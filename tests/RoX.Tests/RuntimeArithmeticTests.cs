using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoX.RuntimeArithmetic;
using Xunit;

namespace RoX.Tests;

[Collection("Global RNG")]
public sealed class RuntimeArithmeticTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UntrustedMethodImplBinding_KeepsProjectUnchanged(bool options)
    {
        string input=(options?UntrustedMethodImplFixture.Options:UntrustedMethodImplFixture.Attribute)
            + "public static class Work {static int Compute(int n){return n+2;}public static int Run()=>Compute(7);}";
        try
        {
            var project=TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp7_3,input);
            project=project.WithCompilationOptions(((CSharpCompilationOptions)project.CompilationOptions!).WithSpecificDiagnosticOptions(
                new System.Collections.Generic.Dictionary<string,ReportDiagnostic>{{"CS0436",ReportDiagnostic.Suppress}}));
            var expected=await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution,"Work","Run");
            var context=new PassContext{Solution=project.Solution};
            context.SetOptions(new RuntimeArithmeticOptions{Probability=100});
            RNG.Seed(42);
            var output=await new RuntimeArithmeticPass().ExecuteAsync(context);
            Assert.Single(output.Projects.Single().Documents);
            Assert.Equal(input,(await output.Projects.Single().Documents.Single().GetTextAsync()).ToString());
            Assert.Equal(expected,await TestWorkspaceBuilder.CompileAndInvokeAsync(output,"Work","Run"));
        }
        finally {RNG.Reset();}
    }

    private const string Source = """
        using System;
        using System.Text;
        public static class Work
        {
            static string log;
            struct Number
            {
                public int Value;
                public static implicit operator int(Number value)
                { log += "convert"; return value.Value; }
            }
            static int Eval(string label, bool fail)
            {
                log += label;
                if (fail) throw new ArgumentException(label);
                return label.Length;
            }
            static uint U(uint x, uint y) { return unchecked((x + y) ^ (x - y)); }
            static int I(int x, int y) { return unchecked((x + y) ^ (x - y)); }
            static int Recurse(int n) { return n == 0 ? 1 : unchecked(Recurse(n - 1) + n); }
            public static string Run()
            {
                var text = new StringBuilder();
                uint[] values = { 0u, 1u, uint.MaxValue, 0x80000000u, 0x7FFFFFFFu, 1234567890u };
                foreach (uint x in values)
                foreach (uint y in values)
                {
                    text.Append(U(x, y)).Append(',');
                    text.Append(I(unchecked((int)x), unchecked((int)y))).Append(';');
                }
                for (int k = 0; k < 3; k++)
                {
                    log = "";
                    try { text.Append(unchecked(Eval("left", k == 1) + Eval("right", k == 2))); }
                    catch (ArgumentException e) { text.Append(e.Message); }
                    finally { text.Append(':').Append(log).Append(';'); }
                }
                text.Append(Recurse(10));
                text.Append($"{I(1, 2) + I(3, 4)}");
                byte b = 255;
                char c = '\uFFFF';
                ushort s = 65535;
                text.Append(b + c).Append(s + b).Append(U(0, 0) + 1);
                log = "";
                Number number = new Number { Value = 7 };
                text.Append(number + Eval("converted-right", false)).Append(log);
                return text.ToString();
            }
        }
        """;

    [Theory]
    [InlineData(42, false, LanguageVersion.CSharp7_3)]
    [InlineData(1337, true, LanguageVersion.CSharp7_3)]
    [InlineData(1701, false, LanguageVersion.CSharp12)]
    [InlineData(99, true, LanguageVersion.CSharp12)]
    public async Task RuntimeOperands_KeepOverflowOrderAndExceptions(int seed, bool check, LanguageVersion language)
    {
        try
        {
            var project = TestWorkspaceBuilder.CreateProject(language, Source);
            project = project.WithCompilationOptions(((CSharpCompilationOptions)project.CompilationOptions!).WithOverflowChecks(check));
            var expected = await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Work", "Run");
            var result = await Transform(project.Solution, seed);
            Assert.Equal(2, result.Projects.Single().Documents.Count());
            string text = (await result.GetDocument(project.DocumentIds.Single())!.GetTextAsync()).ToString();
            Assert.Contains("global::RoXArith", text);
            Assert.Equal(expected, await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(result), "Work", "Run"));
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task UnsupportedBindingsAndDeferredBodies_AreUnchanged()
    {
        const string source = """
            using System;
            using System.Linq;
            using System.Linq.Expressions;
            public struct S { public static S operator +(S a, S b) { return a; } }
            public class Work
            {
                const int Fixed = 1 + 2;
                int field = 1 + 2;
                public int Property { get { return field + 1; } }
                public Work(int n) { field = n + 1; }
                public int Checked(int x, int y) { return checked(x + y); }
                public uint CheckedU(uint x, uint y) { return checked(x - y); }
                public decimal Decimal(decimal x, decimal y) { return x + y; }
                public float Float(float x, float y) { return x + y; }
                public long Long(long x, long y) { return x + y; }
                public dynamic Dynamic(dynamic x, dynamic y) { return x + y; }
                public S Overloaded(S x, S y) { return x + y; }
                public int? Lifted(int? x, int? y) { return x + y; }
                public Expression<Func<int, int>> Tree() { return x => x + 1; }
                public Func<int, int> Delegate() { return x => x + 1; }
                public int Local(int n) { int F(int x) { return x + 1; } return F(n); }
                public object Query(int[] values, int n) { return from v in values select v + n; }
                public int Default(int x = 1 + 2) { const int local = 3 + 4; return local; }
            }
            """;
        try
        {
            var project = TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp7_3, source);
            Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(project.Solution));
            var result = await Transform(project.Solution, 42);
            Assert.Single(result.Projects.Single().Documents);
            Assert.Equal(source, (await result.GetDocument(project.DocumentIds.Single())!.GetTextAsync()).ToString());
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task ProbabilityAndBudget_BoundChangesAndPreserveSeeds()
    {
        const string source = "public static class Work { public static int F(int x, int y) { return x+y+x+y+x+y; } }";
        try
        {
            var input = TestWorkspaceBuilder.CreateProject(source).Solution;
            var a = await Transform(input, 42, 100, 2);
            var b = await Transform(input, 42, 100, 2);
            var c = await Transform(input, 43, 100, 2);
            Assert.Equal(await Text(a), await Text(b));
            Assert.NotEqual(await Text(a), await Text(c));
            var root = await a.Projects.Single().Documents.First().GetSyntaxRootAsync();
            Assert.Equal(2, root!.DescendantNodes().OfType<InvocationExpressionSyntax>().Count());
            RNG.Seed(42);
            uint expected = RNG.NextUInt32();
            RNG.Seed(42);
            var context = new PassContext { Solution = input };
            context.SetOptions(new RuntimeArithmeticOptions { Probability = 0 });
            var none = await new RuntimeArithmeticPass().ExecuteAsync(context);
            Assert.Same(input, none);
            Assert.Equal(expected, RNG.NextUInt32());
        }
        finally { RNG.Reset(); }
    }

    [Theory]
    [InlineData(ObfuscationAttributeMode.Honor)]
    [InlineData(ObfuscationAttributeMode.Require)]
    public async Task TargetPolicy_RestrictsMethodsAndHonorsExclusions(ObfuscationAttributeMode mode)
    {
        const string source = """
            using System.Reflection;
            public static class Work
            {
                [Obfuscation(Exclude = false, Feature = "runtime-arithmetic")]
                public static int Selected(int x, int y) { return x + y; }
                [Obfuscation(Exclude = true, Feature = "runtime-arithmetic")]
                public static int Excluded(int x, int y) { return x + y; }
                public static int Outside(int x, int y) { return x + y; }
            }
            """;
        try
        {
            var input = TestWorkspaceBuilder.CreateProject(source).Solution;
            var targets = new TargetSelectorSet(new[] { "M:Work.Selected(System.Int32,System.Int32)", "M:Work.Excluded(System.Int32,System.Int32)" }
                .Select(t => TargetSelector.Parse(t, new[] { "runtime-arithmetic" })));
            var context = new PassContext { Solution = input, AttributeMode = mode, Targets = targets };
            context.SetOptions(new RuntimeArithmeticOptions { Probability = 100 });
            RNG.Seed(42);
            var output = await new RuntimeArithmeticPass().ExecuteAsync(context);
            var root = await output.GetDocument(input.Projects.Single().DocumentIds.Single())!.GetSyntaxRootAsync();
            foreach (var method in root!.DescendantNodes().OfType<MethodDeclarationSyntax>())
                Assert.Equal(method.Identifier.ValueText == "Selected", method.DescendantNodes().OfType<InvocationExpressionSyntax>().Any());
            Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(await Reparse(output)));
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task NeighboringPasses_PreserveSerializedRuntimeResults()
    {
        const string input = """
            public static class Work
            {
                static uint Mix(uint x, uint y) { return unchecked((x + y) ^ (x - y)); }
                public static string Run()
                {
                    uint x = 0xFEDCBA98u;
                    uint y = 0x87654321u;
                    uint result = Mix(x, y);
                    return "value=" + result;
                }
            }
            """;
        try
        {
            var project = TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp7_3, input);
            var expected = await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Work", "Run");
            var context = new PassContext { Solution = project.Solution };
            context.SetOptions(new RuntimeArithmeticOptions { Probability = 100 });
            context.SetOptions(new ConstantEncoderOptions { EncodeProbability = 100 });
            var pipeline = ObfuscationPipeline.Build(ObfuscationPipeline.CreateDefaultRegistry(),
                enableOnly: new[] { "delegate-proxy", "runtime-arithmetic", "string-encrypt", "const-encode", "control-flow", "rename" });
            RNG.Seed(42);
            await pipeline.ExecuteAsync(context);
            Assert.True(context.Solution.Projects.Single().Documents.Count() > 2);
            Assert.Equal(expected, await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(context.Solution), "Work", "Run"));
        }
        finally { RNG.Reset(); }
    }

    [Theory]
    [InlineData(-1, 128)]
    [InlineData(101, 128)]
    [InlineData(50, 0)]
    [InlineData(50, 1025)]
    public void InvalidLimits_AreRejected(int probability, int sites)
        => Assert.Throws<ArgumentOutOfRangeException>(() => new RuntimeArithmeticOptions
        { Probability = probability, MaxSitesPerDocument = sites }.Validate());

    [Fact]
    public async Task CallerArgumentExpressions_KeepObservedSourceText()
    {
        const string input = """
            using System.Runtime.CompilerServices;
            public class Box
            {
                public string Text;
                public Box(int n, [CallerArgumentExpression("n")] string text = "") { Text = text; }
                public string this[int index, [CallerArgumentExpression("index")] string text = ""] { get { return text; } }
            }
            public static class Ext
            {
                public static string Describe(this int value, [CallerArgumentExpression("value")] string text = "") { return text; }
            }
            public static class Work
            {
                static string Echo(int value, [CallerArgumentExpression("value")] string text = "") { return text; }
                public static string Run()
                {
                    int x = 10, y = 20;
                    Box inferred = new(x + y);
                    Box box = new Box(0);
                    return Echo(x + y) + "|" + (x + y).Describe() + "|" + new Box(x + y).Text
                        + "|" + inferred.Text + "|" + box[x + y] + "|" + box?[x + y];
                }
            }
            """;
        try
        {
            var project = TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp12, input);
            var expected = await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Work", "Run");
            var output = await Transform(project.Solution, 42);
            Assert.Single(output.Projects.Single().Documents);
            Assert.Equal(expected, await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(output), "Work", "Run"));
        }
        finally { RNG.Reset(); }
    }

    private static async Task<Solution> Transform(Solution input, int seed, int probability = 100, int sites = 128)
    {
        RNG.Seed(seed);
        var context = new PassContext { Solution = input };
        context.SetOptions(new RuntimeArithmeticOptions { Probability = probability, MaxSitesPerDocument = sites });
        return await new RuntimeArithmeticPass().ExecuteAsync(context);
    }

    [Fact]
    public async Task ImplicitCalls_KeepObservedArgumentText()
    {
        const string input = """
            using System.Collections;
            using System.Runtime.CompilerServices;
            [InterpolatedStringHandler]
            public struct Handler
            {
                public string Text;
                public Handler(int literalLength, int formattedCount) { Text = ""; }
                public void AppendLiteral(string text) { Text += text; }
                public void AppendFormatted(int value, [CallerArgumentExpression("value")] string text = "") { Text += text; }
            }
            public class Bag : IEnumerable
            {
                public string Text = "";
                public void Add(int value, [CallerArgumentExpression("value")] string text = "") { Text += text; }
                public IEnumerator GetEnumerator() { return new int[0].GetEnumerator(); }
            }
            public static class Work
            {
                static string Log(Handler handler) { return handler.Text; }
                public static string Run()
                {
                    int x = 1, y = 2;
                    var bag = new Bag { x + y };
                    return Log($"{x + y}") + "|" + Log($"a{x + y}" + $"b{y + x}") + "|" + bag.Text;
                }
            }
            """;
        try
        {
            var project = TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp12, input);
            var expected = await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Work", "Run");
            var output = await Transform(project.Solution, 42);
            Assert.Equal(expected, await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(output), "Work", "Run"));
        }
        finally { RNG.Reset(); }
    }

    private static async Task<string> Text(Solution solution)
    {
        string text = "";
        foreach (var doc in solution.Projects.Single().Documents) text += await doc.GetTextAsync();
        return text;
    }

    [Fact]
    public async Task ForeachPatternCalls_KeepCollectionSourceText()
    {
        const string input = """
            using System.Runtime.CompilerServices;
            public static class Enumerators
            {
                public static string Captured;
                public static Numbers GetEnumerator(this int value, [CallerArgumentExpression("value")] string text = "")
                { Captured = text; return new Numbers(); }
                public static Pairs GetEnumerator(this uint value, [CallerArgumentExpression("value")] string text = "")
                { Captured = text; return new Pairs(); }
            }
            public struct Numbers
            {
                public bool MoveNext() { return false; }
                public int Current { get { return 0; } }
            }
            public struct Pairs
            {
                public bool MoveNext() { return false; }
                public (int, int) Current { get { return (0, 0); } }
            }
            public static class Work
            {
                public static string Run()
                {
                    int x = 1, y = 2;
                    uint u = 3, v = 4;
                    foreach (int n in x + y) { }
                    string first = Enumerators.Captured;
                    foreach (var (a, b) in u + v) { }
                    return first + "|" + Enumerators.Captured;
                }
            }
            """;
        try
        {
            var project = TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp12, input);
            var expected = await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Work", "Run");
            var output = await Transform(project.Solution, 42);
            Assert.Equal(expected, await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(output), "Work", "Run"));
        }
        finally { RNG.Reset(); }
    }

    private static async Task<Solution> Reparse(Solution solution)
    {
        foreach (var doc in solution.Projects.Single().Documents.ToArray())
            solution = solution.WithDocumentSyntaxRoot(doc.Id, CSharpSyntaxTree.ParseText(
                await doc.GetTextAsync(), (CSharpParseOptions)doc.Project.ParseOptions!).GetRoot());
        return solution;
    }
    [Fact]
    public async Task SourceDefaultHandler_PreservesObservedExpressionText()
    {
        try
        {
            var project = TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp12, UntrustedDefaultHandlerFixture.Source);
            var context = new PassContext { Solution = project.Solution };
            context.SetOptions(new RuntimeArithmeticOptions { Probability = 100 });
            RNG.Seed(42);
            var output = await new RuntimeArithmeticPass().ExecuteAsync(context);
            Assert.Equal("n + 1", await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(output), "Program", "Run"));
        }
        finally { RNG.Reset(); }
    }

}
