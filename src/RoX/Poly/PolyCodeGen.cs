using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.Linq;

using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace RoX.Poly
{
    public static class PolyCodeGen
    {
        private static readonly string[] JunkMathFunctions = { "Abs", "Sin", "Cos", "Tan", "Sqrt", "Ceiling" };

        private static string DeadName() => "_" + RNG.NextString(6);

        private static T Pick<T>(IEnumerable<T> items)
        {
            var list = items as IList<T> ?? items.ToList();
            return list[RNG.NextInt32(list.Count)];
        }

        #region Original random-junk strategies

        private static StatementSyntax GetMathCallStatement()
        {
            var func = JunkMathFunctions[RNG.NextInt32(JunkMathFunctions.Length)];
            var arg = RNG.NextDouble();
            return ExpressionStatement(ParseExpression($"System.Math.{func}({arg})"));
        }

        private static StatementSyntax[] GetDeadVariableStatements()
        {
            var name = DeadName();
            int val1 = RNG.NextInt32(1, 10000);
            int val2 = RNG.NextInt32(1, 100);

            var decl = ParseStatement($"int {name} = {val1} ^ {val2};");
            var assign = ParseStatement($"{name} = {name} + {RNG.NextInt32(1, 50)};");
            return new[] { decl, assign };
        }

        private static StatementSyntax GetDeadIfStatement()
        {
            int x = RNG.NextInt32(1, 10000);
            var func = JunkMathFunctions[RNG.NextInt32(JunkMathFunctions.Length)];
            var arg = RNG.NextDouble();
            // (x ^ x) != 0 is always false, so the body never executes
            return ParseStatement($"if (({x} ^ {x}) != 0) {{ System.Math.{func}({arg}); }}");
        }

        private static StatementSyntax GetDeadForLoop()
        {
            var varName = DeadName();
            var func = JunkMathFunctions[RNG.NextInt32(JunkMathFunctions.Length)];
            var arg = RNG.NextDouble();
            // Loop bound is 0, so body never executes
            return ParseStatement($"for (int {varName} = 0; {varName} < 0; {varName}++) {{ System.Math.{func}({arg}); }}");
        }

        private static StatementSyntax GetDeadTryCatch()
        {
            var func = JunkMathFunctions[RNG.NextInt32(JunkMathFunctions.Length)];
            var arg = RNG.NextDouble();
            return ParseStatement($"try {{ System.Math.{func}({arg}); }} catch (System.Exception) {{ }}");
        }

        private static StatementSyntax GetRandomJunkStatement()
        {
            int strategy = RNG.NextInt32(5);
            return strategy switch
            {
                0 => GetMathCallStatement(),
                1 => GetDeadIfStatement(),
                2 => GetDeadForLoop(),
                3 => GetDeadTryCatch(),
                _ => GetMathCallStatement()
            };
        }

        #endregion

        #region Context-aware strategies

        // Strategy 1: Variable shadow — declare a dead local initialized from a real variable
        private static StatementSyntax[] VariableShadow(ScopeVariable v)
        {
            var dn = DeadName();
            var decl = ParseStatement($"int {dn} = {v.Name}.GetHashCode();");
            var assign = ParseStatement($"{dn} = {dn} ^ {RNG.NextInt32(1, 2000000000)};");
            return new[] { decl, assign };
        }

        // Strategy 2: Null check block — if (refVar != null) { dead read }
        private static StatementSyntax NullCheckBlock(ScopeVariable v)
        {
            var dn = DeadName();
            return ParseStatement(
                $"if ({v.Name} != null) {{ int {dn} = {v.Name}.GetHashCode(); }}");
        }

        // Strategy 3: Numeric computation — arithmetic on an integer local
        private static StatementSyntax[] NumericComputation(ScopeVariable v)
        {
            var dn = DeadName();
            int xorVal = RNG.NextInt32(1, 2000000000);
            var decl = ParseStatement($"int {dn} = (int)({v.Name} ^ {xorVal});");
            var assign = ParseStatement(
                $"{dn} = (int)global::System.Math.Abs({dn});");
            return new[] { decl, assign };
        }

        // Strategy 4: String length check
        private static StatementSyntax StringLengthCheck(ScopeVariable v)
        {
            var dn = DeadName();
            return ParseStatement(
                $"if ({v.Name} != null) {{ int {dn} = {v.Name}.Length; }}");
        }

        // Strategy 5: Array length check
        private static StatementSyntax ArrayLengthCheck(ScopeVariable v)
        {
            var dn = DeadName();
            return ParseStatement(
                $"if ({v.Name} != null && {v.Name}.Length > 0) {{ int {dn} = {v.Name}.Length; }}");
        }

        // Strategy 6: Member access — read a field/property of the containing type
        private static StatementSyntax MemberAccess(ScopeMember m, bool isStatic)
        {
            var dn = DeadName();
            string accessor = isStatic || m.IsStatic ? m.Name : $"this.{m.Name}";

            if (m.IsValueType)
                return ParseStatement($"int {dn} = {accessor}.GetHashCode();");

            return ParseStatement(
                $"int {dn} = {accessor} != null ? {accessor}.GetHashCode() : 0;");
        }

        // Strategy 7: Dead for loop using scope variable — always 0 iterations
        private static StatementSyntax DeadForWithScope(ScopeVariable intVar)
        {
            var iterName = DeadName();
            var func = JunkMathFunctions[RNG.NextInt32(JunkMathFunctions.Length)];
            var arg = RNG.NextDouble();
            // (intVar & 0) is always 0, loop never executes
            return ParseStatement(
                $"for (int {iterName} = 0; {iterName} < (int)({intVar.Name} & 0); {iterName}++) " +
                $"{{ global::System.Math.{func}({arg}); }}");
        }

        // Strategy 8: Dead if using scope variable — always false
        private static StatementSyntax DeadIfWithScope(ScopeVariable v)
        {
            var dn = DeadName();
            // (x.GetHashCode() ^ x.GetHashCode()) is always 0 → != 0 is always false
            return ParseStatement(
                $"if (({v.Name}.GetHashCode() ^ {v.Name}.GetHashCode()) != 0) " +
                $"{{ int {dn} = {v.Name}.GetHashCode(); }}");
        }

        // Strategy 9: Mixed hash combo — combine hashes of 2+ variables
        private static StatementSyntax MixedHashCombo(ScopeVariable v1, ScopeVariable v2)
        {
            var dn = DeadName();
            string e1 = v1.IsValueType
                ? $"{v1.Name}.GetHashCode()"
                : $"({v1.Name} != null ? {v1.Name}.GetHashCode() : 0)";
            string e2 = v2.IsValueType
                ? $"{v2.Name}.GetHashCode()"
                : $"({v2.Name} != null ? {v2.Name}.GetHashCode() : 0)";
            return ParseStatement($"int {dn} = {e1} ^ {e2};");
        }

        /// <summary>
        /// Picks a context-aware junk statement based on available scope.
        /// Returns null if no suitable strategy could be selected.
        /// </summary>
        private static StatementSyntax[]? GetContextAwareJunkStatements(ScopeContext scope)
        {
            // Build a weighted list of eligible strategies
            var candidates = new List<Func<StatementSyntax[]>>();

            if (scope.Locals.Count > 0)
            {
                // Strategy 1: Variable shadow (any local)
                candidates.Add(() => VariableShadow(Pick(scope.Locals)));
                // Strategy 8: Dead if with scope (any local)
                candidates.Add(() => new[] { DeadIfWithScope(Pick(scope.Locals)) });
            }

            if (scope.HasReferenceLocals)
            {
                // Strategy 2: Null check block
                candidates.Add(() => new[] { NullCheckBlock(Pick(scope.ReferenceLocals)) });
            }

            var numLocals = scope.NumericLocals.ToList();
            if (numLocals.Count > 0)
            {
                // Strategy 3: Numeric computation
                candidates.Add(() => NumericComputation(Pick(numLocals)));
                // Strategy 7: Dead for with scope
                candidates.Add(() => new[] { DeadForWithScope(Pick(numLocals)) });
            }

            if (scope.HasStringLocals)
            {
                // Strategy 4: String length check
                candidates.Add(() => new[] { StringLengthCheck(Pick(scope.StringLocals)) });
            }

            if (scope.HasArrayLocals)
            {
                // Strategy 5: Array length check
                candidates.Add(() => new[] { ArrayLengthCheck(Pick(scope.ArrayLocals)) });
            }

            if (scope.Members.Count > 0)
            {
                // Strategy 6: Member access
                candidates.Add(() => new[] { MemberAccess(Pick(scope.Members), scope.IsStatic) });
            }

            if (scope.Locals.Count >= 2)
            {
                // Strategy 9: Mixed hash combo
                candidates.Add(() =>
                {
                    var shuffled = scope.Locals.OrderBy(_ => RNG.NextInt32()).ToList();
                    return new[] { MixedHashCombo(shuffled[0], shuffled[1]) };
                });
            }

            if (candidates.Count == 0)
                return null;

            return candidates[RNG.NextInt32(candidates.Count)]();
        }

        #endregion

        #region Public API — parameterless (backward-compatible) and ScopeContext overloads

        public static ElseClauseSyntax GetElseClause(int lineCount)
        {
            return ElseClause(GetBlock(lineCount));
        }

        public static ElseClauseSyntax GetElseClause(int lineCount, ScopeContext? scope)
        {
            return ElseClause(GetBlock(lineCount, scope));
        }

        public static BlockSyntax GetBlock(int lineCount)
        {
            return GetBlock(lineCount, null);
        }

        public static BlockSyntax GetBlock(int lineCount, ScopeContext? scope)
        {
            var stmts = new List<StatementSyntax>();

            for (int i = 0; i < lineCount; i++)
            {
                if (scope != null && scope.HasAnyContext && RNG.Roll(70))
                {
                    var contextStmts = GetContextAwareJunkStatements(scope);
                    if (contextStmts != null)
                    {
                        stmts.AddRange(contextStmts);
                        continue;
                    }
                }

                // Fallback: original random junk
                if (RNG.Roll(20))
                {
                    var varStmts = GetDeadVariableStatements();
                    stmts.AddRange(varStmts);
                }
                else
                {
                    stmts.Add(GetRandomJunkStatement());
                }
            }

            return Block(stmts);
        }

        #endregion
    }
}
