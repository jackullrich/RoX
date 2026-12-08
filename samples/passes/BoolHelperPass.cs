// Sample custom pass for RoX that injects a helper document. Load it with:
//
//   RoX <source-dir> <dest-dir> --pass-file samples/passes/BoolHelperPass.cs --seed 1337
//
// It replaces `true` and `false` literals in a few plain positions (return values,
// local and field initializers, call arguments, assignments) with a call to a helper
// that always returns true: `H.P(k)` computes whether k * (k + 1) is even, which it
// always is, because one of two consecutive integers is even (and wrapping arithmetic
// keeps the parity). The helper class is added to each project as its own file with
// PassContext.AddGeneratedDocument. Like SwapIfElsePass, it is small on purpose: the
// point is the shape of a generating pass, not the strength of the transform.
// See docs/custom_passes.md.

using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using RoX;

namespace RoX.Samples.BoolHelper
{
    public sealed class BoolHelperPass : IObfuscationPass
    {
        public string Name => "Bool Helper (sample)";
        public string CliName => "bool-helper";
        public string Description => "Replaces true/false literals with calls to an injected always-true helper";
        public bool EnabledByDefault => true;
        public AttributeTargetingSupport AttributeTargeting => AttributeTargetingSupport.Targetable;

        // Prepare: the helper and the rewritten call sites are still seen by constant
        // encoding, flattening and renaming, which hide the helper's shape and name.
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

            // Stable order: projects by path, documents through GetPassInputDocuments.
            var projectIds = solution.Projects
                .Where(project => project.Language == LanguageNames.CSharp)
                .OrderBy(project => project.FilePath ?? project.Name, System.StringComparer.Ordinal)
                .Select(project => project.Id)
                .ToList();

            foreach (var projectId in projectIds)
            {
                var project = solution.GetProject(projectId);
                var compilation = project == null ? null : await project.GetCompilationAsync(context.CancellationToken);
                if (project == null || compilation == null)
                    continue;

                var helper = HelperNames.Create(compilation);
                var rewrites = 0;

                // The snapshot from the start of this pass: the helper added below is never
                // in it, so this pass cannot rewrite its own helper.
                foreach (var documentId in context.GetPassInputDocuments(projectId))
                {
                    var document = solution.GetDocument(documentId);
                    if (document == null)
                        continue;

                    var root = await document.GetSyntaxRootAsync(context.CancellationToken);
                    var model = await document.GetSemanticModelAsync(context.CancellationToken);
                    if (root == null || model == null)
                        continue;

                    var rewriter = new Rewriter(context.TargetPolicy, documentId, model, CliName, probability, helper);
                    var newRoot = rewriter.Visit(root);
                    if (rewriter.Count == 0)
                        continue;

                    solution = solution.WithDocumentSyntaxRoot(documentId, newRoot);
                    rewrites += rewriter.Count;
                }

                if (rewrites == 0)
                    continue;

                // Registered as generated: later passes always process it (whatever --target
                // says), and it is written next to the project file.
                var helperDocument = context.AddGeneratedDocument(
                    solution.GetProject(projectId)!,
                    helper.ClassName + ".cs",
                    helper.Source);
                solution = helperDocument.Project.Solution;

                System.Console.WriteLine($"[+] bool-helper: {rewrites} literal(s) in {project.Name}, helper {helperDocument.Name}");
            }

            return solution;
        }

        private sealed record HelperNames(string ClassName, string MethodName)
        {
            public string Source =>
                "internal static class " + ClassName + "\n"
                + "{\n"
                + "    internal static bool " + MethodName + "(int k)\n"
                + "    {\n"
                + "        return (unchecked(k * (k + 1)) & 1) == 0;\n"
                + "    }\n"
                + "}\n";

            // Names come from RNG so the same seed gives the same names. A project shared by
            // two solutions is loaded twice and sees the first helper as input, so the name is
            // checked against the compilation. A multi-target project is not supported: each
            // target framework rewrites the shared files with different draws, and RoX stops
            // with "Linked documents produced conflicting output" rather than pick one.
            public static HelperNames Create(Compilation compilation)
            {
                for (var attempt = 0; attempt < 100; attempt++)
                {
                    var className = "RoXBool" + RNG.NextString(10);
                    if (compilation.GetTypeByMetadataName(className) == null)
                        return new HelperNames(className, "P" + RNG.NextString(6));
                }

                throw new System.InvalidOperationException("No free helper class name.");
            }
        }

        private sealed class Rewriter : CSharpSyntaxRewriter
        {
            private readonly ObfuscationTargetPolicy _policy;
            private readonly DocumentId _documentId;
            private readonly SemanticModel _model;
            private readonly string _cliName;
            private readonly int _probability;
            private readonly HelperNames _helper;

            public Rewriter(
                ObfuscationTargetPolicy policy,
                DocumentId documentId,
                SemanticModel model,
                string cliName,
                int probability,
                HelperNames helper)
            {
                _policy = policy;
                _documentId = documentId;
                _model = model;
                _cliName = cliName;
                _probability = probability;
                _helper = helper;
            }

            public int Count { get; private set; }

            public override SyntaxNode? VisitLiteralExpression(LiteralExpressionSyntax node)
            {
                if (!node.IsKind(SyntaxKind.TrueLiteralExpression) && !node.IsKind(SyntaxKind.FalseLiteralExpression))
                    return base.VisitLiteralExpression(node);

                // Decide on the original node, which is what the semantic model knows.
                if (!IsPlainPosition(node)
                    || !HasPlainMeaning(node)
                    || _model.GetTypeInfo(node).Type?.SpecialType != SpecialType.System_Boolean
                    || !_policy.IsSelected(_documentId, node, _model, _cliName, enabledByDefault: true)
                    || !RNG.Roll(_probability))
                {
                    return node;
                }

                Count++;
                var argument = RNG.NextInt32(1, 100_000);
                ExpressionSyntax call = SyntaxFactory.ParseExpression(
                    $"global::{_helper.ClassName}.{_helper.MethodName}({argument})");
                if (node.IsKind(SyntaxKind.FalseLiteralExpression))
                {
                    call = SyntaxFactory.ParenthesizedExpression(
                        SyntaxFactory.PrefixUnaryExpression(SyntaxKind.LogicalNotExpression, call));
                }

                return call.WithTriviaFrom(node);
            }

            // Fail closed: only positions where a runtime call means exactly what the literal
            // meant. Constants, attributes, default parameter values, case labels, patterns,
            // conditions (reachability and definite assignment depend on constant `true`) and
            // lambdas and query expressions (expression trees) all keep their literal.
            private static bool IsPlainPosition(LiteralExpressionSyntax node)
            {
                if (node.Ancestors().Any(ancestor => ancestor is AnonymousFunctionExpressionSyntax
                        or QueryExpressionSyntax
                        or AttributeSyntax
                        or ParameterSyntax
                        or SwitchLabelSyntax
                        or PatternSyntax)
                    || node.ContainsDirectives)
                {
                    return false;
                }

                switch (node.Parent)
                {
                    case ReturnStatementSyntax:
                        return true;

                    case EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } }:
                        return declaration.Parent switch
                        {
                            LocalDeclarationStatementSyntax local => !local.IsConst,
                            FieldDeclarationSyntax field => !field.Modifiers.Any(SyntaxKind.ConstKeyword),
                            _ => false,
                        };

                    case ArgumentSyntax { RefKindKeyword.RawKind: 0, Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax } }:
                        return true;

                    case AssignmentExpressionSyntax assignment:
                        return assignment.IsKind(SyntaxKind.SimpleAssignmentExpression) && assignment.Right == node;

                    default:
                        return false;
                }
            }

            // Attributes can give a constant meaning the compiler acts on: [ConstantExpected]
            // requires a constant argument, [DoesNotReturnIf(false)] makes Debug.Assert(false)
            // end a path, and nullable attributes on a method can depend on what it returns.
            // An argument or return value that any attribute might be reading keeps its literal.
            private bool HasPlainMeaning(LiteralExpressionSyntax node)
            {
                // Any attributed parameter of any enclosing call counts: [CallerArgumentExpression]
                // on one parameter captures the text of another argument, nested calls included,
                // as in Check(Make(true)), and of an extension method's receiver, as in
                // Make(true).Checked().
                foreach (var argument in node.Ancestors().OfType<ArgumentSyntax>())
                {
                    if (_model.GetOperation(argument) is not IArgumentOperation { Parameter.ContainingSymbol: IMethodSymbol callee }
                        || !callee.Parameters.All(parameter => parameter.GetAttributes().IsEmpty))
                    {
                        return false;
                    }
                }

                foreach (var call in node.Ancestors().Where(ancestor => ancestor is InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax))
                {
                    if (_model.GetSymbolInfo(call).Symbol is not IMethodSymbol method
                        || !(method.ReducedFrom ?? method).Parameters.All(parameter => parameter.GetAttributes().IsEmpty))
                    {
                        return false;
                    }
                }

                if (node.Parent is ReturnStatementSyntax)
                {
                    if (_model.GetEnclosingSymbol(node.SpanStart) is not IMethodSymbol method)
                        return false;
                    return method.GetAttributes().IsEmpty
                        && method.GetReturnTypeAttributes().IsEmpty
                        && method.Parameters.All(parameter => parameter.GetAttributes().IsEmpty)
                        && (method.AssociatedSymbol?.GetAttributes().IsEmpty ?? true);
                }

                return true;
            }
        }
    }
}
