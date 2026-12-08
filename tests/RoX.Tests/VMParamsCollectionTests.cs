using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoX.VMObfuscation;
using Xunit;

namespace RoX.Tests;

/// <summary>
/// Compiler-synthesized arguments have no argument syntax of their own; Roslyn
/// reports the whole call as their syntax. Compiling such an argument by syntax
/// re-enters the same call and never terminates, which is how virtualizing RoX's
/// own <c>string.Join(":", a, b, c, ...)</c> overflowed the stack.
/// </summary>
public sealed class VMParamsCollectionTests
{
    [Fact]
    public async Task VirtualizeAsync_PreservesFrameworkParamsSpanCall()
    {
        const string source = """
            namespace Demo;

            public static class Sample
            {
                public static string Run()
                {
                    string left = "left";
                    string right = "right";
                    string joined = string.Join(":", "src", left, right, 7.ToString(), left);
                    return joined;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        await AssertCallBindsToParamsSpanAsync(project, "Join");

        var (original, result, runBody) = await VirtualizeAndRunAsync(project);

        Assert.DoesNotContain("Join", runBody);
        Assert.Equal("src:left:right:7:left", original);
        Assert.Equal(original, result);
    }

    [Fact]
    public async Task VirtualizeAsync_PreservesSourceParamsSpanCalls()
    {
        const string source = """
            using System;

            namespace Demo;

            public sealed class Box
            {
                public readonly int Total;

                public Box(int seed, params ReadOnlySpan<int> values) => Total = seed + Sample.Sum(values);

                public int Add(params Span<int> values) => Total + values.Length * 100 + Sample.Sum(values);
            }

            public static class Sample
            {
                public static int Sum(params ReadOnlySpan<int> values)
                    => values.Length == 0 ? 1000 : values[0] + Sum(values.Slice(1)) - (values.Length == 1 ? 1000 : 0);

                public static long Widen(params ReadOnlySpan<long> values)
                    => values.Length * 10L + values[values.Length - 1];

                public static string Describe(string prefix, params ReadOnlySpan<object?> values)
                    => prefix + values.Length + (values.Length > 1 ? values[1] : "-");

                public static int Next(int[] counter) => ++counter[0];

                public static string Run()
                {
                    int a = 3;
                    int b = 4;
                    int[] counter = new int[1];
                    int total = Sum(a, b, 5);
                    total += Sum();
                    total += Sum(a);
                    total += Sum(Next(counter), Next(counter) * 10, Next(counter) * 100);
                    Box box = new Box(2, a, b);
                    total += box.Add(b, 6);
                    long widened = Widen(a, b, 9L);
                    string text = Describe("n", a, "two", null);
                    return total + "|" + widened + "|" + text + "|" + Describe("e");
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var (original, result, runBody) = await VirtualizeAndRunAsync(project);

        Assert.DoesNotContain("Sum", runBody);
        Assert.DoesNotContain("Describe", runBody);
        Assert.Equal("1555|39|n3two|e0-", original);
        Assert.Equal(original, result);
    }

    [Fact]
    public async Task VirtualizeAsync_KeepsMethodsCallingOtherParamsCollectionKinds()
    {
        const string source = """
            using System.Collections.Generic;
            using System.Linq;

            namespace Demo;

            public static class Sample
            {
                public static int Count(params IEnumerable<int> values) => values.Sum();

                public static int Last(params List<int> values) => values[values.Count - 1];

                public static int RunEnumerable()
                {
                    int a = 3;
                    int b = 4;
                    return Count(a, b, 5);
                }

                public static int RunList()
                {
                    int a = 3;
                    int b = 4;
                    return Last(a, b, 5);
                }

                public static int Run()
                {
                    int total = RunEnumerable();
                    total *= 10;
                    return total + RunList();
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var original = await TestWorkspaceBuilder.CompileAndInvokeAsync(
            project.Solution, "Demo.Sample", "Run");
        var virtualized = await new VMObfuscator().VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));

        // The synthesized collection types of these two kinds are not modeled, so
        // both callers must be left as written rather than lowered approximately.
        Assert.Contains("Count(a, b, 5)", await GetMethodBodyAsync(virtualized, "RunEnumerable"));
        Assert.Contains("Last(a, b, 5)", await GetMethodBodyAsync(virtualized, "RunList"));
        Assert.Equal(125, original);
        Assert.Equal(
            original,
            await TestWorkspaceBuilder.CompileAndInvokeAsync(virtualized, "Demo.Sample", "Run"));
    }

    [Fact]
    public async Task VirtualizeAsync_HandlesOmittedOptionalArgumentWithoutDeclaredDefault()
    {
        const string source = """
            using System.Runtime.InteropServices;

            namespace Demo;

            public static class Sample
            {
                public static int Scale(
                    int value,
                    [Optional] int offset,
                    [Optional] string? label,
                    [Optional] System.Guid id)
                    => value * 2 + offset + (label == null ? 1 : 100) + (id == default ? 0 : 1000);

                public static int Run()
                {
                    int a = 3;
                    int b = Scale(a);
                    return b + Scale(a, 5);
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var (original, result, runBody) = await VirtualizeAndRunAsync(project);

        Assert.DoesNotContain("Scale", runBody);
        Assert.Equal(19, original);
        Assert.Equal(original, result);
    }

    [Fact]
    public async Task VirtualizeAsync_PreservesOmittedArgumentsWithDeclaredDefaults()
    {
        const string source = """
            using System;
            using System.Runtime.CompilerServices;
            using System.Threading;

            namespace Demo;

            public static class Sample
            {
                public static string Where(string prefix, [CallerMemberName] string member = "", long scale = 5)
                    => prefix + member + scale;

                public static int Budget(
                    int value,
                    TimeSpan slack = default,
                    CancellationToken token = default,
                    int? limit = null,
                    DayOfWeek day = DayOfWeek.Friday)
                    => token.IsCancellationRequested ? -1 : value + (int)slack.Ticks + (limit ?? 40) + (int)day;

                public static string Run()
                {
                    int a = 3;
                    int b = Budget(a);
                    return Where("at:") + b;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var (original, result, runBody) = await VirtualizeAndRunAsync(project);

        Assert.DoesNotContain("Budget", runBody);
        Assert.Equal("at:Run548", original);
        Assert.Equal(original, result);
    }

    [Fact]
    public async Task VirtualizeAsync_KeepsMethodsHoldingRefLikeValues()
    {
        const string source = """
            using System;

            namespace Demo;

            public static class Sample
            {
                public static int Sum(params ReadOnlySpan<int> values)
                    => values.Length == 0 ? 0 : values[0] + Sum(values.Slice(1));

                public static int First(ReadOnlySpan<char> text) => text.Length == 0 ? -1 : text[0];

                public static int RunSpanCall()
                {
                    string text = "abcdef";
                    int length = text.AsSpan().Length;
                    return length * 10 + MemoryExtensions.IndexOf(text.AsSpan(), 'c');
                }

                public static int RunSpanLocal()
                {
                    string text = "abcdef";
                    ReadOnlySpan<char> span = text.AsSpan(1);
                    return span.Length;
                }

                public static int RunSpanParameter(ReadOnlySpan<int> values)
                {
                    int a = 1;
                    int b = 2;
                    return a + b + values.Length;
                }

                public static int RunImplicitSpanConversion()
                {
                    string text = "xyz";
                    int[] values = new[] { 4, 5, 6 };
                    int first = First(text);
                    return first + Sum(values);
                }

                public static int Run()
                {
                    int total = RunSpanCall();
                    total = total * 10 + RunSpanLocal();
                    total = total * 10 + RunSpanParameter(new[] { 7, 8 });
                    return total * 1000 + RunImplicitSpanConversion();
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var original = await TestWorkspaceBuilder.CompileAndInvokeAsync(
            project.Solution, "Demo.Sample", "Run");
        var virtualized = await new VMObfuscator().VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Contains("AsSpan", await GetMethodBodyAsync(virtualized, "RunSpanCall"));
        Assert.Contains("AsSpan", await GetMethodBodyAsync(virtualized, "RunSpanLocal"));
        Assert.Contains("values.Length", await GetMethodBodyAsync(virtualized, "RunSpanParameter"));
        Assert.Contains("First(text)", await GetMethodBodyAsync(virtualized, "RunImplicitSpanConversion"));
        Assert.Equal(6255135, original);
        Assert.Equal(
            original,
            await TestWorkspaceBuilder.CompileAndInvokeAsync(virtualized, "Demo.Sample", "Run"));
    }

    private static async Task<(object? Original, object? Result, string RunBody)> VirtualizeAndRunAsync(
        Project project)
    {
        var original = await TestWorkspaceBuilder.CompileAndInvokeAsync(
            project.Solution, "Demo.Sample", "Run");
        var virtualized = await new VMObfuscator().VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));

        var runBody = await GetMethodBodyAsync(virtualized, "Run");
        var result = await TestWorkspaceBuilder.CompileAndInvokeAsync(
            virtualized, "Demo.Sample", "Run");
        return (original, result, runBody);
    }

    private static async Task<string> GetMethodBodyAsync(Solution solution, string methodName)
    {
        var root = await solution.Projects.Single().Documents
            .Single(document => document.Name == "Test1.cs")
            .GetSyntaxRootAsync();
        return root!.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == methodName)
            .Body!.ToString();
    }

    private static async Task AssertCallBindsToParamsSpanAsync(Project project, string methodName)
    {
        var document = project.Documents.Single();
        var model = await document.GetSemanticModelAsync();
        var root = await document.GetSyntaxRootAsync();
        var invocation = root!.DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Single(node => node.Expression is MemberAccessExpressionSyntax access
                && access.Name.Identifier.ValueText == methodName);
        var target = Assert.IsAssignableFrom<IMethodSymbol>(model!.GetSymbolInfo(invocation).Symbol);

        Assert.Equal("ReadOnlySpan", target.Parameters.Last().Type.Name);
        Assert.True(target.Parameters.Last().IsParams);
    }
}
