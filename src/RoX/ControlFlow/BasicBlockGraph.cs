using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace RoX.ControlFlow
{
    internal sealed class BasicBlockGraph
    {
        internal sealed class Node
        {
            internal List<StatementSyntax> Statements { get; } = new();
            internal ExpressionSyntax? Condition { get; set; }
            internal int Next { get; set; } = -1;
            internal int WhenFalse { get; set; } = -1;
        }
        internal List<Node> Blocks { get; } = new();
        internal List<StatementSyntax> Preamble { get; } = new();
        internal int Entry { get; private set; }

        internal static BasicBlockGraph? TryCreate(MethodDeclarationSyntax method, SemanticModel model, int limit,
            IBlockValuePlan? values = null)
            => TryCreateCore(method, model, limit, null, values);

        // Only a freshly generated, semantically rebound mux switch may use this
        // entry point. Ordinary source switches retain their atomic boundary.
        internal static BasicBlockGraph? TryCreateMux(MethodDeclarationSyntax method, SemanticModel model, int limit)
        {
            if (method.Body?.Statements is not { Count: 1 } statements
                || statements[0] is not SwitchStatementSyntax dispatch
                || dispatch.Sections.Count < 3
                || dispatch.Sections.Count(s => s.Labels.Count == 1 && s.Labels[0] is DefaultSwitchLabelSyntax) != 1
                || dispatch.Sections.Any(s => s.Statements.Count != 1 || s.Statements[0] is not (BlockSyntax or ThrowStatementSyntax)
                    || s.Labels.Count != 1 || s.Labels[0] is not (CaseSwitchLabelSyntax or DefaultSwitchLabelSyntax))) return null;
            return TryCreateCore(method, model, limit, dispatch, null);
        }

        private static BasicBlockGraph? TryCreateCore(MethodDeclarationSyntax method, SemanticModel model, int limit,
            SwitchStatementSyntax? muxSwitch, IBlockValuePlan? values)
        {
            if (method.Body == null || method.ContainsDirectives || method.ReturnType is RefTypeSyntax
                || method.Modifiers.Any(SyntaxKind.AsyncKeyword)
                || method.ParameterList.Parameters.Any(p => p.Modifiers.Any(SyntaxKind.OutKeyword))
                || method.DescendantNodes().Any(n => n is AwaitExpressionSyntax or YieldStatementSyntax
                    or GotoStatementSyntax or LabeledStatementSyntax or AnonymousFunctionExpressionSyntax
                    or LocalFunctionStatementSyntax or QueryExpressionSyntax or DeclarationExpressionSyntax
                    or SingleVariableDesignationSyntax or AnonymousObjectCreationExpressionSyntax or TupleExpressionSyntax)
                || BasicBlockSourceContracts.HasContract(method, model)) return null;
            try
            {
                var builder = new Builder(method, model, limit, muxSwitch, values);
                return builder.Build();
            }
            catch (GraphLimitException) { return null; }
        }

        private sealed class GraphLimitException : Exception { }
        private sealed record Local(ILocalSymbol Symbol, string Name, TypeSyntax Type);
        private readonly record struct LoopTargets(int Break, int Continue);

        private sealed class Builder
        {
            private readonly MethodDeclarationSyntax _method;
            private readonly SemanticModel _model;
            private readonly int _limit;
            private readonly SwitchStatementSyntax? _muxSwitch;
            private readonly IBlockValuePlan? _values;
            private readonly BasicBlockGraph _graph = new();
            private readonly Dictionary<StatementSyntax, bool> _split = new();
            private readonly Dictionary<ILocalSymbol, bool> _safe = new(SymbolEqualityComparer.Default);
            private readonly Dictionary<ILocalSymbol, Local> _locals = new(SymbolEqualityComparer.Default);
            private readonly Dictionary<ILocalSymbol, List<IdentifierNameSyntax>> _references = new(SymbolEqualityComparer.Default);
            private readonly Dictionary<Microsoft.CodeAnalysis.Text.TextSpan, ILocalSymbol> _symbols = new();
            private readonly HashSet<ILocalSymbol> _opaque = new(SymbolEqualityComparer.Default);
            private readonly HashSet<string> _reserved;
            private int _localId;

            internal Builder(MethodDeclarationSyntax method, SemanticModel model, int limit, SwitchStatementSyntax? muxSwitch,
                IBlockValuePlan? values)
            {
                _method = method; _model = model; _limit = limit;
                _muxSwitch = muxSwitch;
                _values = values;
                var operations = new Stack<IOperation>();
                if (model.GetOperation(method.Body!) is { } bodyOperation) operations.Push(bodyOperation);
                while (operations.Count != 0)
                {
                    var operation = operations.Pop();
                    if (operation is ILocalReferenceOperation reference)
                    {
                        if (reference.Syntax is IdentifierNameSyntax identifier)
                        {
                            _symbols[identifier.Span] = reference.Local;
                            if (!_references.TryGetValue(reference.Local, out var list))
                                _references.Add(reference.Local, list = new List<IdentifierNameSyntax>());
                            list.Add(identifier);
                        }
                        else _opaque.Add(reference.Local);
                    }
                    foreach (var child in operation.ChildOperations) operations.Push(child);
                }
                _reserved = method.DescendantTokens().Where(t => t.IsKind(SyntaxKind.IdentifierToken))
                    .Select(t => t.ValueText).ToHashSet(StringComparer.Ordinal);
                _reserved.UnionWith(model.LookupSymbols(method.SpanStart).Select(s => s.Name));
            }

            internal BasicBlockGraph? Build()
            {
                if (_muxSwitch != null && _muxSwitch.Sections.Any(s => !CanSplit(s.Statements[0]))) return null;
                Collect(_method.Body!);
                bool isVoid = (_model.GetDeclaredSymbol(_method) as IMethodSymbol)?.ReturnsVoid == true;
                int exit = Add(new Node());
                _graph.Blocks[exit].Statements.Add(isVoid ? ReturnStatement() : ThrowStatement(
                    ObjectCreationExpression(ParseTypeName("global::System.InvalidOperationException")).WithArgumentList(ArgumentList())));
                _graph.Entry = Lower(_method.Body!, exit, new LoopTargets(-1, -1));
                return _graph.Blocks.Count >= 3 ? _graph : null;
            }

            private int Add(Node node)
            {
                if (_graph.Blocks.Count >= _limit) throw new GraphLimitException();
                _graph.Blocks.Add(node);
                return _graph.Blocks.Count - 1;
            }

            private bool CanSplit(StatementSyntax statement)
            {
                if (_split.TryGetValue(statement, out bool result)) return result;
                result = statement switch
                {
                    BlockSyntax block => block.Statements.OfType<LocalDeclarationStatementSyntax>().All(SafeDeclaration),
                    IfStatementSyntax => true,
                    SwitchStatementSyntax dispatch when dispatch == _muxSwitch => true,
                    WhileStatementSyntax loop => SafeLoopBody(loop.Statement),
                    DoStatementSyntax loop => SafeLoopBody(loop.Statement),
                    ForStatementSyntax loop => (loop.Declaration == null || SafeVariables(loop.Declaration)) && SafeLoopBody(loop.Statement),
                    LocalDeclarationStatementSyntax local => SafeDeclaration(local),
                    ExpressionStatementSyntax or ReturnStatementSyntax or ThrowStatementSyntax
                        or BreakStatementSyntax or ContinueStatementSyntax or EmptyStatementSyntax => true,
                    _ => false
                };
                _split.Add(statement, result);
                return result;
            }

            private bool SafeLoopBody(StatementSyntax statement)
            {
                if (!CanSplit(statement)) return !ExternalTransfer(statement);
                return statement switch
                {
                    BlockSyntax block => block.Statements.All(SafeLoopBody),
                    IfStatementSyntax branch => SafeLoopBody(branch.Statement)
                        && (branch.Else == null || SafeLoopBody(branch.Else.Statement)),
                    _ => true // A nested loop has already checked its own atomic regions.
                };
            }

            private static bool ExternalTransfer(StatementSyntax atomic)
            {
                foreach (var jump in atomic.DescendantNodesAndSelf().Where(n => n is BreakStatementSyntax or ContinueStatementSyntax))
                {
                    var target = jump.Ancestors().FirstOrDefault(n => n is WhileStatementSyntax or DoStatementSyntax
                        or ForStatementSyntax or CommonForEachStatementSyntax
                        || jump is BreakStatementSyntax && n is SwitchStatementSyntax);
                    if (target == null || !atomic.Span.Contains(target.Span)) return true;
                }
                return false;
            }

            private bool SafeDeclaration(LocalDeclarationStatementSyntax declaration)
                => declaration.UsingKeyword.IsKind(SyntaxKind.None) && declaration.AwaitKeyword.IsKind(SyntaxKind.None)
                    && !declaration.Modifiers.Any(SyntaxKind.ConstKeyword) && !declaration.Modifiers.Any(SyntaxKind.ScopedKeyword)
                    && declaration.Declaration.Type is not (RefTypeSyntax or ScopedTypeSyntax)
                    && SafeVariables(declaration.Declaration);

            private bool SafeVariables(VariableDeclarationSyntax declaration)
                => declaration.Variables.All(v => _model.GetDeclaredSymbol(v) is ILocalSymbol local && SafeLocal(local, declaration));

            private bool SafeLocal(ILocalSymbol local, VariableDeclarationSyntax declaration)
            {
                if (_safe.TryGetValue(local, out bool safe)) return safe;
                var type = local.Type;
                bool root = declaration.Parent?.Parent == _method.Body;
                safe = !_opaque.Contains(local) && !local.IsConst && local.RefKind == RefKind.None && !type.IsRefLikeType && !type.IsAnonymousType
                    && type.TypeKind is not (TypeKind.Pointer or TypeKind.FunctionPointer or TypeKind.TypeParameter or TypeKind.Dynamic)
                    && (root || type.SpecialType is SpecialType.System_Boolean or SpecialType.System_Char
                        or SpecialType.System_SByte or SpecialType.System_Byte or SpecialType.System_Int16 or SpecialType.System_UInt16
                        or SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64
                        or SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal);
                if (safe && _references.TryGetValue(local, out var references))
                {
                    foreach (var reference in references)
                    {
                        foreach (var ancestor in reference.Ancestors().TakeWhile(n => n != _method))
                        {
                            if (ancestor is RefExpressionSyntax or MakeRefExpressionSyntax || ancestor.IsKind(SyntaxKind.AddressOfExpression)
                                || ancestor is FixedStatementSyntax pin && pin.Declaration.Span.Contains(reference.Span)
                                || ancestor is CommonForEachStatementSyntax loop && loop.Expression.Span.Contains(reference.Span)) { safe = false; break; }
                            if (ancestor is ArgumentSyntax argument)
                            {
                                var operation = _model.GetOperation(argument) as IArgumentOperation;
                                bool arrayIndex = argument.Parent?.Parent is ElementAccessExpressionSyntax element
                                    && _model.GetOperation(element) is IArrayElementReferenceOperation;
                                if (!arrayIndex && (operation?.Parameter == null || operation.Parameter.RefKind != RefKind.None)) { safe = false; break; }
                            }
                            if (ancestor is MemberAccessExpressionSyntax access && access.Expression.Span.Contains(reference.Span))
                            {
                                var member = _model.GetSymbolInfo(access).Symbol;
                                if (!SymbolEqualityComparer.Default.Equals(member?.ContainingType, type)
                                    || !SymbolEqualityComparer.Default.Equals(member?.ContainingAssembly,
                                        _model.Compilation.GetSpecialType(SpecialType.System_Object).ContainingAssembly)) { safe = false; break; }
                            }
                        }
                        if (!safe) break;
                    }
                }
                _safe.Add(local, safe);
                return safe;
            }

            private void Collect(StatementSyntax statement)
            {
                if (!CanSplit(statement)) return;
                switch (statement)
                {
                    case BlockSyntax block: foreach (var child in block.Statements) Collect(child); break;
                    case LocalDeclarationStatementSyntax local: CollectVariables(local.Declaration); break;
                    case IfStatementSyntax branch:
                        Collect(branch.Statement); if (branch.Else != null) Collect(branch.Else.Statement); break;
                    case SwitchStatementSyntax dispatch when dispatch == _muxSwitch:
                        foreach (var section in dispatch.Sections) Collect(section.Statements[0]); break;
                    case WhileStatementSyntax loop: Collect(loop.Statement); break;
                    case DoStatementSyntax loop: Collect(loop.Statement); break;
                    case ForStatementSyntax loop:
                        if (loop.Declaration != null) CollectVariables(loop.Declaration); Collect(loop.Statement); break;
                }
            }

            private void CollectVariables(VariableDeclarationSyntax declaration)
            {
                foreach (var variable in declaration.Variables)
                {
                    var symbol = (ILocalSymbol)_model.GetDeclaredSymbol(variable)!;
                    if (_locals.ContainsKey(symbol)) continue;
                    if (_locals.Count >= 64) throw new GraphLimitException();
                    string name;
                    do { name = "__rox_bb" + (_localId++).ToString(System.Globalization.CultureInfo.InvariantCulture); }
                    while (!_reserved.Add(name));
                    var type = ParseTypeName(symbol.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
                    _locals.Add(symbol, new Local(symbol, name, type));
                    var declarator = VariableDeclarator(name).WithInitializer(EqualsValueClause(DefaultExpression(type)));
                    _graph.Preamble.Add(LocalDeclarationStatement(VariableDeclaration(type, SingletonSeparatedList(declarator))));
                }
            }

            private T Rewrite<T>(T node) where T : SyntaxNode => (T)new LocalRenamer(_symbols, _locals, _values).Visit(node)!;
            private int Lower(StatementSyntax statement, int next, LoopTargets loop)
            {
                if (!CanSplit(statement))
                {
                    var atomic = new Node { Next = next }; atomic.Statements.Add(Rewrite(statement)); return Add(atomic);
                }
                switch (statement)
                {
                    case BlockSyntax block:
                        for (int i = block.Statements.Count - 1; i >= 0; i--) next = Lower(block.Statements[i], next, loop);
                        return next;
                    case LocalDeclarationStatementSyntax local: return LowerVariables(local.Declaration, next);
                    case IfStatementSyntax branch:
                        return Add(new Node { Condition = Rewrite(branch.Condition),
                            Next = Lower(branch.Statement, next, loop),
                            WhenFalse = branch.Else == null ? next : Lower(branch.Else.Statement, next, loop) });
                    case SwitchStatementSyntax dispatch when dispatch == _muxSwitch:
                    {
                        int target = Lower(dispatch.Sections.Single(s => s.Labels[0] is DefaultSwitchLabelSyntax).Statements[0], next, loop);
                        for (int i = dispatch.Sections.Count - 1; i >= 0; i--)
                        {
                            var section = dispatch.Sections[i];
                            if (section.Labels[0] is not CaseSwitchLabelSyntax label) continue;
                            target = Add(new Node { Condition = BinaryExpression(SyntaxKind.EqualsExpression,
                                ParenthesizedExpression(Rewrite(dispatch.Expression)), Rewrite(label.Value)),
                                Next = Lower(section.Statements[0], next, loop), WhenFalse = target });
                        }
                        return target;
                    }
                    case WhileStatementSyntax iteration:
                    {
                        int condition = Add(new Node { Condition = Rewrite(iteration.Condition), WhenFalse = next });
                        _graph.Blocks[condition].Next = Lower(iteration.Statement, condition, new LoopTargets(next, condition));
                        return condition;
                    }
                    case DoStatementSyntax iteration:
                    {
                        int condition = Add(new Node { Condition = Rewrite(iteration.Condition), WhenFalse = next });
                        int body = Lower(iteration.Statement, condition, new LoopTargets(next, condition));
                        _graph.Blocks[condition].Next = body; return body;
                    }
                    case ForStatementSyntax iteration:
                    {
                        int condition = Add(new Node { Condition = iteration.Condition == null
                            ? LiteralExpression(SyntaxKind.TrueLiteralExpression) : Rewrite(iteration.Condition), WhenFalse = next });
                        int increment = LowerExpressions(iteration.Incrementors, condition);
                        _graph.Blocks[condition].Next = Lower(iteration.Statement, increment, new LoopTargets(next, increment));
                        int initial = LowerExpressions(iteration.Initializers, condition);
                        return iteration.Declaration == null ? initial : LowerVariables(iteration.Declaration, initial);
                    }
                    case BreakStatementSyntax: return Add(new Node { Next = loop.Break });
                    case ContinueStatementSyntax: return Add(new Node { Next = loop.Continue });
                    default:
                        var node = new Node { Next = statement is ReturnStatementSyntax or ThrowStatementSyntax ? -1 : next };
                        node.Statements.Add(Rewrite(statement)); return Add(node);
                }
            }

            private int LowerVariables(VariableDeclarationSyntax declaration, int next)
            {
                for (int i = declaration.Variables.Count - 1; i >= 0; i--)
                {
                    var variable = declaration.Variables[i];
                    if (variable.Initializer == null) continue;
                    var symbol = (ILocalSymbol)_model.GetDeclaredSymbol(variable)!;
                    var node = new Node { Next = next };
                    node.Statements.Add(ExpressionStatement(AssignmentExpression(SyntaxKind.SimpleAssignmentExpression,
                        IdentifierName(_locals[symbol].Name), Rewrite(variable.Initializer.Value))).WithTriviaFrom(variable));
                    next = Add(node);
                }
                return next;
            }

            private int LowerExpressions(SeparatedSyntaxList<ExpressionSyntax> expressions, int next)
            {
                for (int i = expressions.Count - 1; i >= 0; i--)
                {
                    var node = new Node { Next = next }; node.Statements.Add(ExpressionStatement(Rewrite(expressions[i]))); next = Add(node);
                }
                return next;
            }
        }

        private sealed class LocalRenamer : CSharpSyntaxRewriter
        {
            private readonly Dictionary<Microsoft.CodeAnalysis.Text.TextSpan, ILocalSymbol> _symbols;
            private readonly Dictionary<ILocalSymbol, Local> _locals;
            private readonly IBlockValuePlan? _values;
            internal LocalRenamer(Dictionary<Microsoft.CodeAnalysis.Text.TextSpan, ILocalSymbol> symbols, Dictionary<ILocalSymbol, Local> locals,
                IBlockValuePlan? values)
            { _symbols = symbols; _locals = locals; _values = values; }
            public override Microsoft.CodeAnalysis.SyntaxNode? VisitLiteralExpression(LiteralExpressionSyntax node)
                => _values?.Mark(node) ?? base.VisitLiteralExpression(node);
            public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax node)
                => _symbols.TryGetValue(node.Span, out var local)
                    && _locals.TryGetValue(local, out var replacement)
                    ? node.WithIdentifier(Identifier(replacement.Name).WithTriviaFrom(node.Identifier)) : node;
        }
    }
}
