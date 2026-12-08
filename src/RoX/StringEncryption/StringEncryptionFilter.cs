using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Linq;

namespace RoX.StringEncryption
{
    public static class StringEncryptionFilter
    {
        public static bool ShouldSkip(LiteralExpressionSyntax node)
        {
            if (!node.IsKind(SyntaxKind.StringLiteralExpression)
                && !node.IsKind(SyntaxKind.CharacterLiteralExpression))
            {
                return true;
            }

            if (node.IsKind(SyntaxKind.StringLiteralExpression)
                && string.IsNullOrEmpty(node.Token.ValueText))
            {
                return true;
            }

            return IsInCompileTimeConstantContext(node);
        }

        public static bool ShouldSkip(InterpolatedStringExpressionSyntax node)
        {
            // No text content at all — nothing to encrypt
            if (!node.Contents.OfType<InterpolatedStringTextSyntax>().Any())
                return true;

            return IsInCompileTimeConstantContext(node);
        }

        /// <summary>
        /// True when the node sits somewhere a compile-time constant is required, so
        /// replacing it with a decrypt() call (or string.Format) would not compile.
        /// Covers: const declarations, attribute arguments, switch case labels, every
        /// kind of pattern, enum member values, interpolation alignments,
        /// <c>goto case</c> targets, and default parameter values.
        ///
        /// Ancestors are walked (rather than only the immediate parent) so the node
        /// is caught even when nested inside a larger constant expression — e.g.
        /// <c>case "a" + Suffix:</c>, <c>goto case "x";</c>, or
        /// <c>void M(string s = Prefix + "x")</c>. Const declarations are preserved
        /// because changing them to runtime values can invalidate references in other
        /// documents, projects, or downstream consumers.
        /// </summary>
        private static bool IsInCompileTimeConstantContext(SyntaxNode node)
        {
            foreach (var ancestor in node.Ancestors())
            {
                switch (ancestor)
                {
                    case AttributeSyntax:
                    case CaseSwitchLabelSyntax:
                    // Every expression nested in a pattern is a constant: constant
                    // patterns, relational patterns (`c is >= 'a' and <= 'z'`), and
                    // the same forms inside property, positional, and list patterns.
                    case PatternSyntax:
                    case EnumMemberDeclarationSyntax: // `Plus = '+'`
                    case InterpolationAlignmentClauseSyntax:
                    case ParameterSyntax: // default value or parameter attribute
                        return true;

                    case FieldDeclarationSyntax field
                        when field.Modifiers.Any(SyntaxKind.ConstKeyword):
                        return true;

                    case LocalDeclarationStatementSyntax local
                        when local.Modifiers.Any(SyntaxKind.ConstKeyword):
                        return true;

                    case GotoStatementSyntax gotoStatement
                        when gotoStatement.IsKind(SyntaxKind.GotoCaseStatement):
                        return true;
                }
            }

            return false;
        }
    }
}
