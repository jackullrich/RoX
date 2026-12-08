using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.Linq;

using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace RoX.ControlFlow
{
    /// <summary>
    /// Generates Mixed Boolean-Arithmetic (MBA) expressions that provably
    /// evaluate to 0 for all 32-bit integer inputs. Used to build opaque
    /// predicates resistant to constant-folding and pattern-matching.
    ///
    /// Theory: 16 boolean functions of two single-bit variables form a basis.
    /// A coefficient vector c[0..15] is a valid identity when
    /// sum(c[i] * f_i(x,y)) == 0 for all int x, y, which holds iff
    /// for each truth-table row r: sum(c[i] * T(r,i)) == 0.
    /// Bitwise independence of boolean functions ensures single-bit
    /// correctness extends to 32-bit integers.
    /// </summary>
    public static class MBAGenerator
    {
        // ─────────────────────────────────────────────────────────────
        //  Truth Table
        // ─────────────────────────────────────────────────────────────
        //
        //  Index i encodes truth table of the i-th boolean function:
        //    bit3 = f_i(0,0)  bit2 = f_i(0,1)  bit1 = f_i(1,0)  bit0 = f_i(1,1)
        //
        //  Row mapping: 0→(0,0)  1→(0,1)  2→(1,0)  3→(1,1)
        //
        //  Func  Expression
        //  ────  ──────────────
        //   0    0 (constant)
        //   1    x & y
        //   2    x & ~y
        //   3    x
        //   4    ~x & y
        //   5    y
        //   6    x ^ y
        //   7    x | y
        //   8    ~(x | y)
        //   9    ~(x ^ y)
        //  10    ~y
        //  11    x | ~y
        //  12    ~x
        //  13    ~x | y
        //  14    ~(x & y)
        //  15    -1 (all ones)

        private static int T(int row, int func) => (func >> (3 - row)) & 1;

        private static bool VerifyIdentity(int[] c)
        {
            if (c.Length != 16) return false;
            for (int row = 0; row < 4; row++)
            {
                long sum = 0;
                for (int i = 0; i < 16; i++)
                    sum += (long)c[i] * T(row, i);
                if (sum != 0) return false;
            }
            return true;
        }

        // ─────────────────────────────────────────────────────────────
        //  Base Identities (verified in static constructor)
        // ─────────────────────────────────────────────────────────────
        //
        //  Indices: 0=Zero  1=AND  2=x&~y  3=x  4=~x&y  5=y
        //           6=XOR   7=OR   8=NOR   9=XNOR  10=~y  11=x|~y
        //           12=~x  13=~x|y  14=NAND  15=AllOnes(-1)

        private static readonly int[][] BaseIdentities =
        {
            //                              0   1   2   3   4   5   6   7   8   9  10  11  12  13  14  15
            new[] {                         0, -2,  0,  1,  0,  1, -1,  0,  0,  0,  0,  0,  0,  0,  0,  0 }, //  x + y - (x^y) - 2(x&y)
            new[] {                         0, -1,  0,  1,  0,  1,  0, -1,  0,  0,  0,  0,  0,  0,  0,  0 }, //  x + y - (x|y) - (x&y)
            new[] {                         0,  1,  0,  0,  0,  0,  1, -1,  0,  0,  0,  0,  0,  0,  0,  0 }, //  (x&y) + (x^y) - (x|y)
            new[] {                         0, -1, -1,  1,  0,  0,  0,  0,  0,  0,  0,  0,  0,  0,  0,  0 }, //  x - (x&y) - (x&~y)
            new[] {                         0, -1,  0,  0, -1,  1,  0,  0,  0,  0,  0,  0,  0,  0,  0,  0 }, //  y - (x&y) - (~x&y)
            new[] {                         0, -1,  0,  0,  0,  0, -1,  1,  0,  0,  0,  0,  0,  0,  0,  0 }, //  (x|y) - (x&y) - (x^y)
            new[] {                         0,  0,  0,  0,  0,  0,  0,  1,  1,  0,  0,  0,  0,  0,  0, -1 }, //  (x|y) + ~(x|y) + 1
            new[] {                         0,  1,  0,  0,  0,  0,  0,  0,  0,  0,  0,  0,  0,  0,  1, -1 }, //  (x&y) + ~(x&y) + 1
            new[] {                         0,  0,  0,  1,  0,  0,  0,  0,  0,  0,  0,  0,  1,  0,  0, -1 }, //  x + ~x + 1
            new[] {                         0,  0,  0,  0,  0,  1,  0,  0,  0,  0,  1,  0,  0,  0,  0, -1 }, //  y + ~y + 1
            new[] {                         0,  0,  0,  0,  0,  0,  1,  0,  0,  1,  0,  0,  0,  0,  0, -1 }, //  (x^y) + ~(x^y) + 1
            new[] {                         0,  0,  1,  0,  1,  0, -1,  0,  0,  0,  0,  0,  0,  0,  0,  0 }, //  (x&~y) + (~x&y) - (x^y)
            new[] {                         0,  0,  0,  0,  0,  0,  0,  0, -1,  0,  1,  0,  1,  0, -1,  0 }, //  ~x + ~y - ~(x|y) - ~(x&y)
            new[] {                         0,  0, -1,  0,  0,  0,  0,  0,  0, -1,  0,  1,  0,  0,  0,  0 }, //  (x|~y) - (x&~y) - ~(x^y)
            new[] {                         0,  0,  0,  0, -1,  0,  0,  0,  0, -1,  0,  0,  0,  1,  0,  0 }, //  (~x|y) - (~x&y) - ~(x^y)
        };

        static MBAGenerator()
        {
            for (int b = 0; b < BaseIdentities.Length; b++)
            {
                if (!VerifyIdentity(BaseIdentities[b]))
                    throw new InvalidOperationException(
                        $"MBA base identity {b} failed truth-table verification");
            }
        }

        // ─────────────────────────────────────────────────────────────
        //  Coefficient Generation
        // ─────────────────────────────────────────────────────────────

        /// <summary>
        /// Compose a random MBA identity by linearly combining base identities.
        /// Returns c[0..15] where sum(c[i]*f_i(x,y)) == 0 for all int x, y.
        /// Guarantees at least <paramref name="minNonZero"/> non-zero terms.
        /// </summary>
        public static int[] GenerateCoefficients(
            int minBases = 4, int maxBases = 8, int minNonZero = 4)
        {
            for (int attempt = 0; attempt < 20; attempt++)
            {
                var merged = new int[16];
                int count = RNG.NextInt32(minBases, maxBases + 1);

                var indices = Enumerable.Range(0, BaseIdentities.Length).ToList();
                indices.Shuffle();

                for (int b = 0; b < count && b < indices.Count; b++)
                {
                    int scalar;
                    do { scalar = RNG.NextInt32(-20, 21); } while (scalar == 0);

                    var basis = BaseIdentities[indices[b]];
                    for (int i = 0; i < 16; i++)
                        merged[i] += scalar * basis[i];
                }

                // Require minimum non-zero terms in indices 1-15 (skip constant-0 func)
                int nz = 0;
                for (int i = 1; i < 16; i++)
                    if (merged[i] != 0) nz++;
                if (nz < minNonZero) continue;

                if (!VerifyIdentity(merged))
                    throw new InvalidOperationException(
                        "Composed MBA identity failed verification");

                return merged;
            }

            // Extremely unlikely fallback: single scaled base identity
            var fallback = (int[])BaseIdentities[
                RNG.NextInt32(BaseIdentities.Length)].Clone();
            int s = RNG.NextInt32(2, 11);
            for (int i = 0; i < 16; i++) fallback[i] *= s;
            return fallback;
        }

        // ─────────────────────────────────────────────────────────────
        //  Roslyn Expression Building
        // ─────────────────────────────────────────────────────────────

        private static ExpressionSyntax BoolFunc(
            int i, ExpressionSyntax x, ExpressionSyntax y)
        {
            return i switch
            {
                0  => Lit(0),
                1  => P(Bin(SyntaxKind.BitwiseAndExpression, x, y)),
                2  => P(Bin(SyntaxKind.BitwiseAndExpression, x, BNot(y))),
                3  => x,
                4  => P(Bin(SyntaxKind.BitwiseAndExpression, BNot(x), y)),
                5  => y,
                6  => P(Bin(SyntaxKind.ExclusiveOrExpression, x, y)),
                7  => P(Bin(SyntaxKind.BitwiseOrExpression, x, y)),
                8  => BNot(P(Bin(SyntaxKind.BitwiseOrExpression, x, y))),
                9  => BNot(P(Bin(SyntaxKind.ExclusiveOrExpression, x, y))),
                10 => BNot(y),
                11 => P(Bin(SyntaxKind.BitwiseOrExpression, x, BNot(y))),
                12 => BNot(x),
                13 => P(Bin(SyntaxKind.BitwiseOrExpression, BNot(x), y)),
                14 => BNot(P(Bin(SyntaxKind.BitwiseAndExpression, x, y))),
                15 => PrefixUnaryExpression(
                          SyntaxKind.UnaryMinusExpression, Lit(1)),
                _  => throw new ArgumentOutOfRangeException(nameof(i))
            };
        }

        // Terse helpers for syntax tree construction
        private static LiteralExpressionSyntax Lit(int v)
            => LiteralExpression(SyntaxKind.NumericLiteralExpression, Literal(v));

        private static ParenthesizedExpressionSyntax P(ExpressionSyntax e)
            => ParenthesizedExpression(e);

        private static PrefixUnaryExpressionSyntax BNot(ExpressionSyntax e)
            => PrefixUnaryExpression(SyntaxKind.BitwiseNotExpression, P(e));

        private static BinaryExpressionSyntax Bin(
            SyntaxKind op, ExpressionSyntax l, ExpressionSyntax r)
            => BinaryExpression(op, l, r);

        private static PrefixUnaryExpressionSyntax Neg(ExpressionSyntax e)
            => PrefixUnaryExpression(SyntaxKind.UnaryMinusExpression, P(e));

        private static ExpressionSyntax Coeff(int coeff)
        {
            if (coeff == int.MinValue)
                return ParseExpression("unchecked((int)0x80000000u)");

            return coeff < 0 ? Neg(Lit(-coeff)) : Lit(coeff);
        }

        /// <summary>
        /// Build coeff * f_i(x, y), preserving int.MinValue without Math.Abs overflow.
        /// </summary>
        private static ExpressionSyntax Term(
            int coeff, int funcIdx, ExpressionSyntax x, ExpressionSyntax y)
        {
            var f = BoolFunc(funcIdx, x, y);
            if (coeff == 1) return f;
            if (coeff == -1) return Neg(f);
            return P(Bin(SyntaxKind.MultiplyExpression, Coeff(coeff), P(f)));
        }

        /// <summary>
        /// Build the full MBA expression wrapped in unchecked(...).
        /// Evaluates to 0 for all int x, y.
        /// </summary>
        public static ExpressionSyntax BuildExpression(
            int[] c, ExpressionSyntax x, ExpressionSyntax y)
        {
            // Collect non-zero terms, skip index 0 (f_0 is constant zero)
            var terms = new List<(int coeff, int idx)>();
            for (int i = 1; i < 16; i++)
                if (c[i] != 0)
                    terms.Add((c[i], i));

            if (terms.Count == 0)
                return Lit(0);

            // Shuffle for structural variety
            terms.Shuffle();

            // First term — may be negated
            ExpressionSyntax expr;
            {
                var (coeff, idx) = terms[0];
                expr = Term(coeff, idx, x, y);
            }

            // Remaining terms — add or subtract
            for (int t = 1; t < terms.Count; t++)
            {
                var (coeff, idx) = terms[t];
                var term = Term(coeff, idx, x, y);
                expr = Bin(SyntaxKind.AddExpression, expr, term);
            }

            return CheckedExpression(SyntaxKind.UncheckedExpression, P(expr));
        }

        /// <summary>
        /// Generate a predicate expression that evaluates to the given boolean
        /// for all integer values of x and y.
        /// </summary>
        public static ExpressionSyntax GeneratePredicate(
            bool expectedValue,
            ExpressionSyntax x, ExpressionSyntax y,
            int minBases = 4, int maxBases = 8)
        {
            var coefficients = GenerateCoefficients(minBases, maxBases);
            var mba = BuildExpression(coefficients, x, y);

            // MBA identity always equals 0:
            //   (mba == 0) is always true
            //   (mba != 0) is always false
            return Bin(
                expectedValue
                    ? SyntaxKind.EqualsExpression
                    : SyntaxKind.NotEqualsExpression,
                mba,
                Lit(0));
        }

        // ─────────────────────────────────────────────────────────────
        //  Constant Encoding
        // ─────────────────────────────────────────────────────────────

        /// <summary>
        /// Evaluate sum(c[i] * f_i(x, y)) for actual 32-bit integer values.
        /// Used to verify constant-encoding coefficients where truth-table
        /// verification doesn't apply (f_15 is -1 in 32-bit but 1 in the
        /// single-bit truth table).
        /// </summary>
        private static int EvalMBA(int[] c, int x, int y)
        {
            int[] f =
            {
                0,            // 0:  constant 0
                x & y,        // 1:  x & y
                x & ~y,       // 2:  x & ~y
                x,            // 3:  x
                ~x & y,       // 4:  ~x & y
                y,            // 5:  y
                x ^ y,        // 6:  x ^ y
                x | y,        // 7:  x | y
                ~(x | y),     // 8:  ~(x | y)
                ~(x ^ y),     // 9:  ~(x ^ y)
                ~y,           // 10: ~y
                x | ~y,       // 11: x | ~y
                ~x,           // 12: ~x
                ~x | y,       // 13: ~x | y
                ~(x & y),     // 14: ~(x & y)
                -1            // 15: all ones
            };

            long sum = 0;
            for (int i = 0; i < 16; i++)
                sum += (long)c[i] * f[i];
            return (int)sum;
        }

        /// <summary>
        /// Verify that coefficients produce the given target constant
        /// for all int x, y by testing representative 32-bit value pairs.
        /// </summary>
        public static bool VerifyConstant(int[] c, int target)
        {
            if (c.Length != 16) return false;

            ReadOnlySpan<(int x, int y)> testPairs = stackalloc (int, int)[]
            {
                (0, 0),
                (-1, -1),
                (0, -1),
                (-1, 0),
                (0x55555555, unchecked((int)0xAAAAAAAA)),
                (0x12345678, unchecked((int)0x9ABCDEF0)),
                (1, 1),
                (int.MaxValue, int.MinValue),
            };

            foreach (var (x, y) in testPairs)
            {
                if (EvalMBA(c, x, y) != target)
                    return false;
            }
            return true;
        }

        /// <summary>
        /// Generate coefficients for an MBA expression that evaluates to
        /// <paramref name="target"/> for all int x, y.
        /// Works by generating a zero-identity then shifting c[15] by -target
        /// (f_15 = -1 for all inputs, so subtracting target adds target to result).
        /// </summary>
        public static int[] GenerateConstantCoefficients(
            int target, int minBases = 4, int maxBases = 8)
        {
            var c = GenerateCoefficients(minBases, maxBases);
            c[15] -= target;

            if (!VerifyConstant(c, target))
                throw new InvalidOperationException(
                    $"MBA constant encoding failed verification for target {target}");

            return c;
        }
    }
}
