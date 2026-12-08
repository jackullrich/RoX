using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;

namespace RoX.RoXRenamer
{
    /// <summary>
    /// Renames all user-defined symbols in a solution using one Roslyn-aware
    /// semantic rewrite pass per document instead of one whole-solution rename
    /// per symbol.
    /// </summary>
    public sealed class RoXRenamer
    {
        private readonly SymbolFilter _filter = new();
        private readonly SymbolFilterConfig _config;
        private readonly ObfuscationTargetPolicy? _targetPolicy;

        public RoXRenamer(SymbolFilterConfig? config = null)
            : this(config, targetPolicy: null)
        {
        }

        internal RoXRenamer(
            SymbolFilterConfig? config,
            ObfuscationTargetPolicy? targetPolicy)
        {
            _config = config ?? new SymbolFilterConfig();
            _targetPolicy = targetPolicy;
        }

        public async Task<Solution> RenameAsync(
            Solution solution,
            CancellationToken cancellationToken = default)
        {
            return await RenameAsync(solution, new RenamerOptions(), cancellationToken);
        }

        public async Task<Solution> RenameAsync(
            Solution solution,
            RenamerOptions options,
            CancellationToken cancellationToken = default)
        {
            return await RenameAsync(
                solution,
                options,
                safetyAnalysis: null,
                cancellationToken);
        }

        internal async Task<Solution> RenameAsync(
            Solution solution,
            RenamerOptions options,
            RenameSafetyAnalysisResult? safetyAnalysis,
            CancellationToken cancellationToken = default)
        {
            ValidateOptions(options);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            safetyAnalysis ??= await ReflectionContractAnalyzer.AnalyzeAsync(
                solution,
                options.SafetyMode,
                cancellationToken);
            var unresolvedReferences = await CollectUnresolvedReferencesAsync(
                solution,
                cancellationToken);
            ObfuscationPipeline.LogElapsed("Rename: finding unresolved references", clock);
            clock.Restart();

            var allSymbols = new HashSet<RenameableSymbol>();
            var preservedSymbols = new HashSet<string>(StringComparer.Ordinal);
            var preservedOriginalNames = new HashSet<string>(StringComparer.Ordinal);
            var reservedIdentifiers = new HashSet<string>(StringComparer.Ordinal);

            foreach (var projectId in solution.ProjectIds)
            {
                var project = solution.GetProject(projectId);
                if (project == null) continue;

                foreach (var documentId in project.DocumentIds)
                {
                    var document = solution.GetDocument(documentId);
                    if (document == null) continue;

                    var semanticModel = await document.GetSemanticModelAsync(cancellationToken);
                    var root = await document.GetSyntaxRootAsync(cancellationToken);
                    if (semanticModel == null || root == null) continue;

                    // Generated names are solution-wide unique. Reserve every existing
                    // identifier as well so a kept/excluded declaration cannot collide
                    // with a newly generated name in the same scope.
                    foreach (var token in root.DescendantTokens())
                    {
                        if (token.IsKind(SyntaxKind.IdentifierToken))
                            reservedIdentifiers.Add(token.ValueText);
                    }

                    var collector = new UnifiedSymbolCollector(semanticModel, _filter, document.Id);
                    collector.Visit(root);

                    foreach (var symbol in collector.Symbols)
                    {
                        // The shared policy owns both hierarchical CLI filters and
                        // attribute selection. Direct API callers without a policy keep
                        // the original SymbolFilterConfig behavior.
                        var isSelected = _targetPolicy?.IsSelected(
                            symbol.DocumentId,
                            symbol.Symbol,
                            featureCliName: "rename",
                            enabledByDefault: true)
                            ?? _config.IsAllowed(symbol.Symbol);
                        if (isSelected
                            && symbol.Symbol is IParameterSymbol parameter
                            && unresolvedReferences.NamedArgumentLabels.Contains(parameter.Name))
                        {
                            // If an incomplete workspace cannot bind a named argument,
                            // its target parameter cannot be rewritten safely. Keep any
                            // matching source parameter stable rather than emitting a
                            // declaration/call-site mismatch (CS1739).
                            preservedOriginalNames.Add(symbol.OriginalName);
                        }
                        else if (isSelected
                            && symbol.Symbol is IMethodSymbol method
                            && unresolvedReferences.InvocationNames.Contains(method.Name))
                        {
                            // An unresolved invocation cannot follow a renamed source
                            // method. Preserve matching declarations so a complete build
                            // can bind the original call after RoX persists the source.
                            preservedOriginalNames.Add(symbol.OriginalName);
                        }
                        else if (isSelected && safetyAnalysis.ShouldPreserve(symbol.Symbol))
                        {
                            preservedSymbols.Add(RenameSafetySymbolKey.Create(symbol.Symbol));
                            preservedOriginalNames.Add(symbol.OriginalName);
                        }
                        else if (isSelected)
                        {
                            allSymbols.Add(symbol);
                        }
                        else
                        {
                            preservedOriginalNames.Add(symbol.OriginalName);
                        }
                    }
                }
            }

            ObfuscationPipeline.LogElapsed("Rename: collecting symbols", clock);
            clock.Restart();
            Console.WriteLine($"[+] Collected {allSymbols.Count} renameable symbols");
            if (preservedSymbols.Count > 0)
            {
                Console.WriteLine(
                    $"[+] Preserved {preservedSymbols.Count} renameable symbol(s) for runtime/API name compatibility");
            }

            var ordered = RenameOrdering.OrderForRename(allSymbols);
            var renamePlan = BuildSymbolRenameMap(
                solution,
                ordered,
                reservedIdentifiers,
                options);
            var symbolRenameMap = renamePlan.SymbolRenameMap;
            var documentationRenameMap = BuildDocumentationRenameMap(symbolRenameMap);
            var disabledTextRenameMap = BuildDisabledTextRenameMap(
                ordered,
                symbolRenameMap,
                preservedOriginalNames);

            ObfuscationPipeline.LogElapsed("Rename: assigning names", clock);
            clock.Restart();

            if (!string.IsNullOrWhiteSpace(options.MapOutPath))
            {
                renamePlan.MapDocument.Save(options.MapOutPath);
                Console.WriteLine($"[+] Wrote rename map: {options.MapOutPath}");
            }

            var currentSolution = await RewriteDocumentsAsync(
                solution,
                symbolRenameMap,
                documentationRenameMap,
                cancellationToken);

            ObfuscationPipeline.LogElapsed("Rename: rewriting documents", clock);
            clock.Restart();
            Console.WriteLine($"[+] Renaming complete: {symbolRenameMap.Count} symbols assigned");

            if (disabledTextRenameMap.Count > 0)
            {
                Console.WriteLine("[+] Patching disabled preprocessor regions...");
                currentSolution = await PatchDisabledTextAsync(
                    currentSolution,
                    disabledTextRenameMap,
                    cancellationToken);
            }

            return currentSolution;
        }

        private static async Task<UnresolvedReferenceProtection> CollectUnresolvedReferencesAsync(
            Solution solution,
            CancellationToken cancellationToken)
        {
            var labels = new HashSet<string>(StringComparer.Ordinal);
            var invocationNames = new HashSet<string>(StringComparer.Ordinal);

            foreach (var project in solution.Projects)
            {
                foreach (var document in project.Documents)
                {
                    var root = await document.GetSyntaxRootAsync(cancellationToken);
                    var model = await document.GetSemanticModelAsync(cancellationToken);
                    if (root == null || model == null)
                        continue;

                    foreach (var argument in root.DescendantNodes().OfType<ArgumentSyntax>())
                    {
                        if (argument.NameColon == null)
                            continue;

                        var parameter = (model.GetOperation(argument, cancellationToken)
                            as IArgumentOperation)?.Parameter;
                        if (parameter == null)
                            labels.Add(argument.NameColon.Name.Identifier.ValueText);
                    }

                    foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
                    {
                        var symbolInfo = model.GetSymbolInfo(invocation, cancellationToken);
                        if (symbolInfo.Symbol != null || symbolInfo.CandidateSymbols.Length == 1)
                            continue;

                        var name = invocation.Expression switch
                        {
                            MemberAccessExpressionSyntax memberAccess => memberAccess.Name.Identifier.ValueText,
                            MemberBindingExpressionSyntax memberBinding => memberBinding.Name.Identifier.ValueText,
                            SimpleNameSyntax simpleName => simpleName.Identifier.ValueText,
                            _ => string.Empty,
                        };
                        if (name.Length > 0)
                            invocationNames.Add(name);
                    }
                }
            }

            return new UnresolvedReferenceProtection(labels, invocationNames);
        }

        private async Task<Solution> RewriteDocumentsAsync(
            Solution solution,
            IReadOnlyDictionary<ISymbol, string> symbolRenameMap,
            IReadOnlyDictionary<string, string> documentationRenameMap,
            CancellationToken cancellationToken)
        {
            var currentSolution = solution;

            foreach (var projectId in solution.ProjectIds)
            {
                var project = solution.GetProject(projectId);
                if (project == null) continue;

                foreach (var documentId in project.DocumentIds)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var document = solution.GetDocument(documentId);
                    if (document == null) continue;

                    var root = await document.GetSyntaxRootAsync(cancellationToken);
                    var semanticModel = await document.GetSemanticModelAsync(cancellationToken);
                    if (root == null || semanticModel == null) continue;

                    var rewriter = new SemanticBatchRenamer(
                        semanticModel,
                        symbolRenameMap,
                        documentationRenameMap);
                    var newRoot = rewriter.Visit(root);

                    if (!ReferenceEquals(root, newRoot))
                        currentSolution = currentSolution.WithDocumentSyntaxRoot(documentId, newRoot!);
                }
            }

            return currentSolution;
        }

        private static RenamePlan BuildSymbolRenameMap(
            Solution solution,
            IReadOnlyCollection<RenameableSymbol> orderedSymbols,
            IReadOnlyCollection<string> reservedIdentifiers,
            RenamerOptions options)
        {
            var renameMap = new Dictionary<ISymbol, string>(SymbolEqualityComparer.Default);
            var entries = new List<RenameMapEntry>();
            var nameGen = new NameGenerator(options.Mode, options.Seed);
            foreach (var identifier in reservedIdentifiers)
                nameGen.Reserve(identifier);

            var imported = string.IsNullOrWhiteSpace(options.MapInPath)
                ? null
                : RenameMapDocument.Load(options.MapInPath).ToEntryLookup();

            foreach (var entry in orderedSymbols)
            {
                var symbolKey = GetRenameKey(entry.Symbol);
                if (renameMap.ContainsKey(symbolKey))
                    continue;

                var mapKey = RenameMapKey.Create(entry, solution);
                string newName;
                if (imported != null && imported.TryGetValue(mapKey, out var importedEntry))
                {
                    newName = importedEntry.NewName;
                    if (!nameGen.Reserve(newName))
                        throw new InvalidOperationException(
                            $"Rename map assigns duplicate new name '{newName}'.");
                }
                else
                {
                    newName = nameGen.Generate(entry.Category);
                }

                renameMap[symbolKey] = newName;
                entries.Add(new RenameMapEntry
                {
                    SymbolKey = mapKey,
                    Kind = entry.Symbol.Kind.ToString(),
                    Category = entry.Category.ToString(),
                    OriginalName = entry.OriginalName,
                    OriginalDisplay = entry.Symbol.ToDisplayString(
                        SymbolDisplayFormat.FullyQualifiedFormat),
                    NewName = newName
                });
            }

            var mapDocument = new RenameMapDocument
            {
                Version = 1,
                Tool = "RoX",
                Mode = options.Mode.ToString().ToLowerInvariant(),
                SeedHash = RenameMapDocument.ComputeSeedHash(options.Seed),
                Entries = entries
            };

            return new RenamePlan(renameMap, mapDocument);
        }

        private static Dictionary<string, string> BuildDocumentationRenameMap(
            IReadOnlyDictionary<ISymbol, string> symbolRenameMap)
        {
            var renameMap = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (var entry in symbolRenameMap)
            {
                var documentationId = SemanticBatchRenamer.CreateDocumentationKey(entry.Key);
                if (!string.IsNullOrEmpty(documentationId))
                    renameMap[documentationId] = entry.Value;
            }

            return renameMap;
        }

        private static Dictionary<string, HashSet<string>> BuildDisabledTextRenameMap(
            IReadOnlyCollection<RenameableSymbol> orderedSymbols,
            IReadOnlyDictionary<ISymbol, string> symbolRenameMap,
            IReadOnlySet<string> preservedOriginalNames)
        {
            var renameMap = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

            foreach (var entry in orderedSymbols)
            {
                // Disabled text has no semantic binding. If any kept declaration uses
                // the same identifier, a textual replacement could bind to the wrong
                // symbol when another preprocessor configuration is compiled.
                if (preservedOriginalNames.Contains(entry.OriginalName))
                    continue;

                var symbolKey = GetRenameKey(entry.Symbol);
                if (!symbolRenameMap.TryGetValue(symbolKey, out var newName))
                    continue;

                if (!renameMap.TryGetValue(entry.OriginalName, out var renamedValues))
                {
                    renamedValues = new HashSet<string>(StringComparer.Ordinal);
                    renameMap[entry.OriginalName] = renamedValues;
                }

                renamedValues.Add(newName);
            }

            return renameMap;
        }

        /// <summary>
        /// Roslyn's semantic rewrite does not touch disabled preprocessor regions.
        /// This pass scans DisabledTextTrivia spans and does whole-word text replacement.
        /// </summary>
        private static async Task<Solution> PatchDisabledTextAsync(
            Solution solution,
            Dictionary<string, HashSet<string>> renameMap,
            CancellationToken ct)
        {
            var sortedEntries = renameMap
                .Where(kv => kv.Value.Count == 1)
                .Select(kv => new KeyValuePair<string, string>(kv.Key, kv.Value.First()))
                .OrderByDescending(kv => kv.Key.Length)
                .ToList();
            int ambiguousCount = renameMap.Count - sortedEntries.Count;

            int patchedFiles = 0;

            foreach (var projectId in solution.ProjectIds)
            {
                var project = solution.GetProject(projectId);
                if (project == null) continue;

                foreach (var docId in project.DocumentIds)
                {
                    var doc = solution.GetDocument(docId);
                    if (doc == null) continue;

                    var root = await doc.GetSyntaxRootAsync(ct);
                    if (root == null) continue;

                    var disabledSpans = root.DescendantTrivia()
                        .Where(t => t.IsKind(SyntaxKind.DisabledTextTrivia))
                        .Select(t => t.Span)
                        .ToList();

                    if (disabledSpans.Count == 0) continue;

                    var sourceText = await doc.GetTextAsync(ct);
                    var changes = new List<TextChange>();

                    foreach (var span in disabledSpans.OrderByDescending(s => s.Start))
                    {
                        var triviaText = sourceText.ToString(span);
                        var patched = ReplaceWholeWords(triviaText, sortedEntries);

                        if (patched != triviaText)
                            changes.Add(new TextChange(span, patched));
                    }

                    if (changes.Count > 0)
                    {
                        var newText = sourceText.WithChanges(changes);
                        solution = solution.WithDocumentText(docId, newText);
                        patchedFiles++;
                    }
                }
            }

            if (ambiguousCount > 0)
                Console.WriteLine($"[+] Skipped {ambiguousCount} ambiguous disabled-text rename(s)");

            if (patchedFiles > 0)
                Console.WriteLine($"[+] Patched disabled text in {patchedFiles} file(s)");

            return solution;
        }

        private static string ReplaceWholeWords(
            string text,
            List<KeyValuePair<string, string>> sortedEntries)
        {
            foreach (var kv in sortedEntries)
            {
                var oldName = kv.Key;
                var newName = kv.Value;

                int idx = 0;
                while (idx <= text.Length - oldName.Length)
                {
                    int pos = text.IndexOf(oldName, idx, StringComparison.Ordinal);
                    if (pos < 0) break;

                    bool leftBoundary = pos == 0 || !IsIdentifierChar(text[pos - 1]);
                    bool rightBoundary = pos + oldName.Length >= text.Length
                        || !IsIdentifierChar(text[pos + oldName.Length]);

                    if (leftBoundary && rightBoundary)
                    {
                        text = text.Substring(0, pos) + newName + text.Substring(pos + oldName.Length);
                        idx = pos + newName.Length;
                    }
                    else
                    {
                        idx = pos + 1;
                    }
                }
            }

            return text;
        }

        private static bool IsIdentifierChar(char c) => char.IsLetterOrDigit(c) || c == '_';

        private static ISymbol GetRenameKey(ISymbol symbol)
        {
            if (symbol is IMethodSymbol method)
            {
                // Reduced extension method -> its underlying definition.
                if (method.ReducedFrom is { } reduced)
                    method = reduced;

                // Partial implementation part -> its defining part, so both
                // declarations (and call sites) share one name (else CS0759).
                if (method.PartialDefinitionPart is { } definition)
                    method = definition;

                symbol = method;
            }

            return symbol.OriginalDefinition;
        }

        private static void ValidateOptions(RenamerOptions options)
        {
            if (options.Mode == RenameMode.Reversible && string.IsNullOrWhiteSpace(options.Seed))
            {
                throw new InvalidOperationException(
                    "--rename-seed is required when --rename-mode reversible is used.");
            }
        }

        private sealed record RenamePlan(
            Dictionary<ISymbol, string> SymbolRenameMap,
            RenameMapDocument MapDocument);

        private sealed record UnresolvedReferenceProtection(
            HashSet<string> NamedArgumentLabels,
            HashSet<string> InvocationNames);
    }

    public sealed class RenamerPass : IObfuscationPass
    {
        public string Name => "Symbol Renamer";
        public string CliName => "rename";
        public string Description => "Renames all user-defined symbols using configurable name modes";
        public bool EnabledByDefault => true;
        public PassPhase Phase => PassPhase.Naming;
        public AttributeTargetingSupport AttributeTargeting
            => AttributeTargetingSupport.Targetable;

        public async Task<Solution> ExecuteAsync(PassContext context)
        {
            var options = context.GetOptions<RenamerOptions>();
            var pass = new RoXRenamer(context.SymbolFilter, context.TargetPolicy);
            return await pass.RenameAsync(
                context.Solution,
                options,
                context.RenameSafetyAnalysis,
                context.CancellationToken);
        }
    }
}
