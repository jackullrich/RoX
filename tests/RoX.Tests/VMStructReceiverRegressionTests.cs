using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CSharp;
using RoX.VMObfuscation;
using Xunit;

namespace RoX.Tests;

/// <summary>
/// Newtonsoft.Json JsonTextReader.WriteCharToBuffer calls <c>_stringBuffer.Append(...)</c>
/// on a field of the mutable struct StringBuffer. Virtualized, the call ran on a boxed
/// copy of the field, so the appended characters were lost and every JSON string with
/// an escape sequence read back as "" (scripts/Test-CorpusRuntime.ps1).
/// </summary>
public sealed class VMStructReceiverRegressionTests
{
    private const string Source = """
        namespace Demo;

        public enum Color { Red, Green }

        public struct Counter
        {
            public int N;
            public int Plain { get; set; }
            public void Inc() { N = N + 1; }
            public readonly int Peek() { return N; }
        }

        public struct Bag : System.Collections.IEnumerable
        {
            public int Count;
            public void Add(int value) { Count = Count + value; }
            public System.Collections.IEnumerator GetEnumerator() { return null!; }
        }

        public static class CounterExtensions
        {
            public static void Bump(this ref Counter counter) { counter.N = counter.N + 1; }
        }

        public class Holder
        {
            private Counter _field;
            private readonly Counter[] _array = new Counter[1];

            public int ViaField()
            {
                int unused = 0;
                _field.Inc();
                _field.Inc();
                return _field.N + unused;
            }

            public int ViaLocal()
            {
                Counter local = new Counter();
                local.Inc();
                local.Inc();
                return local.N;
            }

            public int ViaArray()
            {
                int unused = 0;
                _array[0].Inc();
                _array[0].Inc();
                return _array[0].N + unused;
            }

            public int ViaParameter(Counter counter)
            {
                int unused = 0;
                counter.Inc();
                counter.Inc();
                return counter.N + unused;
            }

            // Found by review: the Add calls have an implicit receiver, the new struct.
            public int ViaCollectionInitializer()
            {
                int unused = 0;
                Bag bag = new Bag { 1, 2 };
                return bag.Count + unused;
            }

            // Found by review: a ref-this extension receiver produced CS1620.
            public int ViaRefExtension()
            {
                Counter local = new Counter();
                local.Bump();
                local.Bump();
                return local.N;
            }

            public int ReadOnlyCalls()
            {
                int value = 41;
                string text = value.ToString();
                int length = text.Length + _field.Peek();
                return length;
            }

            public int ImmutableAndGetterCalls()
            {
                Color color = Color.Green;
                System.ValueTuple<int, int> pair = System.ValueTuple.Create(1, 2);
                Counter local = new Counter();
                string text = color.ToString() + pair.ToString();
                // ValueType.Equals runs on a boxed copy whatever the receiver.
                int same = local.Equals(new Counter()) ? 1 : 0;
                return text.Length + local.Plain + same;
            }

            public static int Run()
            {
                var holder = new Holder();
                return holder.ViaField() * 100000
                    + holder.ViaLocal() * 10000
                    + holder.ViaArray() * 1000
                    + holder.ViaParameter(new Counter()) * 100
                    + holder.ViaCollectionInitializer() * 10
                    + holder.ViaRefExtension();
            }
        }
        """;

    [Fact]
    public async Task VM_KeepsMethodsThatCallMutatingMethodsOnStructVariables()
    {
        var project = TestWorkspaceBuilder.CreateProject(Source);
        var obfuscator = new VMObfuscator { MinStatements = 1 };
        var virtualized = await obfuscator.VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(
            222232,
            await TestWorkspaceBuilder.CompileAndInvokeAsync(virtualized, "Demo.Holder", "Run"));

        var report = obfuscator.LastReport.Methods.ToDictionary(m => m.Method, m => m.Status);
        foreach (var name in new[] { "ViaField", "ViaLocal", "ViaArray", "ViaParameter", "ViaCollectionInitializer", "ViaRefExtension" })
            Assert.NotEqual("virtualized", report.Single(kv => kv.Key.Contains("Holder." + name)).Value);
    }

    [Fact]
    public async Task VM_StillVirtualizesReadOnlyAndImmutableStructCalls()
    {
        var project = TestWorkspaceBuilder.CreateProject(Source);
        var obfuscator = new VMObfuscator { MinStatements = 1 };
        await obfuscator.VirtualizeAsync(project.Solution);

        var report = obfuscator.LastReport.Methods.ToDictionary(m => m.Method, m => m.Status);
        Assert.Equal("virtualized", report.Single(kv => kv.Key.Contains("Holder.ReadOnlyCalls")).Value);
        Assert.Equal("virtualized", report.Single(kv => kv.Key.Contains("Holder.ImmutableAndGetterCalls")).Value);
    }
}

/// <summary>
/// Found by review: the compiler removes a call to a [Conditional] method, arguments
/// included, when its symbol is not defined at the call. The VM evaluates the arguments
/// and the thunk's call is compiled in a generated file under other symbols, so the
/// VM keeps every method that calls a [Conditional] method.
/// </summary>
public sealed class VMConditionalCallRegressionTests
{
    [Fact]
    public async Task VM_KeepsMethodCallingOmittedConditionalMethod()
    {
        const string source = """
            using System.Diagnostics;

            namespace Demo;

            public static class Trace
            {
                [Conditional("ROX_UNDEFINED_SYMBOL")]
                public static void Note(int value) { }
            }

            public class Worker
            {
                private int _calls;

                public int Next()
                {
                    _calls = _calls + 1;
                    return _calls;
                }

                public int Work()
                {
                    int start = 1;
                    Trace.Note(Next());
                    Trace.Note(Next());
                    return start + _calls;
                }

                public int Counted()
                {
                    int start = 1;
                    int next = Next();
                    return start + next;
                }

                public static int Run()
                {
                    return new Worker().Work();
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var obfuscator = new VMObfuscator { MinStatements = 1 };
        var virtualized = await obfuscator.VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(1, await TestWorkspaceBuilder.CompileAndInvokeAsync(virtualized, "Demo.Worker", "Run"));

        var report = obfuscator.LastReport.Methods.ToDictionary(m => m.Method, m => m.Status);
        Assert.NotEqual("virtualized", report.Single(kv => kv.Key.EndsWith("Worker.Work()")).Value);
        Assert.Equal("virtualized", report.Single(kv => kv.Key.EndsWith("Worker.Counted()")).Value);
    }

    // A file-level #define keeps the call in the original, but it does not reach the
    // generated file that holds the thunk, where the call would be dropped.
    [Fact]
    public async Task VM_KeepsMethodCallingConditionalMethodDefinedInFile()
    {
        const string trace = """
            using System.Diagnostics;

            namespace Demo;

            public static class Trace
            {
                public static int Notes;

                [Conditional("ROX_FILE_SYMBOL")]
                public static void Note(int value) { Notes = Notes + value; }
            }
            """;
        const string worker = """
            #define ROX_FILE_SYMBOL
            namespace Demo;

            public class Worker
            {
                public int Work()
                {
                    int start = 1;
                    Trace.Note(10);
                    Trace.Note(20);
                    return start + Trace.Notes;
                }

                public static int Run()
                {
                    return new Worker().Work();
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(trace, worker);
        var obfuscator = new VMObfuscator { MinStatements = 1 };
        var virtualized = await obfuscator.VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(31, await TestWorkspaceBuilder.CompileAndInvokeAsync(virtualized, "Demo.Worker", "Run"));
    }

    // Found by review: a call to a partial method without an implementation is removed
    // by the compiler with its arguments, like a [Conditional] call.
    [Fact]
    public async Task VM_KeepsMethodCallingUnimplementedPartialMethod()
    {
        const string source = """
            namespace Demo;

            public partial class Worker
            {
                private int _calls;

                partial void Log(int value);

                public int Next()
                {
                    _calls = _calls + 1;
                    return _calls;
                }

                public int Work()
                {
                    int start = 1;
                    Log(Next());
                    Log(Next());
                    return start + _calls;
                }

                public static int Run()
                {
                    return new Worker().Work();
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var obfuscator = new VMObfuscator { MinStatements = 1 };
        var virtualized = await obfuscator.VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(1, await TestWorkspaceBuilder.CompileAndInvokeAsync(virtualized, "Demo.Worker", "Run"));
    }

    // Found by review: thunks for C# 14 extension block members named them as static
    // members of the containing class (CS0117).
    [Fact]
    public async Task VM_KeepsExtensionBlockMembersAndTheirCallers()
    {
        const string source = """
            namespace Demo;

            public sealed class Point
            {
                public int X;
            }

            public static class TextExtensions
            {
                extension(string text)
                {
                    public int Twice()
                    {
                        int length = text.Length;
                        int doubled = length * 2;
                        return doubled;
                    }
                }

                extension(Point)
                {
                    public static Point operator +(Point a, Point b) => new Point { X = a.X + b.X };
                }
            }

            public static class Caller
            {
                public static int Run()
                {
                    string value = "abc";
                    int result = value.Twice();
                    return result + Sum();
                }

                // Found by review: an extension operator is reached without naming it.
                public static int Sum()
                {
                    Point a = new Point { X = 10 };
                    Point b = new Point { X = 20 };
                    Point c = a + b;
                    return c.X;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(LanguageVersion.Preview, source);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(project.Solution));
        var obfuscator = new VMObfuscator { MinStatements = 1 };
        var virtualized = await obfuscator.VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(36, await TestWorkspaceBuilder.CompileAndInvokeAsync(virtualized, "Demo.Caller", "Run"));
    }

    // Found by review: with an extension Add, a virtualized collection initializer
    // lost its Add calls and the collection came out empty, with no compile error.
    [Fact]
    public async Task VM_KeepsCollectionInitializerWithExtensionAdd()
    {
        const string source = """
            using System.Collections.Generic;

            namespace Demo;

            public sealed class Bag : System.Collections.IEnumerable
            {
                public List<int> Items = new List<int>();
                public System.Collections.IEnumerator GetEnumerator() { return Items.GetEnumerator(); }
            }

            public static class BagExtensions
            {
                public static void Add(this Bag bag, int value) { bag.Items.Add(value * 10); }
            }

            public static class Caller
            {
                public static int Run()
                {
                    int unused = 0;
                    Bag bag = new Bag { 1, 2, 3 };
                    return bag.Items.Count * 100 + bag.Items[2] + unused;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var obfuscator = new VMObfuscator { MinStatements = 1 };
        var virtualized = await obfuscator.VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(330, await TestWorkspaceBuilder.CompileAndInvokeAsync(virtualized, "Demo.Caller", "Run"));
    }

    // Found by review: the legacy compiler looked up the first member named Add on the
    // created type, so an inherited Add (Dictionary, List subclasses) dropped elements
    // and an overloaded Add called the wrong overload, with no compile error.
    [Fact]
    public async Task VM_KeepsCollectionInitializerWithInheritedOrOverloadedAdd()
    {
        const string source = """
            using System.Collections.Generic;

            namespace Demo;

            public sealed class Headers : Dictionary<string, string>
            {
            }

            public sealed class Numbers : List<int>
            {
            }

            public sealed class Mixed : System.Collections.IEnumerable
            {
                public int Total;
                public void Add(int value) { Total = Total + value; }
                public void Add(string value) { Total = Total + value.Length * 100; }
                public System.Collections.IEnumerator GetEnumerator() { return null!; }
            }

            public static class Caller
            {
                public static int ViaDictionary()
                {
                    int unused = 0;
                    Headers headers = new Headers { { "a", "b" }, { "c", "d" } };
                    return headers.Count + unused;
                }

                public static int ViaList()
                {
                    int unused = 0;
                    Numbers numbers = new Numbers { 1, 2, 3 };
                    return numbers.Count + unused;
                }

                public static int ViaOverloads()
                {
                    int unused = 0;
                    Mixed mixed = new Mixed { 1, "xy" };
                    return mixed.Total + unused;
                }

                public static int Run()
                {
                    return ViaDictionary() * 10000 + ViaList() * 1000 + ViaOverloads();
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var obfuscator = new VMObfuscator { MinStatements = 1 };
        var virtualized = await obfuscator.VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(23201, await TestWorkspaceBuilder.CompileAndInvokeAsync(virtualized, "Demo.Caller", "Run"));
    }
}

// Found by review: the legacy compiler pushed only the written collection-initializer
// elements, skipped index initializers and miscompiled nested member initializers.
// Index initializers returned 0, an Add with an optional or params parameter threw
// (IndexOutOfRangeException, InvalidCastException) and a generic Add failed with
// CS0246. The nested-initializer cases were already kept by an earlier compiler
// failure; they are guards for the refusal now made explicit. Plain checks that a
// field initializer and a single declared Add are still virtualized.
public sealed class VMInitializerShapeRegressionTests
{
    private const string Source = """
        using System.Collections.Generic;

        namespace Demo;

        public sealed class Point { public int X; public int Y; }
        public sealed class Holder
        {
            public List<int> Items { get; } = new List<int>();
            public Point Where { get; } = new Point();
        }
        public sealed class Opt : System.Collections.IEnumerable
        {
            public int Total;
            public void Add(int v, int scale = 7) { Total = Total + v * scale; }
            public System.Collections.IEnumerator GetEnumerator() { return null!; }
        }
        public sealed class Par : System.Collections.IEnumerable
        {
            public int Total;
            public void Add(params int[] v) { Total = Total + v.Length * 10 + v[0]; }
            public System.Collections.IEnumerator GetEnumerator() { return null!; }
        }
        public sealed class Gen : System.Collections.IEnumerable
        {
            public int Total;
            public void Add<T>(T v) { Total = Total + v!.ToString()!.Length; }
            public System.Collections.IEnumerator GetEnumerator() { return null!; }
        }
        public sealed class Idx
        {
            public int Total;
            public int this[string k] { get { return 0; } set { Total = Total + value; } }
        }

        public static class C
        {
            public static int IndexInit() { int u = 0; var d = new Dictionary<string, int> { ["a"] = 1, ["b"] = 2 }; return d.Count + u; }
            public static int IndexInitOwn() { int u = 0; var d = new Idx { ["a"] = 5, ["b"] = 6 }; return d.Total + u; }
            public static int NestedCollection() { int u = 0; var h = new Holder { Items = { 1, 2 } }; return h.Items.Count + u; }
            public static int NestedObject() { int u = 0; var h = new Holder { Where = { X = 3, Y = 4 } }; return h.Where.X * 10 + h.Where.Y + u; }
            public static int Optional() { int u = 0; var o = new Opt { 1, 2 }; return o.Total + u; }
            public static int Params() { int u = 0; var p = new Par { 3 }; return p.Total + u; }
            public static int Generic() { int u = 0; var g = new Gen { 12345, "ab" }; return g.Total + u; }
            public static int Plain() { int u = 0; var p = new Point { X = 2, Y = 9 }; List<int> l = new() { 4, 5 }; return p.X * 100 + p.Y * 10 + l.Count + u; }
        }
        """;

    [Theory]
    [InlineData("IndexInit", 2, false)]
    [InlineData("IndexInitOwn", 11, false)]
    [InlineData("NestedCollection", 2, false)]
    [InlineData("NestedObject", 34, false)]
    [InlineData("Optional", 21, false)]
    [InlineData("Params", 13, false)]
    [InlineData("Generic", 7, false)]
    [InlineData("Plain", 292, true)]
    public async Task VM_KeepsMethodsWithInitializerShapesItCannotCompile(string name, int expected, bool virtualizes)
    {
        // Each case gets a source holding only its own method, so a case that breaks
        // the generated file cannot mask the others.
        var lines = Source.Split('\n')
            .Where(line => !line.Contains("public static int ") || line.Contains(" " + name + "()"));
        var project = TestWorkspaceBuilder.CreateProject(string.Join("\n", lines));
        Assert.Equal(expected, await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Demo.C", name));

        var obfuscator = new VMObfuscator { MinStatements = 1 };
        var virtualized = await obfuscator.VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(expected, await TestWorkspaceBuilder.CompileAndInvokeAsync(virtualized, "Demo.C", name));

        var entry = obfuscator.LastReport.Methods.Single(m => m.Method.EndsWith("C." + name + "()"));
        Assert.Equal(virtualizes, entry.Status == "virtualized");
    }
}

// Found by review. An implicit widening into a nullable type (`long? v = 1`) left the
// boxed int on the stack, and the cast to long? threw InvalidCastException at run
// time. A method with a block-bodied public member and an explicit implementation of
// the same signature (the usual GetEnumerator pair) gave both one stub key, and the
// pass refused its whole output.
public sealed class VMNullableAndExplicitImplementationRegressionTests
{
    [Fact]
    public async Task VM_WidensIntoNullableUnderlyingTypeOrKeepsTheMethod()
    {
        const string source = """
            namespace Demo;

            public sealed class Box<T> { public T Value = default!; }

            public static class C
            {
                public static int Widen()
                {
                    long? v = 1;
                    double? d = 2;
                    Box<long?> b = new Box<long?> { Value = 3 };
                    b.Value = 4;
                    return (int)(v ?? 0) * 1000 + (int)(d ?? 0) * 100 + (int)(b.Value ?? 0) * 10 + (v.HasValue ? 1 : 0);
                }

                public static int Lifted()
                {
                    int? x = 5;
                    int? none = null;
                    long? y = x;
                    long? z = none;
                    return (int)(y ?? 0) * 10 + (z.HasValue ? 1 : 0);
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var obfuscator = new VMObfuscator { MinStatements = 1 };
        var virtualized = await obfuscator.VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(1241, await TestWorkspaceBuilder.CompileAndInvokeAsync(virtualized, "Demo.C", "Widen"));
        Assert.Equal(50, await TestWorkspaceBuilder.CompileAndInvokeAsync(virtualized, "Demo.C", "Lifted"));
        Assert.Contains(obfuscator.LastReport.Methods, m => m.Method.EndsWith("C.Widen()") && m.Status == "virtualized");
    }

    [Fact]
    public async Task VM_VirtualizesPublicMemberAndExplicitImplementationWithOneSignature()
    {
        const string source = """
            using System.Collections;
            using System.Collections.Generic;

            namespace Demo;

            public interface I { int M(); }

            public sealed class Both : I
            {
                public int M() { int a = 1; return a; }
                int I.M() { int a = 2; return a; }
            }

            public sealed class Seq : IEnumerable<int>
            {
                public IEnumerator<int> GetEnumerator() { List<int> items = new List<int>(); items.Add(3); return items.GetEnumerator(); }
                IEnumerator IEnumerable.GetEnumerator() { IEnumerator<int> inner = GetEnumerator(); return inner; }
            }

            public static class C
            {
                public static int Run()
                {
                    Both both = new Both();
                    I viaInterface = both;
                    int total = 0;
                    IEnumerable untyped = new Seq();
                    foreach (object item in untyped) total = total + (int)item;
                    return both.M() * 100 + viaInterface.M() * 10 + total;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var obfuscator = new VMObfuscator { MinStatements = 1 };
        var virtualized = await obfuscator.VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(123, await TestWorkspaceBuilder.CompileAndInvokeAsync(virtualized, "Demo.C", "Run"));
        Assert.Equal(2, obfuscator.LastReport.Methods.Count(m => m.Method.Contains("Both.") && m.Status == "virtualized"));
    }
}

// Found by review: overloads that differ only by ref kind shared one stub key, so the
// stub of M(int) was applied to M(ref int) as well and the pass refused its output.
public sealed class VMRefKindOverloadRegressionTests
{
    [Fact]
    public async Task VM_KeepsOverloadsThatDifferOnlyByRefKindApart()
    {
        const string source = """
            namespace Demo;

            public sealed class R
            {
                public int M(int x) { int a = x + 1; return a; }
                public int M(ref int x) { x = x + 10; return x; }
                public int N(int x) { int a = x + 2; return a; }
                public int N(in int x) { int a = x + 20; return a; }
            }

            public static class C
            {
                public static int Run()
                {
                    R r = new R();
                    int value = 1;
                    int viaRef = r.M(ref value);
                    int viaIn = r.N(in value);
                    return r.M(1) * 1000 + viaRef * 100 + r.N(1) * 10 + viaIn - value;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var obfuscator = new VMObfuscator { MinStatements = 1 };
        var virtualized = await obfuscator.VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(
            await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Demo.C", "Run"),
            await TestWorkspaceBuilder.CompileAndInvokeAsync(virtualized, "Demo.C", "Run"));
        Assert.Contains(obfuscator.LastReport.Methods, m => m.Method.EndsWith("R.M(int)") && m.Status == "virtualized");
    }
}

// Found by review: a call thunk passes arguments by value. A virtualized call to
// M(in int) or M(ref readonly int) bound to an M(int) overload (also through a
// target-typed new and an indexer), and a lone M(in int) read a copy of a field it
// was meant to see change. User-defined operators taking `in` operands are the same.
public sealed class VMInArgumentRegressionTests
{
    private const string Source = """
        namespace Demo;

        public sealed class R
        {
            public int M(int x) { int a = x + 1; return a; }
            public int M(in int x) { int a = x + 20; return a; }
            public int P(int x) { int a = x + 3; return a; }
            public int P(ref readonly int x) { int a = x + 30; return a; }
            public int this[int x] { get { return x + 4; } }
            public int this[in int x] { get { return x + 40; } }
        }

        public sealed class T
        {
            public readonly int Value;
            public T(int x) { Value = x + 5; }
            public T(in int x) { Value = x + 50; }
        }

        public static class S
        {
            public static int F;
            public static int Watch(in int x) { F = 9; return x; }
            public static W A = new W();
            public static W B = new W();
        }

        public sealed class W
        {
            public int X;
            public static int operator +(in W left, W right) { S.A = new W(); S.A.X = 50; return left.X + right.X; }
            public static int operator -(in W value) { S.A = new W(); S.A.X = 50; return value.X; }
            public static implicit operator int(in W value) { S.A = new W(); S.A.X = 50; return value.X; }
        }

        public static class C
        {
            public static int ViaIn() { R r = new R(); int value = 5; return r.M(5) * 100 + r.M(in value); }
            public static int ViaRefReadonly() { R r = new R(); int value = 5; return r.P(5) * 100 + r.P(in value); }
            public static int ViaIndexer() { R r = new R(); int value = 5; return r[5] * 100 + r[in value]; }
            public static int ViaTargetTypedNew() { int value = 5; T t = new(in value); return t.Value; }
            public static int ViaAlias() { S.F = 1; return S.Watch(in S.F); }
            public static int ViaBinaryOperator() { S.A = new W(); S.A.X = 1; S.B.X = 2; return S.A + S.B; }
            public static int ViaUnaryOperator() { S.A = new W(); S.A.X = 1; return -S.A; }
            public static int ViaConversionOperator() { S.A = new W(); S.A.X = 1; int r = S.A; return r; }
        }
        """;

    [Theory]
    [InlineData("ViaIn", 625)]
    [InlineData("ViaRefReadonly", 835)]
    [InlineData("ViaIndexer", 945)]
    [InlineData("ViaTargetTypedNew", 55)]
    [InlineData("ViaAlias", 9)]
    [InlineData("ViaBinaryOperator", 52)]
    [InlineData("ViaUnaryOperator", 50)]
    [InlineData("ViaConversionOperator", 50)]
    public async Task VM_KeepsMethodsPassingInOrRefReadonlyArguments(string name, int expected)
    {
        var project = TestWorkspaceBuilder.CreateProject(Source);
        Assert.Equal(expected, await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Demo.C", name));

        var obfuscator = new VMObfuscator { MinStatements = 1 };
        var virtualized = await obfuscator.VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(expected, await TestWorkspaceBuilder.CompileAndInvokeAsync(virtualized, "Demo.C", name));
        Assert.DoesNotContain(obfuscator.LastReport.Methods, m => m.Method.EndsWith("C." + name + "()") && m.Status == "virtualized");
    }
}

// Found by review: the legacy compiler tested a user type for truth as a non-null
// object and never called its true/false operators, so a condition, ?:, && and ||
// took the wrong path with no compile error.
public sealed class VMTruthOperatorRegressionTests
{
    private const string Source = """
        namespace Demo;

        public sealed class W
        {
            public int X;
            public static bool operator true(W w) { return w.X > 0; }
            public static bool operator false(W w) { return w.X <= 0; }
            public static W operator &(W a, W b) { return new W { X = a.X * 10 + b.X }; }
            public static W operator |(W a, W b) { return new W { X = a.X * 10 + b.X }; }
        }

        public static class C
        {
            public static int ViaIf() { W a = new W { X = 0 }; if (a) return 1; return 2; }
            public static int ViaConditional() { W a = new W { X = 0 }; return a ? 1 : 2; }
            public static int ViaAnd() { W a = new W { X = 1 }; W b = new W { X = 2 }; W z = new W { X = 0 }; return (a && b).X * 100 + (z && b).X; }
            public static int ViaOr() { W a = new W { X = 1 }; W b = new W { X = 2 }; W z = new W { X = 0 }; return (a || b).X * 100 + (z || b).X; }
        }
        """;

    [Theory]
    [InlineData("ViaIf", 2)]
    [InlineData("ViaConditional", 2)]
    [InlineData("ViaAnd", 1200)]
    [InlineData("ViaOr", 102)]
    public async Task VM_KeepsMethodsThatUseUserDefinedTruthOperators(string name, int expected)
    {
        var project = TestWorkspaceBuilder.CreateProject(Source);
        Assert.Equal(expected, await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Demo.C", name));

        var obfuscator = new VMObfuscator { MinStatements = 1 };
        var virtualized = await obfuscator.VirtualizeAsync(project.Solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(expected, await TestWorkspaceBuilder.CompileAndInvokeAsync(virtualized, "Demo.C", name));
    }
}
