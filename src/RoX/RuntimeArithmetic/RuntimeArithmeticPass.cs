using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using RoX.ControlFlow;

namespace RoX.RuntimeArithmetic
{
    public sealed class RuntimeArithmeticPass : IObfuscationPass
    {
        public string Name => "Runtime Arithmetic";
        public string CliName => "runtime-arithmetic";
        public string Description => "Obscures built-in unchecked 32-bit runtime arithmetic through bounded MBA helpers";
        public bool EnabledByDefault => false;
        public AttributeTargetingSupport AttributeTargeting => AttributeTargetingSupport.Targetable;

        public async Task<Solution> ExecuteAsync(PassContext context)
        {
            var options = context.GetOptions<RuntimeArithmeticOptions>();
            options.Validate();
            if (options.Probability == 0) return context.Solution;
            var solution = context.Solution;
            foreach (var projectId in solution.ProjectIds)
            {
                var project = solution.GetProject(projectId)!;
                if (project.Language != LanguageNames.CSharp) continue;
                var compilation = await project.GetCompilationAsync(context.CancellationToken);
                // Existing errors can hide operator binding or conversions; retain the project.
                if (compilation == null || compilation.GetDiagnostics(context.CancellationToken)
                    .Any(d => d.Severity == DiagnosticSeverity.Error)) continue;
                string className;
                do { className = "RoXArith" + RNG.NextString(14); }
                while (compilation.GetTypeByMetadataName(className) != null);
                var plan = new HelperPlan(className);
                var candidate = solution;
                foreach (var docId in context.GetPassInputDocuments(projectId))
                {
                    var doc = project.GetDocument(docId)!;
                    var root = await doc.GetSyntaxRootAsync(context.CancellationToken);
                    var model = await doc.GetSemanticModelAsync(context.CancellationToken);
                    if (root == null || model == null) continue;
                    var rewriter = new Rewriter(model, context, docId, options, plan);
                    var rewritten = rewriter.Visit(root)!;
                    if (rewriter.Count > 0)
                    {
                        // Persist exactly what was checked; a factory tree alone is insufficient.
                        var parsed = CSharpSyntaxTree.ParseText(rewritten.ToFullString(),
                            (CSharpParseOptions)project.ParseOptions!, cancellationToken: context.CancellationToken);
                        candidate = candidate.WithDocumentSyntaxRoot(docId, await parsed.GetRootAsync(context.CancellationToken));
                    }
                }
                if (plan.Count == 0) continue;
                var helper = context.AddGeneratedDocument(candidate.GetProject(projectId)!, className + ".cs", plan.Build());
                candidate = helper.Project.Solution;
                var changedCompilation = await candidate.GetProject(projectId)!.GetCompilationAsync(context.CancellationToken);
                if (changedCompilation != null && !changedCompilation.GetDiagnostics(context.CancellationToken)
                    .Any(d => d.Severity == DiagnosticSeverity.Error)
                    && await GeneratedMethodContracts.HasCoreNoInliningAsync(helper, context.CancellationToken)) solution = candidate;
            }
            return solution;
        }

        private sealed class Rewriter : CSharpSyntaxRewriter
        {
            private readonly SemanticModel _model;
            private readonly PassContext _context;
            private readonly DocumentId _document;
            private readonly RuntimeArithmeticOptions _options;
            private readonly HelperPlan _plan;
            private readonly Dictionary<SyntaxNode, bool> _observedCalls = new();
            public int Count { get; private set; }

            internal Rewriter(SemanticModel model, PassContext context, DocumentId document,
                RuntimeArithmeticOptions options, HelperPlan plan)
            {
                _model = model; _context = context; _document = document; _options = options; _plan = plan;
            }

            public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node)
            {
                if (!_context.TargetPolicy.IsSelected(_document, node, _model, "runtime-arithmetic", false))
                    return node;
                return base.VisitMethodDeclaration(node);
            }

            // Only ordinary method bodies, never expression trees, nested/deferred code or initializers.
            public override SyntaxNode? VisitConstructorDeclaration(ConstructorDeclarationSyntax node) => node;
            public override SyntaxNode? VisitPropertyDeclaration(PropertyDeclarationSyntax node) => node;
            public override SyntaxNode? VisitFieldDeclaration(FieldDeclarationSyntax node) => node;
            public override SyntaxNode? VisitEventDeclaration(EventDeclarationSyntax node) => node;
            public override SyntaxNode? VisitIndexerDeclaration(IndexerDeclarationSyntax node) => node;
            public override SyntaxNode? VisitLocalFunctionStatement(LocalFunctionStatementSyntax node) => node;
            public override SyntaxNode? VisitSimpleLambdaExpression(SimpleLambdaExpressionSyntax node) => node;
            public override SyntaxNode? VisitParenthesizedLambdaExpression(ParenthesizedLambdaExpressionSyntax node) => node;
            public override SyntaxNode? VisitAnonymousMethodExpression(AnonymousMethodExpressionSyntax node) => node;
            // Collection/index initializers can invoke Add/indexers with caller-text parameters.
            public override SyntaxNode? VisitInitializerExpression(InitializerExpressionSyntax node) => node;
            public override SyntaxNode? VisitCollectionExpression(CollectionExpressionSyntax node) => node;
            // Pattern-based extension GetEnumerator can capture the collection's source text.
            public override SyntaxNode? VisitForEachStatement(ForEachStatementSyntax node)
                => node.WithStatement((StatementSyntax)Visit(node.Statement)!);
            public override SyntaxNode? VisitForEachVariableStatement(ForEachVariableStatementSyntax node)
                => node.WithStatement((StatementSyntax)Visit(node.Statement)!);
            public override SyntaxNode? VisitInterpolatedStringExpression(InterpolatedStringExpressionSyntax node)
                => _model.GetTypeInfo(node).ConvertedType?.SpecialType == SpecialType.System_String
                    && InterpolationContracts.HasTrustedDefaultHandler(_model.Compilation)
                    ? base.VisitInterpolatedStringExpression(node)
                    : node; // Custom handlers can observe hole text through implicit AppendFormatted calls.

            public override SyntaxNode? VisitBinaryExpression(BinaryExpressionSyntax node)
            {
                // A handler-converted concatenation's child interpolations can each report
                // string as ConvertedType. Refuse the outer conversion before visiting them.
                if (_model.GetTypeInfo(node).ConvertedType?.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString()
                    == "System.Runtime.CompilerServices.InterpolatedStringHandlerAttribute") == true) return node;
                var visited = (BinaryExpressionSyntax)base.VisitBinaryExpression(node)!;
                if (Count >= _options.MaxSitesPerDocument
                    || node.ContainsDirectives
                    || !node.Ancestors().OfType<MethodDeclarationSyntax>().Any()
                    || node.Ancestors().Any(n => n is QueryExpressionSyntax)
                    || HasObservedArgumentText(node)
                    || _model.GetConstantValue(node).HasValue
                    || _model.GetOperation(node) is not IBinaryOperation operation
                    || operation.OperatorMethod != null || operation.IsLifted || operation.IsChecked
                    || operation.Type?.SpecialType is not (SpecialType.System_Int32 or SpecialType.System_UInt32)
                    || operation.LeftOperand.Type?.SpecialType != operation.Type.SpecialType
                    || operation.RightOperand.Type?.SpecialType != operation.Type.SpecialType
                    || operation.OperatorKind is not (BinaryOperatorKind.Add or BinaryOperatorKind.Subtract or BinaryOperatorKind.ExclusiveOr)
                    || !RNG.Roll(_options.Probability)) return visited;

                string helper = _plan.Get(operation.OperatorKind, operation.Type.SpecialType);
                Count++;
                var separator = SyntaxFactory.Token(SyntaxKind.CommaToken)
                    .WithLeadingTrivia(visited.OperatorToken.LeadingTrivia)
                    .WithTrailingTrivia(visited.OperatorToken.TrailingTrivia);
                var invocation = SyntaxFactory.InvocationExpression(SyntaxFactory.ParseExpression(helper),
                    SyntaxFactory.ArgumentList(SyntaxFactory.SeparatedList<ArgumentSyntax>(new SyntaxNodeOrToken[]
                    {
                        SyntaxFactory.Argument(visited.Left.WithoutLeadingTrivia()), separator,
                        SyntaxFactory.Argument(visited.Right.WithoutTrailingTrivia())
                    })));
                // In interpolation holes global:: otherwise looks like a format specifier.
                return SyntaxFactory.ParenthesizedExpression(invocation).WithTriviaFrom(node);
            }

            private bool HasObservedArgumentText(SyntaxNode node)
            {
                foreach (var call in node.Ancestors().TakeWhile(n => n is not MethodDeclarationSyntax))
                {
                    if (call is not (InvocationExpressionSyntax or ObjectCreationExpressionSyntax
                        or ImplicitObjectCreationExpressionSyntax or ElementAccessExpressionSyntax or ElementBindingExpressionSyntax))
                        continue;
                    if (!_observedCalls.TryGetValue(call, out bool observed))
                    {
                        var symbol = _model.GetSymbolInfo(call).Symbol;
                        var parameters = symbol switch
                        {
                            IMethodSymbol method => (method.ReducedFrom ?? method).Parameters,
                            IPropertySymbol property => property.Parameters,
                            _ => default
                        };
                        // A dynamic/unresolved caller cannot establish the text contract.
                        observed = parameters.IsDefault || parameters.Any(p => p.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString()
                            == "System.Runtime.CompilerServices.CallerArgumentExpressionAttribute"));
                        _observedCalls.Add(call, observed);
                    }
                    if (observed) return true;
                }
                return false;
            }
        }

        private sealed class HelperPlan
        {
            private readonly string _className;
            private readonly Dictionary<(BinaryOperatorKind, SpecialType), string> _names = new();
            private readonly List<string> _members = new();
            internal int Count => _members.Count;
            internal HelperPlan(string className) { _className = className; }

            internal string Get(BinaryOperatorKind op, SpecialType type)
            {
                if (!_names.TryGetValue((op, type), out var name))
                {
                    name = "_a" + _members.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    _names.Add((op, type), name);
                    string keyword = type == SpecialType.System_Int32 ? "int" : "uint";
                    var zero = MBAGenerator.BuildExpression(MBAGenerator.GenerateCoefficients(1, 2),
                        SyntaxFactory.IdentifierName("x"), SyntaxFactory.IdentifierName("y"))
                        .NormalizeWhitespace().ToFullString();
                    string result = op switch
                    {
                        BinaryOperatorKind.Add => "((x ^ y) + ((x & y) << 1))",
                        BinaryOperatorKind.Subtract => "((x ^ y) - ((~x & y) << 1))",
                        _ => "((x | y) - (x & y))"
                    };
                    _members.Add("[global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]\n"
                        + "internal static " + keyword + " " + name + "(" + keyword + " left, " + keyword + " right) { unchecked { "
                        + "int x = (int)left; int y = (int)right; return (" + keyword + ")(" + result + " + " + zero + "); } }");
                }
                return "global::" + _className + "." + name;
            }

            internal string Build() => SyntaxFactory.ParseCompilationUnit("internal static class " + _className
                + " { " + string.Join("\n", _members) + " }").NormalizeWhitespace().ToFullString();
        }
    }
}
