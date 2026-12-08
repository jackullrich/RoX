// Sample custom pass for RoX. Load it with:
//
//   RoX <source-dir> <dest-dir> --pass-file samples/passes/SwapIfElsePass.cs --seed 1337
//
// It rewrites `if (c) { A } else { B }` as `if (!(c)) { B } else { A }`. It is small on
// purpose: the point is the shape of a pass, not the strength of the transform.
// See docs/custom_passes.md for the contract.

using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoX;

namespace RoX.Samples
{
    public sealed class SwapIfElsePass : IObfuscationPass
    {
        public string Name => "Swap If/Else (sample)";
        public string CliName => "swap-if-else";
        public string Description => "Negates if conditions and swaps the two branches";
        public bool EnabledByDefault => true;

        // Branch on source the user selected, the way the built-in passes do.
        public AttributeTargetingSupport AttributeTargeting => AttributeTargetingSupport.Targetable;

        // Prepare runs before the code generators, so the swapped branches are still
        // seen by string encryption, constant encoding, flattening and renaming.
        public PassPhase Phase => PassPhase.Prepare;

        public async Task<Solution> ExecuteAsync(PassContext context)
        {
            var probability = 100;
            if (context.GetPassSettings(CliName).TryGetValue("probability", out var text)
                && int.TryParse(text, out var parsed))
            {
                probability = System.Math.Clamp(parsed, 0, 100);
            }

            var solution = context.Solution;

            // Stable order: projects and documents by path, so one seed gives one output.
            foreach (var project in solution.Projects.OrderBy(p => p.FilePath ?? p.Name, System.StringComparer.Ordinal))
            {
                foreach (var documentId in project.Documents
                    .OrderBy(d => d.FilePath ?? d.Name, System.StringComparer.Ordinal)
                    .Select(d => d.Id))
                {
                    var document = solution.GetDocument(documentId);
                    if (document == null)
                        continue;

                    var root = await document.GetSyntaxRootAsync(context.CancellationToken);
                    var model = await document.GetSemanticModelAsync(context.CancellationToken);

                    // An unresolved document is an expected workspace condition: skip it.
                    if (root == null || model == null)
                        continue;

                    var rewriter = new Rewriter(context.TargetPolicy, documentId, model, CliName, probability);
                    var newRoot = rewriter.Visit(root);
                    if (!ReferenceEquals(newRoot, root))
                        solution = solution.WithDocumentSyntaxRoot(documentId, newRoot);
                }
            }

            return solution;
        }

        private sealed class Rewriter : CSharpSyntaxRewriter
        {
            private readonly ObfuscationTargetPolicy _policy;
            private readonly DocumentId _documentId;
            private readonly SemanticModel _model;
            private readonly string _cliName;
            private readonly int _probability;

            public Rewriter(
                ObfuscationTargetPolicy policy,
                DocumentId documentId,
                SemanticModel model,
                string cliName,
                int probability)
            {
                _policy = policy;
                _documentId = documentId;
                _model = model;
                _cliName = cliName;
                _probability = probability;
            }

            public override SyntaxNode? VisitIfStatement(IfStatementSyntax node)
            {
                // Decide on the original node: the semantic model only knows original syntax.
                var swap = IsSafeToSwap(node)
                    && _policy.IsSelected(_documentId, node, _model, _cliName, enabledByDefault: true)
                    && RNG.Roll(_probability);

                var visited = (IfStatementSyntax)base.VisitIfStatement(node)!;
                if (!swap || visited.Else == null)
                    return visited;

                var negated = SyntaxFactory.PrefixUnaryExpression(
                    SyntaxKind.LogicalNotExpression,
                    SyntaxFactory.ParenthesizedExpression(visited.Condition.WithoutTrivia()));

                // Each block takes the whitespace of the slot it moves into, so the
                // line breaks around `else` stay where they were.
                var first = visited.Else.Statement.WithTriviaFrom(visited.Statement);
                var second = visited.Statement.WithTriviaFrom(visited.Else.Statement);

                return visited
                    .WithCondition(negated.WithTriviaFrom(visited.Condition))
                    .WithStatement(first)
                    .WithElse(visited.Else.WithStatement(second));
            }

            // Fail closed: anything this pass is not sure about keeps its original form.
            private bool IsSafeToSwap(IfStatementSyntax node)
                => node.Else != null
                    // Both branches must be blocks. Swapping an `else if` chain into the
                    // first position would re-attach its trailing else.
                    && node.Statement is BlockSyntax
                    && node.Else.Statement is BlockSyntax
                    // Preprocessor regions can select different branches per configuration.
                    && !node.ContainsDirectives
                    // Only plain bool conditions. A type with `operator true` or a dynamic
                    // condition may not define `!`, or may define it to mean something else.
                    && _model.GetTypeInfo(node.Condition).Type?.SpecialType == SpecialType.System_Boolean;
        }
    }
}
