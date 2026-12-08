using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace RoX
{
    /// <summary>
    /// Evaluation-order facts shared by the passes that thread a rolling key through
    /// consecutive helper calls (state-bound string wrappers, stateful constants).
    /// Those helpers are only correct when every call runs exactly once, in source
    /// order, each time the enclosing statement runs: a skipped or repeated call
    /// leaves the key out of step and every later value decodes to garbage.
    /// </summary>
    internal static class EvaluationOrder
    {
        /// <summary>
        /// True when <paramref name="node"/> is proven to be evaluated exactly once
        /// whenever its enclosing statement runs. Returns false for anything that may
        /// be skipped (<c>?:</c> branches, the right side of <c>&amp;&amp;</c>,
        /// <c>||</c>, <c>??</c> and <c>??=</c>, <c>?.</c> continuations, switch
        /// expression arms), deferred or repeated (lambdas, local functions, query
        /// clauses), or removed by the compiler (calls to conditional methods and
        /// unimplemented partial methods, holes of custom interpolated string
        /// handlers), and for calls that cannot be resolved.
        /// </summary>
        public static bool RunsOncePerStatement(SyntaxNode node, SemanticModel? model)
        {
            var child = node;
            for (var parent = node.Parent; parent != null; child = parent, parent = parent.Parent)
            {
                switch (parent)
                {
                    case AnonymousFunctionExpressionSyntax:
                    case LocalFunctionStatementSyntax:
                    case QueryExpressionSyntax:
                    case SwitchExpressionArmSyntax:
                        return false;

                    case ConditionalExpressionSyntax conditional
                        when child != conditional.Condition:
                        return false;

                    case BinaryExpressionSyntax binary
                        when child == binary.Right
                            && (binary.IsKind(SyntaxKind.LogicalAndExpression)
                                || binary.IsKind(SyntaxKind.LogicalOrExpression)
                                || binary.IsKind(SyntaxKind.CoalesceExpression)):
                        return false;

                    case AssignmentExpressionSyntax assignment
                        when child == assignment.Right
                            && assignment.IsKind(SyntaxKind.CoalesceAssignmentExpression):
                        return false;

                    case ConditionalAccessExpressionSyntax conditionalAccess
                        when child == conditionalAccess.WhenNotNull:
                        return false;

                    case InvocationExpressionSyntax invocation
                        when !IsAlwaysEmitted(invocation, model):
                        return false;

                    case InterpolatedStringExpressionSyntax interpolated
                        when !IsBuiltAsString(interpolated, model):
                        return false;

                    case StatementSyntax:
                    case MemberDeclarationSyntax:
                        return true;
                }
            }

            return true;
        }

        /// <summary>
        /// False when the compiler may drop the call together with its receiver and
        /// arguments: <c>[Conditional]</c> methods and partial methods without an
        /// implementing declaration. Whether the condition symbol is defined is a
        /// property of the build that compiles the output, so any conditional method
        /// counts. Unresolved calls (including <c>nameof</c> and dynamic dispatch)
        /// are not proven either way and are reported as possibly dropped.
        /// </summary>
        private static bool IsAlwaysEmitted(InvocationExpressionSyntax invocation, SemanticModel? model)
        {
            if (model?.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method)
                return false;

            if (method.IsConditional)
                return false;

            var definition = method.OriginalDefinition;
            if (definition.IsPartialDefinition && definition.PartialImplementationPart == null)
                return false;

            return true;
        }

        /// <summary>
        /// True when the interpolated string is built as a plain <c>string</c>, which
        /// evaluates every hole. A custom interpolated string handler can decline to
        /// evaluate the holes at all.
        /// </summary>
        private static bool IsBuiltAsString(InterpolatedStringExpressionSyntax interpolated, SemanticModel? model)
        {
            return model?.GetTypeInfo(interpolated).ConvertedType?.SpecialType == SpecialType.System_String;
        }
    }
}
