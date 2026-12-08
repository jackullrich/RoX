using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace RoX.EncodedLocals
{
    public sealed class EncodedIntegerLocalsPass : IObfuscationPass
    {
        public string Name => "Encoded Integer Locals";
        public string CliName => "encoded-locals";
        public string Description => "Maintains selected nonescaping uint locals in an additive representation";
        public bool EnabledByDefault => false;
        public AttributeTargetingSupport AttributeTargeting => AttributeTargetingSupport.Targetable;

        public async Task<Solution> ExecuteAsync(PassContext context)
        {
            var options = context.GetOptions<EncodedIntegerLocalsOptions>();
            options.Validate();
            if (options.Probability == 0) return context.Solution;
            var solution = context.Solution;
            foreach (var projectId in solution.ProjectIds)
            {
                var project = solution.GetProject(projectId)!;
                if (project.Language != LanguageNames.CSharp) continue;
                var compilation = await project.GetCompilationAsync(context.CancellationToken);
                if (compilation == null || compilation.GetDiagnostics(context.CancellationToken)
                    .Any(d => d.Severity == DiagnosticSeverity.Error)) continue;
                string helperName;
                do { helperName = "RoXLocal" + RNG.NextString(14); }
                while (compilation.GetTypeByMetadataName(helperName) != null);
                var candidate = solution;
                int count = 0;
                foreach (var docId in context.GetPassInputDocuments(projectId))
                {
                    var doc = project.GetDocument(docId)!;
                    var root = await doc.GetSyntaxRootAsync(context.CancellationToken);
                    var model = await doc.GetSemanticModelAsync(context.CancellationToken);
                    if (root == null || model == null) continue;
                    var rewriter = new Rewriter(context, docId, model, options, helperName);
                    var changed = rewriter.Visit(root)!;
                    if (rewriter.Count == 0) continue;
                    count += rewriter.Count;
                    var parsed = CSharpSyntaxTree.ParseText(changed.ToFullString(),
                        (CSharpParseOptions)project.ParseOptions!, cancellationToken: context.CancellationToken);
                    candidate = candidate.WithDocumentSyntaxRoot(docId, await parsed.GetRootAsync(context.CancellationToken));
                }
                if (count == 0) continue;
                var helper = context.AddGeneratedDocument(candidate.GetProject(projectId)!, helperName + ".cs", Helper(helperName));
                candidate = helper.Project.Solution;
                var rewrittenCompilation = await candidate.GetProject(projectId)!.GetCompilationAsync(context.CancellationToken);
                if (rewrittenCompilation != null && !rewrittenCompilation.GetDiagnostics(context.CancellationToken)
                    .Any(d => d.Severity == DiagnosticSeverity.Error)
                    && await GeneratedMethodContracts.HasCoreNoInliningAsync(helper, context.CancellationToken, new[] { "E", "D" })) solution = candidate;
            }
            return solution;
        }

        private static string Helper(string name) => @"
internal static class " + name + @"
{
    [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    internal static uint E(uint value, uint mask) { return unchecked(value + mask); }
    [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    internal static uint D(uint value, uint mask) { return unchecked(value - mask); }
    internal static uint A(uint encoded, uint value) { return unchecked(encoded + value); }
    internal static uint S(uint encoded, uint value) { return unchecked(encoded - value); }
}";

        private sealed class Rewriter : CSharpSyntaxRewriter
        {
            private readonly PassContext _context;
            private readonly DocumentId _document;
            private readonly SemanticModel _model;
            private readonly EncodedIntegerLocalsOptions _options;
            private readonly string _helper;
            private Dictionary<ILocalSymbol, uint> _locals = new(SymbolEqualityComparer.Default);
            private readonly Dictionary<SyntaxNode, bool> _observed = new();
            public int Count { get; private set; }

            internal Rewriter(PassContext context, DocumentId document, SemanticModel model,
                EncodedIntegerLocalsOptions options, string helper)
            { _context = context; _document = document; _model = model; _options = options; _helper = "global::" + helper; }

            public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node)
            {
                if (node.Body == null || node.ContainsDirectives || node.Modifiers.Any(SyntaxKind.AsyncKeyword)
                    || node.DescendantNodes().Any(n => n is YieldStatementSyntax or AwaitExpressionSyntax)
                    || !_context.TargetPolicy.IsSelected(_document, node, _model, "encoded-locals", false)) return node;
                var previous = _locals;
                _locals = Plan(node);
                Count += _locals.Count;
                var result = base.VisitMethodDeclaration(node);
                _locals = previous;
                return result;
            }

            private Dictionary<ILocalSymbol, uint> Plan(MethodDeclarationSyntax method)
            {
                var selected = new Dictionary<ILocalSymbol, uint>(SymbolEqualityComparer.Default);
                var names = method.Body!.DescendantNodes().OfType<IdentifierNameSyntax>()
                    .GroupBy(n => n.Identifier.ValueText, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
                var indexedNames = new HashSet<string>(StringComparer.Ordinal);
                var usesBySymbol = new Dictionary<ILocalSymbol, List<IdentifierNameSyntax>>(SymbolEqualityComparer.Default);
                IReadOnlyList<IdentifierNameSyntax> References(ILocalSymbol local)
                {
                    if (indexedNames.Add(local.Name) && names.TryGetValue(local.Name, out var matching))
                    {
                        foreach (var identifier in matching)
                        {
                            if (_model.GetSymbolInfo(identifier).Symbol is not ILocalSymbol symbol) continue;
                            if (!usesBySymbol.TryGetValue(symbol, out var list))
                                usesBySymbol.Add(symbol, list = new List<IdentifierNameSyntax>());
                            list.Add(identifier);
                        }
                    }
                    return usesBySymbol.TryGetValue(local, out var references) ? references : Array.Empty<IdentifierNameSyntax>();
                }
                var declarations = method.Body!.DescendantNodes(n => n is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax))
                    .OfType<LocalDeclarationStatementSyntax>();
                foreach (var declaration in declarations)
                {
                    if (selected.Count == _options.MaxLocalsPerMethod) break;
                    if (declaration.Declaration.Variables.Count != 1 || !declaration.UsingKeyword.IsKind(SyntaxKind.None)
                        || declaration.Declaration.Type is RefTypeSyntax or ScopedTypeSyntax) continue;
                    var variable = declaration.Declaration.Variables[0];
                    if (variable.Initializer == null || _model.GetDeclaredSymbol(variable) is not ILocalSymbol local
                        || local.IsConst || local.RefKind != RefKind.None || local.Type.SpecialType != SpecialType.System_UInt32) continue;
                    // Passing a dynamic value to E would dynamically bind the helper call,
                    // instead of performing the original assignment's implicit conversion.
                    if (_model.GetTypeInfo(variable.Initializer.Value).Type?.TypeKind == TypeKind.Dynamic) continue;
                    // Bind only matching names, not every identifier in a potentially large method.
                    var references = References(local);
                    if (references.Count == 0 || references.Any(n => UnsafeUse(n, method))) continue;
                    bool direct = false, valid = true;
                    foreach (var reference in references)
                    {
                        var parent = UnwrapParent(reference);
                        if (parent.Parent is AssignmentExpressionSyntax assignment && assignment.Left == parent)
                        {
                            if (!Unused(assignment)) { valid = false; break; }
                            if (assignment.IsKind(SyntaxKind.SimpleAssignmentExpression))
                            {
                                if (_model.GetTypeInfo(assignment.Right).Type?.TypeKind == TypeKind.Dynamic) { valid = false; break; }
                                direct |= SelfUpdate(assignment, local);
                            }
                            else if (_model.GetOperation(assignment) is ICompoundAssignmentOperation operation
                                && !operation.IsChecked && operation.OperatorMethod == null
                                && operation.OperatorKind is BinaryOperatorKind.Add or BinaryOperatorKind.Subtract
                                && operation.Value.Type?.SpecialType == SpecialType.System_UInt32
                                && operation.InConversion.IsIdentity && operation.OutConversion.IsIdentity) direct = true;
                            else { valid = false; break; }
                        }
                        else if (parent.Parent is PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax
                            && _model.GetOperation(parent.Parent) is IIncrementOrDecrementOperation mutation)
                        {
                            if (mutation.IsChecked || !Unused(parent.Parent)) { valid = false; break; }
                            direct = true;
                        }
                    }
                    if (valid && direct && RNG.Roll(_options.Probability)) selected.Add(local, RNG.NextUInt32() | 1u);
                }
                return selected;
            }

            private bool UnsafeUse(IdentifierNameSyntax reference, MethodDeclarationSyntax method)
            {
                foreach (var ancestor in reference.Ancestors().TakeWhile(n => n != method))
                {
                    if (ancestor is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or RefExpressionSyntax
                        or MakeRefExpressionSyntax or InitializerExpressionSyntax or CollectionExpressionSyntax
                        or TupleExpressionSyntax or AnonymousObjectCreationExpressionSyntax or QueryExpressionSyntax
                        || ancestor.IsKind(SyntaxKind.AddressOfExpression)) return true;
                    if (ancestor is ArgumentSyntax argument && (_model.GetOperation(argument) is not IArgumentOperation operation
                        || operation.Parameter == null || operation.Parameter.RefKind != RefKind.None)) return true;
                    if (ancestor is CommonForEachStatementSyntax loop && loop.Expression.Span.Contains(reference.Span)) return true;
                    // GetPinnableReference can bind implicitly to `this in uint` and expose storage.
                    if (ancestor is FixedStatementSyntax pin && pin.Declaration.Span.Contains(reference.Span)) return true;
                    if (ancestor is InterpolatedStringExpressionSyntax interpolation
                        && (_model.GetTypeInfo(interpolation).ConvertedType?.SpecialType != SpecialType.System_String
                            || !InterpolationContracts.HasTrustedDefaultHandler(_model.Compilation))) return true;
                    if (ancestor is BinaryExpressionSyntax binary && HandlerConverted(binary)) return true;
                    if (ancestor is MemberAccessExpressionSyntax access && access.Expression.Span.Contains(reference.Span))
                    {
                        // C# 14 extension-block properties/methods do not necessarily have
                        // ReducedFrom. Only known core UInt32 members have a safe value receiver.
                        var member = _model.GetSymbolInfo(access).Symbol;
                        var uintType = _model.Compilation.GetSpecialType(SpecialType.System_UInt32);
                        if (member?.ContainingType?.SpecialType != SpecialType.System_UInt32
                            || !SymbolEqualityComparer.Default.Equals(member.ContainingAssembly, uintType.ContainingAssembly)) return true;
                    }
                    if (ancestor is InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax
                        or ElementAccessExpressionSyntax or ElementBindingExpressionSyntax)
                    {
                        if (!_observed.TryGetValue(ancestor, out bool observed))
                        {
                            var symbol = _model.GetSymbolInfo(ancestor).Symbol;
                            var parameters = symbol switch
                            {
                                IMethodSymbol callee => (callee.ReducedFrom ?? callee).Parameters,
                                IPropertySymbol property => property.Parameters,
                                _ => default
                            };
                            observed = parameters.IsDefault || parameters.Any(p => p.GetAttributes().Any(a =>
                                a.AttributeClass?.ToDisplayString() == "System.Runtime.CompilerServices.CallerArgumentExpressionAttribute"));
                            _observed.Add(ancestor, observed);
                        }
                        if (observed) return true;
                        if (ancestor is InvocationExpressionSyntax invocation
                            && invocation.Expression is MemberAccessExpressionSyntax member && member.Expression.Span.Contains(reference.Span)
                            && _model.GetSymbolInfo(invocation).Symbol is IMethodSymbol { ReducedFrom: { } extension }
                            && extension.Parameters[0].RefKind != RefKind.None) return true;
                    }
                }
                return false;
            }

            private bool HandlerConverted(ExpressionSyntax node) => _model.GetTypeInfo(node).ConvertedType?.GetAttributes()
                .Any(a => a.AttributeClass?.ToDisplayString() == "System.Runtime.CompilerServices.InterpolatedStringHandlerAttribute") == true;

            private bool SelfUpdate(AssignmentExpressionSyntax assignment, ILocalSymbol local)
                => assignment.Right is BinaryExpressionSyntax binary
                    && SymbolEqualityComparer.Default.Equals(Symbol(binary.Left), local)
                    && _model.GetOperation(binary) is IBinaryOperation { IsChecked: false, OperatorMethod: null,
                        OperatorKind: BinaryOperatorKind.Add or BinaryOperatorKind.Subtract, Type.SpecialType: SpecialType.System_UInt32 };

            private ILocalSymbol? Symbol(ExpressionSyntax expression)
                => _model.GetSymbolInfo(Unwrap(expression)).Symbol as ILocalSymbol;
            private static ExpressionSyntax Unwrap(ExpressionSyntax expression)
                => expression switch
                {
                    ParenthesizedExpressionSyntax p => Unwrap(p.Expression),
                    PostfixUnaryExpressionSyntax p when p.IsKind(SyntaxKind.SuppressNullableWarningExpression) => Unwrap(p.Operand),
                    _ => expression
                };
            private static SyntaxNode UnwrapParent(SyntaxNode node)
                => node.Parent switch
                {
                    ParenthesizedExpressionSyntax p => UnwrapParent(p),
                    PostfixUnaryExpressionSyntax p when p.IsKind(SyntaxKind.SuppressNullableWarningExpression) => UnwrapParent(p),
                    _ => node
                };
            private static bool Unused(SyntaxNode node) => node.Parent is ExpressionStatementSyntax
                || node.Parent is ForStatementSyntax loop && loop.Incrementors.Any(e => e == node);

            public override SyntaxNode? VisitLocalFunctionStatement(LocalFunctionStatementSyntax node) => node;
            public override SyntaxNode? VisitSimpleLambdaExpression(SimpleLambdaExpressionSyntax node) => node;
            public override SyntaxNode? VisitParenthesizedLambdaExpression(ParenthesizedLambdaExpressionSyntax node) => node;
            public override SyntaxNode? VisitAnonymousMethodExpression(AnonymousMethodExpressionSyntax node) => node;

            public override SyntaxNode? VisitVariableDeclarator(VariableDeclaratorSyntax node)
            {
                if (_model.GetDeclaredSymbol(node) is ILocalSymbol local && _locals.TryGetValue(local, out uint mask))
                {
                    var value = node.Initializer!.Value;
                    return node.WithInitializer(node.Initializer.WithValue(Call("E", (ExpressionSyntax)Visit(value)!, Key(mask)).WithTriviaFrom(value)));
                }
                return base.VisitVariableDeclarator(node);
            }

            public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax node)
            {
                if (_locals.Count == 0 || !_locals.Keys.Any(l => l.Name == node.Identifier.ValueText)) return node;
                return _model.GetSymbolInfo(node).Symbol is ILocalSymbol local && _locals.TryGetValue(local, out uint mask)
                    ? Call("D", node, Key(mask)).WithTriviaFrom(node) : node;
            }

            public override SyntaxNode? VisitAssignmentExpression(AssignmentExpressionSyntax node)
            {
                var local = Symbol(node.Left);
                if (local == null || !_locals.TryGetValue(local, out uint mask)) return base.VisitAssignmentExpression(node);
                ExpressionSyntax value;
                if (node.IsKind(SyntaxKind.SimpleAssignmentExpression) && SelfUpdate(node, local))
                {
                    var binary = (BinaryExpressionSyntax)node.Right;
                    value = Call(binary.IsKind(SyntaxKind.AddExpression) ? "A" : "S", binary.Left,
                        (ExpressionSyntax)Visit(binary.Right)!, binary.Left.GetTrailingTrivia().AddRange(binary.OperatorToken.LeadingTrivia)
                            .AddRange(binary.OperatorToken.TrailingTrivia).AddRange(binary.Right.GetLeadingTrivia()));
                }
                else if (node.IsKind(SyntaxKind.SimpleAssignmentExpression)) value = Call("E", (ExpressionSyntax)Visit(node.Right)!, Key(mask));
                else value = Call(node.IsKind(SyntaxKind.AddAssignmentExpression) ? "A" : "S", Unwrap(node.Left).WithoutTrivia(), (ExpressionSyntax)Visit(node.Right)!);
                return SyntaxFactory.AssignmentExpression(SyntaxKind.SimpleAssignmentExpression, node.Left,
                    SyntaxFactory.Token(SyntaxKind.EqualsToken).WithTriviaFrom(node.OperatorToken), value.WithTriviaFrom(node.Right));
            }

            public override SyntaxNode? VisitPrefixUnaryExpression(PrefixUnaryExpressionSyntax node)
                => Update(node, node.Operand) ?? base.VisitPrefixUnaryExpression(node);
            public override SyntaxNode? VisitPostfixUnaryExpression(PostfixUnaryExpressionSyntax node)
                => Update(node, node.Operand) ?? base.VisitPostfixUnaryExpression(node);
            private SyntaxNode? Update(ExpressionSyntax node, ExpressionSyntax operand)
            {
                if (Symbol(operand) is not { } local || !_locals.ContainsKey(local)
                    || _model.GetOperation(node) is not IIncrementOrDecrementOperation) return null;
                var raw = Unwrap(operand).WithoutTrivia();
                var interior = node.WithoutLeadingTrivia().WithoutTrailingTrivia().DescendantTrivia();
                return SyntaxFactory.AssignmentExpression(SyntaxKind.SimpleAssignmentExpression, raw,
                    SyntaxFactory.Token(SyntaxKind.EqualsToken).WithTrailingTrivia(interior),
                    Call(node.IsKind(SyntaxKind.PreIncrementExpression) || node.IsKind(SyntaxKind.PostIncrementExpression) ? "A" : "S",
                        raw, SyntaxFactory.ParseExpression("1u"))).WithTriviaFrom(node);
            }

            private ExpressionSyntax Call(string method, ExpressionSyntax a, ExpressionSyntax b, SyntaxTriviaList separatorTrivia = default)
                => SyntaxFactory.ParenthesizedExpression(SyntaxFactory.InvocationExpression(SyntaxFactory.ParseExpression(_helper + "." + method),
                    SyntaxFactory.ArgumentList(SyntaxFactory.SeparatedList<ArgumentSyntax>(new SyntaxNodeOrToken[]
                    {
                        SyntaxFactory.Argument(a.WithoutLeadingTrivia().WithoutTrailingTrivia()),
                        SyntaxFactory.Token(SyntaxKind.CommaToken).WithTrailingTrivia(separatorTrivia),
                        SyntaxFactory.Argument(b.WithoutLeadingTrivia().WithoutTrailingTrivia())
                    }))));
            private static ExpressionSyntax Key(uint mask) => SyntaxFactory.ParseExpression("0x" + mask.ToString("X8", CultureInfo.InvariantCulture) + "u");
        }
    }
}
