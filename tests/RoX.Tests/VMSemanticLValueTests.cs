using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoX.VMObfuscation;
using Xunit;

namespace RoX.Tests;

public sealed class VMSemanticLValueTests
{
    [Fact]
    public async Task VirtualizeAsync_EvaluatesArrayAssignmentTargetsOnceInSourceOrder()
    {
        const string source = """
            namespace Demo;

            public static class Sample
            {
                private static int _trace;
                private static readonly int[] _items = new[] { 10 };

                private static int[] Items(int digit)
                {
                    _trace = _trace * 10 + digit;
                    return _items;
                }

                private static int Index(int digit)
                {
                    _trace = _trace * 10 + digit;
                    return 0;
                }

                private static int Value(int digit, int value)
                {
                    _trace = _trace * 10 + digit;
                    return value;
                }

                public static int Run()
                {
                    _trace = 0;
                    _items[0] = 10;
                    Items(1)[Index(2)] = Value(3, 5);
                    int firstTrace = _trace;
                    _trace = 0;
                    Items(4)[Index(5)] += Value(6, 7);
                    int secondTrace = _trace;
                    return firstTrace * 1000000 + secondTrace * 1000 + _items[0];
                }
            }
            """;

        var (original, virtualized) = await VirtualizeRunAsync(source);

        Assert.Equal(123456012, original);
        Assert.Equal(original, await InvokeRunAsync(virtualized));
        await AssertRunWasRewrittenAsync(virtualized, "Items(");
    }

    [Fact]
    public async Task VirtualizeAsync_PreservesConsumedPropertyMutationAndIncrement()
    {
        const string source = """
            namespace Demo;

            public sealed class Box
            {
                public int Value { get; set; }
            }

            public static class Sample
            {
                private static int _trace;
                private static readonly Box _box = new Box();

                private static Box Get(int digit)
                {
                    _trace = _trace * 10 + digit;
                    return _box;
                }

                private static int Rhs(int digit, int value)
                {
                    _trace = _trace * 10 + digit;
                    return value;
                }

                public static int Run()
                {
                    _trace = 0;
                    _box.Value = 10;
                    int assigned = Get(1).Value += Rhs(2, 5);
                    int firstTrace = _trace;
                    _trace = 0;
                    int previous = Get(3).Value++;
                    return firstTrace * 100000 + _trace * 10000
                        + assigned * 100 + previous * 10 + _box.Value;
                }
            }
            """;

        var (original, virtualized) = await VirtualizeRunAsync(source);

        Assert.Equal(1231666, original);
        Assert.Equal(original, await InvokeRunAsync(virtualized));
        await AssertRunWasRewrittenAsync(virtualized, "Get(");
    }

    [Fact]
    public async Task VirtualizeAsync_PreservesCoalescingPropertyAssignmentCaptures()
    {
        const string source = """
            namespace Demo;

            public sealed class Box
            {
                public string Value { get; set; }
            }

            public static class Sample
            {
                private static int _trace;
                private static readonly Box _box = new Box();

                private static Box Get(int digit)
                {
                    _trace = _trace * 10 + digit;
                    return _box;
                }

                private static string Create(int digit)
                {
                    _trace = _trace * 10 + digit;
                    return "rox";
                }

                public static int Run()
                {
                    _trace = 0;
                    _box.Value = null;
                    string first = Get(1).Value ??= Create(2);
                    int firstTrace = _trace;
                    _trace = 0;
                    string second = Get(3).Value ??= Create(4);
                    return firstTrace * 100 + _trace * 10 + first.Length + second.Length;
                }
            }
            """;

        var (original, virtualized) = await VirtualizeRunAsync(source);

        Assert.Equal(1236, original);
        Assert.Equal(original, await InvokeRunAsync(virtualized));
        await AssertRunWasRewrittenAsync(virtualized, "Get(");
    }

    [Fact]
    public async Task VirtualizeAsync_PreservesIndexerMutationOrderAndConsumedResults()
    {
        const string source = """
            namespace Demo;

            public sealed class Box
            {
                private readonly int[] _values = new int[1];

                public int this[int index]
                {
                    get => _values[index];
                    set => _values[index] = value;
                }
            }

            public static class Sample
            {
                private static int _trace;
                private static readonly Box _box = new Box();

                private static Box Get(int digit)
                {
                    _trace = _trace * 10 + digit;
                    return _box;
                }

                private static int Index(int digit)
                {
                    _trace = _trace * 10 + digit;
                    return 0;
                }

                private static int Rhs(int digit, int value)
                {
                    _trace = _trace * 10 + digit;
                    return value;
                }

                public static int Run()
                {
                    _trace = 0;
                    _box[0] = 10;
                    int prefix = ++Get(1)[Index(2)];
                    int firstTrace = _trace;
                    _trace = 0;
                    int previous = Get(3)[Index(4)]++;
                    int secondTrace = _trace;
                    _trace = 0;
                    int assigned = Get(5)[Index(6)] += Rhs(7, 3);
                    int thirdTrace = _trace;
                    return firstTrace * 100000000
                        + secondTrace * 1000000
                        + thirdTrace * 1000
                        + prefix * 100
                        + previous * 10
                        + assigned;
                }
            }
            """;

        var (original, virtualized) = await VirtualizeRunAsync(source);

        Assert.Equal(1234568225, original);
        Assert.Equal(original, await InvokeRunAsync(virtualized));
        await AssertRunWasRewrittenAsync(virtualized, "Get(");
    }

    private static async Task<(object? Original, Microsoft.CodeAnalysis.Solution Virtualized)>
        VirtualizeRunAsync(string source)
    {
        var project = TestWorkspaceBuilder.CreateProject(source);
        var original = await TestWorkspaceBuilder.CompileAndInvokeAsync(
            project.Solution, "Demo.Sample", "Run");
        var virtualized = await new VMObfuscator
        {
            Probability = 100,
            MinStatements = 3,
        }.VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(3, virtualized.Projects.Single().Documents.Count());
        return (original, virtualized);
    }

    private static Task<object?> InvokeRunAsync(Microsoft.CodeAnalysis.Solution solution)
        => TestWorkspaceBuilder.CompileAndInvokeAsync(solution, "Demo.Sample", "Run");

    private static async Task AssertRunWasRewrittenAsync(
        Microsoft.CodeAnalysis.Solution solution,
        string sourceFragment)
    {
        var root = await solution.Projects.Single().Documents
            .Single(document => document.Name == "Test1.cs")
            .GetSyntaxRootAsync();
        var run = root!.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "Run");

        Assert.DoesNotContain(sourceFragment, run.Body!.ToString());
    }
}
