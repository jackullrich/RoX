using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoX.EncodedLocals;
using Xunit;

namespace RoX.Tests;

[Collection("Global RNG")]
public sealed class EncodedIntegerLocalsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UntrustedMethodImplBinding_KeepsProjectUnchanged(bool options)
    {
        string input=(options?UntrustedMethodImplFixture.Options:UntrustedMethodImplFixture.Attribute)
            + "public static class Work {public static uint Run(){uint n=1;n+=2;return n;}}";
        try
        {
            var project=TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp7_3,input);
            project=project.WithCompilationOptions(((CSharpCompilationOptions)project.CompilationOptions!).WithSpecificDiagnosticOptions(
                new System.Collections.Generic.Dictionary<string,ReportDiagnostic>{{"CS0436",ReportDiagnostic.Suppress}}));
            var expected=await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution,"Work","Run");
            var context=new PassContext{Solution=project.Solution};
            context.SetOptions(new EncodedIntegerLocalsOptions{Probability=100});
            RNG.Seed(42);
            var output=await new EncodedIntegerLocalsPass().ExecuteAsync(context);
            Assert.Single(output.Projects.Single().Documents);
            Assert.Equal(input,(await output.Projects.Single().Documents.Single().GetTextAsync()).ToString());
            Assert.Equal(expected,await TestWorkspaceBuilder.CompileAndInvokeAsync(output,"Work","Run"));
        }
        finally {RNG.Reset();}
    }

    private const string Source = """
        using System;
        using System.Text;
        using System.Threading.Tasks;
        public static class Work
        {
            static int effects;
            static uint Value(uint value) { effects++; return value; }
            static uint Compute(uint seed, uint delta)
            {
                unchecked
                {
                    uint state = Value(seed);
                    state += Value(delta);
                    state = state - Value(seed);
                    state++;
                    --state;
                    state = state * 3u;
                    state -= Value(delta);
                    try
                    {
                        state += 7;
                        if (delta == 1) throw new ArgumentException();
                        state += 3;
                    }
                    catch (ArgumentException) { state -= 2; }
                    finally { state += 11; }
                    return state;
                }
            }
            static uint Initial(long value)
            {
                uint state = checked((uint)value);
                unchecked { state += 5; }
                return state;
            }
            static string Format(uint n)
            {
                unchecked { uint state = n; state += 5; return $"{state:X8}"; }
            }
            static uint CheckedAssignment(uint n)
            {
                uint state = n;
                unchecked { state += 0; }
                checked { state = state + 1; }
                return state;
            }
            static uint Recursive(uint n)
            {
                unchecked
                {
                    uint state = n;
                    if (n != 0) state += Recursive(n - 1);
                    state++;
                    return state;
                }
            }
            static uint ParallelValue(uint n)
            {
                unchecked
                {
                    uint state = n;
                    for (int i = 0; i < 8; i++) { state += n; state--; }
                    return state;
                }
            }
            public static string Run()
            {
                effects = 0;
                var text = new StringBuilder();
                uint[] values = { 0u, 1u, uint.MaxValue, 0x80000000u, 0x7FFFFFFFu, 1234567890u };
                foreach (uint x in values)
                foreach (uint y in values) text.Append(Compute(x, y)).Append(';');
                text.Append(effects);
                foreach (long value in new[] { -1L, 0L, 1L, (long)uint.MaxValue, long.MaxValue })
                {
                    try { text.Append(Initial(value)); }
                    catch (OverflowException) { text.Append("overflow"); }
                }
                uint[] parallel = new uint[32];
                Parallel.For(0, parallel.Length, i => { parallel[i] = ParallelValue((uint)i); });
                foreach (uint value in parallel) text.Append(value).Append(',');
                foreach (uint value in values)
                {
                    try { text.Append(CheckedAssignment(value)); }
                    catch (OverflowException) { text.Append("checked-assignment-overflow"); }
                }
                text.Append(Recursive(10));
                text.Append(Format(uint.MaxValue));
                return text.ToString();
            }
        }
        """;

    [Theory]
    [InlineData(42, false, LanguageVersion.CSharp7_3)]
    [InlineData(1337, true, LanguageVersion.CSharp7_3)]
    [InlineData(99, false, LanguageVersion.CSharp12)]
    [InlineData(1701, true, LanguageVersion.CSharp12)]
    public async Task EncodedStorage_PreservesRuntimeAcrossBoundaries(int seed, bool check, LanguageVersion language)
    {
        try
        {
            var project = TestWorkspaceBuilder.CreateProject(language, Source);
            project = project.WithCompilationOptions(((CSharpCompilationOptions)project.CompilationOptions!).WithOverflowChecks(check));
            var expected = await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Work", "Run");
            var output = await Transform(project.Solution, seed);
            Assert.Equal(2, output.Projects.Single().Documents.Count());
            var root = await output.GetDocument(project.DocumentIds.Single())!.GetSyntaxRootAsync();
            var method = root!.DescendantNodes().OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.ValueText == "Compute");
            var calls = method.DescendantNodes().OfType<InvocationExpressionSyntax>().ToArray();
            var updates = calls.Where(c => c.Expression.ToString().EndsWith(".A", StringComparison.Ordinal)
                || c.Expression.ToString().EndsWith(".S", StringComparison.Ordinal)).ToArray();
            Assert.True(updates.Length >= 7);
            Assert.All(updates, call => Assert.IsType<IdentifierNameSyntax>(call.ArgumentList.Arguments[0].Expression));
            // Initial encode plus a multiplication boundary, rather than encode/decode per update.
            Assert.Equal(2, calls.Count(c => c.Expression.ToString().EndsWith(".E", StringComparison.Ordinal)));
            Assert.Equal(expected, await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(output), "Work", "Run"));
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task EscapingObservableCheckedAndUnprofitableLocals_AreUnchanged()
    {
        const string input = """
            using System;
            using System.Linq;
            using System.Runtime.CompilerServices;
            public static class Ext
            {
                public static void Bump(this ref uint value) { value++; }
                public static uint ReadOnly(this in uint value) { return value; }
            }
            public static class Work
            {
                static uint Read(in uint value) { return value; }
                static void Write(ref uint value) { value = 7; }
                static uint Echo(uint value, [CallerArgumentExpression("value")] string text = "") { return value; }
                public static uint Capture() { uint x = 1; x += 2; Func<uint> f = () => x; return f(); }
                public static uint Local() { uint x = 1; x += 2; uint F() { return x; } return F(); }
                public static uint Query() { uint x = 1; x += 2; var q = from i in new[] { 0 } select x; return q.First(); }
                public static uint Alias() { uint x = 1; ref uint r = ref x; x += 2; r = 7; return x; }
                public static uint RefArg() { uint x = 1; x += 2; Write(ref x); return x; }
                public static uint InArg() { uint x = 1; x += 2; return Read(x); }
                public static uint RefReceiver() { uint x = 1; x += 2; x.Bump(); return x; }
                public static uint InReceiver() { uint x = 1; x += 2; return x.ReadOnly(); }
                public static unsafe uint Address() { uint x = 1; uint* p = &x; x += 2; *p = 7; return x; }
                public static uint Typed() { uint x = 1; TypedReference r = __makeref(x); x += 2; __refvalue(r, uint) = 7; return x; }
                public static uint Checked() { uint x = 1; checked { x += 2; } return x; }
                public static uint UsedIncrement() { uint x = 1; uint y = x++; x += 2; return x + y; }
                public static uint UsedAssignment() { uint x = 1; x += 2; return x = 7; }
                public static uint Mixed() { uint x = 1; x += 2; x *= 3; return x; }
                public static uint NoBenefit() { uint x = 1; return x + 2; }
                public static uint Named() { uint x = 1; x += 2; string n = nameof(x); return x; }
                public static uint Anonymous() { uint x = 1; x += 2; var a = new { x }; return a.x; }
                public static uint Tuple() { uint x = 1; x += 2; var a = (x, y: 3u); return a.x; }
                public static uint Initializer() { uint x = 1; x += 2; return new uint[] { x }[0]; }
                public static uint Observed() { uint x = 1; x += 2; return Echo(x); }
            }
            """;
        try
        {
            var project = TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp12, input);
            project = project.WithCompilationOptions(((CSharpCompilationOptions)project.CompilationOptions!).WithAllowUnsafe(true));
            Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(project.Solution));
            var output = await Transform(project.Solution, 42);
            Assert.Single(output.Projects.Single().Documents);
            Assert.Equal(input, (await output.GetDocument(project.DocumentIds.Single())!.GetTextAsync()).ToString());
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task SourceTextObservers_KeepOriginalStorageAndText()
    {
        const string input = """
            using System;
            using System.Runtime.CompilerServices;
            [InterpolatedStringHandler]
            public struct Handler
            {
                public string Text;
                public Handler(int literalLength, int formattedCount) { Text = ""; }
                public void AppendLiteral(string text) { Text += text; }
                public void AppendFormatted(uint value, [CallerArgumentExpression("value")] string text = "") { Text += text + value; }
            }
            public struct Numbers
            {
                public bool MoveNext() { return false; }
                public uint Current { get { return 0; } }
            }
            public static class Ext
            {
                public static string Text;
                public static Numbers GetEnumerator(this uint value, [CallerArgumentExpression("value")] string text = "")
                { Text = text + value; return new Numbers(); }
            }
            public static class Work
            {
                static string Log(Handler handler) { return handler.Text; }
                static string Echo(uint value, [CallerArgumentExpression("value")] string text = "") { return text + value; }
                static string Direct()
                {
                    uint x = 5;
                    x += 7;
                    return Echo(x);
                }
                static string Foreach()
                {
                    uint x = 5;
                    x += 7;
                    foreach (uint n in x) { }
                    return Ext.Text;
                }
                static string Handled() { uint x = 5; x += 7; return Log($"{x}"); }
                static string Concatenated() { uint x = 5; x += 7; return Log($"a{x}" + $"b{x}"); }
                public static string Run() { return Direct() + "|" + Foreach() + "|" + Handled() + "|" + Concatenated(); }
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

    [Fact]
    public async Task SeedsBudgetsAndDisabledProbability_AreRespected()
    {
        const string input = "public static class Work { public static uint Run(uint n) { uint a=n; uint b=n; uint c=n; a+=1; b+=2; c+=3; return a+b+c; } }";
        try
        {
            var project = TestWorkspaceBuilder.CreateProject(input);
            var first = await Transform(project.Solution, 42, 100, 1);
            Assert.Equal(await Text(first), await Text(await Transform(project.Solution, 42, 100, 1)));
            Assert.NotEqual(await Text(first), await Text(await Transform(project.Solution, 43, 100, 1)));
            string source = (await first.GetDocument(project.DocumentIds.Single())!.GetTextAsync()).ToString();
            Assert.Equal(1, CSharpSyntaxTree.ParseText(source).GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Count(c => c.Expression.ToString().EndsWith(".E", StringComparison.Ordinal)));
            RNG.Seed(42); uint next = RNG.NextUInt32(); RNG.Seed(42);
            var context = new PassContext { Solution = project.Solution };
            context.SetOptions(new EncodedIntegerLocalsOptions { Probability = 0 });
            Assert.Same(project.Solution, await new EncodedIntegerLocalsPass().ExecuteAsync(context));
            Assert.Equal(next, RNG.NextUInt32());
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task ImplicitPinning_LeavesObservableStorageUnencoded()
    {
        const string input = """
            public static class Ext
            {
                public static ref readonly uint GetPinnableReference(this in uint value) { return ref value; }
            }
            public static class Work
            {
                public static unsafe uint Run()
                {
                    uint x = 1;
                    x += 2;
                    fixed (uint* pointer = x) { *pointer = 100; }
                    return x;
                }
            }
            """;
        try
        {
            var project = TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp12, input);
            project = project.WithCompilationOptions(((CSharpCompilationOptions)project.CompilationOptions!).WithAllowUnsafe(true));
            Assert.Equal(100u, await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Work", "Run"));
            var output = await Transform(project.Solution, 42);
            Assert.Single(output.Projects.Single().Documents);
            Assert.Equal(100u, await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(output), "Work", "Run"));
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task DifferentMasksForLoopsAndAssignments_PreserveValues()
    {
        const string input = """
            using System;
            public static class Work
            {
                public static uint Run()
                {
                    unchecked
                    {
                        uint x = uint.MaxValue;
                        uint y = 0x80000000u;
                        uint @event = 13;
                        x += y;
                        y -= x;
                        x = x + y;
                        @event = @event - x;
                        for (int i = 0; i < 4; y++) { x -= y; i++; }
                        x = y + @event;
                        checked { y = (uint)7L; }
                        return x ^ y ^ @event;
                    }
                }
            }
            """;
        try
        {
            var project = TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp7_3, input);
            var expected = await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Work", "Run");
            var output = await Transform(project.Solution, 42);
            Assert.Equal(2, output.Projects.Single().Documents.Count());
            Assert.Equal(expected, await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(output), "Work", "Run"));
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task DynamicAssignmentConversions_RemainImplicitAssignments()
    {
        const string input = """
            using System.Dynamic;
            public sealed class Number : DynamicObject
            {
                public override bool TryConvert(ConvertBinder binder, out object result)
                { result = 7u; return !binder.Explicit; }
            }
            public static class Work
            {
                static uint Initial() { dynamic source = new Number(); uint x = source; x += 2; return x; }
                static uint Assignment() { dynamic source = new Number(); uint x = 0; x = source; x += 2; return x; }
                public static uint Run() { return Initial() + Assignment(); }
            }
            """;
        try
        {
            var project = TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp12, input);
            Assert.Equal(18u, await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Work", "Run"));
            var output = await Transform(project.Solution, 42);
            Assert.Single(output.Projects.Single().Documents);
            Assert.Equal(18u, await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(output), "Work", "Run"));
        }
        finally { RNG.Reset(); }
    }

    [Theory]
    [InlineData(ObfuscationAttributeMode.Honor)]
    [InlineData(ObfuscationAttributeMode.Require)]
    public async Task TargetPolicy_OnlySelectsAllowedMethods(ObfuscationAttributeMode mode)
    {
        const string input = """
            using System.Reflection;
            public static class Work
            {
                [Obfuscation(Exclude = false, Feature = "encoded-locals")]
                public static uint Selected(uint n) { uint x=n; x+=1; return x; }
                [Obfuscation(Exclude = true, Feature = "encoded-locals")]
                public static uint Excluded(uint n) { uint x=n; x+=1; return x; }
                public static uint Outside(uint n) { uint x=n; x+=1; return x; }
            }
            """;
        try
        {
            var project = TestWorkspaceBuilder.CreateProject(input);
            var targets = new TargetSelectorSet(new[] { "M:Work.Selected(System.UInt32)", "M:Work.Excluded(System.UInt32)" }
                .Select(t => TargetSelector.Parse(t, new[] { "encoded-locals" })));
            var context = new PassContext { Solution = project.Solution, AttributeMode = mode, Targets = targets };
            context.SetOptions(new EncodedIntegerLocalsOptions { Probability = 100 });
            RNG.Seed(42);
            var output = await new EncodedIntegerLocalsPass().ExecuteAsync(context);
            var root = await output.GetDocument(project.DocumentIds.Single())!.GetSyntaxRootAsync();
            foreach (var method in root!.DescendantNodes().OfType<MethodDeclarationSyntax>())
                Assert.Equal(method.Identifier.ValueText == "Selected", method.DescendantNodes().OfType<InvocationExpressionSyntax>().Any());
            Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(await Reparse(output)));
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task ShadowedLocalNames_KeepSeparateMasksAndSymbols()
    {
        const string input = """
            public static class Work
            {
                public static uint Run()
                {
                    uint result = 0;
                    { uint x = 1; x += 2; result += x; }
                    { uint x = 4; x += 5; result += x; }
                    return result;
                }
            }
            """;
        try
        {
            var project = TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp7_3, input);
            var output = await Transform(project.Solution, 42);
            Assert.Equal(2, output.Projects.Single().Documents.Count());
            Assert.Equal(12u, await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(output), "Work", "Run"));
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task ExtensionBlockReceivers_KeepOriginalStorage()
    {
        const string input = """
            using System.Runtime.CompilerServices;
            public static class Ext
            {
                extension(in uint value)
                {
                    public uint Mutate { get { Unsafe.AsRef(in value) = 100; return value; } }
                    public uint Change() { Unsafe.AsRef(in value) = 100; return value; }
                }
            }
            public static class Work
            {
                static uint Property() { uint x = 1; x += 2; uint result = x.Mutate; return result + x; }
                static uint Method() { uint x = 1; x += 2; uint result = x.Change(); return result + x; }
                static uint SuppressedProperty() { uint x = 1; x += 2; uint result = x!.Mutate; return result + x; }
                static uint SuppressedMethod() { uint x = 1; x += 2; uint result = x!.Change(); return result + x; }
                static uint CheckedProperty() { uint x = 1; x += 2; uint result = checked(x).Mutate; return result + x; }
                static uint CheckedMethod() { uint x = 1; x += 2; uint result = checked(x).Change(); return result + x; }
                static uint UncheckedProperty() { uint x = 1; x += 2; uint result = unchecked(x).Mutate; return result + x; }
                static uint UncheckedMethod() { uint x = 1; x += 2; uint result = unchecked(x).Change(); return result + x; }
                public static uint Run() { return Property() + Method() + SuppressedProperty() + SuppressedMethod()
                    + CheckedProperty() + CheckedMethod() + UncheckedProperty() + UncheckedMethod(); }
            }
            """;
        try
        {
            var project = TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp14, input);
            Assert.Equal(1600u, await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Work", "Run"));
            var output = await Transform(project.Solution, 42);
            Assert.Single(output.Projects.Single().Documents);
            Assert.Equal(1600u, await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(output), "Work", "Run"));
        }
        finally { RNG.Reset(); }
    }

    [Theory]
    [InlineData(-1, 4)]
    [InlineData(101, 4)]
    [InlineData(50, 0)]
    [InlineData(50, 17)]
    public void InvalidOptions_AreRejected(int probability, int maximum)
        => Assert.Throws<ArgumentOutOfRangeException>(() => new EncodedIntegerLocalsOptions
        { Probability = probability, MaxLocalsPerMethod = maximum }.Validate());

    [Fact]
    public async Task NeighboringPasses_PreserveEncodedStorageRuntime()
    {
        const string input = """
            public static class Work
            {
                public static string Run()
                {
                    uint state = uint.MaxValue;
                    state += 3;
                    state = state - 1;
                    return "value=" + state.ToString();
                }
            }
            """;
        try
        {
            var project = TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp7_3, input);
            var context = new PassContext { Solution = project.Solution };
            context.SetOptions(new EncodedIntegerLocalsOptions { Probability = 100 });
            context.SetOptions(new ConstantEncoderOptions { EncodeProbability = 100 });
            RNG.Seed(42);
            var pipeline = ObfuscationPipeline.Build(ObfuscationPipeline.CreateDefaultRegistry(),
                enableOnly: new[] { "delegate-proxy", "encoded-locals", "string-encrypt", "const-encode", "control-flow", "rename" });
            await pipeline.ExecuteAsync(context);
            Assert.True(context.Solution.Projects.Single().Documents.Count() > 2);
            Assert.Equal("value=1", await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(context.Solution), "Work", "Run"));
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task MultilineUpdates_PreserveFollowingCallerLineNumber()
    {
        const string input = """
            using System.Runtime.CompilerServices;
            public static class Work
            {
                static int Line([CallerLineNumber] int line = 0) { return line; }
                public static string Run()
                {
                    unchecked
                    {
                        uint state =
                            0;
                        state +=
                            1;
                        (state) += // compound
                            2;
                        state = state // operand
                            + // operator
                            3;
                        state // increment
                            ++;
                        return Line() + ":" + state;
                    }
                }
            }
            """;
        try
        {
            var project = TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp7_3, input);
            var expected = await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Work", "Run");
            var output = await Transform(project.Solution, 42);
            Assert.Equal(2, output.Projects.Single().Documents.Count());
            Assert.Equal(expected, await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(output), "Work", "Run"));
        }
        finally { RNG.Reset(); }
    }

    private static async Task<Solution> Transform(Solution input, int seed, int probability = 100, int maximum = 4)
    {
        RNG.Seed(seed);
        var context = new PassContext { Solution = input };
        context.SetOptions(new EncodedIntegerLocalsOptions { Probability = probability, MaxLocalsPerMethod = maximum });
        return await new EncodedIntegerLocalsPass().ExecuteAsync(context);
    }
    private static async Task<string> Text(Solution solution)
    {
        string text = "";
        foreach (var doc in solution.Projects.Single().Documents) text += await doc.GetTextAsync();
        return text;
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
            context.SetOptions(new EncodedIntegerLocalsOptions { Probability = 100 });
            RNG.Seed(42);
            var output = await new EncodedIntegerLocalsPass().ExecuteAsync(context);
            Assert.Equal("n + 1", await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(output), "Program", "Run"));
        }
        finally { RNG.Reset(); }
    }

}
