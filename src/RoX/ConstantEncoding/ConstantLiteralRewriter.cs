using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoX.ControlFlow;
using System;
using System.Collections.Generic;
using System.Linq;

using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace RoX.ConstantEncoding
{
    public class ConstantLiteralRewriter : CSharpSyntaxRewriter
    {
        private readonly SemanticModel _model;
        private readonly ConstantEncoderOptions _options;
        private readonly ConstantHelperRegistry? _helperRegistry;
        private readonly DocumentId? _documentId;
        private readonly ObfuscationTargetPolicy? _targetPolicy;
        private ConstantRewriteScope? _currentScope;
        private int _stateSuppressionDepth;

        public int EncodedCount { get; private set; }
        public int EligibleCount { get; private set; }

        public ConstantLiteralRewriter(
            SemanticModel model,
            int probability = 50,
            int minAbsValue = 2,
            int minBases = 4,
            int maxBases = 8)
            : this(
                  model,
                  new ConstantEncoderOptions
                  {
                      Profile = ConstantEncodingProfile.Mba,
                      EncodeProbability = probability,
                      MinAbsValue = minAbsValue,
                      MinBases = minBases,
                      MaxBases = maxBases,
                  },
                  null,
                  null,
                  null)
        {
        }

        internal ConstantLiteralRewriter(
            SemanticModel model,
            ConstantEncoderOptions options,
            ConstantHelperRegistry? helperRegistry,
            DocumentId? documentId = null,
            ObfuscationTargetPolicy? targetPolicy = null)
        {
            _model = model;
            _options = options;
            _helperRegistry = helperRegistry;
            _documentId = documentId;
            _targetPolicy = targetPolicy;
        }

        public override SyntaxNode? VisitBlock(BlockSyntax node)
        {
            if (_options.Profile != ConstantEncodingProfile.Stateful
                || _helperRegistry == null
                || _stateSuppressionDepth > 0)
            {
                return base.VisitBlock(node);
            }

            // A label lets `goto` re-enter or skip part of the statement list, so the
            // statements no longer run once each in order. Leave the whole block
            // stateless; nested blocks cannot be jumped into and keep their own state.
            if (node.Statements.Any(statement => statement is LabeledStatementSyntax))
                return VisitWithStateSuppressed(() => base.VisitBlock(node), suppressNestedBlocks: false);

            var previousScope = _currentScope;
            var scope = _helperRegistry.CreateScope();
            var rewrittenStatements = new List<StatementSyntax>();

            foreach (var statement in node.Statements)
            {
                var statementScope = CanUseBlockState(statement) ? scope : null;
                rewrittenStatements.Add((StatementSyntax)VisitWithScope(statementScope, statement)!);
            }

            _currentScope = previousScope;

            if (scope.Used)
                rewrittenStatements.InsertRange(0, scope.BuildDeclarations());

            return node.WithStatements(List(rewrittenStatements));
        }

        public override SyntaxNode? VisitPrefixUnaryExpression(PrefixUnaryExpressionSyntax node)
        {
            if (!node.IsKind(SyntaxKind.UnaryMinusExpression) ||
                node.Operand is not LiteralExpressionSyntax operand ||
                !operand.IsKind(SyntaxKind.NumericLiteralExpression))
            {
                return base.VisitPrefixUnaryExpression(node);
            }

            return TryRewriteNumeric(node) ?? base.VisitPrefixUnaryExpression(node);
        }

        public override SyntaxNode? VisitLiteralExpression(LiteralExpressionSyntax node)
        {
            if (node.Parent is PrefixUnaryExpressionSyntax prefix &&
                prefix.IsKind(SyntaxKind.UnaryMinusExpression) &&
                prefix.Operand == node)
            {
                return node;
            }

            return TryRewriteNumeric(node) ?? base.VisitLiteralExpression(node);
        }

        public override SyntaxNode? VisitInterpolation(InterpolationSyntax node)
        {
            var visited = (InterpolationSyntax)base.VisitInterpolation(node)!;

            // An encoded literal is a helper call that starts with `global::`. Inside
            // an interpolation hole the first unparenthesized ':' begins the format
            // specifier, so `{count + global::Helper._s(1)}` would parse as the
            // expression `count + global` with format `:Helper...` (CS0103).
            // Parenthesizing a rewritten hole keeps the ':' out of that position.
            if (!ReferenceEquals(visited.Expression, node.Expression)
                && visited.Expression is not ParenthesizedExpressionSyntax)
            {
                return visited.WithExpression(ParenthesizedExpression(visited.Expression));
            }

            return visited;
        }

        public override SyntaxNode? VisitParenthesizedLambdaExpression(ParenthesizedLambdaExpressionSyntax node)
        {
            return VisitWithStateSuppressed(() => base.VisitParenthesizedLambdaExpression(node));
        }

        public override SyntaxNode? VisitSimpleLambdaExpression(SimpleLambdaExpressionSyntax node)
        {
            return VisitWithStateSuppressed(() => base.VisitSimpleLambdaExpression(node));
        }

        public override SyntaxNode? VisitAnonymousMethodExpression(AnonymousMethodExpressionSyntax node)
        {
            return VisitWithStateSuppressed(() => base.VisitAnonymousMethodExpression(node));
        }

        public override SyntaxNode? VisitLocalFunctionStatement(LocalFunctionStatementSyntax node)
        {
            return VisitWithStateSuppressed(() => base.VisitLocalFunctionStatement(node));
        }

        private ExpressionSyntax? TryRewriteNumeric(ExpressionSyntax node)
        {
            if (ConstantEncodingFilter.ShouldSkip(node, _model, _options.MinAbsValue))
                return null;

            if (_targetPolicy != null
                && (_documentId == null
                    || !_targetPolicy.IsSelected(
                        _documentId,
                        node,
                        _model,
                        "const-encode",
                        enabledByDefault: true)))
            {
                return null;
            }

            EligibleCount++;

            if (!RNG.Roll(_options.EncodeProbability))
                return null;

            // Block state is a rolling key shared by every stateful helper call in the
            // block, so it is only usable where this literal is proven to be evaluated
            // exactly once per statement. Everywhere else fall back to a stateless slot.
            var previousScope = _currentScope;
            if (_currentScope != null && !EvaluationOrder.RunsOncePerStatement(node, _model))
                _currentScope = null;

            ExpressionSyntax? encoded;
            try
            {
                encoded = TryBuildEncodedExpression(node);
            }
            finally
            {
                _currentScope = previousScope;
            }

            if (encoded == null)
                return null;

            EncodedCount++;
            return encoded
                .WithLeadingTrivia(node.GetLeadingTrivia())
                .WithTrailingTrivia(node.GetTrailingTrivia());
        }

        private ExpressionSyntax? TryBuildEncodedExpression(ExpressionSyntax node)
        {
            var constant = _model.GetConstantValue(node);
            if (!constant.HasValue)
                return null;

            var typeInfo = _model.GetTypeInfo(node);
            var targetType = typeInfo.ConvertedType ?? typeInfo.Type;

            return targetType?.SpecialType switch
            {
                SpecialType.System_Byte => CastUnchecked("byte", BuildEncodedInt(Convert.ToInt32(constant.Value))),
                SpecialType.System_SByte => CastUnchecked("sbyte", BuildEncodedInt(Convert.ToInt32(constant.Value))),
                SpecialType.System_Int16 => CastUnchecked("short", BuildEncodedInt(Convert.ToInt32(constant.Value))),
                SpecialType.System_UInt16 => CastUnchecked("ushort", BuildEncodedInt(Convert.ToInt32(constant.Value))),
                SpecialType.System_Int32 => BuildEncodedInt(Convert.ToInt32(constant.Value)),
                SpecialType.System_UInt32 => CastUnchecked("uint", BuildEncodedInt(unchecked((int)Convert.ToUInt32(constant.Value)))),
                SpecialType.System_Int64 => BuildEncodedInt64(Convert.ToInt64(constant.Value)),
                SpecialType.System_UInt64 => BuildEncodedUInt64(Convert.ToUInt64(constant.Value)),
                SpecialType.System_Single => BuildEncodedSingle(Convert.ToSingle(constant.Value)),
                SpecialType.System_Double => BuildEncodedDouble(Convert.ToDouble(constant.Value)),
                SpecialType.System_Decimal => BuildEncodedDecimal(Convert.ToDecimal(constant.Value)),
                _ => null,
            };
        }

        private ExpressionSyntax BuildEncodedInt(int target)
        {
            if (_options.Profile != ConstantEncodingProfile.Mba && _helperRegistry != null)
            {
                var scope = _options.Profile == ConstantEncodingProfile.Stateful
                    ? _currentScope
                    : null;
                return _helperRegistry.BuildInt32Expression(target, scope, _options);
            }

            return BuildLegacyMbaInt(target);
        }

        private ExpressionSyntax BuildLegacyMbaInt(int target)
        {
            var coefficients = MBAGenerator.GenerateConstantCoefficients(
                target, _options.MinBases, _options.MaxBases);

            const string xName = "__rox_mx";
            const string yName = "__rox_my";
            var xExpr = IdentifierName(xName);
            var yExpr = IdentifierName(yName);
            var mba = MBAGenerator.BuildExpression(coefficients, xExpr, yExpr);

            return UncheckedExpression(ParseExpression(
                "((global::System.Func<int>)(() => { int " + xName + " = "
                + BuildRuntimeSeedExpression() + "; int " + yName + " = "
                + BuildRuntimeSeedExpression() + "; return " + mba + "; }))()"));
        }

        private string BuildRuntimeSeedExpression()
        {
            return _helperRegistry?.BuildSeedExpression()
                ?? PredicateGenerator.RandomRuntimeSeed();
        }

        private ExpressionSyntax BuildEncodedInt64(long target)
        {
            var bits = unchecked((ulong)target);
            var asUlong = BuildEncodedUInt64(bits);
            return ParseExpression($"unchecked((long)({asUlong}))");
        }

        private ExpressionSyntax BuildEncodedUInt64(ulong target)
        {
            var low = BuildEncodedInt(unchecked((int)(target & 0xffffffffUL)));
            var high = BuildEncodedInt(unchecked((int)((target >> 32) & 0xffffffffUL)));
            return ParseExpression(
                $"unchecked(((ulong)(uint)({low})) | (((ulong)(uint)({high})) << 32))");
        }

        private ExpressionSyntax BuildEncodedSingle(float target)
        {
            var bits = BitConverter.ToInt32(BitConverter.GetBytes(target), 0);
            var encodedBits = BuildEncodedInt(bits);
            return ParseExpression(
                $"global::System.BitConverter.ToSingle(global::System.BitConverter.GetBytes({encodedBits}), 0)");
        }

        private ExpressionSyntax BuildEncodedDouble(double target)
        {
            var bits = unchecked((ulong)BitConverter.DoubleToInt64Bits(target));
            var encodedBits = BuildEncodedInt64(unchecked((long)bits));
            return ParseExpression(
                $"global::System.BitConverter.ToDouble(global::System.BitConverter.GetBytes({encodedBits}), 0)");
        }

        private ExpressionSyntax BuildEncodedDecimal(decimal target)
        {
            var bits = decimal.GetBits(target);
            var encoded = new[]
            {
                BuildEncodedInt(bits[0]),
                BuildEncodedInt(bits[1]),
                BuildEncodedInt(bits[2]),
                BuildEncodedInt(bits[3])
            };

            return ParseExpression(
                $"new decimal(new int[] {{ {encoded[0]}, {encoded[1]}, {encoded[2]}, {encoded[3]} }})");
        }

        private static ExpressionSyntax CastUnchecked(string typeName, ExpressionSyntax expression)
        {
            return UncheckedExpression(CastExpression(
                ParseTypeName(typeName),
                ParenthesizedExpression(expression)));
        }

        private static ExpressionSyntax UncheckedExpression(ExpressionSyntax expression)
        {
            return CheckedExpression(
                SyntaxKind.UncheckedExpression,
                ParenthesizedExpression(expression));
        }

        private SyntaxNode? VisitWithScope(ConstantRewriteScope? scope, SyntaxNode node)
        {
            var previousScope = _currentScope;
            _currentScope = scope;
            var result = Visit(node);
            _currentScope = previousScope;
            return result;
        }

        private SyntaxNode? VisitWithStateSuppressed(Func<SyntaxNode?> visit, bool suppressNestedBlocks = true)
        {
            if (suppressNestedBlocks)
                _stateSuppressionDepth++;
            var previousScope = _currentScope;
            _currentScope = null;

            try
            {
                return visit();
            }
            finally
            {
                _currentScope = previousScope;
                if (suppressNestedBlocks)
                    _stateSuppressionDepth--;
            }
        }

        private static bool CanUseBlockState(StatementSyntax statement)
        {
            if (statement.DescendantNodes().OfType<AnonymousFunctionExpressionSyntax>().Any())
                return false;

            if (statement.DescendantNodes().OfType<LocalFunctionStatementSyntax>().Any())
                return false;

            return statement is LocalDeclarationStatementSyntax
                or ExpressionStatementSyntax
                or ReturnStatementSyntax
                or ThrowStatementSyntax;
        }
    }
}
