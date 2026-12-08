using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using RoX.MethodMultiplexing;
using RoX.RoXRenamer;
using RoX.VMObfuscation;
using Xunit;

namespace RoX.Tests;

// The pass draws selectors, names and ordering from the global RNG, and several
// tests seed it, so the whole class shares the serialized RNG collection.
[Collection("Global RNG")]
public sealed class MethodMultiplexingTests
{
    // ── Runtime equivalence ─────────────────────────────────────────────

    [Fact]
    public async Task StaticValueReturningGroup_IsMergedAndBehavesIdentically()
    {
        const string source = """
            namespace Demo;

            public static class Program
            {
                private static int AddOne(int value) => value + 1;

                private static int Twofold(int value)
                {
                    return value * 2;
                }

                private static int Negate(int value)
                {
                    if (value == 0)
                        return 0;
                    return -value;
                }

                public static int Run() => AddOne(4) + Twofold(10) * 100 + Negate(3) * 10000;
            }
            """;

        var (solution, pass) = await AssertEquivalentAsync(source, -27995);

        Assert.Equal(1, pass.MergedGroupCount);
        Assert.Equal(3, pass.MergedMethodCount);
        Assert.Equal(3, pass.RewrittenCallSiteCount);

        var root = await GetRootAsync(solution);
        var methods = root.DescendantNodes().OfType<MethodDeclarationSyntax>().ToList();
        Assert.Equal(2, methods.Count);
        Assert.DoesNotContain(methods, method => method.Identifier.Text is "AddOne" or "Twofold" or "Negate");

        var merged = methods.Single(method => method.Identifier.Text != "Run");
        Assert.Equal(2, merged.ParameterList.Parameters.Count);
        Assert.Equal("int", merged.ParameterList.Parameters[0].Type!.ToString());
        Assert.Equal(3, merged.DescendantNodes().OfType<CaseSwitchLabelSyntax>().Count());
        Assert.Single(merged.DescendantNodes().OfType<DefaultSwitchLabelSyntax>());
    }

    [Fact]
    public async Task InstanceGroup_KeepsReceiverStateAndBehavesIdentically()
    {
        const string source = """
            namespace Demo;

            public sealed class Counter
            {
                private int _total;

                private void Bump(int amount) { _total += amount; }

                private void Scale(int factor) => _total *= factor;

                private void Settle(int floor)
                {
                    if (_total < floor)
                    {
                        _total = floor;
                        return;
                    }

                    _total -= floor;
                }

                private int Peek() => _total;

                public int Drive()
                {
                    Bump(5);
                    Scale(3);
                    Settle(4);
                    this.Bump(1);
                    return Peek();
                }
            }

            public static class Program
            {
                public static int Run() => new Counter().Drive();
            }
            """;

        var (solution, pass) = await AssertEquivalentAsync(source, 12);

        Assert.Equal(1, pass.MergedGroupCount);
        Assert.Equal(3, pass.MergedMethodCount);
        Assert.Equal(4, pass.RewrittenCallSiteCount);

        var text = await GetTextAsync(solution);
        Assert.Contains("Peek", text);
        Assert.DoesNotContain("Bump", text);
        Assert.DoesNotContain("this.Bump", text);
    }

    [Fact]
    public async Task StructInstanceGroup_MutatesTheSameReceiver()
    {
        const string source = """
            namespace Demo;

            public struct Meter
            {
                private int _value;

                private void Raise(int by) { _value += by; }
                private void Lower(int by) => _value -= by;

                public int Measure()
                {
                    Raise(10);
                    Lower(3);
                    return _value;
                }
            }

            public static class Program
            {
                public static int Run()
                {
                    var meter = new Meter();
                    return meter.Measure() + meter.Measure() * 10;
                }
            }
            """;

        var (_, pass) = await AssertEquivalentAsync(source, 147);
        Assert.Equal(1, pass.MergedGroupCount);
    }

    [Fact]
    public async Task VoidAndThrowingBodies_KeepTheirControlFlow()
    {
        const string source = """
            namespace Demo;

            public static class Program
            {
                private static string _log = "";

                private static void Note(string message) { _log += message; }

                private static void Shout(string message) => _log += message.ToUpperInvariant();

                private static void Fail(string message) => throw new System.InvalidOperationException(message);

                private static void Guard(string message)
                {
                    if (message.Length == 0)
                        return;
                    _log += "[" + message + "]";
                }

                private static int Parse(string text) => int.Parse(text);

                private static int Reject(string text) => throw new System.ArgumentException(text);

                public static string Run()
                {
                    _log = "";
                    Note("a");
                    Shout("b");
                    Guard("");
                    Guard("c");
                    try { Fail("boom"); } catch (System.InvalidOperationException e) { _log += e.Message; }
                    try { _log += Reject("bad"); } catch (System.ArgumentException e) { _log += e.Message; }
                    return _log + Parse("42");
                }
            }
            """;

        var (_, pass) = await AssertEquivalentAsync(source, "aB[c]boombad42");

        Assert.Equal(2, pass.MergedGroupCount);
        Assert.Equal(6, pass.MergedMethodCount);
    }

    [Fact]
    public async Task RecursionAndMutualCalls_AreRewrittenInsideMergedBodies()
    {
        const string source = """
            namespace Demo;

            public static class Program
            {
                private static int Fact(int n) => n <= 1 ? 1 : n * Fact(n - 1);

                private static int Fib(int n)
                {
                    if (n < 2)
                        return n;
                    return Fib(n - 1) + Fib(n - 2);
                }

                private static bool IsEven(int n) => n == 0 || IsOdd(n - 1);

                private static bool IsOdd(int n) => n != 0 && IsEven(n - 1);

                private static int Collatz(int n)
                {
                    var steps = 0;
                    while (n != 1)
                    {
                        n = Step(n);
                        steps++;
                    }

                    return steps;
                }

                private static int Step(int n) => n % 2 == 0 ? n / 2 : 3 * n + 1;

                public static int Run()
                    => Fact(5) + Fib(10) + (IsEven(10) ? 1000 : 0) + (IsOdd(7) ? 10000 : 0) + Collatz(6) * 100000;
            }
            """;

        var (solution, pass) = await AssertEquivalentAsync(source, 811175);

        Assert.Equal(2, pass.MergedGroupCount);
        Assert.Equal(6, pass.MergedMethodCount);

        var text = await GetTextAsync(solution);
        foreach (var name in new[] { "Fact", "Fib", "IsEven", "IsOdd", "Collatz", "Step" })
            Assert.DoesNotContain(name + "(", text);
    }

    [Fact]
    public async Task CallsFromNestedClasses_AreRewritten()
    {
        const string source = """
            namespace Demo;

            public sealed class Outer
            {
                private int _seed = 7;

                private static int Twice(int value) => value * 2;
                private static int Thrice(int value) => value * 3;
                private int WithSeed(int value) => value + _seed;
                private int LessSeed(int value) { return value - _seed; }

                public sealed class Inner
                {
                    public int Compute(Outer outer)
                        => Twice(3) + Outer.Thrice(4) + outer.WithSeed(10) + outer.LessSeed(100);

                    public sealed class Deep
                    {
                        public int Go(Outer outer) => Thrice(Twice(1)) + (outer?.WithSeed(0) ?? -1);
                    }
                }
            }

            public static class Program
            {
                public static int Run()
                {
                    var outer = new Outer();
                    return new Outer.Inner().Compute(outer) * 100 + new Outer.Inner.Deep().Go(outer);
                }
            }
            """;

        var (solution, pass) = await AssertEquivalentAsync(source, 12813);

        Assert.Equal(2, pass.MergedGroupCount);
        Assert.Equal(4, pass.MergedMethodCount);
        Assert.Equal(7, pass.RewrittenCallSiteCount);

        var text = await GetTextAsync(solution);
        foreach (var name in new[] { "Twice", "Thrice", "WithSeed", "LessSeed" })
            Assert.DoesNotContain(name, text);
    }

    [Fact]
    public async Task DifferingParameterNames_AreUnifiedAndNamedArgumentsRemapped()
    {
        const string source = """
            namespace Demo;

            public static class Program
            {
                private static int _next;

                private static int Next() => ++_next;

                private static int Area(int width, int height) => width * height;

                private static int Diff(int left, int right)
                {
                    left -= 1;
                    return left - right;
                }

                private static int Mix(int width, int scale)
                {
                    int height = scale + 1;
                    return width * 10 + height;
                }

                private static string Tag(string text, int n) => text + n;

                private static string Wrap(string text, int count)
                {
                    var result = "";
                    for (var i = 0; i < count; i++)
                        result += text;
                    return result;
                }

                public static string Run()
                {
                    _next = 0;
                    var number = Area(height: 3, width: 4)
                        + Diff(10, right: 2) * 100
                        + Mix(2, 5) * 10000
                        + Area(height: Next(), width: Next() * 5) * 1000000;
                    return number + "|" + Tag(n: 2, text: "a") + "|" + Wrap("b", count: 3);
                }
            }
            """;

        // Area(height: 1, width: 10): the named arguments are still evaluated left to right.
        var (solution, pass) = await AssertEquivalentAsync(source, "10260712|a2|bbb");

        Assert.Equal(2, pass.MergedGroupCount);
        Assert.Equal(5, pass.MergedMethodCount);

        var root = await GetRootAsync(solution);
        var merged = root.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Where(method => method.DescendantNodes().OfType<DefaultSwitchLabelSyntax>().Any())
            .ToList();
        Assert.Equal(2, merged.Count);

        // Tag and Wrap agree on "text", so that name survives; every disagreeing
        // position gets a synthetic name instead.
        var stringMerged = merged.Single(method => method.ReturnType.ToString() == "string");
        Assert.Equal("text", stringMerged.ParameterList.Parameters[1].Identifier.Text);
        Assert.StartsWith("_", stringMerged.ParameterList.Parameters[2].Identifier.Text);

        var intMerged = merged.Single(method => method.ReturnType.ToString() == "int");
        Assert.All(
            intMerged.ParameterList.Parameters,
            parameter => Assert.StartsWith("_", parameter.Identifier.Text));
    }

    [Fact]
    public async Task UnknownSelector_Throws()
    {
        const string source = """
            namespace Demo;

            public static class Program
            {
                private static int Up(int value) => value + 1;
                private static int Down(int value) => value - 1;
                public static int Run() => Up(1) + Down(1);
            }
            """;

        var (solution, _) = await AssertEquivalentAsync(source, 2);

        var assembly = await LoadAssemblyAsync(solution);
        var merged = assembly.GetType("Demo.Program", throwOnError: true)!
            .GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
            .Single(method => method.GetParameters().Length == 2);

        var exception = Assert.Throws<TargetInvocationException>(
            () => merged.Invoke(null, new object[] { 0, 5 }));
        Assert.IsType<InvalidOperationException>(exception.InnerException);
    }

    [Fact]
    public async Task ComplexBodies_KeepCapturesCleanupAndJumps()
    {
        const string source = """
            using System;
            using System.Collections.Generic;

            namespace Demo;

            public static class Program
            {
                private sealed class Probe : IDisposable
                {
                    private readonly List<string> _log;
                    private readonly string _name;
                    public Probe(List<string> log, string name) { _log = log; _name = name; }
                    public void Dispose() => _log.Add("dispose:" + _name);
                }

                private static readonly List<string> Log = new List<string>();

                // Captures a parameter in a lambda and a local function.
                private static int Capture(int seed, string label)
                {
                    Func<int, int> add = value => value + seed;
                    int Twice() => seed * 2;
                    seed++;
                    Log.Add(label + ":" + nameof(seed));
                    return add(1) + Twice();
                }

                // using declaration, try/finally and an early return.
                private static int Guarded(int count, string name)
                {
                    using var probe = new Probe(Log, name);
                    try
                    {
                        if (count > 2)
                            return count * 10;
                        System.Threading.Interlocked.Increment(ref count);
                    }
                    finally
                    {
                        Log.Add("finally:" + name);
                    }

                    return count;
                }

                // Nested switch with break, a loop with continue, and a goto.
                private static int Jumps(int limit, string tag)
                {
                    var total = 0;
                    for (var i = 0; i < limit; i++)
                    {
                        switch (i % 3)
                        {
                            case 0:
                                continue;
                            case 1:
                                total += i;
                                break;
                            default:
                                goto done;
                        }
                    }

                done:
                    Log.Add(tag + total);
                    return total;
                }

                public static string Run()
                {
                    Log.Clear();
                    var number = Capture(5, "c") + Guarded(1, "a") * 100 + Guarded(7, "b") * 10000 + Jumps(9, "j") * 1000000;
                    return number + "|" + string.Join(",", Log);
                }
            }
            """;

        var (_, pass) = await AssertEquivalentAsync(
            source,
            "1700219|c:seed,finally:a,dispose:a,finally:b,dispose:b,j1");

        Assert.Equal(1, pass.MergedGroupCount);
        Assert.Equal(3, pass.MergedMethodCount);
    }

    [Fact]
    public async Task PartialTypeAcrossDocuments_RewritesCallSitesInEveryPart()
    {
        const string declarations = """
            namespace Demo;

            public static partial class Program
            {
                private static int Up(int value) => value + 1;
                private static int Down(int value) => value - 1;

                public static int Run() => Up(10) * 100 + Down(10) + Elsewhere();
            }
            """;
        const string callers = """
            namespace Demo;

            public static partial class Program
            {
                private static int Elsewhere() => Up(Down(1)) * 10000;
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(declarations, callers);
        var expected = await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Demo.Program", "Run");
        Assert.Equal(11109, expected);

        var pass = new MethodMultiplexer();
        var result = await pass.RunPassAsync(project.Solution);

        Assert.Equal(1, pass.MergedGroupCount);
        Assert.Equal(4, pass.RewrittenCallSiteCount);
        foreach (var document in result.Projects.Single().Documents)
        {
            var text = (await document.GetTextAsync()).ToString();
            Assert.DoesNotContain("Up(", text);
            Assert.DoesNotContain("Down(", text);
        }

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(result));
        Assert.Equal(expected, await TestWorkspaceBuilder.CompileAndInvokeAsync(
            await ReparseAsync(result), "Demo.Program", "Run"));
    }

    [Fact]
    public async Task MultiProjectSolution_MergesWithinEachProject()
    {
        const string library = """
            namespace Lib;

            public static class Calculator
            {
                private static int Square(int value) => value * value;
                private static int Cube(int value) => value * value * value;
                public static int Combine(int value) => Square(value) + Cube(value);
            }
            """;
        const string app = """
            namespace App;

            public static class Entry
            {
                private static int Plus(int value) => value + Lib.Calculator.Combine(2);
                private static int Minus(int value) => value - Lib.Calculator.Combine(1);
                public static int Run() => Plus(100) + Minus(50);
            }
            """;

        var solution = TestWorkspaceBuilder.CreateSolution(
            new TestWorkspaceBuilder.TestProjectSpec("Lib", new[] { library }),
            new TestWorkspaceBuilder.TestProjectSpec("App", new[] { app }, new[] { "Lib" }));

        var pass = new MethodMultiplexer();
        var result = await pass.RunPassAsync(solution);

        Assert.Equal(2, pass.MergedGroupCount);
        Assert.Equal(4, pass.MergedMethodCount);
        Assert.Equal(0, pass.RolledBackProjectCount);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(result));

        foreach (var document in result.Projects.SelectMany(project => project.Documents))
        {
            var text = (await document.GetTextAsync()).ToString();
            Assert.DoesNotContain("Square", text);
            Assert.DoesNotContain("Plus", text);
            Assert.Empty(CSharpSyntaxTree.ParseText(text).GetDiagnostics());
        }
    }

    [Fact]
    public async Task DirectiveBetweenMethods_SplitsTheGroup()
    {
        const string source = """
            namespace Demo;

            public static class Program
            {
                private static int A(int value) => value + 1;
                private static int B(int value) => value + 2;

            #nullable disable
                private static int C(int value) => value + 3;
                private static int D(int value) => value + 4;
                private static int E(int value) => value + 5;
            #nullable restore

                public static int Run() => A(1) + B(1) * 10 + C(1) * 100 + D(1) * 1000 + E(1) * 10000;
            }
            """;

        var (solution, pass) = await AssertEquivalentAsync(source, 65432);

        // A and B share the stretch before the directive; D and E the one after
        // it. C carries the directive in its own leading trivia and stays.
        Assert.Equal(2, pass.MergedGroupCount);
        Assert.Equal(4, pass.MergedMethodCount);
        Assert.Contains(pass.Refusals, refusal =>
            refusal.Method.Contains(".C(", StringComparison.Ordinal)
            && refusal.Reason == MethodMuxRefusalReason.PreprocessorDirective);

        var text = await GetTextAsync(solution);
        Assert.Contains("#nullable disable", text);
        Assert.Contains("#nullable restore", text);
        Assert.Contains("private static int C(int value) => value + 3;", text);

        var root = await GetRootAsync(solution);
        Assert.All(
            root.DescendantNodes().OfType<MethodDeclarationSyntax>()
                .Where(method => method.DescendantNodes().OfType<DefaultSwitchLabelSyntax>().Any()),
            method => Assert.Equal(2, method.DescendantNodes().OfType<CaseSwitchLabelSyntax>().Count()));
    }

    // ── Refusals ────────────────────────────────────────────────────────

    public sealed record RefusalCase(
        string Source,
        string Method,
        MethodMuxRefusalReason Reason,
        bool Compiles = true);

    private static string StaticProgram(string members, string runBody) => $$"""
        namespace Demo;

        public static partial class Program
        {
        {{members}}

            public static int Run()
            {
                {{runBody}}
            }
        }
        """;

    private static readonly Dictionary<string, RefusalCase> RefusalCases = new()
    {
        ["non-private"] = new(StaticProgram("""
                internal static int Target(int value) => value + 1;
                private static int Partner(int value) => value + 2;
            """, "return Target(1) + Partner(1);"),
            "Target", MethodMuxRefusalReason.NotPrivate),

        ["generic method"] = new(StaticProgram("""
                private static int Target<T>(int value) => value + 1;
                private static int Partner(int value) => value + 2;
            """, "return Target<int>(1) + Partner(1);"),
            "Target", MethodMuxRefusalReason.Generic),

        ["generic containing type"] = new("""
            namespace Demo;

            public static class Box<T>
            {
                private static int Target(int value) => value + 1;
                private static int Partner(int value) => value + 2;
                public static int Go() => Target(1) + Partner(1);
            }

            public static class Program
            {
                public static int Run() => Box<int>.Go();
            }
            """,
            "Target", MethodMuxRefusalReason.UnsupportedContainingType),

        ["nested in generic type"] = new("""
            namespace Demo;

            public static class Box<T>
            {
                public static class Inner
                {
                    private static int Target(int value) => value + 1;
                    private static int Partner(int value) => value + 2;
                    public static int Go() => Target(1) + Partner(1);
                }
            }

            public static class Program
            {
                public static int Run() => Box<int>.Inner.Go();
            }
            """,
            "Target", MethodMuxRefusalReason.UnsupportedContainingType),

        ["record type"] = new("""
            namespace Demo;

            public sealed record Holder
            {
                private static int Target(int value) => value + 1;
                private static int Partner(int value) => value + 2;
                public static int Go() => Target(1) + Partner(1);
            }

            public static class Program
            {
                public static int Run() => Holder.Go();
            }
            """,
            "Target", MethodMuxRefusalReason.UnsupportedContainingType),

        ["async"] = new(StaticProgram("""
                private static async System.Threading.Tasks.Task<int> Target(int value)
                {
                    await System.Threading.Tasks.Task.Yield();
                    return value + 1;
                }

                private static System.Threading.Tasks.Task<int> Partner(int value)
                    => System.Threading.Tasks.Task.FromResult(value + 2);
            """, "return Target(1).Result + Partner(1).Result;"),
            "Target", MethodMuxRefusalReason.Async),

        ["iterator"] = new(StaticProgram("""
                private static System.Collections.Generic.IEnumerable<int> Target(int value)
                {
                    yield return value + 1;
                }

                private static System.Collections.Generic.IEnumerable<int> Partner(int value)
                    => new[] { value + 2 };
            """, "return System.Linq.Enumerable.Sum(Target(1)) + System.Linq.Enumerable.Sum(Partner(1));"),
            "Target", MethodMuxRefusalReason.Iterator),

        ["unsafe"] = new(StaticProgram("""
                private static unsafe int Target(int value) => value + 1;
                private static int Partner(int value) => value + 2;
            """, "return Target(1) + Partner(1);"),
            "Target", MethodMuxRefusalReason.Unsafe, Compiles: false),

        ["extern"] = new(StaticProgram("""
                [System.Runtime.InteropServices.DllImport("kernel32.dll")]
                private static extern int Target(int value);
                private static int Partner(int value) => value + 2;
            """, "return Target(1) + Partner(1);"),
            "Target", MethodMuxRefusalReason.Extern),

        ["partial"] = new(StaticProgram("""
                private static partial int Target(int value);
                private static partial int Target(int value) => value + 1;
                private static int Partner(int value) => value + 2;
            """, "return Target(1) + Partner(1);"),
            "Target", MethodMuxRefusalReason.Partial),

        ["ref parameter"] = new(StaticProgram("""
                private static int Target(ref int value) => value + 1;
                private static int Partner(ref int value) => value + 2;
            """, "var v = 1; return Target(ref v) + Partner(ref v);"),
            "Target", MethodMuxRefusalReason.UnsupportedParameter),

        ["out parameter"] = new(StaticProgram("""
                private static int Target(out int value) { value = 1; return 1; }
                private static int Partner(out int value) { value = 2; return 2; }
            """, "return Target(out var a) + Partner(out var b) + a + b;"),
            "Target", MethodMuxRefusalReason.UnsupportedParameter),

        ["in parameter"] = new(StaticProgram("""
                private static int Target(in int value) => value + 1;
                private static int Partner(in int value) => value + 2;
            """, "var v = 1; return Target(in v) + Partner(in v);"),
            "Target", MethodMuxRefusalReason.UnsupportedParameter),

        ["params parameter"] = new(StaticProgram("""
                private static int Target(params int[] values) => values.Length + 1;
                private static int Partner(params int[] values) => values.Length + 2;
            """, "return Target(1, 2) + Partner(1);"),
            "Target", MethodMuxRefusalReason.UnsupportedParameter),

        ["optional parameter"] = new(StaticProgram("""
                private static int Target(int value = 3) => value + 1;
                private static int Partner(int value = 4) => value + 2;
            """, "return Target() + Partner(1);"),
            "Target", MethodMuxRefusalReason.UnsupportedParameter),

        ["ref-like parameter type"] = new(StaticProgram("""
                private static int Target(System.ReadOnlySpan<int> values) => values.Length + 1;
                private static int Partner(System.ReadOnlySpan<int> values) => values.Length + 2;
            """, "var data = new[] { 1, 2 }; return Target(data) + Partner(data);"),
            "Target", MethodMuxRefusalReason.UnsupportedSignatureType),

        ["attribute"] = new(StaticProgram("""
                [System.Diagnostics.DebuggerStepThrough]
                private static int Target(int value) => value + 1;
                private static int Partner(int value) => value + 2;
            """, "return Target(1) + Partner(1);"),
            "Target", MethodMuxRefusalReason.HasAttributes),

        ["method group conversion"] = new(StaticProgram("""
                private static int Target(int value) => value + 1;
                private static int Partner(int value) => value + 2;
            """, "System.Func<int, int> f = Target; return f(1) + Target(1) + Partner(1);"),
            "Target", MethodMuxRefusalReason.MethodGroupReference),

        ["delegate creation"] = new(StaticProgram("""
                private static int Target(int value) => value + 1;
                private static int Partner(int value) => value + 2;
            """, "var f = new System.Func<int, int>(Target); return f(1) + Target(1) + Partner(1);"),
            "Target", MethodMuxRefusalReason.MethodGroupReference),

        ["documentation cref"] = new(StaticProgram("""
                private static int Target(int value) => value + 1;
                private static int Partner(int value) => value + 2;

                /// <summary>See <see cref="Target"/>.</summary>
                public static int Documented() => 0;
            """, "return Target(1) + Partner(1);"),
            "Target", MethodMuxRefusalReason.MethodGroupReference),

        ["nameof"] = new(StaticProgram("""
                private static int Target(int value) => value + 1;
                private static int Partner(int value) => value + 2;
            """, "return nameof(Target).Length + Target(1) + Partner(1);"),
            "Target", MethodMuxRefusalReason.NameofReference),

        ["dynamic call"] = new(StaticProgram("""
                private static int Target(int value) => value + 1;
                private static int Partner(int value) => value + 2;
            """, "dynamic d = 1; return (int)Target(d) + Partner(1);"),
            "Target", MethodMuxRefusalReason.UnsupportedCallSite),

        ["entry point"] = new(StaticProgram("""
                private static int Main(string[] args) => args.Length + 1;
                private static int Partner(string[] args) => args.Length + 2;
            """, "return Main(new string[0]) + Partner(new string[0]);"),
            "Main", MethodMuxRefusalReason.EntryPoint),

        ["compiler pattern name"] = new(StaticProgram("""
                private static int Add(int value) => value + 1;
                private static int Partner(int value) => value + 2;
            """, "return Add(1) + Partner(1);"),
            "Add", MethodMuxRefusalReason.CompilerPatternName),

        ["directive inside method"] = new(StaticProgram("""
                private static int Target(int value)
                {
            #pragma warning disable CS0219
                    var unused = 5;
            #pragma warning restore CS0219
                    return value + 1;
                }

                private static int Partner(int value) => value + 2;
            """, "return Target(1) + Partner(1);"),
            "Target", MethodMuxRefusalReason.PreprocessorDirective),

        ["conditional compilation in type"] = new(StaticProgram("""
                private static int Target(int value) => value + 1;
                private static int Partner(int value) => value + 2;
            #if NEVER_DEFINED
                private static int Hidden() => Target(1);
            #endif
            """, "return Target(1) + Partner(1);"),
            "Target", MethodMuxRefusalReason.UnsupportedContainingType),

        ["no direct call site"] = new(StaticProgram("""
                private static int Target(int value) => value + 1;
                private static int Partner(int value) => value + 2;
            """, "return Partner(1);"),
            "Target", MethodMuxRefusalReason.NoDirectCallSite),

        ["caller member name"] = new(StaticProgram("""
                private static string Who([System.Runtime.CompilerServices.CallerMemberName] string name = "") => name;
                private static int Target(int value) => Who().Length + value;
                private static int Partner(int value) => value + 2;
            """, "return Target(1) + Partner(1);"),
            "Target", MethodMuxRefusalReason.ObservesMethodIdentity),

        ["explicit interface implementation"] = new("""
            namespace Demo;

            public interface IThing
            {
                int Target(int value);
            }

            public sealed class Thing : IThing
            {
                int IThing.Target(int value) => value + 1;
                private int Partner(int value) => value + 2;
                public int Go() => ((IThing)this).Target(1) + Partner(1);
            }

            public static class Program
            {
                public static int Run() => new Thing().Go();
            }
            """,
            "Target", MethodMuxRefusalReason.NotOrdinaryMethod),
    };

    public static IEnumerable<object[]> RefusalCaseNames()
        => RefusalCases.Keys.Select(name => new object[] { name });

    [Theory]
    [MemberData(nameof(RefusalCaseNames))]
    public async Task RefusedMethod_IsLeftExactlyAsWritten(string caseName)
    {
        var testCase = RefusalCases[caseName];
        var project = TestWorkspaceBuilder.CreateProject(testCase.Source);

        var pass = new MethodMultiplexer();
        var result = await pass.RunPassAsync(project.Solution);

        Assert.Equal(0, pass.MergedGroupCount);
        Assert.Equal(0, pass.RolledBackProjectCount);
        Assert.Equal(testCase.Source, await GetTextAsync(result));
        Assert.Contains(
            pass.Refusals,
            refusal => (refusal.Method.Contains("." + testCase.Method + "(", StringComparison.Ordinal)
                    || refusal.Method.Contains("." + testCase.Method + "<", StringComparison.Ordinal))
                && refusal.Reason == testCase.Reason);

        if (testCase.Compiles)
            Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(result));
    }

    [Fact]
    public async Task StaticAndInstanceMethods_AreNeverMixed()
    {
        const string source = """
            namespace Demo;

            public sealed class Mixed
            {
                private static int Shared(int value) => value + 1;
                private int Own(int value) => value + 2;
                public int Go() => Shared(1) + Own(1);
            }

            public static class Program
            {
                public static int Run() => new Mixed().Go();
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var pass = new MethodMultiplexer();
        var result = await pass.RunPassAsync(project.Solution);

        Assert.Equal(0, pass.EligibleGroupCount);
        Assert.Equal(0, pass.MergedGroupCount);
        Assert.Equal(source, await GetTextAsync(result));
    }

    [Fact]
    public async Task NonMethodMembers_AreNeverConsidered()
    {
        const string source = """
            namespace Demo;

            public sealed class Value
            {
                private readonly int _raw;

                private Value(int raw) { _raw = raw; }
                private Value(int raw, int extra) { _raw = raw + extra; }

                public static Value operator +(Value left, Value right) => new Value(left._raw + right._raw);
                public static Value operator -(Value left, Value right) => new Value(left._raw, -right._raw);

                private int First { get { return _raw + 1; } }
                private int Second { get { return _raw + 2; } }

                public static int Go()
                {
                    int LocalA(int value) => value + 1;
                    int LocalB(int value) => value + 2;

                    var sum = new Value(1) + new Value(2) - new Value(1);
                    return sum.First + sum.Second + LocalA(1) + LocalB(1);
                }
            }

            public static class Program
            {
                public static int Run() => Value.Go();
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var pass = new MethodMultiplexer();
        var result = await pass.RunPassAsync(project.Solution);

        Assert.Equal(0, pass.EligibleGroupCount);
        Assert.Equal(source, await GetTextAsync(result));
    }

    [Fact]
    public async Task RenameSafetyProtectedMethod_IsLeftAlone()
    {
        const string source = """
            using System.Reflection;

            namespace Demo;

            public static class Program
            {
                private static int Target(int value) => value + 1;
                private static int Partner(int value) => value + 2;

                public static int Run()
                {
                    var method = typeof(Program).GetMethod("Target", BindingFlags.NonPublic | BindingFlags.Static)!;
                    return (int)method.Invoke(null, new object[] { 1 })! + Target(1) + Partner(1);
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var analysis = await ReflectionContractAnalyzer.AnalyzeAsync(project.Solution);

        var pass = new MethodMultiplexer();
        var result = await pass.RunPassAsync(project.Solution, default, targetPolicy: null, analysis);

        Assert.Equal(0, pass.MergedGroupCount);
        Assert.Equal(source, await GetTextAsync(result));
        Assert.Contains(
            pass.Refusals,
            refusal => refusal.Method.Contains(".Target(", StringComparison.Ordinal)
                && refusal.Reason == MethodMuxRefusalReason.RenameSafetyProtected);
    }

    [Fact]
    public async Task Pipeline_WithoutRenamePass_StillProtectsReflectionNames()
    {
        const string source = """
            using System.Reflection;

            namespace Demo;

            public static class Program
            {
                private static int Target(int value) => value + 1;
                private static int Partner(int value) => value + 2;
                private static int Other(int value) => value + 3;

                public static int Run()
                {
                    var method = typeof(Program).GetMethod("Target", BindingFlags.NonPublic | BindingFlags.Static)!;
                    return (int)method.Invoke(null, new object[] { 1 })! + Target(1) + Partner(1) + Other(1);
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var expected = await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Demo.Program", "Run");

        var registry = ObfuscationPipeline.CreateDefaultRegistry();
        var pipeline = ObfuscationPipeline.Build(registry, enableOnly: new[] { "method-mux" });
        var context = new PassContext { Solution = project.Solution };
        await pipeline.ExecuteAsync(context);

        var run = registry.OfType<MethodMultiplexingPass>().Single().LastRun!;
        Assert.Equal(1, run.MergedGroupCount);
        Assert.Equal(2, run.MergedMethodCount);

        var text = await GetTextAsync(context.Solution);
        Assert.Contains("private static int Target(int value) => value + 1;", text);
        Assert.DoesNotContain("Partner", text);

        Assert.Equal(11, expected);
        Assert.Equal(expected, await TestWorkspaceBuilder.CompileAndInvokeAsync(
            await ReparseAsync(context.Solution), "Demo.Program", "Run"));
    }

    [Fact]
    public async Task VmStubs_AreSkipped()
    {
        const string source = """
            namespace Demo;

            public static class Program
            {
                private static int First(int value)
                {
                    var a = value + 1;
                    var b = a * 2;
                    return b - 3;
                }

                private static int Second(int value)
                {
                    var a = value + 4;
                    var b = a * 5;
                    return b - 6;
                }

                public static int Run() => First(1) + Second(1);
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var virtualized = await new VMObfuscator().VirtualizeAsync(project.Solution);

        var before = await GetTextAsync(virtualized);
        Assert.Contains("_bc_", before);

        var pass = new MethodMultiplexer();
        var result = await pass.RunPassAsync(virtualized);

        Assert.Equal(0, pass.MergedGroupCount);
        Assert.Equal(before, await GetTextAsync(result));
        Assert.Equal(2, pass.Refusals.Count(refusal =>
            refusal.Reason == MethodMuxRefusalReason.VmStub
            && (refusal.Method.Contains(".First(", StringComparison.Ordinal)
                || refusal.Method.Contains(".Second(", StringComparison.Ordinal))));
    }

    // ── Targeting ───────────────────────────────────────────────────────

    [Fact]
    public async Task ExcludedMethodGlob_KeepsTheMethod()
    {
        var source = StaticProgram("""
                private static int Target(int value) => value + 1;
                private static int Partner(int value) => value + 2;
            """, "return Target(1) + Partner(1);");

        var filter = new SymbolFilterConfig();
        filter.ExcludeMethods.Add("Demo.Program.Target");

        var (result, pass) = await RunWithPolicyAsync(source, filter, ObfuscationAttributeMode.Ignore);

        Assert.Equal(0, pass.MergedGroupCount);
        Assert.Equal(source, await GetTextAsync(result));
        Assert.Contains(pass.Refusals, refusal =>
            refusal.Method.Contains(".Target(", StringComparison.Ordinal)
            && refusal.Reason == MethodMuxRefusalReason.ExcludedByPolicy);
    }

    [Fact]
    public async Task CallSiteInExcludedCode_KeepsTheCallee()
    {
        const string source = """
            namespace Demo;

            public static class Program
            {
                private static int Target(int value) => value + 1;
                private static int Partner(int value) => value + 2;
                private static int Go() => Target(1) + Partner(1);
                public static int Run() => Go() + Target(2);
            }
            """;

        var filter = new SymbolFilterConfig();
        filter.ExcludeMethods.Add("Demo.Program.Run");

        var (result, pass) = await RunWithPolicyAsync(source, filter, ObfuscationAttributeMode.Ignore);

        Assert.Equal(0, pass.MergedGroupCount);
        Assert.Equal(source, await GetTextAsync(result));
        Assert.Contains(pass.Refusals, refusal =>
            refusal.Method.Contains(".Target(", StringComparison.Ordinal)
            && refusal.Reason == MethodMuxRefusalReason.CallSiteExcludedByPolicy);
    }

    [Fact]
    public async Task HonorMode_TypeLevelExclusion_KeepsTheType()
    {
        const string source = """
            using System.Reflection;

            namespace Demo;

            [Obfuscation(Exclude = true, Feature = "method-mux")]
            public static class Kept
            {
                private static int One(int value) => value + 1;
                private static int Two(int value) => value + 2;
                public static int Go() => One(1) + Two(1);
            }

            public static class Merged
            {
                private static int Three(int value) => value + 3;
                private static int Four(int value) => value + 4;
                public static int Go() => Three(1) + Four(1);
            }

            public static class Program
            {
                public static int Run() => Kept.Go() * 100 + Merged.Go();
            }
            """;

        var (result, pass) = await RunWithPolicyAsync(
            source, new SymbolFilterConfig(), ObfuscationAttributeMode.Honor);

        Assert.Equal(1, pass.MergedGroupCount);
        var text = await GetTextAsync(result);
        Assert.Contains("private static int One(int value) => value + 1;", text);
        Assert.Contains("private static int Two(int value) => value + 2;", text);
        Assert.DoesNotContain("Three", text);
        Assert.DoesNotContain("Four", text);
        Assert.Equal(509, await TestWorkspaceBuilder.CompileAndInvokeAsync(
            await ReparseAsync(result), "Demo.Program", "Run"));
    }

    [Fact]
    public async Task RequireMode_OnlyMergesOptedInTypes()
    {
        const string source = """
            using System.Reflection;

            namespace Demo;

            public static class Kept
            {
                private static int One(int value) => value + 1;
                private static int Two(int value) => value + 2;
                public static int Go() => One(1) + Two(1);
            }

            [Obfuscation(Exclude = false, Feature = "method-mux", StripAfterObfuscation = false)]
            public static class Merged
            {
                private static int Three(int value) => value + 3;
                private static int Four(int value) => value + 4;
                public static int Go() => Three(1) + Four(1);
            }

            public static class Program
            {
                public static int Run() => Kept.Go() * 100 + Merged.Go();
            }
            """;

        var (result, pass) = await RunWithPolicyAsync(
            source, new SymbolFilterConfig(), ObfuscationAttributeMode.Require);

        Assert.Equal(1, pass.MergedGroupCount);
        var text = await GetTextAsync(result);
        Assert.Contains("private static int One(int value) => value + 1;", text);
        Assert.Contains("private static int Two(int value) => value + 2;", text);
        Assert.DoesNotContain("Three", text);
        Assert.DoesNotContain("Four", text);
        Assert.Equal(509, await TestWorkspaceBuilder.CompileAndInvokeAsync(
            await ReparseAsync(result), "Demo.Program", "Run"));
    }

    [Fact]
    public async Task DocumentsGeneratedByEarlierPasses_AreNotProcessed()
    {
        const string original = """
            namespace Demo;

            public static class Program
            {
                private static int Up(int value) => value + 1;
                private static int Down(int value) => value - 1;
                public static int Run() => Up(1) + Down(1) + Helper.Go();
            }
            """;
        const string generated = """
            namespace Demo;

            internal static class Helper
            {
                private static int Left(int value) => value + 10;
                private static int Right(int value) => value + 20;
                public static int Go() => Left(1) + Right(1);
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(original);
        var policy = new ObfuscationTargetPolicy(new SymbolFilterConfig(), ObfuscationAttributeMode.Ignore);
        policy.Reset(project.Solution);

        // Anything added after the input snapshot counts as pipeline-generated.
        var generatedDocument = project.AddDocument("Helper.cs", SourceText.From(generated));
        var solution = generatedDocument.Project.Solution;

        var pass = new MethodMultiplexer();
        var result = await pass.RunPassAsync(solution, default, policy, renameSafety: null);

        Assert.Equal(1, pass.MergedGroupCount);
        Assert.Equal(
            generated,
            (await result.GetDocument(generatedDocument.Id)!.GetTextAsync()).ToString());
        Assert.DoesNotContain(pass.Refusals, refusal => refusal.Method.Contains("Helper", StringComparison.Ordinal));
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(result));
    }

    [Fact]
    public async Task LinkedDocuments_AreLeftAlone()
    {
        var source = StaticProgram("""
                private static int Target(int value) => value + 1;
                private static int Partner(int value) => value + 2;
            """, "return Target(1) + Partner(1);");

        var solution = TestWorkspaceBuilder.CreateSolution(
            new TestWorkspaceBuilder.TestProjectSpec("First", new[] { source }),
            new TestWorkspaceBuilder.TestProjectSpec("Second", new[] { source }));

        // The same file compiled into two projects.
        const string sharedPath = @"C:\rox-test\Shared.cs";
        foreach (var documentId in solution.Projects.SelectMany(project => project.DocumentIds).ToList())
            solution = solution.WithDocumentFilePath(documentId, sharedPath);

        Assert.All(
            solution.Projects.SelectMany(project => project.Documents),
            document => Assert.Single(document.GetLinkedDocumentIds()));

        var pass = new MethodMultiplexer();
        var result = await pass.RunPassAsync(solution);

        Assert.Equal(0, pass.MergedGroupCount);
        foreach (var document in result.Projects.SelectMany(project => project.Documents))
            Assert.Equal(source, (await document.GetTextAsync()).ToString());
        Assert.Contains(pass.Refusals, refusal =>
            refusal.Reason == MethodMuxRefusalReason.UnsupportedContainingType);
    }

    // ── Options and determinism ─────────────────────────────────────────

    private const string ManyGroupsSource = """
        namespace Demo;

        public static class Program
        {
            private static int A(int value) => value + 1;
            private static int B(int value) => value + 2;
            private static int C(int value) => value + 3;
            private static int D(int value) => value + 4;
            private static int E(int value) => value + 5;

            private static string Left(string text, int pad) => text.PadLeft(pad, '.');
            private static string Right(string text, int width) => text.PadRight(width, '.');

            public static string Run()
                => Left("x", A(1)) + Right("y", B(1)) + C(1) + D(1) + E(1);
        }
        """;

    private const string ManyGroupsExpected = ".xy..456";

    [Fact]
    public async Task ZeroProbability_MergesNothing()
    {
        var project = TestWorkspaceBuilder.CreateProject(ManyGroupsSource);
        var pass = new MethodMultiplexer { Probability = 0 };
        var result = await pass.RunPassAsync(project.Solution);

        Assert.True(pass.EligibleGroupCount >= 2);
        Assert.Equal(0, pass.MergedGroupCount);
        Assert.Equal(ManyGroupsSource, await GetTextAsync(result));
    }

    [Fact]
    public async Task MaxGroupSize_LimitsHowManyMethodsShareOneMergedMethod()
    {
        var (solution, pass) = await AssertEquivalentAsync(
            ManyGroupsSource, ManyGroupsExpected, maxGroupSize: 2);

        // Five int(int) methods split 2 + 2 + 1; the leftover stays as written.
        Assert.Equal(3, pass.MergedGroupCount);
        Assert.Equal(6, pass.MergedMethodCount);

        var root = await GetRootAsync(solution);
        var merged = root.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Where(method => method.DescendantNodes().OfType<DefaultSwitchLabelSyntax>().Any())
            .ToList();
        Assert.Equal(3, merged.Count);
        Assert.All(merged, method =>
            Assert.Equal(2, method.DescendantNodes().OfType<CaseSwitchLabelSyntax>().Count()));

        var leftovers = root.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Count(method => method.Identifier.Text is "A" or "B" or "C" or "D" or "E");
        Assert.Equal(1, leftovers);
    }

    [Fact]
    public async Task InvalidOptions_AreRejected()
    {
        var project = TestWorkspaceBuilder.CreateProject(ManyGroupsSource);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => new MethodMultiplexer { Probability = 101 }.RunPassAsync(project.Solution));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => new MethodMultiplexer { MaxGroupSize = 1 }.RunPassAsync(project.Solution));
    }

    [Fact]
    public async Task SameSeed_ProducesIdenticalText_DifferentSeedsDiffer()
    {
        try
        {
            var first = await RunSeededAsync(ManyGroupsSource, 20261109);
            var second = await RunSeededAsync(ManyGroupsSource, 20261109);
            var third = await RunSeededAsync(ManyGroupsSource, 7);

            Assert.NotEqual(ManyGroupsSource, first);
            Assert.Equal(first, second);
            Assert.NotEqual(first, third);
        }
        finally
        {
            RNG.Reset();
        }
    }

    // ── Pipeline integration ────────────────────────────────────────────

    [Fact]
    public void Registry_PlacesMethodMuxBetweenPInvokeAndDelegateProxy_OffByDefault()
    {
        var registry = ObfuscationPipeline.CreateDefaultRegistry();
        var order = registry.Select(pass => pass.CliName).ToList();

        Assert.Equal(registry.Count, registry.Select(pass => pass.CliName).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(8, registry.Count(pass => pass.EnabledByDefault));

        var mux = registry.Single(pass => pass.CliName == "method-mux");
        Assert.False(mux.EnabledByDefault);
        Assert.Equal(AttributeTargetingSupport.Targetable, mux.AttributeTargeting);

        var index = order.IndexOf("method-mux");
        Assert.True(order.IndexOf("vm") < index);
        Assert.Equal(order.IndexOf("pinvoke") + 1, index);
        Assert.Equal(order.IndexOf("delegate-proxy") - 1, index);
        Assert.True(index < order.IndexOf("string-encrypt"));
        Assert.True(index < order.IndexOf("const-encode"));

        Assert.DoesNotContain(
            ObfuscationPipeline.Build(registry).Passes,
            pass => pass.CliName == "method-mux");
    }

    private const string PipelineSource = """
        using System.Collections.Generic;
        using System.Text;

        namespace Demo;

        public sealed class Ledger
        {
            private readonly List<int> _entries = new List<int>();
            private int _balance;

            private void Deposit(int amount)
            {
                _balance += amount;
                _entries.Add(amount);
            }

            private void Withdraw(int amount)
            {
                if (amount > _balance)
                {
                    _entries.Add(0);
                    return;
                }

                _balance -= amount;
                _entries.Add(-amount);
            }

            private void Fee(int percent) => _balance -= _balance * percent / 100;

            private static int Clamp(int value, int limit) => value > limit ? limit : value;

            private static int Spread(int low, int high)
            {
                var total = 0;
                for (var i = low; i <= high; i++)
                {
                    total += i;
                }

                return total;
            }

            private static int Gcd(int a, int b) => b == 0 ? a : Gcd(b, a % b);

            private static string Label(string name) => "<" + name + ">";

            private static string Shout(string text)
            {
                var builder = new StringBuilder();
                foreach (var c in text)
                {
                    builder.Append(char.ToUpperInvariant(c));
                }

                return builder.ToString();
            }

            public string Summarize()
            {
                Deposit(Clamp(500, 120));
                Withdraw(Spread(1, 5));
                Withdraw(10000);
                Fee(Gcd(84, 36));
                return Label("bal") + _balance + Shout("ok") + _entries.Count;
            }
        }

        public static class Program
        {
            public static string Run() => new Ledger().Summarize();
        }
        """;

    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 20261109)]
    [InlineData(true, 1)]
    [InlineData(true, 20261109)]
    [InlineData(true, 424242)]
    public async Task Pipeline_WithMethodMux_CompilesAndBehavesIdentically(bool everyPass, int seed)
    {
        var project = TestWorkspaceBuilder.CreateProject(PipelineSource);
        var expected = await TestWorkspaceBuilder.CompileAndInvokeAsync(
            project.Solution, "Demo.Program", "Run");
        Assert.Equal("<bal>93OK3", expected);

        var registry = ObfuscationPipeline.CreateDefaultRegistry();
        var enabled = registry
            .Where(pass => everyPass || pass.EnabledByDefault || pass.CliName == "method-mux")
            .Select(pass => pass.CliName)
            .ToList();
        var pipeline = ObfuscationPipeline.Build(registry, enableOnly: enabled);
        Assert.Contains(pipeline.Passes, pass => pass.CliName == "method-mux");

        var context = new PassContext { Solution = project.Solution };
        context.SetOptions(new MethodMuxOptions { Probability = 100 });
        context.SetOptions(new DelegateProxyOptions { ProxyProbability = 100 });
        context.SetOptions(new OpaquePredicateOptions { WrapProbability = 100 });
        context.SetOptions(new ConstantEncoderOptions { EncodeProbability = 100 });
        context.SetOptions(new StringEncryptionOptions
        {
            StateProbability = 100,
            SinkProbability = 100,
            CompareProbability = 100,
        });
        context.SetOptions(new VMOptions { Probability = 100 });

        try
        {
            RNG.Seed(seed);
            await pipeline.ExecuteAsync(context);
        }
        finally
        {
            RNG.Reset();
        }

        var run = registry.OfType<MethodMultiplexingPass>().Single().LastRun!;
        Assert.True(run.MergedGroupCount > 0, "method-mux merged nothing inside the pipeline.");
        Assert.Equal(0, run.RolledBackProjectCount);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(context.Solution));

        var reparsed = await ReparseAsync(context.Solution);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(reparsed));
        Assert.Equal(expected, await TestWorkspaceBuilder.CompileAndInvokeAsync(
            reparsed, "Demo.Program", "Run"));
    }

    // ── Helpers ─────────────────────────────────────────────────────────

    /// <summary>
    /// Runs the pass at full probability and checks the result three ways: the
    /// rewritten trees compile, the serialized text compiles, and the serialized
    /// text returns the same value as the original program.
    /// </summary>
    private static async Task<(Solution Solution, MethodMultiplexer Pass)> AssertEquivalentAsync(
        string source,
        object expected,
        int maxGroupSize = 4)
    {
        var project = TestWorkspaceBuilder.CreateProject(source);
        var original = await TestWorkspaceBuilder.CompileAndInvokeAsync(
            project.Solution, "Demo.Program", "Run");
        Assert.Equal(expected, original);

        var pass = new MethodMultiplexer { Probability = 100, MaxGroupSize = maxGroupSize };
        var result = await pass.RunPassAsync(project.Solution);

        Assert.True(pass.MergedGroupCount > 0, "Expected at least one merged group.");
        Assert.Equal(0, pass.RolledBackProjectCount);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(result));

        var reparsed = await ReparseAsync(result);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(reparsed));
        Assert.Equal(original, await TestWorkspaceBuilder.CompileAndInvokeAsync(
            reparsed, "Demo.Program", "Run"));

        return (result, pass);
    }

    private static async Task<(Solution Solution, MethodMultiplexer Pass)> RunWithPolicyAsync(
        string source,
        SymbolFilterConfig filter,
        ObfuscationAttributeMode mode)
    {
        var project = TestWorkspaceBuilder.CreateProject(source);
        var policy = new ObfuscationTargetPolicy(filter, mode);
        policy.Reset(project.Solution);

        var pass = new MethodMultiplexer();
        var result = await pass.RunPassAsync(project.Solution, default, policy, renameSafety: null);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(result));
        return (result, pass);
    }

    private static async Task<string> RunSeededAsync(string source, int seed)
    {
        var project = TestWorkspaceBuilder.CreateProject(source);
        RNG.Seed(seed);
        var result = await new MethodMultiplexer().RunPassAsync(project.Solution);
        return await GetTextAsync(result);
    }

    /// <summary>Rebuilds the project from the text each document would be written as.</summary>
    private static async Task<Solution> ReparseAsync(Solution solution)
    {
        var texts = new List<string>();
        foreach (var document in solution.Projects.Single().Documents)
            texts.Add((await document.GetTextAsync()).ToString());

        return TestWorkspaceBuilder.CreateProject(texts.ToArray()).Solution;
    }

    private static async Task<string> GetTextAsync(Solution solution)
        => (await solution.Projects.First().Documents
            .Single(document => document.Name.EndsWith("1.cs", StringComparison.Ordinal))
            .GetTextAsync()).ToString();

    private static async Task<SyntaxNode> GetRootAsync(Solution solution)
        => CSharpSyntaxTree.ParseText(await GetTextAsync(solution)).GetRoot();

    private static async Task<Assembly> LoadAssemblyAsync(Solution solution)
    {
        var compilation = (await (await ReparseAsync(solution)).Projects.Single().GetCompilationAsync())!
            .WithAssemblyName("RoXMuxTest_" + Guid.NewGuid().ToString("N"));

        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream);
        Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));
        return Assembly.Load(stream.ToArray());
    }
}
