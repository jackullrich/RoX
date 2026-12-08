using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoX.VMObfuscation;
using Xunit;

namespace RoX.Tests;

/// <summary>
/// Shapes that virtualized without a diagnostic but ran differently, found by
/// running RoX's own tests against a virtualized copy of RoX. Each test is
/// reduced from the RoX method named in its comment.
/// </summary>
public sealed class VMSelfHostingRegressionTests
{
    // StringEncryption.CipherPipeline.Generate
    [Fact]
    public async Task VirtualizeAsync_ConvertsTargetTypedSwitchArmsOnce()
    {
        const string source = """
            namespace Demo;

            public enum Kind { First, Second, Third }

            public static class Sample
            {
                public static int Pick(Kind kind, int seed)
                {
                    byte operand = kind switch
                    {
                        Kind.First => (byte)seed,
                        Kind.Second => (byte)(seed + 1),
                        _ => 0
                    };
                    long wide = kind switch { Kind.First => 5, _ => 7 };
                    int total = operand;
                    return total + (int)wide;
                }

                public static int Run()
                    => Pick(Kind.First, 300) * 1000000 + Pick(Kind.Second, 300) * 1000 + Pick(Kind.Third, 50);
            }
            """;

        var (original, result, virtualized) = await VirtualizeAndRunAsync(source);

        Assert.DoesNotContain("switch", await GetMethodBodyAsync(virtualized, "Pick"));
        Assert.Equal(49052007, original);
        Assert.Equal(original, result);
    }

    // ConstantEncoding.ConstantLiteralRewriter.VisitWithStateSuppressed
    [Fact]
    public async Task VirtualizeAsync_InvokesDelegateValuesOnTheDelegate()
    {
        const string source = """
            using System;

            namespace Demo;

            public sealed class Runner
            {
                private readonly Func<int, int> _step;

                public Runner(Func<int, int> step) => _step = step;

                public Func<int, int> Step => _step;

                public int Apply(Func<int> source, int extra)
                {
                    int first = source();
                    int second = _step(first);
                    int third = this._step(second) + Step(extra);
                    return third + source.Invoke();
                }
            }

            public static class Sample
            {
                public static int Twice(Func<int, int> step, int value)
                {
                    int first = step(value);
                    int second = step(first);
                    return second;
                }

                public static int Run()
                    => new Runner(value => value * 3).Apply(() => 7, 2) + Twice(value => value + 1, 5);
            }
            """;

        var (original, result, virtualized) = await VirtualizeAndRunAsync(source);

        Assert.DoesNotContain("source()", await GetMethodBodyAsync(virtualized, "Apply"));
        Assert.DoesNotContain("step(", await GetMethodBodyAsync(virtualized, "Twice"));
        Assert.Equal(83, original);
        Assert.Equal(original, result);
    }

    // ControlFlow.MBAGenerator.EvalMBA
    [Fact]
    public async Task VirtualizeAsync_BuildsArraysFromBareInitializers()
    {
        const string source = """
            namespace Demo;

            public static class Sample
            {
                public static int Run()
                {
                    int x = 6;
                    int y = 3;
                    int[] values = { 0, x & y, x | y, x ^ y, -1 };
                    string[] names = { "a", "bc" };
                    long sum = 0;
                    for (int i = 0; i < values.Length; i++)
                        sum += (long)values[i] * (i + 1);
                    return (int)sum + names[1].Length + names.Length;
                }
            }
            """;

        var (original, result, virtualized) = await VirtualizeAndRunAsync(source);

        Assert.DoesNotContain("names", await GetMethodBodyAsync(virtualized, "Run"));
        Assert.Equal(44, original);
        Assert.Equal(original, result);
    }

    // ControlFlow.MBAGenerator.EvalMBA
    [Fact]
    public async Task VirtualizeAsync_ConvertsParenthesizedOperandOnce()
    {
        const string source = """
            namespace Demo;

            public static class Sample
            {
                public static long Run()
                {
                    int a = 5;
                    int b = 7;
                    long big = 10000000000L;
                    long sum = big + (a + b);
                    return sum * 2 + ((a * b));
                }
            }
            """;

        var (original, result, virtualized) = await VirtualizeAndRunAsync(source);

        Assert.DoesNotContain("big", await GetMethodBodyAsync(virtualized, "Run"));
        Assert.Equal(20000000059L, original);
        Assert.Equal(original, result);
    }

    // StringEncryption.DecryptorSyntaxGen.BuildStringFormatInvocation
    [Fact]
    public async Task VirtualizeAsync_RunsUserDefinedConversionOperators()
    {
        const string source = """
            using System.Collections.Generic;

            namespace Demo;

            public readonly struct Meters
            {
                public readonly int Value;

                public Meters(int value) => Value = value;

                public static implicit operator Meters(Label label) => new Meters(label.Text.Length);

                public static explicit operator int(Meters meters) => meters.Value * 2;
            }

            public sealed class Label
            {
                public readonly string Text;

                public Label(string text) => Text = text;

                public static implicit operator string(Label label) => "<" + label.Text + ">";
            }

            public static class Sample
            {
                public static string Run()
                {
                    var list = new List<Meters>();
                    Label label = new Label("abcd");
                    list.Add(label);
                    Meters direct = label;
                    string text = label;
                    int doubled = (int)direct;
                    return text + list[0].Value + doubled + list.Count;
                }
            }
            """;

        var (original, result, virtualized) = await VirtualizeAndRunAsync(source);

        Assert.DoesNotContain("list", await GetMethodBodyAsync(virtualized, "Run"));
        Assert.Equal("<abcd>481", original);
        Assert.Equal(original, result);
    }

    // VMCompiler (List<CleanupContext>.Count) and LegacySolutionLoader (Any<SlnProject>)
    [Fact]
    public async Task VirtualizeAsync_NamesPrivateTypeArgumentsOnlyInsideTheirOwner()
    {
        const string source = """
            using System.Collections.Generic;
            using System.Linq;

            namespace Demo;

            public sealed class Loader
            {
                private sealed class Entry
                {
                    public readonly int Value;

                    public Entry(int value) => Value = value;
                }

                private readonly List<Entry> _entries = new List<Entry> { new Entry(1), new Entry(2) };

                private IEnumerable<Entry> Enumerate() => _entries;

                public int CountEntries()
                {
                    int count = _entries.Count;
                    int pad = 1;
                    return count + pad - 1;
                }

                public bool HasAny()
                {
                    bool any = Enumerate().Any();
                    int pad = 0;
                    return any && pad == 0;
                }
            }

            public static class Sample
            {
                public static int Run()
                {
                    var loader = new Loader();
                    int total = loader.CountEntries();
                    return loader.HasAny() ? total + 10 : total;
                }
            }
            """;

        var (original, result, virtualized) = await VirtualizeAndRunAsync(source);

        // List<Entry>.Count is public, but only Loader can name List<Entry>: the
        // thunk is hosted in Loader and keeps the receiver's own type.
        Assert.DoesNotContain("_entries", await GetMethodBodyAsync(virtualized, "CountEntries"));

        // Enumerable.Any<Entry> lives in metadata and its thunk would have to spell
        // out the private type argument from outside Loader, so the caller stays.
        Assert.Contains("Any()", await GetMethodBodyAsync(virtualized, "HasAny"));
        Assert.Equal(12, original);
        Assert.Equal(original, result);
    }

    private static async Task<(object? Original, object? Result, Solution Virtualized)> VirtualizeAndRunAsync(
        string source)
    {
        var project = TestWorkspaceBuilder.CreateProject(source);
        var original = await TestWorkspaceBuilder.CompileAndInvokeAsync(
            project.Solution, "Demo.Sample", "Run");
        var virtualized = await new VMObfuscator().VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));

        var result = await TestWorkspaceBuilder.CompileAndInvokeAsync(
            virtualized, "Demo.Sample", "Run");
        return (original, result, virtualized);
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
}
