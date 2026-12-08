using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoX.ConstantEncoding;
using Xunit;

namespace RoX.Tests;

public sealed class ConstantEncodingTests
{
    [Fact]
    public async Task EncodeAsync_RewritesSupportedNumericTypesAndPreservesConstantContexts()
    {
        const string source = """
            using System;

            namespace Demo;

            public static class Sample
            {
                public const int ConstInt = 42;

                [Obsolete("kept")]
                public static int WithDefault(int value = 7)
                {
                    return value switch
                    {
                        42 => 1,
                        _ => 2
                    };
                }

                public static object[] Values()
                {
                    byte b = 200;
                    sbyte sb = -100;
                    short s = -32000;
                    ushort us = 65000;
                    int i = -2147483648;
                    uint ui = 4294967295u;
                    long l = 9223372036854775807L;
                    ulong ul = 18446744073709551615UL;
                    float f = 123.5f;
                    double d = -98765.25d;
                    decimal m = 123456789.125m;
                    var sized = new int[2] { 1, 2 };
                    return new object[] { b, sb, s, us, i, ui, l, ul, f, d, m, sized[0] };
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var encoder = new ConstantEncoder
        {
            EncodeProbability = 100,
            MinAbsValue = 0,
        };

        var rewrittenSolution = await encoder.EncodeAsync(project.Solution);

        var errors = await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewrittenSolution);
        Assert.Empty(errors);

        var root = (CompilationUnitSyntax)(await rewrittenSolution.Projects.Single()
            .Documents.Single(document => document.Name == "Test1.cs")
            .GetSyntaxRootAsync())!;

        var text = root.ToFullString();
        var helperText = (await rewrittenSolution.Projects.Single()
            .Documents.Single(document => document.Name.StartsWith("RoX"))
            .GetTextAsync()).ToString();

        Assert.Contains("BitConverter.ToSingle", text);
        Assert.Contains("BitConverter.ToDouble", text);
        Assert.Contains("new decimal(new int[]", text);
        Assert.Contains("ref __rox_ca", text);
        Assert.Contains("private static readonly uint[] _p", helperText);
        Assert.Contains("private static uint _mask", helperText);
        Assert.Contains("private static void _mut", helperText);
        Assert.Contains("private static uint _env", helperText);
        Assert.Contains("private static uint _loadA", helperText);
        Assert.Contains("private static void _next", helperText);
        Assert.Contains("private static void _save", helperText);
        Assert.DoesNotContain("_noise", helperText);
        Assert.Contains("internal static _I _id", helperText);
        Assert.Contains("internal static _S _sd", helperText);
        Assert.DoesNotContain(".GetHashCode()", helperText);
        Assert.DoesNotContain("Func<int>", text);
        Assert.DoesNotContain("StackTrace", helperText);
        Assert.DoesNotContain("Reflection", helperText);

        var values = (object[])await InvokeStaticAsync(rewrittenSolution, "Demo.Sample", "Values");
        Assert.Equal((byte)200, values[0]);
        Assert.Equal((sbyte)-100, values[1]);
        Assert.Equal((short)-32000, values[2]);
        Assert.Equal((ushort)65000, values[3]);
        Assert.Equal(int.MinValue, values[4]);
        Assert.Equal(uint.MaxValue, values[5]);
        Assert.Equal(long.MaxValue, values[6]);
        Assert.Equal(ulong.MaxValue, values[7]);
        Assert.Equal(BitConverter.SingleToInt32Bits(123.5f), BitConverter.SingleToInt32Bits((float)values[8]));
        Assert.Equal(BitConverter.DoubleToInt64Bits(-98765.25d), BitConverter.DoubleToInt64Bits((double)values[9]));
        Assert.Equal(123456789.125m, values[10]);
        Assert.Equal(1, values[11]);

        var constField = root.DescendantNodes().OfType<FieldDeclarationSyntax>()
            .Single(field => field.Modifiers.Any(modifier => modifier.RawKind == (int)SyntaxKind.ConstKeyword));
        Assert.IsType<LiteralExpressionSyntax>(constField.Declaration.Variables.Single().Initializer!.Value);

        var parameter = root.DescendantNodes().OfType<ParameterSyntax>()
            .Single(parameter => parameter.Identifier.ValueText == "value");
        Assert.IsType<LiteralExpressionSyntax>(parameter.Default!.Value);

        var switchLabel = root.DescendantNodes().OfType<ConstantPatternSyntax>().Single();
        Assert.IsType<LiteralExpressionSyntax>(switchLabel.Expression);

        var sizedArray = root.DescendantNodes().OfType<ArrayCreationExpressionSyntax>()
            .Single(array => array.Type.ElementType.ToString() == "int" &&
                array.Type.RankSpecifiers.Single().Sizes.Single() is not OmittedArraySizeExpressionSyntax);
        Assert.IsType<LiteralExpressionSyntax>(sizedArray.Type.RankSpecifiers.Single().Sizes.Single());
    }

    [Fact]
    public async Task EncodeAsync_StatefulProfile_ChainsConstantsThroughSharedBlockState()
    {
        const string source = """
            namespace Demo;

            public static class Sample
            {
                public static int Chain()
                {
                    int a = 10;
                    int b = 20;
                    int c = 30;
                    return a + b + c + 40;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var encoder = new ConstantEncoder
        {
            EncodeProbability = 100,
            MinAbsValue = 0,
            StateProbability = 100,
        };

        var rewrittenSolution = await encoder.EncodeAsync(project.Solution);
        var errors = await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewrittenSolution);
        Assert.Empty(errors);

        var text = await GetPrimaryDocumentTextAsync(rewrittenSolution);
        Assert.Contains("uint __rox_ca", text);
        Assert.True(CountOccurrences(text, "ref __rox_ca") >= 4);
        var helperText = await GetHelperDocumentTextAsync(rewrittenSolution);
        Assert.Contains("ref uint n", helperText);
        Assert.Contains("_loadA(a, n)", helperText);
        Assert.Contains("_next(i, e, ref n)", helperText);
        Assert.Contains("_save(i, x, y, n, e, ref a, ref b)", helperText);

        var result = await InvokeStaticAsync(rewrittenSolution, "Demo.Sample", "Chain");
        Assert.Equal(100, result);
    }

    [Fact]
    public async Task EncodeAsync_StatefulProfile_PreservesLeadingConditionalDirective()
    {
        const string source = """
            #define FEATURE
            namespace Demo;

            public static class Sample
            {
                public static int Value(bool enabled)
                {
            #if FEATURE
                    if (enabled)
                        return 10;
            #endif
                    return 20;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var encoder = new ConstantEncoder
        {
            EncodeProbability = 100,
            MinAbsValue = 0,
            StateProbability = 100,
        };

        var rewrittenSolution = await encoder.EncodeAsync(project.Solution);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewrittenSolution));
        Assert.Equal(10, await InvokeStaticAsync(rewrittenSolution, "Demo.Sample", "Value", true));
        Assert.Equal(20, await InvokeStaticAsync(rewrittenSolution, "Demo.Sample", "Value", false));
    }

    [Fact]
    public async Task EncodeAsync_StatefulProfile_UsesStatelessFallbackForBranchSensitiveContexts()
    {
        const string source = """
            using System;

            namespace Demo;

            public static class Sample
            {
                public static readonly int Field = 10 + 11;

                public static int Branch(bool flag)
                {
                    int x = 1;
                    if (flag)
                    {
                        x += 2;
                    }
                    else
                    {
                        x += 3;
                    }

                    for (int i = 0; i < 2; i++)
                    {
                        x += i + 4;
                    }

                    Func<int> f = () => 5 + 6;
                    int Local() { return 7; }
                    return x + f() + Local();
                }

                public static int Expr() => 8 + 9;
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var encoder = new ConstantEncoder
        {
            EncodeProbability = 100,
            MinAbsValue = 0,
            StateProbability = 100,
        };

        var rewrittenSolution = await encoder.EncodeAsync(project.Solution);
        var errors = await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewrittenSolution);
        Assert.Empty(errors);

        var text = await GetPrimaryDocumentTextAsync(rewrittenSolution);
        Assert.Contains("ref __rox_ca", text);
        Assert.Contains("._s(", text);

        Assert.Equal(30, await InvokeStaticAsync(rewrittenSolution, "Demo.Sample", "Branch", true));
        Assert.Equal(31, await InvokeStaticAsync(rewrittenSolution, "Demo.Sample", "Branch", false));
        Assert.Equal(17, await InvokeStaticAsync(rewrittenSolution, "Demo.Sample", "Expr"));
        Assert.Equal(21, await GetStaticFieldAsync(rewrittenSolution, "Demo.Sample", "Field"));
    }

    [Fact]
    public async Task EncodeAsync_ProfileOptions_SelectMaskedAndLegacyMbaShapes()
    {
        const string source = """
            namespace Demo;

            public static class Sample
            {
                public static int Value()
                {
                    return 1234 + 5678;
                }
            }
            """;

        var masked = new ConstantEncoder
        {
            Profile = ConstantEncodingProfile.Masked,
            EncodeProbability = 100,
            MinAbsValue = 0,
        };
        var maskedSolution = await masked.EncodeAsync(TestWorkspaceBuilder.CreateProject(source).Solution);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(maskedSolution));
        var maskedText = await GetPrimaryDocumentTextAsync(maskedSolution);
        Assert.Contains("._s(", maskedText);
        Assert.DoesNotContain("ref __rox_ca", maskedText);
        Assert.Equal(6912, await InvokeStaticAsync(maskedSolution, "Demo.Sample", "Value"));

        var mba = new ConstantEncoder
        {
            Profile = ConstantEncodingProfile.Mba,
            EncodeProbability = 100,
            MinAbsValue = 0,
        };
        var mbaSolution = await mba.EncodeAsync(TestWorkspaceBuilder.CreateProject(source).Solution);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(mbaSolution));
        var mbaText = await GetPrimaryDocumentTextAsync(mbaSolution);
        Assert.Contains("Func<int>", mbaText);
        Assert.Contains("._z(", mbaText);
        Assert.DoesNotContain("ref __rox_ca", mbaText);
        var mbaHelperText = await GetHelperDocumentTextAsync(mbaSolution);
        Assert.Contains(".GetHashCode()", mbaHelperText);
        Assert.Equal(6912, await InvokeStaticAsync(mbaSolution, "Demo.Sample", "Value"));
    }

    [Theory]
    [InlineData(ConstantEncodingProfile.Stateful)]
    [InlineData(ConstantEncodingProfile.Masked)]
    [InlineData(ConstantEncodingProfile.Mba)]
    public async Task EncodeAsync_PreservesPatternAndInterpolationAlignmentConstants(
        ConstantEncodingProfile profile)
    {
        // Every expression inside a pattern and every interpolation alignment has to be
        // a compile-time constant (CS9135 / CS0150), so none of them may be rewritten.
        // A literal in an interpolation hole is rewritten, but the `global::` qualifier
        // of the helper call must not be read as the start of a format specifier.
        const string source = """
            namespace Demo;

            public static class Sample
            {
                public static bool OutOfRange(int value)
                {
                    return value is < 1 or > 31;
                }

                public static bool InRange(int value)
                {
                    return value is >= 10 and <= 20 and not 15;
                }

                public static bool Folded(int value)
                {
                    return value is 2 + 3 or -7 or < -100 or (40);
                }

                public static bool Shape(string text, int[] items)
                {
                    return text is { Length: > 3 } && items is [10, .., >= 30];
                }

                public static int Classify(int value)
                {
                    return value switch
                    {
                        < 10 => 1000,
                        >= 10 and < 100 => 2000,
                        _ => 3000,
                    };
                }

                public static int Statement(int value)
                {
                    switch (value)
                    {
                        case > 500:
                            return 4000;
                        default:
                            return 5000;
                    }
                }

                public static string Aligned(int value)
                {
                    return $"[{value,-12}|{value,8:X4}|{value + 1000}|{2000:D5}]";
                }
            }
            """;

        var encoder = new ConstantEncoder
        {
            Profile = profile,
            EncodeProbability = 100,
            MinAbsValue = 0,
        };

        var original = TestWorkspaceBuilder.CreateProject(source).Solution;
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(original));
        var rewrittenSolution = await encoder.EncodeAsync(original);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewrittenSolution));

        var originalRoot = (await original.Projects.Single().Documents.Single().GetSyntaxRootAsync())!;
        var root = (await rewrittenSolution.Projects.Single()
            .Documents.Single(document => document.Name == "Test1.cs")
            .GetSyntaxRootAsync())!;

        static string[] ConstantContexts(SyntaxNode node) => node.DescendantNodes()
            .Where(candidate => candidate is PatternSyntax or InterpolationAlignmentClauseSyntax)
            .Select(candidate => candidate.ToString())
            .ToArray();

        Assert.Equal(ConstantContexts(originalRoot), ConstantContexts(root));

        // Values outside those contexts are still encoded.
        var arms = root.DescendantNodes().OfType<SwitchExpressionArmSyntax>().ToArray();
        Assert.Equal(3, arms.Length);
        Assert.All(arms, arm => Assert.IsNotType<LiteralExpressionSyntax>(arm.Expression));
        Assert.All(
            root.DescendantNodes().OfType<SwitchStatementSyntax>().Single()
                .DescendantNodes().OfType<ReturnStatementSyntax>(),
            statement => Assert.IsNotType<LiteralExpressionSyntax>(statement.Expression));

        var assembly = await EmitAssemblyAsync(rewrittenSolution);
        var sample = assembly.GetType("Demo.Sample", throwOnError: true)!;
        object Invoke(string name, params object[] args) =>
            sample.GetMethod(name, BindingFlags.Public | BindingFlags.Static)!.Invoke(null, args)!;

        Assert.Equal(true, Invoke("OutOfRange", 0));
        Assert.Equal(false, Invoke("OutOfRange", 31));
        Assert.Equal(true, Invoke("OutOfRange", 32));
        Assert.Equal(true, Invoke("InRange", 10));
        Assert.Equal(false, Invoke("InRange", 15));
        Assert.Equal(false, Invoke("InRange", 21));
        Assert.Equal(true, Invoke("Folded", 5));
        Assert.Equal(true, Invoke("Folded", 40));
        Assert.Equal(true, Invoke("Folded", -7));
        Assert.Equal(true, Invoke("Folded", -101));
        Assert.Equal(false, Invoke("Folded", 6));
        Assert.Equal(true, Invoke("Shape", "text", new[] { 10, 20, 30 }));
        Assert.Equal(false, Invoke("Shape", "abc", new[] { 10, 20, 30 }));
        Assert.Equal(false, Invoke("Shape", "text", new[] { 10, 20, 29 }));
        Assert.Equal(1000, Invoke("Classify", 9));
        Assert.Equal(2000, Invoke("Classify", 99));
        Assert.Equal(3000, Invoke("Classify", 100));
        Assert.Equal(4000, Invoke("Statement", 501));
        Assert.Equal(5000, Invoke("Statement", 500));
        Assert.Equal("[255         |    00FF|1255|02000]", Invoke("Aligned", 255));
    }

    [Fact]
    public async Task EncodeAsync_StatefulProfile_SurvivesConditionalAndRepeatedEvaluation()
    {
        // Stateful helpers chain a rolling key through every call in a block, so a
        // helper that is skipped, repeated, or compiled away would corrupt every later
        // constant. Each method brackets such a construct with plain constants.
        const string source = """
            using System;
            using System.Diagnostics;
            using System.Linq;
            using System.Runtime.CompilerServices;

            namespace Demo;

            [InterpolatedStringHandler]
            public ref struct SkippingHandler
            {
                public SkippingHandler(int literalLength, int formattedCount, out bool enabled)
                {
                    enabled = false;
                }

                public void AppendLiteral(string text)
                {
                }

                public void AppendFormatted<T>(T value)
                {
                }
            }

            public static partial class Sample
            {
                private static int Pick(bool flag)
                {
                    int head = 11;
                    int value = flag ? 100 : 200;
                    int tail = 33;
                    return head + value + tail;
                }

                private static int ShortCircuit(int v)
                {
                    int head = 11;
                    bool hit = v > 50 && v < 500 || v == 7;
                    int tail = 33;
                    return (hit ? 1 : 0) + head + tail;
                }

                private static int Coalesce(int? v)
                {
                    int head = 11;
                    int value = v ?? 444;
                    int tail = 33;
                    return head + value + tail;
                }

                private static int CoalesceAssign(int? v)
                {
                    int head = 11;
                    v ??= 555;
                    int tail = 33;
                    return head + v.Value + tail;
                }

                private static int ConditionalAccess(int[]? items)
                {
                    int head = 11;
                    int? value = items?.ElementAtOrDefault(2);
                    int tail = 33;
                    return head + value.GetValueOrDefault() + tail;
                }

                private static int SwitchExpression(int v)
                {
                    int head = 11;
                    int value = v switch { < 10 => 1000, < 100 => 2000, _ => 3000 };
                    int tail = 33;
                    return head + value + tail;
                }

                private static int Query(int[] items)
                {
                    int head = 11;
                    var query = from item in items where item > 20 select item * 30;
                    int tail = 33;
                    return head + query.Sum() + tail;
                }

                [Conditional("ROX_TEST_SYMBOL_THAT_IS_NEVER_DEFINED")]
                private static void Trace(int value)
                {
                }

                static partial void Hook(int value);

                private static void Log(SkippingHandler handler)
                {
                }

                private static int OmittedCalls(int v)
                {
                    int head = 11;
                    Trace(v + 70);
                    Hook(v + 80);
                    Log($"skipped {v + 90}");
                    int tail = 33;
                    return head + v + tail;
                }

                private static int Jump(int v)
                {
                    int total = 11;
                    int rounds = 0;
                again:
                    total += 22;
                    rounds++;
                    if (rounds < 3)
                    {
                        goto again;
                    }

                    total += 33;
                    return total + v;
                }

                public static string Run()
                {
                    return string.Join(
                        "|",
                        Pick(true), Pick(false),
                        ShortCircuit(7), ShortCircuit(60), ShortCircuit(5000),
                        Coalesce(null), Coalesce(9),
                        CoalesceAssign(null), CoalesceAssign(8),
                        ConditionalAccess(null), ConditionalAccess(new[] { 1, 2, 3 }),
                        SwitchExpression(5), SwitchExpression(50), SwitchExpression(500),
                        Query(new[] { 10, 25, 40 }),
                        OmittedCalls(3),
                        Jump(4));
                }
            }
            """;

        var original = TestWorkspaceBuilder.CreateProject(source).Solution;
        var expected = await TestWorkspaceBuilder.CompileAndInvokeAsync(original, "Demo.Sample", "Run");
        Assert.Equal("144|244|45|45|44|488|53|599|52|44|47|1044|2044|3044|1994|47|114", expected);

        var encoder = new ConstantEncoder
        {
            Profile = ConstantEncodingProfile.Stateful,
            EncodeProbability = 100,
            MinAbsValue = 0,
            StateProbability = 100,
        };

        var rewrittenSolution = await encoder.EncodeAsync(original);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewrittenSolution));

        // The straight-line statements around each construct still use block state.
        Assert.Contains("ref __rox_ca", await GetPrimaryDocumentTextAsync(rewrittenSolution));

        Assert.Equal(
            expected,
            await TestWorkspaceBuilder.CompileAndInvokeAsync(rewrittenSolution, "Demo.Sample", "Run"));
    }

    private static async Task<string> GetPrimaryDocumentTextAsync(Solution solution)
    {
        return (await solution.Projects.Single()
            .Documents.Single(document => document.Name == "Test1.cs")
            .GetTextAsync()).ToString();
    }

    private static async Task<string> GetHelperDocumentTextAsync(Solution solution)
    {
        return (await solution.Projects.Single()
            .Documents.Single(document => document.Name.StartsWith("RoX"))
            .GetTextAsync()).ToString();
    }

    private static async Task<object> InvokeStaticAsync(
        Solution solution,
        string typeName,
        string methodName,
        params object[] args)
    {
        var assembly = await EmitAssemblyAsync(solution);
        var type = assembly.GetType(typeName, throwOnError: true)!;
        return type.GetMethod(methodName, BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, args)!;
    }

    private static async Task<object> GetStaticFieldAsync(
        Solution solution,
        string typeName,
        string fieldName)
    {
        var assembly = await EmitAssemblyAsync(solution);
        var type = assembly.GetType(typeName, throwOnError: true)!;
        return type.GetField(fieldName, BindingFlags.Public | BindingFlags.Static)!
            .GetValue(null)!;
    }

    private static async Task<Assembly> EmitAssemblyAsync(Solution solution)
    {
        var compilation = await solution.Projects.Single().GetCompilationAsync();
        Assert.NotNull(compilation);

        using var pe = new System.IO.MemoryStream();
        var emit = compilation!.Emit(pe);
        Assert.True(emit.Success, string.Join("\n", emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        pe.Position = 0;
        return Assembly.Load(pe.ToArray());
    }

    private static int CountOccurrences(string value, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = value.IndexOf(needle, index, System.StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }
}
