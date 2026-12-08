using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Formatting;
using RoX.ControlFlow;

namespace RoX.MethodMultiplexing
{
    internal static class MethodMuxGraph
    {
        internal static async Task<(Solution Solution, int Count)> ApplyAsync(Solution solution, ProjectId projectId,
            MuxProjectPlan plan, int limit, CancellationToken cancellationToken)
        {
            // Rebind after call rewriting/parameter aliasing. Original semantic models
            // cannot describe the generated mux, especially recursive calls and aliases.
            var project = solution.GetProject(projectId)!;
            var candidate = solution;
            int count = 0;
            foreach (var hosted in plan.Groups.GroupBy(g => g.DocumentId))
            {
                var document = project.GetDocument(hosted.Key)!;
                var root = await document.GetSyntaxRootAsync(cancellationToken);
                var model = await document.GetSemanticModelAsync(cancellationToken);
                if (root == null || model == null) continue;
                var replacements = new Dictionary<MethodDeclarationSyntax, MethodDeclarationSyntax>();
                var renderer = new ControlFlowFlattener(null, document.Id, model, new ControlFlowOptions
                {
                    Loop = ControlFlowLoop.While, Condition = ControlFlowCondition.StateNotEqual
                });
                foreach (var method in root.GetAnnotatedNodes(MethodMuxRewriter.GraphAnnotation).OfType<MethodDeclarationSyntax>())
                {
                    var graph = BasicBlockGraph.TryCreateMux(method, model, limit);
                    if (graph == null) continue; // Encoded switch remains the bounded fallback.
                    replacements.Add(method, method.WithBody(renderer.FlattenGraph(method, graph))
                        .WithAdditionalAnnotations(Formatter.Annotation));
                }
                if (replacements.Count == 0) continue;
                var changed = root.ReplaceNodes(replacements.Keys, (original, _) => replacements[original]);
                changed = Formatter.Format(changed, Formatter.Annotation, solution.Workspace, cancellationToken: cancellationToken);
                var parsed = CSharpSyntaxTree.ParseText(changed.ToFullString(),
                    (CSharpParseOptions)project.ParseOptions!, cancellationToken: cancellationToken);
                candidate = candidate.WithDocumentSyntaxRoot(document.Id, await parsed.GetRootAsync(cancellationToken));
                count += replacements.Count;
            }
            return (candidate, count);
        }
    }
}
