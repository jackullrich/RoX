using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace RoX.VMObfuscation
{
    public sealed class VMMethodData
    {
        public int Index { get; init; }
        public VMCompilationResult Result { get; init; } = null!;
        public string MethodName { get; init; } = "";
        public bool IsStatic { get; init; }
        public bool ReturnsVoid { get; init; }
        public string ReturnTypeDisplay { get; init; } = "";
        public List<string> ParameterTypeDisplays { get; init; } = new();
        public List<string> ParameterNames { get; init; } = new();
    }

    public static class VMDataSyntaxGen
    {
        public static (CompilationUnitSyntax unit, string className) Generate(
            List<VMMethodData> methods,
            string interpreterClassName)
        {
            var className = "_" + RNG.NextString(12);
            var sb = new StringBuilder();

            sb.AppendLine("using System;");
            sb.AppendLine();
            sb.AppendLine($"internal static class {className}");
            sb.AppendLine("{");

            foreach (var m in methods)
            {
                var i = m.Index;
                var r = m.Result;

                // Bytecode array
                sb.AppendLine($"    internal static readonly byte[] _bc_{i} = new byte[] {{ {string.Join(", ", r.Bytecode.Select(b => b.ToString()))} }};");

                // XOR key
                sb.AppendLine($"    internal static readonly byte[] _key_{i} = new byte[] {{ {string.Join(", ", r.Key.Select(b => b.ToString()))} }};");

                // String table
                if (r.StringTable.Count > 0)
                {
                    var escapedStrings = r.StringTable.Select(s => "\"" + EscapeString(s) + "\"");
                    sb.AppendLine($"    internal static readonly string[] _str_{i} = new string[] {{ {string.Join(", ", escapedStrings)} }};");
                }
                else
                {
                    sb.AppendLine($"    internal static readonly string[] _str_{i} = new string[0];");
                }

                // Call table
                var orderedEntries = r.CallTable.GetOrderedEntries();
                if (orderedEntries.Count > 0)
                {
                    sb.AppendLine($"    internal static readonly Func<object[], object>[] _ct_{i} = new Func<object[], object>[]");
                    sb.AppendLine("    {");
                    for (int j = 0; j < orderedEntries.Count; j++)
                    {
                        var entry = orderedEntries[j];
                        var comma = j < orderedEntries.Count - 1 ? "," : "";
                        sb.AppendLine($"        {entry.LambdaCode}{comma}");
                    }
                    sb.AppendLine("    };");
                }
                else
                {
                    sb.AppendLine($"    internal static readonly Func<object[], object>[] _ct_{i} = new Func<object[], object>[0];");
                }

                // Type table
                if (r.TypeTable.Count > 0)
                {
                    var typeNames = r.TypeTable.Select(t => $"typeof({CallTableBuilder.FormatType(t)})");
                    sb.AppendLine($"    internal static readonly Type[] _types_{i} = new Type[] {{ {string.Join(", ", typeNames)} }};");
                }
                else
                {
                    sb.AppendLine($"    internal static readonly Type[] _types_{i} = new Type[0];");
                }

                // Exception table
                if (r.ExceptionTable.Count > 0)
                {
                    sb.AppendLine($"    internal static readonly int[] _ex_{i} = new int[] {{ {string.Join(", ", r.ExceptionTable)} }};");
                }
                else
                {
                    sb.AppendLine($"    internal static readonly int[] _ex_{i} = new int[0];");
                }

                sb.AppendLine();
            }

            sb.AppendLine("}");

            var source = sb.ToString();
            var unit = SyntaxFactory.ParseCompilationUnit(source).NormalizeWhitespace();
            unit = KeepPayloadArraysOnOneLine(unit);

            return (unit, className);
        }

        private static CompilationUnitSyntax KeepPayloadArraysOnOneLine(
            CompilationUnitSyntax unit)
        {
            var payloadVariables = unit.DescendantNodes()
                .OfType<VariableDeclaratorSyntax>()
                .Where(variable =>
                    variable.Initializer?.Value is ArrayCreationExpressionSyntax
                    {
                        Initializer: not null
                    }
                    && (variable.Identifier.ValueText.StartsWith("_bc_", StringComparison.Ordinal)
                        || variable.Identifier.ValueText.StartsWith("_key_", StringComparison.Ordinal)
                        || variable.Identifier.ValueText.StartsWith("_ex_", StringComparison.Ordinal)))
                .ToArray();

            return unit.ReplaceNodes(payloadVariables, static (original, _) =>
            {
                var initializer = original.Initializer!;
                var array = (ArrayCreationExpressionSyntax)initializer.Value;
                var arrayType = array.Type.WithoutTrivia().ToFullString();
                var values = string.Join(", ", array.Initializer!.Expressions.Select(
                    expression => expression.ToString()));
                var compactArray = SyntaxFactory.ParseExpression(
                    $"new {arrayType} {{ {values} }}");

                return original.WithInitializer(initializer.WithValue(compactArray));
            });
        }

        private static string EscapeString(string s)
        {
            var sb = new StringBuilder(s.Length);
            foreach (var c in s)
            {
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\0': sb.Append("\\0"); break;
                    default:
                        if (c < 32 || c > 126)
                            sb.Append($"\\u{(int)c:X4}");
                        else
                            sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }
    }
}
