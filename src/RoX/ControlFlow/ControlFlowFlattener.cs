using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace RoX.ControlFlow
{
    /// <summary>
    /// Rewrites method bodies into randomized hierarchical dispatch loops.
    /// Each top-level statement becomes a state. Compound statements
    /// (if, while, for, try, etc.) are treated as atomic blocks within a single case.
    ///
    /// Prerequisite: variable declarations must be hoisted to the top of the method
    /// by ControlFlowPass before this rewriter runs.
    /// </summary>
    public sealed partial class ControlFlowFlattener : CSharpSyntaxRewriter
    {
        private const int MinExecutableStatements = 3;
        private readonly ObfuscationTargetPolicy? _targetPolicy;
        private readonly DocumentId? _documentId;
        private readonly SemanticModel? _semanticModel;
        private readonly ControlFlowOptions _options;
        private HashSet<string>? _reservedNames;

        public ControlFlowFlattener()
            : this(targetPolicy: null, documentId: null, semanticModel: null)
        {
        }

        public ControlFlowFlattener(
            ObfuscationTargetPolicy? targetPolicy,
            DocumentId? documentId,
            SemanticModel? semanticModel,
            ControlFlowOptions? options = null)
        {
            if (targetPolicy != null && documentId == null)
                throw new System.ArgumentNullException(nameof(documentId));
            if (targetPolicy != null && semanticModel == null)
                throw new System.ArgumentNullException(nameof(semanticModel));

            _targetPolicy = targetPolicy;
            _documentId = documentId;
            _semanticModel = semanticModel;
            _options = options ?? new ControlFlowOptions();
            _options.Validate();
        }

        public int FlattenedCount { get; private set; }

        public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node)
        {
            if (_targetPolicy != null
                && !_targetPolicy.IsSelected(
                    _documentId,
                    node,
                    _semanticModel,
                    "control-flow",
                    enabledByDefault: true))
            {
                return base.VisitMethodDeclaration(node);
            }

            if (ShouldSkip(node))
                return base.VisitMethodDeclaration(node);

            ReserveNames(node);

            bool isVoid = node.ReturnType is PredefinedTypeSyntax type
                && type.Keyword.IsKind(SyntaxKind.VoidKeyword);
            var flattenedBody = FlattenBody(node.Body!, isVoid);
            FlattenedCount++;
            return node.WithBody(flattenedBody);
        }

        /// <summary>
        /// True if <paramref name="node"/> contains a conditional preprocessor directive
        /// (#if/#elif/#else/#endif). These are trivia rather than syntax, and a disabled
        /// region's body is "disabled text" trivia; passes that relocate statements can
        /// drop the matching #endif, leaving an unbalanced directive (CS1027). Methods
        /// containing them are left unobfuscated by control-flow hoisting and flattening.
        /// </summary>
        public static bool ContainsConditionalDirectives(SyntaxNode node)
        {
            if (!node.ContainsDirectives)
                return false;

            return node.DescendantTrivia(descendIntoTrivia: true).Any(t =>
                t.IsKind(SyntaxKind.IfDirectiveTrivia)
                || t.IsKind(SyntaxKind.ElifDirectiveTrivia)
                || t.IsKind(SyntaxKind.ElseDirectiveTrivia)
                || t.IsKind(SyntaxKind.EndIfDirectiveTrivia));
        }

        private static bool ShouldSkip(MethodDeclarationSyntax method)
        {
            // No body to flatten
            if (method.Body == null)
                return true;

            // Conditional preprocessor directives don't survive statement relocation.
            if (ContainsConditionalDirectives(method.Body))
                return true;

            // Async methods — compiler generates its own state machine
            if (method.Modifiers.Any(SyntaxKind.AsyncKeyword))
                return true;

            // Iterators, goto, and labels require state mapping we don't handle
            if (method.Body.DescendantNodes().Any(n =>
                n is YieldStatementSyntax
                || n is GotoStatementSyntax
                || n is LabeledStatementSyntax))
                return true;

            // Methods with out parameters — compiler can't verify assignment through switch-dispatch
            if (method.ParameterList.Parameters.Any(p =>
                p.Modifiers.Any(SyntaxKind.OutKeyword)))
                return true;

            // Declaration expressions can introduce locals used by later states.
            if (method.Body.Statements
                .Where(statement => statement is not LocalDeclarationStatementSyntax)
                .Any(statement => statement.DescendantNodes().OfType<DeclarationExpressionSyntax>().Any()))
                return true;

            // Ref locals cannot be default-initialized or split into value assignments.
            if (method.Body.Statements.OfType<LocalDeclarationStatementSyntax>()
                .Any(d => d.Declaration.Type is RefTypeSyntax or ScopedTypeSyntax
                    || d.Modifiers.Any(SyntaxKind.ScopedKeyword)))
                return true;

            // Pattern variables (`x is Foo f`, `x is not { } f`) leak the same way and
            // are not declaration expressions.
            if (HasEscapingExpressionVariable(method.Body.Statements))
                return true;

            // Preserve the existing eligibility boundary for ref-returning methods.
            if (method.ReturnType is RefTypeSyntax)
                return true;

            // Skip if any top-level non-const declaration still has an initializer —
            // means the hoisting pass didn't fully process this method
            if (method.Body.Statements.OfType<LocalDeclarationStatementSyntax>()
                .Where(d => !d.Modifiers.Any(SyntaxKind.ConstKeyword))
                .Any(d => d.Declaration.Variables.Any(v => v.Initializer != null)))
                return true;

            // Need enough executable statements to be worth flattening
            int execCount = method.Body.Statements
                .Count(s => s is not LocalDeclarationStatementSyntax
                         && s is not LocalFunctionStatementSyntax);

            if (execCount < MinExecutableStatements)
                return true;

            return false;
        }

        /// <summary>
        /// True when one of the statements declares an expression variable (a pattern
        /// variable or `out var`) whose scope is the enclosing statement list and whose
        /// name is used by another statement in the list. After flattening, each
        /// statement sits in its own switch section in shuffled order, so such a use
        /// would come before the declaration (CS0841) or be unassigned (CS0165).
        /// The use check is by name, so it can only over-report.
        /// </summary>
        internal static bool HasEscapingExpressionVariable(SyntaxList<StatementSyntax> statements)
        {
            foreach (var statement in statements)
            {
                foreach (var designation in statement.DescendantNodes().OfType<SingleVariableDesignationSyntax>())
                {
                    if (!LeaksIntoEnclosingStatementList(designation, statement))
                        continue;

                    var name = designation.Identifier.ValueText;
                    foreach (var other in statements)
                    {
                        if (other != statement
                            && other.DescendantTokens().Any(token =>
                                token.IsKind(SyntaxKind.IdentifierToken) && token.ValueText == name))
                        {
                            return true;
                        }
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// False only when the variable is proven to be scoped inside
        /// <paramref name="statement"/>: it is declared under a nested statement,
        /// lambda, switch section, switch expression arm or catch clause, or the
        /// statement is a loop, `using`, `lock` or `fixed`, whose expression variables
        /// stay within the statement. Variables declared directly in an expression
        /// statement, a declaration, or an `if`, `switch`, `return` or `throw`
        /// expression belong to the enclosing statement list.
        /// </summary>
        private static bool LeaksIntoEnclosingStatementList(
            SingleVariableDesignationSyntax designation,
            StatementSyntax statement)
        {
            for (var node = designation.Parent; node != null && node != statement; node = node.Parent)
            {
                if (node is StatementSyntax
                    or AnonymousFunctionExpressionSyntax
                    or SwitchSectionSyntax
                    or SwitchExpressionArmSyntax
                    or CatchClauseSyntax)
                {
                    return false;
                }
            }

            return statement is not (WhileStatementSyntax
                or DoStatementSyntax
                or ForStatementSyntax
                or CommonForEachStatementSyntax
                or UsingStatementSyntax
                or LockStatementSyntax
                or FixedStatementSyntax);
        }

        private BlockSyntax FlattenBody(BlockSyntax body, bool isVoid)
        {
            // Separate hoisted declarations and local functions from executable statements
            var preamble = new List<StatementSyntax>();
            var executable = new List<StatementSyntax>();

            foreach (var stmt in body.Statements)
            {
                if (stmt is LocalDeclarationStatementSyntax localDecl)
                {
                    // Add = default to uninitialized declarations so definite assignment
                    // analysis passes — the compiler can't see through the switch-dispatch.
                    preamble.Add(EnsureDefaultInitializers(localDecl));
                }
                else if (stmt is LocalFunctionStatementSyntax)
                {
                    preamble.Add(stmt);
                }
                else
                {
                    executable.Add(stmt);
                }
            }

            // All decoded states are nonnegative; -1 is reserved for loop guards.
            int deadCount = RNG.NextInt32(2, 5);
            int totalStates = executable.Count + deadCount;
            var stateIds = new int[totalStates];
            var usedStates = new HashSet<int>();
            for (int i = 0; i < totalStates; i++)
            {
                int value;
                do { value = RNG.NextInt32(); } while (!usedStates.Add(value));
                stateIds[i] = value;
            }

            var stateVariables = Enumerable.Range(0, _options.StateVariables)
                .Select(_ => NextName()).ToArray();
            var states = new List<DispatchState>();

            for (int i = 0; i < executable.Count; i++)
            {
                var stmt = executable[i];
                bool isTerminal = stmt is ReturnStatementSyntax or ThrowStatementSyntax;
                var caseStatements = new List<StatementSyntax> { stmt };
                if (!isTerminal)
                {
                    if (i < executable.Count - 1)
                    {
                        caseStatements.AddRange(MakeTransition(stateVariables, stateIds[i + 1]));
                        // Continue works identically through switch and if dispatchers.
                        caseStatements.Add(ContinueStatement());
                    }
                    else
                    {
                        // Only void methods can legally fall through in the input.
                        // Non-void methods with a terminal compound statement never reach this.
                        caseStatements.Add(isVoid ? ReturnStatement() : InvalidState());
                    }
                }
                states.Add(new DispatchState(stateIds[i], Block(caseStatements)));
            }

            for (int i = executable.Count; i < totalStates; i++)
            {
                var deadStatements = MakeTransition(stateVariables, stateIds[RNG.NextInt32(totalStates)]);
                deadStatements.Add(ContinueStatement());
                states.Add(new DispatchState(stateIds[i], Block(deadStatements)));
            }

            return FinishDispatcher(body, preamble, states, stateVariables, stateIds[0]);
        }

        private void ReserveNames(MethodDeclarationSyntax node)
        {
            _reservedNames ??= node.SyntaxTree.GetRoot().DescendantTokens()
                .Where(token => token.IsKind(SyntaxKind.IdentifierToken))
                .Select(token => token.ValueText).ToHashSet(System.StringComparer.Ordinal);
            if (_semanticModel != null)
                _reservedNames.UnionWith(_semanticModel.LookupSymbols(node.SpanStart).Select(symbol => symbol.Name));
        }

        private BlockSyntax FinishDispatcher(BlockSyntax body, List<StatementSyntax> preamble,
            List<DispatchState> states, string[] stateVariables, int entryState)
        {
            var initialShares = SplitState(stateVariables.Length, entryState);
            for (int i = 0; i < stateVariables.Length; i++)
                preamble.Add(LocalDeclarationStatement(VariableDeclaration(
                    PredefinedType(Token(SyntaxKind.IntKeyword)),
                    SingletonSeparatedList(VariableDeclarator(stateVariables[i])
                        .WithInitializer(EqualsValueClause(Number(initialShares[i])))))));

            var decoded = DecodeState(stateVariables);
            var dispatch = Block(BuildDispatcher(states, decoded, _options.Depth));
            var conditionKind = _options.Condition == ControlFlowCondition.Mixed
                ? (ControlFlowCondition)RNG.NextInt32(1, 4) : _options.Condition;
            ExpressionSyntax condition = conditionKind switch
            {
                ControlFlowCondition.StateNotEqual => BinaryExpression(SyntaxKind.NotEqualsExpression, decoded, Number(-1)),
                ControlFlowCondition.StateNonNegative => BinaryExpression(SyntaxKind.GreaterThanOrEqualExpression, decoded, Number(0)),
                _ => LiteralExpression(SyntaxKind.TrueLiteralExpression)
            };
            var loopKind = _options.Loop == ControlFlowLoop.Mixed
                ? (ControlFlowLoop)RNG.NextInt32(1, 4) : _options.Loop;
            StatementSyntax loop = loopKind switch
            {
                ControlFlowLoop.For => ForStatement(dispatch)
                    .WithCondition(conditionKind == ControlFlowCondition.True ? null : condition),
                ControlFlowLoop.DoWhile => DoStatement(dispatch, condition),
                _ => WhileStatement(condition, dispatch)
            };
            preamble.Add(loop);
            // Runtime guards aren't compile-time constants. This also handles ref returns.
            if (conditionKind != ControlFlowCondition.True)
                preamble.Add(InvalidState());
            return body.WithStatements(List(preamble));
        }

        private sealed record DispatchState(int Id, BlockSyntax Body);

        private string NextName()
        {
            string name;
            do { name = "_" + RNG.NextString(8); } while (!_reservedNames!.Add(name));
            return name;
        }

        private StatementSyntax BuildDispatcher(List<DispatchState> states, ExpressionSyntax decoded, int depth)
        {
            if (depth > 1 && states.Count > 2)
            {
                // Route by ordered ranges, then independently choose each leaf's shape.
                // Only existing states are partitioned, so no transition can lose its target.
                states.Sort((left, right) => left.Id.CompareTo(right.Id));
                int middle = states.Count / 2;
                var lower = BuildDispatcher(states.GetRange(0, middle), decoded, depth - 1);
                var upper = BuildDispatcher(states.GetRange(middle, states.Count - middle), decoded, depth - 1);
                bool invert = RNG.CoinFlip();
                return IfStatement(
                    BinaryExpression(invert ? SyntaxKind.GreaterThanOrEqualExpression : SyntaxKind.LessThanExpression,
                        decoded, Number(states[middle].Id)),
                    Block(invert ? upper : lower), ElseClause(Block(invert ? lower : upper)));
            }

            states.Shuffle();
            var shape = _options.Dispatcher == ControlFlowDispatcher.Mixed
                ? (RNG.CoinFlip() ? ControlFlowDispatcher.Switch : ControlFlowDispatcher.IfElse)
                : _options.Dispatcher;
            if (shape == ControlFlowDispatcher.IfElse)
            {
                StatementSyntax tail = InvalidState();
                foreach (var state in states)
                    tail = IfStatement(BinaryExpression(SyntaxKind.EqualsExpression, decoded, Number(state.Id)),
                        state.Body, ElseClause(tail));
                return tail;
            }

            var sections = states.Select(state => SwitchSection(
                SingletonList<SwitchLabelSyntax>(CaseSwitchLabel(Number(state.Id))),
                SingletonList<StatementSyntax>(state.Body))).ToList();
            sections.Add(SwitchSection(SingletonList<SwitchLabelSyntax>(DefaultSwitchLabel()),
                SingletonList<StatementSyntax>(InvalidState())));
            return SwitchStatement(decoded, List(sections));
        }

        private static ExpressionSyntax DecodeState(string[] variables)
        {
            ExpressionSyntax decoded = IdentifierName(variables[0]);
            foreach (string variable in variables.Skip(1))
                decoded = BinaryExpression(SyntaxKind.ExclusiveOrExpression, decoded, IdentifierName(variable));
            return ParenthesizedExpression(decoded);
        }

        private static int[] SplitState(int count, int value)
        {
            var shares = new int[count];
            for (int i = 1; i < count; i++)
            {
                shares[i] = RNG.NextInt32();
                value ^= shares[i];
            }
            shares[0] = value;
            return shares;
        }

        private static List<StatementSyntax> MakeTransition(string[] variables, int value)
        {
            var statements = new List<StatementSyntax>();
            ExpressionSyntax encoded = Number(value);
            for (int i = 1; i < variables.Length; i++)
            {
                // Refresh masks from their previous runtime values, then encode the
                // target with the new masks. No individual share identifies a state.
                statements.Add(ExpressionStatement(AssignmentExpression(
                    SyntaxKind.ExclusiveOrAssignmentExpression,
                    IdentifierName(variables[i]), Number(RNG.NextInt32(1, int.MaxValue)))));
                encoded = BinaryExpression(SyntaxKind.ExclusiveOrExpression, encoded, IdentifierName(variables[i]));
            }
            statements.Add(ExpressionStatement(AssignmentExpression(
                SyntaxKind.SimpleAssignmentExpression, IdentifierName(variables[0]), encoded)));
            return statements;
        }

        private static LiteralExpressionSyntax Number(int value)
            => LiteralExpression(SyntaxKind.NumericLiteralExpression, Literal(value));

        private static ThrowStatementSyntax InvalidState()
            => ThrowStatement(ObjectCreationExpression(ParseTypeName("global::System.InvalidOperationException"))
                .WithArgumentList(ArgumentList()));

        /// <summary>
        /// Ensures every variable declarator has an initializer (= default).
        /// Without this, the compiler's definite assignment analysis fails because
        /// it can't prove variables are assigned before use through the switch-dispatch.
        /// </summary>
        private static LocalDeclarationStatementSyntax EnsureDefaultInitializers(
            LocalDeclarationStatementSyntax localDecl)
        {
            bool needsUpdate = false;
            var newVariables = new SeparatedSyntaxList<VariableDeclaratorSyntax>();

            foreach (var variable in localDecl.Declaration.Variables)
            {
                if (variable.Initializer == null)
                {
                    newVariables = newVariables.Add(
                        variable.WithInitializer(
                            EqualsValueClause(
                                DefaultExpression(localDecl.Declaration.Type.WithoutTrivia()))));
                    needsUpdate = true;
                }
                else
                {
                    newVariables = newVariables.Add(variable);
                }
            }

            return needsUpdate
                ? localDecl.WithDeclaration(localDecl.Declaration.WithVariables(newVariables))
                : localDecl;
        }
    }
}
