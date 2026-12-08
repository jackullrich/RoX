using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
namespace RoX.PInvoke
{
    public sealed class PInvokePass
    {
        private readonly ObfuscationTargetPolicy? _targetPolicy;

        public int CollectedCount { get; private set; }
        public int RewrittenCount { get; private set; }

        internal const string AnnotationKind = "PInvokeProxy";

        public PInvokePass()
        {
        }

        public PInvokePass(ObfuscationTargetPolicy? targetPolicy)
        {
            _targetPolicy = targetPolicy;
        }

        public async Task<Solution> RunPassAsync(Solution solution, CancellationToken ct = default)
        {
            Solution newSln = solution;

            foreach (var projId in newSln.ProjectIds)
            {
                var proj = newSln.GetProject(projId);
                if (proj == null) continue;

                // ── Phase 1: Collect [DllImport] methods ──

                var allCollected = new List<CollectedPInvoke>();

                foreach (var docId in proj.DocumentIds)
                {
                    var doc = newSln.GetDocument(docId);
                    if (doc == null) continue;

                    var root = await doc.GetSyntaxRootAsync(ct);
                    if (root == null) continue;

                    var model = await doc.GetSemanticModelAsync(ct);
                    if (model == null) continue;

                    var collector = new PInvokeCollector(model, docId, _targetPolicy);
                    collector.Visit(root);

                    foreach (var pi in collector.Collected)
                    {
                        pi.DocumentId = docId;
                        allCollected.Add(pi);
                    }
                }

                if (allCollected.Count == 0)
                    continue;

                // ── Phase 2: Assign random names, dedup by UniqueKey ──

                var uniqueByKey = new Dictionary<string, CollectedPInvoke>();
                // Map every collected pinvoke to the unique representative's wrapper name
                var keyToWrapper = new Dictionary<string, string>();

                foreach (var pi in allCollected)
                {
                    if (!uniqueByKey.ContainsKey(pi.UniqueKey))
                    {
                        pi.DelegateTypeName = "_d" + RNG.NextString(10);
                        pi.CachedFieldName = "_c" + RNG.NextString(10);
                        pi.WrapperMethodName = "_w" + RNG.NextString(10);
                        uniqueByKey[pi.UniqueKey] = pi;
                        keyToWrapper[pi.UniqueKey] = pi.WrapperMethodName;
                    }
                    else
                    {
                        // Point to the same wrapper
                        var rep = uniqueByKey[pi.UniqueKey];
                        pi.DelegateTypeName = rep.DelegateTypeName;
                        pi.CachedFieldName = rep.CachedFieldName;
                        pi.WrapperMethodName = rep.WrapperMethodName;
                    }
                }

                CollectedCount += allCollected.Count;

                Console.WriteLine($"[+] PInvoke: Found {allCollected.Count} [DllImport] methods ({uniqueByKey.Count} unique) in {proj.Name}");

                // ── Phase 3: Generate resolver class ──

                var (unit, resolverClassName) = NativeResolverGen.Generate(
                    uniqueByKey.Values.ToList());

                // Check for parse errors before injecting
                var parseErrors = unit.GetDiagnostics()
                    .Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
                if (parseErrors.Count > 0)
                {
                    Console.WriteLine($"[!] PInvoke: Skipping {proj.Name} — generated code has {parseErrors.Count} parse error(s)");
                    continue;
                }

                // Inject as document
                string? docFilePath = null;
                if (proj.FilePath != null)
                {
                    var projDir = Path.GetDirectoryName(proj.FilePath);
                    if (projDir != null)
                        docFilePath = Path.Combine(projDir, resolverClassName + ".cs");
                }

                var resolverDoc = proj.AddDocument(
                    resolverClassName + ".cs", unit, filePath: docFilePath);
                newSln = resolverDoc.Project.Solution;

                // ── Phase 4: Annotate invocations of [DllImport] methods ──

                // Build a lookup: (containingType, methodName, paramTypes) → CollectedPInvoke
                // Include parameter types so overloaded DllImport methods map to distinct wrappers
                var methodLookup = new Dictionary<string, CollectedPInvoke>();
                foreach (var pi in allCollected)
                {
                    var paramSig = string.Join(",", pi.Parameters.Select(p =>
                        $"{p.RefKind}{p.TypeDisplay}"));
                    var lookupKey = $"{pi.ContainingTypeDisplay}::{pi.OriginalMethodName}({paramSig})";
                    methodLookup.TryAdd(lookupKey, pi);
                }

                // Track which method declarations to remove (per document)
                var declsToRemove = new Dictionary<DocumentId, List<(int Start, int End)>>();
                foreach (var pi in allCollected)
                {
                    if (!declsToRemove.ContainsKey(pi.DocumentId))
                        declsToRemove[pi.DocumentId] = new();
                    declsToRemove[pi.DocumentId].Add((pi.SpanStart, pi.SpanEnd));
                }

                // Annotate invocations across all documents
                var perDocAnnotations = new Dictionary<DocumentId, Dictionary<int, string>>();

                // Re-fetch project from solution (it changed after AddDocument)
                proj = newSln.GetProject(projId)!;

                foreach (var docId in proj.DocumentIds)
                {
                    // Skip the resolver document we just injected
                    if (docId == resolverDoc.Id) continue;

                    var doc = newSln.GetDocument(docId);
                    if (doc == null) continue;

                    var root = await doc.GetSyntaxRootAsync(ct);
                    if (root == null) continue;

                    var model = await doc.GetSemanticModelAsync(ct);
                    if (model == null) continue;

                    var annotations = new Dictionary<int, string>();

                    foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
                    {
                        var symbolInfo = model.GetSymbolInfo(invocation);
                        if (symbolInfo.Symbol is not IMethodSymbol method)
                            continue;

                        // Check if this is a DllImport method we collected
                        if (!method.GetAttributes().Any(a =>
                            a.AttributeClass?.Name == "DllImportAttribute"))
                            continue;

                        var qualFormat = new SymbolDisplayFormat(
                            globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Included,
                            typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
                            genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
                            miscellaneousOptions: SymbolDisplayMiscellaneousOptions.ExpandNullable);

                        var containingType = method.ContainingType.ToDisplayString(qualFormat);
                        var paramSig = string.Join(",", method.Parameters.Select(p =>
                            $"{p.RefKind}{p.Type.ToDisplayString(qualFormat)}"));
                        var lookupKey = $"{containingType}::{method.Name}({paramSig})";
                        if (methodLookup.TryGetValue(lookupKey, out var pi))
                        {
                            annotations[invocation.SpanStart] = pi.WrapperMethodName;
                        }
                    }

                    if (annotations.Count > 0)
                        perDocAnnotations[docId] = annotations;
                }

                // ── Phase 5: Rewrite — remove decls, rewrite call sites ──

                foreach (var docId in proj.DocumentIds)
                {
                    if (docId == resolverDoc.Id) continue;

                    var doc = newSln.GetDocument(docId);
                    if (doc == null) continue;

                    var root = await doc.GetSyntaxRootAsync(ct);
                    if (root == null) continue;

                    bool modified = false;

                    // Step A: Annotate invocations before removing declarations.
                    // Annotations do not change text spans, so the recorded declaration
                    // spans remain valid for the following step.
                    if (perDocAnnotations.TryGetValue(docId, out var annotations))
                    {
                        var toAnnotate = root.DescendantNodes()
                            .OfType<InvocationExpressionSyntax>()
                            .Where(inv => annotations.ContainsKey(inv.SpanStart))
                            .ToList();

                        if (toAnnotate.Count > 0)
                        {
                            root = root.ReplaceNodes(toAnnotate,
                                (original, rewritten) => rewritten.WithAdditionalAnnotations(
                                    new SyntaxAnnotation(AnnotationKind,
                                        original.SpanStart.ToString())));
                            modified = true;
                        }
                    }

                    // Step B: Remove only declarations accepted by the collector.
                    // Unsupported imports in the same document must remain intact.
                    if (declsToRemove.TryGetValue(docId, out var spans))
                    {
                        var nodesToRemove = root.DescendantNodes()
                            .OfType<MethodDeclarationSyntax>()
                            .Where(method => spans.Any(span =>
                                method.SpanStart == span.Start
                                && method.Span.End == span.End))
                            .ToList();

                        if (nodesToRemove.Count > 0)
                        {
                            root = root.RemoveNodes(nodesToRemove, SyntaxRemoveOptions.KeepNoTrivia)!;
                            modified = true;
                        }
                    }

                    // Step C: Strip orphaned #region/#endregion directives
                    root = StripOrphanedRegions(root);

                    // Step D: Rewrite annotated call sites
                    var rewriter = new PInvokeCallSiteRewriter(
                        perDocAnnotations.GetValueOrDefault(docId) ?? new(),
                        resolverClassName);
                    var transformed = rewriter.Visit(root);

                    if (rewriter.RewrittenCount > 0)
                    {
                        modified = true;
                        RewrittenCount += rewriter.RewrittenCount;
                    }

                    if (modified)
                        newSln = newSln.WithDocumentSyntaxRoot(docId, transformed!);
                }

                Console.WriteLine($"[+] PInvoke: Rewrote {RewrittenCount} call site(s) in {proj.Name}");
            }

            return newSln;
        }

        /// <summary>
        /// After removing DllImport methods, #region/#endregion directives may become
        /// orphaned (one half removed with the method's trivia, the other left behind).
        /// This walks all trivia, finds unmatched directives, and strips them.
        /// </summary>
        private static SyntaxNode StripOrphanedRegions(SyntaxNode root)
        {
            // Collect all region/endregion trivia in document order
            var allTrivia = root.DescendantTrivia(descendIntoTrivia: true).ToList();

            var regionTrivia = new List<SyntaxTrivia>();
            var endRegionTrivia = new List<SyntaxTrivia>();

            foreach (var t in allTrivia)
            {
                if (t.IsKind(SyntaxKind.RegionDirectiveTrivia))
                    regionTrivia.Add(t);
                else if (t.IsKind(SyntaxKind.EndRegionDirectiveTrivia))
                    endRegionTrivia.Add(t);
            }

            // Walk in document order: #region pushes, #endregion pops.
            // Orphaned = #endregion with no matching #region, or #region with no matching #endregion.
            var stack = new Stack<SyntaxTrivia>();
            var orphaned = new HashSet<SyntaxTrivia>();

            // Merge and sort by span position
            var all = regionTrivia.Concat(endRegionTrivia)
                .OrderBy(t => t.SpanStart)
                .ToList();

            foreach (var t in all)
            {
                if (t.IsKind(SyntaxKind.RegionDirectiveTrivia))
                {
                    stack.Push(t);
                }
                else // EndRegion
                {
                    if (stack.Count > 0)
                        stack.Pop(); // matched pair
                    else
                        orphaned.Add(t); // orphaned #endregion
                }
            }

            // Any remaining on stack are orphaned #region
            while (stack.Count > 0)
                orphaned.Add(stack.Pop());

            if (orphaned.Count == 0)
                return root;

            // Remove orphaned directives by rewriting trivia on their parent tokens
            return root.ReplaceTrivia(orphaned,
                (original, _) => default); // replace with nothing
        }
    }

    public sealed class PInvokeObfuscationPass : IObfuscationPass
    {
        public string Name => "P/Invoke Obfuscation";
        public string CliName => "pinvoke";
        public string Description => "Replaces [DllImport] with runtime-resolved delegates via PE export parsing";
        public bool EnabledByDefault => true;
        public AttributeTargetingSupport AttributeTargeting
            => AttributeTargetingSupport.Targetable;

        public async Task<Solution> ExecuteAsync(PassContext context)
        {
            var pass = new PInvokePass(context.TargetPolicy);
            var result = await pass.RunPassAsync(context.Solution, context.CancellationToken);
            Console.WriteLine($"[+] Collected {pass.CollectedCount} P/Invoke(s), rewrote {pass.RewrittenCount} call site(s)");
            return result;
        }
    }

    internal sealed class PInvokeCallSiteRewriter : CSharpSyntaxRewriter
    {
        private readonly Dictionary<int, string> _spanToWrapper;
        private readonly string _resolverClassName;

        public int RewrittenCount { get; private set; }

        public PInvokeCallSiteRewriter(
            Dictionary<int, string> spanToWrapper,
            string resolverClassName)
        {
            _spanToWrapper = spanToWrapper;
            _resolverClassName = resolverClassName;
        }

        public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax node)
        {
            // Depth-first
            node = (InvocationExpressionSyntax)base.VisitInvocationExpression(node)!;

            var annotations = node.GetAnnotations(PInvokePass.AnnotationKind);
            if (!annotations.Any())
                return node;

            var annotation = annotations.First();
            if (!int.TryParse(annotation.Data, out int spanStart))
                return node;

            if (!_spanToWrapper.TryGetValue(spanStart, out var wrapperName))
                return node;

            // Replace: MethodName(args) → ResolverClass.WrapperName(args)
            var newExpr = SyntaxFactory.MemberAccessExpression(
                SyntaxKind.SimpleMemberAccessExpression,
                SyntaxFactory.IdentifierName(_resolverClassName),
                SyntaxFactory.IdentifierName(wrapperName));

            RewrittenCount++;

            return node
                .WithExpression(newExpr)
                .WithArgumentList(node.ArgumentList)
                .WithoutAnnotations(PInvokePass.AnnotationKind);
        }
    }
}
