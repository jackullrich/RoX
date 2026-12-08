using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Formatting;
using RoX.RoXRenamer;
using RoX.ControlFlow;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace RoX.MethodMultiplexing
{
    /// <summary>
    /// Merges groups of same-shaped private methods of one type into a single
    /// method that takes an extra selector argument and dispatches to the original
    /// bodies, then rewrites every call site to pass the matching selector.
    /// </summary>
    public sealed class MethodMultiplexer
    {
        private readonly List<MethodMuxRefusal> _refusals = new();
        private readonly List<string> _rollbackReasons = new();

        /// <summary>How likely an eligible group is merged (0-100).</summary>
        public int Probability { get; set; } = 100;

        /// <summary>Largest number of methods folded into one merged method.</summary>
        public int MaxGroupSize { get; set; } = 4;
        public MethodMuxDispatch Dispatch { get; set; }
        public int MaxBlocks { get; set; } = 128;
        public int InterleavedGroupCount { get; private set; }

        public int EligibleGroupCount { get; private set; }
        public int MergedGroupCount { get; private set; }
        public int MergedMethodCount { get; private set; }
        public int RewrittenCallSiteCount { get; private set; }

        /// <summary>Projects whose rewrite failed verification and were left unchanged.</summary>
        public int RolledBackProjectCount { get; private set; }

        /// <summary>One entry per rolled-back project, naming the check that failed.</summary>
        public IReadOnlyList<string> RollbackReasons => _rollbackReasons;

        /// <summary>Every method declaration that was considered and left as written, with the rule that stopped it.</summary>
        public IReadOnlyList<MethodMuxRefusal> Refusals => _refusals;

        internal void ApplyOptions(MethodMuxOptions options)
        {
            Probability = options.Probability;
            MaxGroupSize = options.MaxGroupSize;
            Dispatch = options.Dispatch;
            MaxBlocks = options.MaxBlocks;
        }

        public Task<Solution> RunPassAsync(
            Solution solution,
            CancellationToken cancellationToken = default)
            => RunPassAsync(solution, cancellationToken, targetPolicy: null, renameSafety: null);

        public async Task<Solution> RunPassAsync(
            Solution solution,
            CancellationToken cancellationToken,
            ObfuscationTargetPolicy? targetPolicy,
            RenameSafetyAnalysisResult? renameSafety)
        {
            if (Probability is < 0 or > 100)
                throw new ArgumentOutOfRangeException(nameof(Probability));
            if (MaxGroupSize < 2)
                throw new ArgumentOutOfRangeException(nameof(MaxGroupSize));
            if (!Enum.IsDefined(Dispatch)) throw new ArgumentOutOfRangeException(nameof(Dispatch));
            if (MaxBlocks is < 8 or > 1024) throw new ArgumentOutOfRangeException(nameof(MaxBlocks));

            var current = solution;

            // Private methods cannot be referenced across assemblies, so handling
            // one project at a time still covers every call site in the solution.
            foreach (var projectId in solution.ProjectIds)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var project = current.GetProject(projectId);
                if (project == null || project.Language != LanguageNames.CSharp)
                    continue;
                if (Dispatch != MethodMuxDispatch.Plain && (await project.GetCompilationAsync(cancellationToken))?
                    .GetDiagnostics(cancellationToken).Any(d => d.Severity == DiagnosticSeverity.Error) != false) continue;

                var planner = new MethodMuxPlanner(
                    project,
                    Probability,
                    MaxGroupSize,
                    targetPolicy,
                    renameSafety,
                    _refusals,
                    cancellationToken);
                var plan = await planner.PlanAsync();
                if (plan == null)
                    continue;

                if (Dispatch != MethodMuxDispatch.Plain)
                {
                    var observed = new HashSet<DocumentId>();
                    foreach (var document in project.Documents)
                    {
                        var root = await document.GetSyntaxRootAsync(cancellationToken);
                        var model = await document.GetSemanticModelAsync(cancellationToken);
                        if (root == null || model == null || BasicBlockSourceContracts.HasDocumentContract(root, model))
                            observed.Add(document.Id);
                    }
                    var blocked = plan.Groups.Where(g => observed.Contains(g.DocumentId)
                        || g.Members.Any(m => m.CallSites.Any(s => observed.Contains(s.DocumentId)))).ToArray();
                    foreach (var hosted in blocked.GroupBy(g => g.DocumentId))
                    {
                        var document = project.GetDocument(hosted.Key)!;
                        var root = await document.GetSyntaxRootAsync(cancellationToken);
                        var model = await document.GetSemanticModelAsync(cancellationToken);
                        foreach (var group in hosted)
                        {
                            foreach (var member in group.Members)
                            {
                                var declaration = root!.FindNode(member.DeclarationSpan) as Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax;
                                var symbol = declaration == null ? null : model!.GetDeclaredSymbol(declaration);
                                _refusals.Add(new MethodMuxRefusal(symbol?.ToDisplayString() ?? group.MergedName,
                                    MethodMuxRefusalReason.SourceTextContract));
                            }
                            plan.Groups.Remove(group);
                        }
                    }
                    foreach (var group in plan.Groups)
                    {
                        group.Dispatch = Dispatch;
                        group.SelectorXor = RNG.NextInt32() | 1;
                        group.SelectorOffset = RNG.NextInt32() | 1;
                    }
                }

                EligibleGroupCount += plan.EligibleGroupCount;
                if (plan.Groups.Count == 0)
                    continue;

                var applied = await ApplyAsync(current, project, plan, cancellationToken);
                if (applied.Solution == null)
                {
                    RolledBackProjectCount++;
                    _rollbackReasons.Add($"{project.Name}: {applied.Failure}");
                    Console.WriteLine(
                        $"[!] method-mux: rewrite of '{project.Name}' failed verification "
                        + $"({applied.Failure}); project left unchanged.");
                    continue;
                }

                current = applied.Solution;
                MergedGroupCount += plan.Groups.Count;
                MergedMethodCount += plan.Groups.Sum(group => group.Members.Count);
                RewrittenCallSiteCount += applied.CallSites;
            }

            return current;
        }

        /// <summary>
        /// Rewrites every affected document of one project from the same snapshot.
        /// Returns no solution, leaving the project untouched, unless the result
        /// survives a text round trip and introduces no new compiler error.
        /// </summary>
        private async Task<(Solution? Solution, int CallSites, string? Failure)> ApplyAsync(
            Solution solution,
            Project project,
            MuxProjectPlan plan,
            CancellationToken cancellationToken)
        {
            var updated = solution;
            var changedDocuments = new List<DocumentId>();
            var rewrittenCallSites = 0;
            var mergedGroups = 0;

            foreach (var documentId in project.DocumentIds)
            {
                var rewriter = new MethodMuxRewriter(documentId, plan.Groups);
                if (!rewriter.HasWork)
                    continue;

                var document = project.GetDocument(documentId);
                var root = document == null
                    ? null
                    : await document.GetSyntaxRootAsync(cancellationToken);
                if (root == null)
                    return (null, 0, "a planned document has no syntax root");

                var rewritten = rewriter.Visit(root);
                if (rewritten == null
                    || rewriter.RewrittenCallSiteCount != rewriter.PlannedCallSiteCount
                    || rewriter.MergedGroupCount != rewriter.PlannedGroupCount)
                {
                    return (null, 0, "the rewriter did not reach every planned call site and group");
                }

                // Only the merged methods carry the formatter annotation; the rest
                // of the document keeps its original layout.
                rewritten = Formatter.Format(
                    rewritten,
                    Formatter.Annotation,
                    solution.Workspace,
                    cancellationToken: cancellationToken);

                // The tree is what later passes see, but the text is what gets
                // written to disk. They must describe the same program.
                var reparsed = CSharpSyntaxTree.ParseText(
                        rewritten.ToFullString(),
                        (CSharpParseOptions)root.SyntaxTree.Options,
                        cancellationToken: cancellationToken)
                    .GetRoot(cancellationToken);
                if (!HasSameStructure(rewritten, reparsed))
                    return (null, 0, $"'{document!.Name}' does not survive a text round trip");

                updated = updated.WithDocumentSyntaxRoot(documentId, rewritten);
                changedDocuments.Add(documentId);
                rewrittenCallSites += rewriter.RewrittenCallSiteCount;
                mergedGroups += rewriter.MergedGroupCount;
            }

            if (mergedGroups != plan.Groups.Count)
                return (null, 0, "not every planned group was merged");

            int interleaved = 0;
            if (Dispatch == MethodMuxDispatch.Interleaved)
                (updated, interleaved) = await MethodMuxGraph.ApplyAsync(updated, project.Id, plan, MaxBlocks, cancellationToken);

            foreach (var documentId in plan.VerificationDocuments.Concat(changedDocuments).Distinct())
            {
                var before = await GetErrorsAsync(solution, documentId, cancellationToken);
                var after = await GetErrorsAsync(updated, documentId, cancellationToken);
                if (before == null || after == null)
                    return (null, 0, "a rewritten document could not be re-analysed");

                if (after.Count > before.Count)
                {
                    var known = new HashSet<string>(before.Select(diagnostic => diagnostic.Id));
                    var introduced = after.FirstOrDefault(diagnostic => !known.Contains(diagnostic.Id))
                        ?? after[0];
                    return (null, 0, $"it would introduce {introduced.Id}: {introduced.GetMessage()}");
                }
            }

            InterleavedGroupCount += interleaved;
            return (updated, rewrittenCallSites, null);
        }

        /// <summary>
        /// Compares two trees node by node and token by token, ignoring trivia.
        /// <c>SyntaxFactory.AreEquivalent</c> is not used because it also compares
        /// how single-element lists happen to be stored, which differs between a
        /// factory-built tree and the parser's tree for the same text.
        /// </summary>
        private static bool HasSameStructure(SyntaxNode left, SyntaxNode right)
        {
            using var leftItems = left.DescendantNodesAndTokensAndSelf().GetEnumerator();
            using var rightItems = right.DescendantNodesAndTokensAndSelf().GetEnumerator();

            while (true)
            {
                var hasLeft = leftItems.MoveNext();
                var hasRight = rightItems.MoveNext();
                if (hasLeft != hasRight)
                    return false;
                if (!hasLeft)
                    return true;

                var a = leftItems.Current;
                var b = rightItems.Current;
                if (a.RawKind != b.RawKind || a.IsToken != b.IsToken || a.IsMissing != b.IsMissing)
                    return false;
                if (a.IsToken && a.AsToken().Text != b.AsToken().Text)
                    return false;
            }
        }

        private static async Task<List<Diagnostic>?> GetErrorsAsync(
            Solution solution,
            DocumentId documentId,
            CancellationToken cancellationToken)
        {
            var document = solution.GetDocument(documentId);
            if (document == null)
                return null;

            var model = await document.GetSemanticModelAsync(cancellationToken);
            return model?.GetDiagnostics(cancellationToken: cancellationToken)
                .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                .ToList();
        }
    }

    public sealed class MethodMultiplexingPass : IObfuscationPass
    {
        internal const string FeatureCliName = "method-mux";

        public string Name => "Method Multiplexing";
        public string CliName => FeatureCliName;
        public string Description => "Merges same-shaped private methods of a type into one selector-dispatched method";
        public bool EnabledByDefault => false;
        public AttributeTargetingSupport AttributeTargeting
            => AttributeTargetingSupport.Targetable;

        /// <summary>Counts and refusals from the most recent execution.</summary>
        public MethodMultiplexer? LastRun { get; private set; }

        public async Task<Solution> ExecuteAsync(PassContext context)
        {
            var options = context.GetOptions<MethodMuxOptions>();
            var pass = new MethodMultiplexer();
            pass.ApplyOptions(options);
            LastRun = pass;

            // The pipeline only runs the rename-safety preflight when the rename
            // pass is selected. Merging removes a method name just as renaming
            // does, so the same reflection contracts are computed here when they
            // are missing. String literals are still readable at this point because
            // string encryption runs later.
            var renameSafety = context.RenameSafetyAnalysis
                ?? await ReflectionContractAnalyzer.AnalyzeAsync(
                    context.Solution,
                    context.GetOptions<RenamerOptions>().SafetyMode,
                    context.CancellationToken);

            var result = await pass.RunPassAsync(
                context.Solution,
                context.CancellationToken,
                context.TargetPolicy,
                renameSafety);

            Console.WriteLine(
                $"[+] Multiplexed {pass.MergedMethodCount} method(s) into {pass.MergedGroupCount} of "
                + $"{pass.EligibleGroupCount} eligible group(s); rewrote {pass.RewrittenCallSiteCount} call site(s)");
            return result;
        }
    }
}
