using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Linq;

namespace RoX.ConstantEncoding
{
    public static class ConstantEncodingFilter
    {
        public static bool ShouldSkip(ExpressionSyntax node, SemanticModel model, int minAbsValue)
        {
            if (!IsNumericLiteralExpression(node))
                return true;

            var constant = model.GetConstantValue(node);
            if (!constant.HasValue || !IsSupportedNumericValue(constant.Value))
                return true;

            if (IsBelowMinimumMagnitude(constant.Value, minAbsValue))
                return true;

            // Switch case labels must remain compile-time constants.
            if (node.Ancestors().OfType<CaseSwitchLabelSyntax>().Any())
                return true;

            if (node.Ancestors().OfType<CasePatternSwitchLabelSyntax>().Any())
                return true;

            // Every expression nested in a pattern is a compile-time constant: constant
            // patterns (`is 2 + 3`, `is (40)`), relational patterns (`is < 1 or > 31`),
            // and the same forms inside property, positional, and list patterns.
            // Patterns cannot contain lambdas or statements, so any pattern ancestor
            // means the literal is part of such a constant.
            if (node.Ancestors().OfType<PatternSyntax>().Any())
                return true;

            // `$"{value,-20}"`: the alignment must be a constant expression.
            if (node.Ancestors().OfType<InterpolationAlignmentClauseSyntax>().Any())
                return true;

            if (node.Ancestors().OfType<AttributeArgumentSyntax>().Any())
                return true;

            // Default parameter values — must be compile-time constants. Walk ancestors
            // so the literal is caught even inside a larger constant expression, e.g.
            // `int timeoutMs = 30 * 1000`.
            if (node.Ancestors().OfType<ParameterSyntax>().Any())
                return true;

            if (node.Ancestors().OfType<FieldDeclarationSyntax>().Any(f =>
                f.Modifiers.Any(SyntaxKind.ConstKeyword)))
                return true;

            if (node.Ancestors().OfType<LocalDeclarationStatementSyntax>().Any(l =>
                l.Modifiers.Any(SyntaxKind.ConstKeyword)))
                return true;

            if (node.Ancestors().OfType<EnumMemberDeclarationSyntax>().Any())
                return true;

            if (node.Ancestors().OfType<ArrayRankSpecifierSyntax>().Any(rank =>
                rank.Sizes.Any(size => size.Span.Contains(node.Span)) &&
                rank.Ancestors().OfType<ArrayCreationExpressionSyntax>().Any(array => array.Initializer != null)))
                return true;

            if (node.Ancestors().OfType<ArrayRankSpecifierSyntax>().Any(rank =>
                rank.Sizes.Any(size => size.Span.Contains(node.Span)) &&
                rank.Ancestors().OfType<StackAllocArrayCreationExpressionSyntax>().Any(array => array.Initializer != null)))
                return true;

            if (node.Parent is BracketedArgumentListSyntax bal &&
                bal.Parent is VariableDeclaratorSyntax vd &&
                vd.Parent is VariableDeclarationSyntax vds &&
                vds.Parent is FieldDeclarationSyntax fds &&
                fds.Modifiers.Any(SyntaxKind.FixedKeyword))
                return true;

            if (node.Parent is GotoStatementSyntax gs &&
                gs.CaseOrDefaultKeyword.IsKind(SyntaxKind.CaseKeyword))
                return true;

            return false;
        }

        private static bool IsNumericLiteralExpression(ExpressionSyntax node)
        {
            if (node is LiteralExpressionSyntax literal)
                return literal.IsKind(SyntaxKind.NumericLiteralExpression);

            return node is PrefixUnaryExpressionSyntax prefix
                && prefix.IsKind(SyntaxKind.UnaryMinusExpression)
                && prefix.Operand is LiteralExpressionSyntax operand
                && operand.IsKind(SyntaxKind.NumericLiteralExpression);
        }

        private static bool IsSupportedNumericValue(object? value)
        {
            return value is byte or sbyte or short or ushort or int or uint
                or long or ulong or float or double or decimal;
        }

        private static bool IsBelowMinimumMagnitude(object? value, int minAbsValue)
        {
            return value switch
            {
                byte v => v < minAbsValue,
                sbyte v => Math.Abs((int)v) < minAbsValue,
                short v => Math.Abs((int)v) < minAbsValue,
                ushort v => v < minAbsValue,
                int v => Math.Abs((long)v) < minAbsValue,
                uint v => v < minAbsValue,
                long v => AbsAsDecimal(v) < minAbsValue,
                ulong v => v < (ulong)minAbsValue,
                float v => float.IsFinite(v) && Math.Abs(v) < minAbsValue,
                double v => double.IsFinite(v) && Math.Abs(v) < minAbsValue,
                decimal v => Math.Abs(v) < minAbsValue,
                _ => true,
            };
        }

        private static decimal AbsAsDecimal(long value)
        {
            return value == long.MinValue
                ? (decimal)long.MaxValue + 1m
                : Math.Abs(value);
        }
    }
}
