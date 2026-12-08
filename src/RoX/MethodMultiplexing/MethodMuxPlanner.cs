using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using RoX.RoXRenamer;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace RoX.MethodMultiplexing
{
    /// <summary>
    /// Analyses one project snapshot and decides which methods are merged. Nothing
    /// is rewritten here; the plan only records spans in the snapshot it was built
    /// from.
    /// </summary>
    internal sealed class MethodMuxPlanner
    {
        private sealed record DocumentState(
            Document Document,
            SyntaxNode Root,
            SemanticModel Model,
            bool IsGenerated,
            bool IsLinked);

        private readonly Project _project;
        private readonly int _probability;
        private readonly int _maxGroupSize;
        private readonly ObfuscationTargetPolicy? _targetPolicy;
        private readonly RenameSafetyAnalysisResult? _renameSafety;
        private readonly List<MethodMuxRefusal> _refusals;
        private readonly CancellationToken _cancellationToken;

        private readonly List<DocumentState> _documents = new();
        private readonly Dictionary<SyntaxTree, DocumentState> _documentsByTree = new();
        private readonly Dictionary<INamedTypeSymbol, bool> _typeEligibility =
            new(SymbolEqualityComparer.Default);
        private readonly Dictionary<SyntaxTree, List<int>> _directivePositions = new();
        private readonly Dictionary<SyntaxTree, HashSet<string>> _identifiersByTree = new();
        private readonly Dictionary<INamedTypeSymbol, HashSet<string>> _reservedNames =
            new(SymbolEqualityComparer.Default);
        private readonly Dictionary<string, HashSet<DocumentId>> _documentsMentioningName =
            new(StringComparer.Ordinal);

        public MethodMuxPlanner(
            Project project,
            int probability,
            int maxGroupSize,
            ObfuscationTargetPolicy? targetPolicy,
            RenameSafetyAnalysisResult? renameSafety,
            List<MethodMuxRefusal> refusals,
            CancellationToken cancellationToken)
        {
            _project = project;
            _probability = probability;
            _maxGroupSize = maxGroupSize;
            _targetPolicy = targetPolicy;
            _renameSafety = renameSafety;
            _refusals = refusals;
            _cancellationToken = cancellationToken;
        }

        public async Task<MuxProjectPlan?> PlanAsync()
        {
            var compilation = await _project.GetCompilationAsync(_cancellationToken);
            if (compilation == null)
                return null;

            // The unknown-selector arm throws this type; without exactly one
            // definition the generated code could not be proven to compile.
            if (compilation.GetTypeByMetadataName("System.InvalidOperationException") == null)
                return null;

            foreach (var documentId in _project.DocumentIds)
            {
                var document = _project.GetDocument(documentId);
                if (document == null || !document.SupportsSyntaxTree)
                    continue;

                var root = await document.GetSyntaxRootAsync(_cancellationToken);
                var model = await document.GetSemanticModelAsync(_cancellationToken);
                if (root == null || model == null)
                    continue;

                var state = new DocumentState(
                    document,
                    root,
                    model,
                    _targetPolicy?.IsGeneratedDocument(documentId) ?? false,
                    document.GetLinkedDocumentIds().Length > 0);
                _documents.Add(state);
                _documentsByTree[root.SyntaxTree] = state;
            }

            var candidates = CollectCandidates(compilation);
            if (candidates.Count == 0)
                return null;

            var plan = new MuxProjectPlan();
            ScanReferences(candidates);

            foreach (var candidate in candidates)
            {
                _cancellationToken.ThrowIfCancellationRequested();

                if (candidate.Refusal == null && candidate.CallSites.Count == 0)
                    candidate.Refuse(MethodMuxRefusalReason.NoDirectCallSite);

                if (candidate.Refusal == null)
                {
                    var bodyRefusal = MethodMuxEligibility.GetBodyRefusal(candidate, _cancellationToken);
                    if (bodyRefusal.HasValue)
                        candidate.Refuse(bodyRefusal.Value);
                }

                if (candidate.Refusal.HasValue)
                    Report(candidate.Symbol, candidate.Refusal.Value);
            }

            BuildGroups(candidates, plan);
            return plan;
        }

        /// <summary>
        /// A reference to a removed method can only dangle in a document that
        /// spelled its name, so those documents are re-checked after the rewrite.
        /// </summary>
        private void AddVerificationDocuments(MuxProjectPlan plan, IEnumerable<MuxCandidate> members)
        {
            foreach (var member in members)
            {
                if (_documentsMentioningName.TryGetValue(member.Symbol.Name, out var documents))
                    plan.VerificationDocuments.UnionWith(documents);
            }
        }

        // ── Candidate discovery ─────────────────────────────────────────────

        private List<MuxCandidate> CollectCandidates(Compilation compilation)
        {
            var candidates = new List<MuxCandidate>();

            foreach (var state in _documents)
            {
                // Documents emitted by earlier passes are never a source of groups.
                if (state.IsGenerated)
                    continue;

                var typeDeclarations = state.Root
                    .DescendantNodes(node => node is CompilationUnitSyntax
                        or BaseNamespaceDeclarationSyntax
                        or TypeDeclarationSyntax)
                    .OfType<TypeDeclarationSyntax>();

                foreach (var typeDeclaration in typeDeclarations)
                {
                    _cancellationToken.ThrowIfCancellationRequested();

                    var methods = typeDeclaration.Members.OfType<MethodDeclarationSyntax>().ToList();
                    if (methods.Count == 0)
                        continue;

                    if (state.Model.GetDeclaredSymbol(typeDeclaration, _cancellationToken)
                        is not INamedTypeSymbol type)
                    {
                        continue;
                    }

                    var typeEligible = IsEligibleType(type);

                    foreach (var method in methods)
                    {
                        var symbol = state.Model.GetDeclaredSymbol(method, _cancellationToken);
                        if (symbol == null)
                            continue;

                        if (!typeEligible)
                        {
                            Report(symbol, MethodMuxRefusalReason.UnsupportedContainingType);
                            continue;
                        }

                        var refusal = MethodMuxEligibility.GetDeclarationRefusal(
                            method,
                            symbol,
                            compilation,
                            _cancellationToken);

                        if (refusal == null
                            && _renameSafety != null
                            && _renameSafety.ShouldPreserve(symbol))
                        {
                            refusal = MethodMuxRefusalReason.RenameSafetyProtected;
                        }

                        if (refusal == null
                            && _targetPolicy != null
                            && !_targetPolicy.IsSelected(
                                state.Document.Id,
                                symbol,
                                MethodMultiplexingPass.FeatureCliName,
                                enabledByDefault: false))
                        {
                            refusal = MethodMuxRefusalReason.ExcludedByPolicy;
                        }

                        if (refusal.HasValue)
                        {
                            Report(symbol, refusal.Value);
                            continue;
                        }

                        candidates.Add(new MuxCandidate
                        {
                            Symbol = symbol,
                            DocumentId = state.Document.Id,
                            Declaration = method,
                            TypeDeclaration = typeDeclaration,
                            Model = state.Model,
                            BucketKey = new MuxBucketKey(
                                state.Document.Id,
                                typeDeclaration.Span,
                                symbol.IsStatic,
                                GetDirectiveSegment(method),
                                MethodMuxEligibility.GetSignature(symbol)),
                            ParameterNames = symbol.Parameters.Select(p => p.Name).ToArray(),
                        });
                    }
                }
            }

            return candidates;
        }

        private bool IsEligibleType(INamedTypeSymbol type)
        {
            if (_typeEligibility.TryGetValue(type, out var cached))
                return cached;

            var eligible = ComputeTypeEligibility(type);
            _typeEligibility[type] = eligible;
            return eligible;
        }

        private bool ComputeTypeEligibility(INamedTypeSymbol type)
        {
            if (type.TypeKind is not (TypeKind.Class or TypeKind.Struct)
                || type.IsRecord
                || type.IsImplicitlyDeclared
                || type.IsAnonymousType
                || type.IsComImport
                || type.DeclaringSyntaxReferences.IsEmpty)
            {
                return false;
            }

            for (var current = type; current != null; current = current.ContainingType)
            {
                if (current.IsGenericType)
                    return false;
            }

            // Private members are only reachable from the declaring type's own
            // parts (including nested types), so these parts are exactly where a
            // call site can live. Each of them must be rewritable and fully visible:
            // no generated or linked document, and no conditional compilation that
            // could hide a call site in inactive text.
            foreach (var reference in type.DeclaringSyntaxReferences)
            {
                if (!_documentsByTree.TryGetValue(reference.SyntaxTree, out var state)
                    || state.IsGenerated
                    || state.IsLinked)
                {
                    return false;
                }

                if (reference.GetSyntax(_cancellationToken) is not TypeDeclarationSyntax part
                    || part is not (ClassDeclarationSyntax or StructDeclarationSyntax)
                    || MethodMuxEligibility.HasConditionalDirectives(part)
                    || MethodMuxEligibility.IsInUnsafeTypeContext(part))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Counts the non-region directives that precede the method. Methods only
        /// merge within one directive-free stretch, so a body never crosses a
        /// <c>#nullable</c>, <c>#pragma</c> or <c>#line</c> boundary.
        /// </summary>
        private int GetDirectiveSegment(MethodDeclarationSyntax method)
        {
            var tree = method.SyntaxTree;
            if (!_directivePositions.TryGetValue(tree, out var positions))
            {
                positions = new List<int>();
                var root = tree.GetRoot(_cancellationToken);
                if (root.ContainsDirectives)
                {
                    for (var directive = root.GetFirstDirective();
                         directive != null;
                         directive = directive.GetNextDirective())
                    {
                        if (directive is RegionDirectiveTriviaSyntax or EndRegionDirectiveTriviaSyntax)
                            continue;
                        positions.Add(directive.SpanStart);
                    }
                }

                _directivePositions[tree] = positions;
            }

            var segment = 0;
            foreach (var position in positions)
            {
                if (position >= method.SpanStart)
                    break;
                segment++;
            }

            return segment;
        }

        // ── Reference scan ──────────────────────────────────────────────────

        private void ScanReferences(List<MuxCandidate> candidates)
        {
            var bySymbol = new Dictionary<IMethodSymbol, MuxCandidate>(SymbolEqualityComparer.Default);
            var byName = new Dictionary<string, List<MuxCandidate>>(StringComparer.Ordinal);
            foreach (var candidate in candidates)
            {
                bySymbol[candidate.Symbol] = candidate;
                if (!byName.TryGetValue(candidate.Symbol.Name, out var sameName))
                    byName[candidate.Symbol.Name] = sameName = new List<MuxCandidate>();
                sameName.Add(candidate);
            }

            foreach (var state in _documents)
            {
                _cancellationToken.ThrowIfCancellationRequested();

                // Structured trivia is included so documentation crefs count as
                // references too.
                var identifiers = state.Root
                    .DescendantNodes(descendIntoTrivia: true)
                    .OfType<IdentifierNameSyntax>()
                    .Where(identifier => byName.ContainsKey(identifier.Identifier.ValueText));

                foreach (var identifier in identifiers)
                {
                    var name = identifier.Identifier.ValueText;
                    if (!_documentsMentioningName.TryGetValue(name, out var documents))
                        _documentsMentioningName[name] = documents = new HashSet<DocumentId>();
                    documents.Add(state.Document.Id);

                    ClassifyReference(state, identifier, bySymbol, byName);
                }
            }
        }

        private void ClassifyReference(
            DocumentState state,
            IdentifierNameSyntax identifier,
            Dictionary<IMethodSymbol, MuxCandidate> bySymbol,
            Dictionary<string, List<MuxCandidate>> byName)
        {
            var info = state.Model.GetSymbolInfo(identifier, _cancellationToken);

            if (info.Symbol != null)
            {
                if (info.Symbol is not IMethodSymbol method)
                    return;

                method = method.ReducedFrom ?? method;
                if (!bySymbol.TryGetValue(method.OriginalDefinition, out var candidate))
                    return;

                var invocation = GetDirectInvocation(identifier);
                if (invocation == null)
                {
                    candidate.Refuse(MethodMuxRefusalReason.MethodGroupReference);
                    return;
                }

                var siteRefusal = GetCallSiteRefusal(state, invocation, candidate);
                if (siteRefusal.HasValue)
                {
                    candidate.Refuse(siteRefusal.Value);
                    return;
                }

                candidate.CallSites.Add(new MuxCallSite(state.Document.Id, invocation.Span));
                return;
            }

            if (!info.CandidateSymbols.IsEmpty)
            {
                var reason = IsNameofArgument(identifier)
                    ? MethodMuxRefusalReason.NameofReference
                    : MethodMuxRefusalReason.AmbiguousReference;

                foreach (var symbol in info.CandidateSymbols)
                {
                    if (symbol is IMethodSymbol method
                        && bySymbol.TryGetValue(
                            (method.ReducedFrom ?? method).OriginalDefinition,
                            out var candidate))
                    {
                        candidate.Refuse(reason);
                    }
                }

                return;
            }

            // Nothing bound at all. Inside the declaring type this can be a
            // dynamically dispatched call to the private method, which is resolved
            // by name at run time.
            foreach (var candidate in byName[identifier.Identifier.ValueText])
            {
                foreach (var reference in candidate.Symbol.ContainingType.DeclaringSyntaxReferences)
                {
                    if (reference.SyntaxTree == identifier.SyntaxTree
                        && reference.Span.Contains(identifier.Span))
                    {
                        candidate.Refuse(MethodMuxRefusalReason.AmbiguousReference);
                        break;
                    }
                }
            }
        }

        private static InvocationExpressionSyntax? GetDirectInvocation(IdentifierNameSyntax identifier)
        {
            ExpressionSyntax callee = identifier;
            switch (identifier.Parent)
            {
                case MemberAccessExpressionSyntax access
                    when access.IsKind(SyntaxKind.SimpleMemberAccessExpression) && access.Name == identifier:
                    callee = access;
                    break;
                case MemberBindingExpressionSyntax binding when binding.Name == identifier:
                    callee = binding;
                    break;
            }

            return callee.Parent is InvocationExpressionSyntax invocation && invocation.Expression == callee
                ? invocation
                : null;
        }

        private static bool IsNameofArgument(IdentifierNameSyntax identifier)
        {
            return identifier.Ancestors()
                .OfType<InvocationExpressionSyntax>()
                .Any(invocation => invocation.Expression is IdentifierNameSyntax
                {
                    Identifier.ValueText: "nameof"
                });
        }

        private MethodMuxRefusalReason? GetCallSiteRefusal(
            DocumentState state,
            InvocationExpressionSyntax invocation,
            MuxCandidate candidate)
        {
            if (state.IsGenerated || state.IsLinked)
                return MethodMuxRefusalReason.UnsupportedCallSite;

            // A dynamic invocation binds by name at run time; only a statically
            // bound call to exactly this method may be rewritten.
            if (state.Model.GetOperation(invocation, _cancellationToken) is not IInvocationOperation operation
                || !SymbolEqualityComparer.Default.Equals(
                    (operation.TargetMethod.ReducedFrom ?? operation.TargetMethod).OriginalDefinition,
                    candidate.Symbol))
            {
                return MethodMuxRefusalReason.UnsupportedCallSite;
            }

            var arguments = invocation.ArgumentList.Arguments;
            if (arguments.Count != candidate.ParameterNames.Count)
                return MethodMuxRefusalReason.UnsupportedCallSite;

            foreach (var argument in arguments)
            {
                if (!argument.RefKindKeyword.IsKind(SyntaxKind.None))
                    return MethodMuxRefusalReason.UnsupportedCallSite;

                if (argument.NameColon != null
                    && !candidate.ParameterNames.Contains(argument.NameColon.Name.Identifier.ValueText))
                {
                    return MethodMuxRefusalReason.UnsupportedCallSite;
                }
            }

            // Code the user excluded stays byte-for-byte untouched, so a method
            // called from it cannot be merged.
            if (_targetPolicy != null
                && !_targetPolicy.IsSelected(
                    state.Document.Id,
                    invocation,
                    state.Model,
                    MethodMultiplexingPass.FeatureCliName,
                    enabledByDefault: false))
            {
                return MethodMuxRefusalReason.CallSiteExcludedByPolicy;
            }

            return null;
        }

        // ── Grouping ────────────────────────────────────────────────────────

        private void BuildGroups(List<MuxCandidate> candidates, MuxProjectPlan plan)
        {
            // Buckets keep first-appearance order so RNG draws happen in the same
            // sequence for the same input.
            var buckets = new List<List<MuxCandidate>>();
            var bucketIndex = new Dictionary<MuxBucketKey, int>();
            foreach (var candidate in candidates)
            {
                if (candidate.Refusal.HasValue)
                    continue;

                if (!bucketIndex.TryGetValue(candidate.BucketKey, out var index))
                {
                    index = buckets.Count;
                    bucketIndex[candidate.BucketKey] = index;
                    buckets.Add(new List<MuxCandidate>());
                }

                buckets[index].Add(candidate);
            }

            foreach (var bucket in buckets)
            {
                if (bucket.Count < 2)
                    continue;

                // Which same-shaped methods end up together is itself seed dependent.
                bucket.Shuffle();

                var chunkCount = (bucket.Count + _maxGroupSize - 1) / _maxGroupSize;
                var baseSize = bucket.Count / chunkCount;
                var remainder = bucket.Count % chunkCount;
                var offset = 0;

                for (var chunk = 0; chunk < chunkCount; chunk++)
                {
                    var size = baseSize + (chunk < remainder ? 1 : 0);
                    var members = bucket.GetRange(offset, size);
                    offset += size;

                    if (members.Count < 2)
                        continue;

                    plan.EligibleGroupCount++;
                    if (!RNG.Roll(_probability))
                        continue;

                    plan.Groups.Add(CreateGroup(plan.Groups.Count, members));
                    AddVerificationDocuments(plan, members);
                }
            }
        }

        private MuxGroupPlan CreateGroup(int id, List<MuxCandidate> members)
        {
            members.Sort((left, right) => left.Declaration.SpanStart.CompareTo(right.Declaration.SpanStart));

            var first = members[0];
            var type = first.Symbol.ContainingType;
            var reserved = GetReservedNames(type);

            var mergedName = NextFreeName(reserved, type);
            var selectorName = NextFreeName(reserved, type);

            var parameterCount = first.ParameterNames.Count;
            var syntheticNames = new string?[parameterCount];
            for (var i = 0; i < parameterCount; i++)
            {
                var shared = members.All(member => member.ParameterNames[i] == first.ParameterNames[i]);
                syntheticNames[i] = shared ? null : NextFreeName(reserved, type);
            }

            var selectors = new HashSet<int>();
            var memberPlans = new List<MuxMemberPlan>(members.Count);
            foreach (var member in members)
            {
                int selector;
                do
                {
                    selector = RNG.NextInt32(1, int.MaxValue);
                } while (!selectors.Add(selector));

                memberPlans.Add(new MuxMemberPlan
                {
                    DeclarationSpan = member.Declaration.Span,
                    Selector = selector,
                    NeedsTrailingReturn = member.NeedsTrailingReturn,
                    ParameterNames = member.ParameterNames,
                    CallSites = member.CallSites.ToArray(),
                });
            }

            var caseOrder = Enumerable.Range(0, members.Count).ToList();
            caseOrder.Shuffle();

            return new MuxGroupPlan
            {
                Id = id,
                DocumentId = first.DocumentId,
                TypeSpan = first.TypeDeclaration.Span,
                MergedName = mergedName,
                SelectorName = selectorName,
                IsStatic = first.Symbol.IsStatic,
                ReturnsVoid = first.Symbol.ReturnsVoid,
                SyntheticParameterNames = syntheticNames,
                Members = memberPlans,
                CaseOrder = caseOrder,
            };
        }

        /// <summary>
        /// Every identifier written in any file that declares part of the type. A
        /// generated name outside this set cannot capture, shadow or be captured by
        /// anything a moved body or rewritten call site refers to.
        /// </summary>
        private HashSet<string> GetReservedNames(INamedTypeSymbol type)
        {
            if (_reservedNames.TryGetValue(type, out var reserved))
                return reserved;

            reserved = new HashSet<string>(StringComparer.Ordinal);
            foreach (var reference in type.DeclaringSyntaxReferences)
            {
                if (!_identifiersByTree.TryGetValue(reference.SyntaxTree, out var identifiers))
                {
                    identifiers = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var token in reference.SyntaxTree.GetRoot(_cancellationToken).DescendantTokens())
                    {
                        if (token.IsKind(SyntaxKind.IdentifierToken))
                            identifiers.Add(token.ValueText);
                    }

                    _identifiersByTree[reference.SyntaxTree] = identifiers;
                }

                reserved.UnionWith(identifiers);
            }

            _reservedNames[type] = reserved;
            return reserved;
        }

        private static string NextFreeName(HashSet<string> reserved, INamedTypeSymbol type)
        {
            while (true)
            {
                var name = "_" + RNG.NextString(10);
                if (reserved.Contains(name) || HasMemberNamed(type, name))
                    continue;

                reserved.Add(name);
                return name;
            }
        }

        private static bool HasMemberNamed(INamedTypeSymbol type, string name)
        {
            for (INamedTypeSymbol? current = type; current != null; current = current.BaseType)
            {
                if (!current.GetMembers(name).IsEmpty)
                    return true;
            }

            return false;
        }

        private static readonly SymbolDisplayFormat ReportFormat = new(
            typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
            genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
            memberOptions: SymbolDisplayMemberOptions.IncludeContainingType
                | SymbolDisplayMemberOptions.IncludeParameters,
            parameterOptions: SymbolDisplayParameterOptions.IncludeType,
            miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes);

        private void Report(IMethodSymbol symbol, MethodMuxRefusalReason reason)
        {
            _refusals.Add(new MethodMuxRefusal(symbol.ToDisplayString(ReportFormat), reason));
        }
    }
}
