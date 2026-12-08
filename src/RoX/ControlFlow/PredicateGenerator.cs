using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.Linq;

using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace RoX.ControlFlow
{
    public class PredicateGenerator
    {
        public enum MathOp
        {
            Abs,
            Ceiling,
            Sin,
            Cos,
            Tan,
            Sqrt
        }

        private static double EvalMathOp(MathOp op, double arg)
        {
            return op switch
            {
                MathOp.Abs => Math.Abs(arg),
                MathOp.Ceiling => Math.Ceiling(arg),
                MathOp.Sin => Math.Sin(arg),
                MathOp.Cos => Math.Cos(arg),
                MathOp.Tan => Math.Tan(arg),
                MathOp.Sqrt => Math.Sqrt(Math.Abs(arg)),
                _ => arg
            };
        }

        private static int ApplyBinOp(SyntaxKind op, int left, int right)
        {
            // Guard against divide-by-zero
            if (right == 0 && (op == SyntaxKind.DivideExpression || op == SyntaxKind.ModuloExpression))
                right = 1;

            return op switch
            {
                SyntaxKind.AddExpression => left + right,
                SyntaxKind.SubtractExpression => left - right,
                SyntaxKind.MultiplyExpression => left * right,
                SyntaxKind.DivideExpression => left / right,
                SyntaxKind.ModuloExpression => left % right,
                SyntaxKind.BitwiseAndExpression => left & right,
                SyntaxKind.BitwiseOrExpression => left | right,
                SyntaxKind.ExclusiveOrExpression => left ^ right,
                _ => left + right
            };
        }

        private static bool EvalComparison(SyntaxKind op, int left, int right)
        {
            return op switch
            {
                SyntaxKind.EqualsExpression => left == right,
                SyntaxKind.NotEqualsExpression => left != right,
                SyntaxKind.GreaterThanExpression => left > right,
                SyntaxKind.GreaterThanOrEqualExpression => left >= right,
                SyntaxKind.LessThanExpression => left < right,
                SyntaxKind.LessThanOrEqualExpression => left <= right,
                _ => false
            };
        }

        private static readonly SyntaxKind[] ComparisonOps =
        {
            SyntaxKind.EqualsExpression,
            SyntaxKind.NotEqualsExpression,
            SyntaxKind.GreaterThanExpression,
            SyntaxKind.GreaterThanOrEqualExpression,
            SyntaxKind.LessThanExpression,
            SyntaxKind.LessThanOrEqualExpression
        };

        private static SyntaxKind PickOperatorForResult(int comparand, int computed, bool want)
        {
            foreach (var op in ComparisonOps)
            {
                if (EvalComparison(op, comparand, computed) == want)
                    return op;
            }
            // Fallback: use == or != which are guaranteed to cover both cases
            return want ? SyntaxKind.EqualsExpression : SyntaxKind.NotEqualsExpression;
        }

        private static ExpressionSyntax MakeMathCallSyntax(MathOp op, double arg)
        {
            return ParseExpression($"System.Math.{Enum.GetName(typeof(MathOp), op)}({arg})");
        }

        private static ExpressionSyntax CastToInt(ExpressionSyntax expr)
        {
            return CastExpression(
                PredefinedType(Token(SyntaxKind.IntKeyword)),
                ParenthesizedExpression(expr));
        }

        public static SyntaxKind GetRandomBinaryOperator()
        {
            var x = RNG.NextInt32(6);
            return x switch
            {
                0 => SyntaxKind.AddExpression,
                1 => SyntaxKind.SubtractExpression,
                2 => SyntaxKind.MultiplyExpression,
                3 => SyntaxKind.BitwiseAndExpression,
                4 => SyntaxKind.BitwiseOrExpression,
                5 => SyntaxKind.ExclusiveOrExpression,
                _ => SyntaxKind.AddExpression
            };
        }

        public static ExpressionSyntax GeneratePredicateMath(bool expectedValue, int depth)
        {
            // Build a math expression tree while tracking the computed value directly
            var lhsOp = RNG.RandomEnumValue<MathOp>();
            double lhsArg = RNG.NextDouble();
            int computedValue = (int)EvalMathOp(lhsOp, lhsArg);

            var rhsOp = RNG.RandomEnumValue<MathOp>();
            double rhsArg = RNG.NextDouble();
            int rhsComputedValue = (int)EvalMathOp(rhsOp, rhsArg);

            var binOp = GetRandomBinaryOperator();

            // Guard against divide-by-zero in the actual generated code too
            if (rhsComputedValue == 0 && (binOp == SyntaxKind.DivideExpression || binOp == SyntaxKind.ModuloExpression))
            {
                rhsArg = RNG.NextDouble(0.1, 10.0);
                rhsComputedValue = (int)EvalMathOp(rhsOp, rhsArg);
                if (rhsComputedValue == 0) rhsComputedValue = 1;
            }

            computedValue = ApplyBinOp(binOp, computedValue, rhsComputedValue);

            // Build the Roslyn syntax tree
            ExpressionSyntax exprSyntax = BinaryExpression(
                binOp,
                CastToInt(MakeMathCallSyntax(lhsOp, lhsArg)),
                CastToInt(MakeMathCallSyntax(rhsOp, rhsArg)));

            // Add depth layers
            for (int i = 0; i < depth; i++)
            {
                var nOp = RNG.RandomEnumValue<MathOp>();
                double nArg = RNG.NextDouble();
                int nVal = (int)EvalMathOp(nOp, nArg);

                var nOp2 = RNG.RandomEnumValue<MathOp>();
                double nArg2 = RNG.NextDouble();
                int nVal2 = (int)EvalMathOp(nOp2, nArg2);

                var nBinOp = GetRandomBinaryOperator();

                if (nVal2 == 0 && (nBinOp == SyntaxKind.DivideExpression || nBinOp == SyntaxKind.ModuloExpression))
                {
                    nArg2 = RNG.NextDouble(0.1, 10.0);
                    nVal2 = (int)EvalMathOp(nOp2, nArg2);
                    if (nVal2 == 0) nVal2 = 1;
                }

                int depthResult = ApplyBinOp(nBinOp, nVal, nVal2);

                var outerBinOp = GetRandomBinaryOperator();

                if (computedValue == 0 && (outerBinOp == SyntaxKind.DivideExpression || outerBinOp == SyntaxKind.ModuloExpression))
                    outerBinOp = SyntaxKind.AddExpression;

                computedValue = ApplyBinOp(outerBinOp, depthResult, computedValue);

                var depthExpr = BinaryExpression(
                    nBinOp,
                    CastToInt(MakeMathCallSyntax(nOp, nArg)),
                    CastToInt(MakeMathCallSyntax(nOp2, nArg2)));

                exprSyntax = BinaryExpression(
                    outerBinOp,
                    depthExpr,
                    ParenthesizedExpression(exprSyntax));
            }

            // Pick a comparand and operator that produces the desired boolean result
            int comparand = RNG.NextInt32(-50, 100);
            var cmpOp = PickOperatorForResult(comparand, computedValue, expectedValue);

            // If PickOperatorForResult couldn't find a match (shouldn't happen, but safety),
            // adjust comparand so == works for true and != works for false
            if (EvalComparison(cmpOp, comparand, computedValue) != expectedValue)
            {
                comparand = computedValue;
                cmpOp = expectedValue ? SyntaxKind.EqualsExpression : SyntaxKind.NotEqualsExpression;
            }

            return BinaryExpression(
                cmpOp,
                LiteralExpression(SyntaxKind.NumericLiteralExpression, Literal(comparand)),
                ParenthesizedExpression(exprSyntax));
        }

        /// <summary>
        /// Legacy predicate generation (no runtime variables). Used by external
        /// callers and as fallback when MBA variables are not available.
        /// </summary>
        public static ExpressionSyntax GeneratePredicate(bool expectedValue, int depth)
        {
            return GeneratePredicateMath(expectedValue, depth);
        }

        /// <summary>
        /// Generate a predicate using MBA (80%) or legacy math (20%),
        /// with runtime variable expressions for MBA terms.
        /// </summary>
        public static ExpressionSyntax GeneratePredicate(
            bool expectedValue, int depth,
            ExpressionSyntax xVar, ExpressionSyntax yVar)
        {
            if (RNG.Roll(80))
                return MBAGenerator.GeneratePredicate(expectedValue, xVar, yVar);
            return GeneratePredicateMath(expectedValue, depth);
        }

        internal static readonly string[] RuntimeSeeds =
        {
            // Environment
            "global::System.Environment.TickCount",
            "global::System.Environment.TickCount.GetHashCode()",
            "global::System.GC.GetTotalMemory(false).GetHashCode()",
            "global::System.Environment.ProcessorCount",
            "global::System.Environment.CommandLine.GetHashCode()",
            "global::System.Environment.NewLine.GetHashCode()",
            "global::System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(global::System.DBNull.Value)",
            "global::System.Environment.Version.GetHashCode()",
            // Threading
            "global::System.Threading.Thread.CurrentThread.ManagedThreadId",
            "global::System.Threading.Thread.CurrentThread.GetHashCode()",
            // GC / runtime
            "global::System.GC.CollectionCount(0)",
            "global::System.GC.MaxGeneration.GetHashCode()",
            "global::System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(global::System.Type.EmptyTypes)",
            "global::System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(global::System.String.Empty)",
            // DateTime / timing
            "global::System.DateTime.UtcNow.Ticks.GetHashCode()",
            "global::System.DateTimeOffset.UtcNow.GetHashCode()",
            // Object identity hashes (vary per AppDomain / run)
            "global::System.AppDomain.CurrentDomain.GetHashCode()",
            "global::System.AppDomain.CurrentDomain.BaseDirectory.GetHashCode()",
            "global::System.Reflection.Assembly.GetExecutingAssembly().GetHashCode()",
            // NOTE: seeds must be cheap, non-throwing, and allocation-free because the
            // constant encoder inlines them many times per encoded value. Deliberately
            // excluded: Assembly.GetEntryAssembly() (null -> NRE in non-managed hosts),
            // Process.GetCurrentProcess().* (undisposed handle leak + PlatformNotSupported
            // for HandleCount/Threads on some OSes), and Environment.StackTrace (rebuilds
            // the whole stack trace on each evaluation).
            //
            // A seed must also leave the last P/Invoke error alone. Generated code can
            // run between a caller's P/Invoke and its Marshal.GetLastWin32Error(), and
            // on .NET these make a SetLastError P/Invoke of their own that resets the
            // saved error to 0: Environment.SystemDirectory, Environment.CurrentDirectory
            // and Environment.UserName on every read, DateTime.Now on a process's first
            // read. On Linux, Environment.WorkingSet, Environment.MachineName and
            // Environment.OSVersion do the same; the entries that replaced them keep
            // their positions, so a fixed seed still picks the same index.
            // RuntimeSeeds_DoNotChangeTheLastPInvokeError checks the list on the OS
            // the tests run on.
        };

        internal static string RandomRuntimeSeed()
        {
            return RuntimeSeeds[RNG.NextInt32(RuntimeSeeds.Length)];
        }

        public static SyntaxNode EncapsulateStatement(
            StatementSyntax statement, bool executeStatement,
            int complexity, int depth,
            Poly.ScopeContext? scopeContext = null)
        {
            // Generate unique runtime variable names
            string xName = "_" + RNG.NextString(6);
            string yName = "_" + RNG.NextString(6);
            int mixConst = RNG.NextInt32(100000, 2000000000);

            // Declare runtime variables — prevents constant-folding of MBA predicates.
            // Rotate through different runtime entropy sources so repeated
            // wrapping doesn't produce a recognizable pattern.
            var xDecl = ParseStatement(
                $"int {xName} = {RandomRuntimeSeed()};");
            var yDecl = ParseStatement(
                $"int {yName} = {xName} ^ {mixConst};");

            var xExpr = IdentifierName(xName);
            var yExpr = IdentifierName(yName);

            // The statement's outer trivia moves to the wrapping block (below), so it
            // is not repeated inside.
            var outerLeading = statement.GetLeadingTrivia();
            var outerTrailing = statement.GetTrailingTrivia();
            var inner = statement.WithoutLeadingTrivia().WithoutTrailingTrivia();

            // Build innermost if/else
            ExpressionSyntax predicate = GeneratePredicate(
                executeStatement, complexity, xExpr, yExpr);
            IfStatementSyntax result = IfStatement(
                predicate,
                Block(inner),
                Poly.PolyCodeGen.GetElseClause(RNG.NextInt32(1, 5), scopeContext));

            // Add nesting depth layers
            for (int i = 0; i < depth; i++)
            {
                bool flip = RNG.CoinFlip();
                ExpressionSyntax predicate_n = GeneratePredicate(
                    flip, complexity, xExpr, yExpr);

                if (flip)
                {
                    result = IfStatement(predicate_n, Block(result),
                        Poly.PolyCodeGen.GetElseClause(
                            RNG.NextInt32(1, complexity + 1), scopeContext));
                }
                else
                {
                    result = IfStatement(predicate_n,
                        Poly.PolyCodeGen.GetBlock(
                            RNG.NextInt32(1, complexity + 1), scopeContext),
                        ElseClause(Block(result)));
                }
            }

            // Wrap in block to scope the variable declarations. The block takes the
            // statement's own outer trivia: a directive that begins the next line sits in
            // the next token's leading trivia and needs the line break this statement's
            // trailing trivia ended with ("}#pragma" does not compile).
            return Block(xDecl, yDecl, result)
                .NormalizeWhitespace()
                .WithLeadingTrivia(outerLeading)
                .WithTrailingTrivia(outerTrailing);
        }
    }
}
