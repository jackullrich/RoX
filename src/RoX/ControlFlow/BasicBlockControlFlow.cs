using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Operations;

namespace RoX.ControlFlow
{
    internal static class BasicBlockControlFlow
    {
        internal static async Task<Solution> RunAsync(Solution solution, ControlFlowOptions options,
            ObfuscationTargetPolicy? policy, CancellationToken cancellationToken)
        {
            foreach (var projectId in solution.ProjectIds)
            {
                var project = solution.GetProject(projectId)!;
                if (project.Language != LanguageNames.CSharp) continue;
                var originalCompilation = await project.GetCompilationAsync(cancellationToken);
                if (originalCompilation == null || originalCompilation.GetDiagnostics(cancellationToken)
                    .Any(d => d.Severity == DiagnosticSeverity.Error)) continue;
                var candidate = solution;
                int count = 0;
                foreach (var document in project.Documents.OrderBy(d => d.FilePath ?? d.Name, StringComparer.Ordinal))
                {
                    string text = (await document.GetTextAsync(cancellationToken)).ToString();
                    if (ControlFlowPass.IsDataHeavyConstantHelper(text)) continue;
                    var root = await document.GetSyntaxRootAsync(cancellationToken);
                    var model = await document.GetSemanticModelAsync(cancellationToken);
                    if (root == null || model == null) continue;
                    // Formatting and added states move even untouched methods/initializers.
                    // A caller-line/text contract anywhere in the document therefore protects it all.
                    if (BasicBlockSourceContracts.HasDocumentContract(root, model)) continue;
                    var rewriter = new Rewriter(model, document.Id, policy, options);
                    var changed = rewriter.Visit(root)!;
                    if (rewriter.Count == 0) continue;
                    count += rewriter.Count;
                    var formatted = Formatter.Format(changed, solution.Workspace, cancellationToken: cancellationToken);
                    if (options.SuppressWarnings)
                    {
                        var token = formatted.GetFirstToken();
                        formatted = formatted.ReplaceToken(token, token.WithLeadingTrivia(
                            SyntaxFactory.ParseLeadingTrivia("#pragma warning disable CS0162\r\n").AddRange(token.LeadingTrivia)));
                    }
                    var parsed = CSharpSyntaxTree.ParseText(formatted.ToFullString(),
                        (CSharpParseOptions)project.ParseOptions!, cancellationToken: cancellationToken);
                    candidate = candidate.WithDocumentSyntaxRoot(document.Id, await parsed.GetRootAsync(cancellationToken));
                }
                if (count == 0) continue;
                var compilation = await candidate.GetProject(projectId)!.GetCompilationAsync(cancellationToken);
                if (compilation != null && !compilation.GetDiagnostics(cancellationToken)
                    .Any(d => d.Severity == DiagnosticSeverity.Error)) solution = candidate;
            }
            return solution;
        }

        private sealed class Rewriter : CSharpSyntaxRewriter
        {
            private readonly SemanticModel _model;
            private readonly DocumentId _document;
            private readonly ObfuscationTargetPolicy? _policy;
            private readonly ControlFlowOptions _options;
            private readonly ControlFlowFlattener _renderer;
            internal int Count { get; private set; }
            internal Rewriter(SemanticModel model, DocumentId document, ObfuscationTargetPolicy? policy, ControlFlowOptions options)
            {
                _model = model; _document = document; _policy = policy; _options = options;
                _renderer = new ControlFlowFlattener(policy, document, model, options);
            }
            public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node)
            {
                if (_policy != null && !_policy.IsSelected(_document, node, _model, "control-flow", true)) return node;
                var graph = BasicBlockGraph.TryCreate(node, _model, _options.MaxBasicBlocks);
                if (graph == null) return node;
                Count++;
                return node.WithBody(_renderer.FlattenGraph(node, graph));
            }
        }
    }

    internal static class BasicBlockSourceContracts
    {
        private static bool Observes(IEnumerable<IParameterSymbol> parameters) => parameters.Any(p => p.GetAttributes().Any(a =>
            a.AttributeClass?.ContainingNamespace.ToDisplayString() == "System.Runtime.CompilerServices"
            && a.AttributeClass.Name is "CallerArgumentExpressionAttribute" or "CallerLineNumberAttribute"
                or "CallerFilePathAttribute" or "CallerMemberNameAttribute"));

        internal static bool HasContract(MethodDeclarationSyntax method, SemanticModel model)
        {
            if (InterpolationOrEnumerationContract(method, model)) return true;
            return OperationContract(model.GetOperation(method.Body!), includeUnsupported: true);
        }

        internal static bool HasDocumentContract(SyntaxNode root, SemanticModel model)
        {
            if (InterpolationOrEnumerationContract(root, model)) return true;
            // Declaration attributes are not children of the enclosing body operation
            // (including attributes on local functions, lambdas and their parameters).
            foreach (var attribute in root.DescendantNodes().OfType<AttributeSyntax>())
                if (model.GetSymbolInfo(attribute).Symbol is IMethodSymbol attributeConstructor
                    && Observes(attributeConstructor.Parameters)) return true;
            foreach (var node in root.DescendantNodes().Where(IsOperationRoot))
            {
                if (node.Ancestors().Any(IsOperationRoot)) continue;
                SyntaxNode operationRoot = node switch
                {
                    EqualsValueClauseSyntax value => value.Value,
                    ArrowExpressionClauseSyntax arrow => arrow.Expression,
                    GlobalStatementSyntax global => global.Statement,
                    _ => node
                };
                if (OperationContract(model.GetOperation(operationRoot), includeUnsupported: false)) return true;
                if (node is (PrimaryConstructorBaseTypeSyntax or AttributeSyntax) && model.GetSymbolInfo(node).Symbol is IMethodSymbol constructor
                    && Observes(constructor.Parameters)) return true;
            }
            return false;
        }

        private static bool IsOperationRoot(SyntaxNode node) => node is EqualsValueClauseSyntax or ArrowExpressionClauseSyntax
            or ConstructorInitializerSyntax or PrimaryConstructorBaseTypeSyntax or AttributeSyntax or GlobalStatementSyntax
            || node is BlockSyntax { Parent: BaseMethodDeclarationSyntax or AccessorDeclarationSyntax };

        private static bool InterpolationOrEnumerationContract(SyntaxNode root, SemanticModel model)
        {
            // Awaiter/disposal pattern calls are implicit and not all are exposed as
            // invocation operations. Keep suspension-bearing documents unchanged.
            if (root.DescendantNodes().Any(n => n is AwaitExpressionSyntax
                || n is UsingStatementSyntax u && !u.AwaitKeyword.IsKind(SyntaxKind.None)
                || n is LocalDeclarationStatementSyntax d && !d.AwaitKeyword.IsKind(SyntaxKind.None)
                || n is CommonForEachStatementSyntax f && !f.AwaitKeyword.IsKind(SyntaxKind.None))) return true;
            foreach (var expression in root.DescendantNodes().OfType<InterpolatedStringExpressionSyntax>())
                if (model.GetTypeInfo(expression).ConvertedType?.SpecialType != SpecialType.System_String
                    || !InterpolationContracts.HasTrustedDefaultHandler(model.Compilation)) return true;
            foreach (var expression in root.DescendantNodes().OfType<BinaryExpressionSyntax>())
                if (model.GetTypeInfo(expression).ConvertedType?.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString()
                    == "System.Runtime.CompilerServices.InterpolatedStringHandlerAttribute") == true) return true;
            foreach (var loop in root.DescendantNodes().OfType<CommonForEachStatementSyntax>())
            {
                var enumerator = model.GetForEachStatementInfo(loop).GetEnumeratorMethod;
                if (enumerator != null && Observes((enumerator.ReducedFrom ?? enumerator).Parameters)) return true;
                var dispose = model.GetForEachStatementInfo(loop).DisposeMethod;
                if (dispose != null && Observes(dispose.Parameters)) return true;
                if (enumerator != null && DisposalContract(enumerator.ReturnType)) return true;
            }
            foreach (var statement in root.DescendantNodes().OfType<UsingStatementSyntax>())
                if (statement.Expression != null && DisposalContract(model.GetTypeInfo(statement.Expression).Type)
                    || statement.Declaration != null && DeclarationDisposal(statement.Declaration, model)) return true;
            foreach (var declaration in root.DescendantNodes().OfType<LocalDeclarationStatementSyntax>())
                if (!declaration.UsingKeyword.IsKind(SyntaxKind.None) && DeclarationDisposal(declaration.Declaration, model)) return true;
            return false;
        }

        private static bool DeclarationDisposal(VariableDeclarationSyntax declaration, SemanticModel model)
            => declaration.Variables.Any(v => DisposalContract((model.GetDeclaredSymbol(v) as ILocalSymbol)?.Type));

        private static bool DisposalContract(ITypeSymbol? type)
        {
            if (type == null || type.TypeKind is TypeKind.Error or TypeKind.Dynamic or TypeKind.TypeParameter) return true;
            for (var current = type as INamedTypeSymbol; current != null; current = current.BaseType)
                if (current.GetMembers().OfType<IMethodSymbol>().Any(m =>
                    m.Name is "Dispose" or "DisposeAsync" && Observes(m.Parameters))) return true;
            return false;
        }

        private static bool OperationContract(IOperation? body, bool includeUnsupported)
        {
            var pending = new Stack<IOperation>();
            if (body == null) return includeUnsupported;
            pending.Push(body);
            while (pending.Count != 0)
            {
                var operation = pending.Pop();
                if (includeUnsupported && operation is (INameOfOperation or IDynamicInvocationOperation or IDynamicIndexerAccessOperation)) return true;
                if (operation is IInvocationOperation call && Observes((call.TargetMethod.ReducedFrom ?? call.TargetMethod).Parameters)) return true;
                if (operation is IObjectCreationOperation { Constructor: { } constructor } && Observes(constructor.Parameters)) return true;
                if (operation is IPropertyReferenceOperation property && Observes(property.Property.Parameters)) return true;
                foreach (var child in operation.ChildOperations) pending.Push(child);
            }
            return false;
        }
    }
}
