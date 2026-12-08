using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoX.ControlFlow;
using Xunit;

namespace RoX.Tests;

[Collection("Global RNG")]
public sealed class BasicBlockControlFlowTests
{
    private const string Source = """
        public static class Work
        {
            static int effects;
            static int Value(int value) { effects += 3; return value; }
            static bool Less(int x, int y) { effects += 5; return x < y; }
            static int Compute(int n)
            {
                int sum = Value(n);
                int j = 0;
                for (int i = Value(0); Less(i, n); i++, Value(0))
                {
                    if (i == 1) continue;
                    if (i == 5) break;
                    int step = Value(i);
                    if ((i & 1) == 0) sum += step;
                    else { sum -= step; if (n == 4) return sum; }
                    while (Less(j, i))
                    {
                        j++;
                        if (j == 2) continue;
                        sum += j;
                        if (j == 4) break;
                    }
                }
                do
                {
                    j--;
                    if (j == 2) continue;
                    sum += j;
                } while (Less(0, j));
                if (n < 0) return -sum;
                return sum;
            }
            public static string Run()
            {
                effects = 0;
                int total = 0;
                for (int n = -1; n < 9; n++) total += Compute(n);
                return total + ":" + effects;
            }
        }
        """;

    [Theory]
    [MemberData(nameof(ControlFlowVariationTests.Variants), MemberType = typeof(ControlFlowVariationTests))]
    public async Task Graphs_PreserveBranchesBackEdgesAndTransfers(ControlFlowDispatcher shape, ControlFlowLoop loop,
        ControlFlowCondition condition, int depth, int shares)
    {
        try
        {
            var project = TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp7_3, Source);
            project = project.WithCompilationOptions(((CSharpCompilationOptions)project.CompilationOptions!).WithOverflowChecks(true));
            var expected = await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Work", "Run");
            RNG.Seed(1701 + depth * 10 + shares);
            var result = await new ControlFlowPass(new ControlFlowOptions
            {
                BasicBlocks = true, Dispatcher = shape, Loop = loop, Condition = condition,
                Depth = depth, StateVariables = shares
            }).RunPassAsync(project.Solution);
            var root = await result.GetDocument(project.DocumentIds.Single())!.GetSyntaxRootAsync();
            var method = root!.DescendantNodes().OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.ValueText == "Compute");
            var loops = method.DescendantNodes().OfType<StatementSyntax>().Where(IsLoop).ToArray();
            Assert.Single(loops); // Three source loops were lowered, not kept as atomic states.
            Assert.Equal(loop switch
            {
                ControlFlowLoop.For => SyntaxKind.ForStatement,
                ControlFlowLoop.DoWhile => SyntaxKind.DoStatement,
                _ => SyntaxKind.WhileStatement
            }, loops[0].Kind());
            Assert.DoesNotContain(method.DescendantNodes().OfType<BreakStatementSyntax>(), _ => true);
            Assert.Contains(method.Body!.Statements.OfType<LocalDeclarationStatementSyntax>(), d =>
                d.Declaration.Variables.Any(v => v.Identifier.ValueText.StartsWith("__rox_bb", StringComparison.Ordinal)));
            Assert.Equal(expected, await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(result), "Work", "Run"));
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task ExceptionAndCleanupRegions_KeepAbruptTransfersAtomic()
    {
        const string input = """
            using System;
            public static class Work
            {
                static int effects;
                sealed class Resource : IDisposable { public void Dispose() { effects += 100; } }
                static int Compute(int n)
                {
                    int sum = 0;
                    for (int i = 0; i < 5; i++)
                    {
                        try
                        {
                            if (i == 1) continue;
                            if (i == 4) break;
                            using (var resource = new Resource())
                            {
                                sum += i;
                                if (i == n) return sum;
                                if (n == 9) throw new ArgumentException();
                            }
                        }
                        catch (ArgumentException) { sum -= 1; }
                        finally { effects += 7; }
                    }
                    return sum;
                }
                public static int Run()
                {
                    effects = 0;
                    return Compute(2) + Compute(9) + Compute(8) + effects;
                }
            }
            """;
        try
        {
            var project = TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp7_3, input);
            var expected = await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Work", "Run");
            var result = await Transform(project.Solution, 42);
            var root = await result.GetDocument(project.DocumentIds.Single())!.GetSyntaxRootAsync();
            var method = root!.DescendantNodes().OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.ValueText == "Compute");
            Assert.Single(method.DescendantNodes().OfType<ForStatementSyntax>());
            Assert.Single(method.DescendantNodes().OfType<WhileStatementSyntax>()); // Dispatcher plus original atomic for.
            Assert.Single(method.DescendantNodes().OfType<TryStatementSyntax>());
            Assert.Single(method.DescendantNodes().OfType<UsingStatementSyntax>());
            Assert.Equal(expected, await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(result), "Work", "Run"));
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task RefLikeBodyScope_StaysInsideAnAtomicBlock()
    {
        const string input = """
            using System;
            public static class Work
            {
                public static int Run()
                {
                    int total = 0;
                    for (int i = 0; i < 4; i++)
                    {
                        Span<int> buffer = stackalloc int[2];
                        buffer[0] = i;
                        total += buffer[0];
                    }
                    return total;
                }
            }
            """;
        try
        {
            var project = TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp7_3, input);
            var result = await Transform(project.Solution, 42);
            var root = await result.GetDocument(project.DocumentIds.Single())!.GetSyntaxRootAsync();
            Assert.Empty(root!.DescendantNodes().OfType<ForStatementSyntax>());
            var span = root.DescendantNodes().OfType<LocalDeclarationStatementSyntax>()
                .Single(d => d.Declaration.Type.ToString().StartsWith("Span", StringComparison.Ordinal));
            Assert.IsType<StackAllocArrayCreationExpressionSyntax>(span.Declaration.Variables.Single().Initializer!.Value);
            Assert.NotSame(root.DescendantNodes().OfType<MethodDeclarationSyntax>().Single().Body, span.Parent);
            Assert.Equal(6, await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(result), "Work", "Run"));
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task LocalScopesInitializationAndShadowing_PreserveValues()
    {
        const string input = """
            public static class Work
            {
                static int field = 7;
                static int effects;
                static int Next() { effects++; return effects; }
                public static int Run()
                {
                    effects = 0;
                    int total = 0;
                    { int field = Next(), other = Next(); total += field + other; }
                    { int field = Next(); total += field; }
                    for (int i = 0; i < 3; i++)
                    {
                        int field = Next();
                        total += field + i;
                    }
                    for (int i = 0; i < 2; i++) total += i;
                    return total + field + effects;
                }
            }
            """;
        try
        {
            var project = TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp12, input);
            var expected = await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Work", "Run");
            var result = await Transform(project.Solution, 42);
            var root = await result.GetDocument(project.DocumentIds.Single())!.GetSyntaxRootAsync();
            Assert.Empty(root!.DescendantNodes().OfType<ForStatementSyntax>());
            Assert.Equal(expected, await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(result), "Work", "Run"));
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task SourceContractsEscapesAndUnsupportedScopes_AreUnchanged()
    {
        const string input = """
            using System;
            using System.Runtime.CompilerServices;
            public static class Work
            {
                static string Echo(int n, [CallerArgumentExpression("n")] string text = "") { return text; }
                static int Line([CallerLineNumber] int n = 0) { return n; }
                public static string Observed() { int x = 1; x += 2; return Echo(x); }
                public static int Number() { int x = 1; if (x == 1) x++; return x + Line(); }
                public static string Named() { int x = 1; if (x > 0) x++; return nameof(x); }
                public static int Captured() { int x = 1; Func<int> f = () => x; x++; return f(); }
                public static int Pattern(object o) { if (o is int x) return x; return 0; }
                public static int Out(out int n) { n = 1; if (n > 0) n++; return n; }
                public static ref int Reference(ref int n) { n++; n++; return ref n; }
                public static int Alias() { int n = 1; ref int r = ref n; n++; r++; return n; }
                public static int Jump() { int n = 0; again: n++; if (n < 3) goto again; return n; }
            }
            """;
        try
        {
            var project = TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp12, input);
            var result = await Transform(project.Solution, 42);
            Assert.Equal(input, (await result.GetDocument(project.DocumentIds.Single())!.GetTextAsync()).ToString());
        }
        finally { RNG.Reset(); }
    }

    [Theory]
    [InlineData("int x=1; System.Func<int> f=()=>x; x++; return f();")]
    [InlineData("object o=1; if(o is int x) return x; return 0;")]
    [InlineData("int n=1; ref int r=ref n; n++; r++; return n;")]
    [InlineData("int n=0; again: n++; if(n<3) goto again; return n;")]
    [InlineData("int n=1; if(n>0)n++; return nameof(n).Length;")]
    [InlineData("dynamic n=1; if(n>0)n++; return n.GetHashCode();")]
    public async Task UnsupportedMethods_AreIndependentlyUnchanged(string body)
    {
        string input="public static class Work { public static int Run() { "+body+" } }";
        try
        {
            var project=TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp12,input);
            Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(project.Solution));
            var result=await Transform(project.Solution,42);
            Assert.Equal(input,(await result.GetDocument(project.DocumentIds.Single())!.GetTextAsync()).ToString());
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task BudgetAndFixedSeeds_AreRespected()
    {
        try
        {
            var project = TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp7_3, Source);
            var first = await Transform(project.Solution, 42);
            Assert.Equal(await Text(first), await Text(await Transform(project.Solution, 42)));
            Assert.NotEqual(await Text(first), await Text(await Transform(project.Solution, 43)));
            const string big = "public static class Work { public static int Run() { int n=0; "
                + "n++;n++;n++;n++;n++;n++;n++;n++;n++;n++;n++;n++;return n; } }";
            var limited = TestWorkspaceBuilder.CreateProject(big);
            var output = await Transform(limited.Solution, 42, 8);
            Assert.Equal(big, (await output.GetDocument(limited.DocumentIds.Single())!.GetTextAsync()).ToString());
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task ArrayLoopsCustomTruthAndMissingForCondition_PreserveBehavior()
    {
        const string input = """
            public struct Truth
            {
                public int Value;
                public static int Tests;
                public static bool operator true(Truth value) { Tests++; return value.Value > 0; }
                public static bool operator false(Truth value) { Tests++; return value.Value <= 0; }
            }
            public static class Work
            {
                static int Sum(int[] values)
                {
                    int sum = 0;
                    for (int i = 0; i < values.Length; i++) sum += values[i];
                    return sum;
                }
                static int Choose(Truth value)
                {
                    int result = 0;
                    while (value) { result++; value.Value--; }
                    if (value) result += 100; else result += 7;
                    return result;
                }
                static int Infinite()
                {
                    int sum = 0;
                    for (;;) { sum++; if (sum < 4) continue; return sum; }
                }
                public static int Run()
                {
                    Truth.Tests = 0;
                    return Sum(new[] { 1, 2, 3 }) + Choose(new Truth { Value = 3 }) + Infinite() + Truth.Tests;
                }
            }
            """;
        try
        {
            var project = TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp7_3, input);
            var expected = await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Work", "Run");
            var result = await Transform(project.Solution, 42);
            var root = await result.GetDocument(project.DocumentIds.Single())!.GetSyntaxRootAsync();
            Assert.Empty(root!.DescendantNodes().OfType<ForStatementSyntax>());
            Assert.Equal(expected, await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(result), "Work", "Run"));
        }
        finally { RNG.Reset(); }
    }

    [Theory]
    [InlineData(ObfuscationAttributeMode.Honor)]
    [InlineData(ObfuscationAttributeMode.Require)]
    public async Task Targeting_PreservesUnselectedMethods(ObfuscationAttributeMode mode)
    {
        const string input = """
            using System.Reflection;
            public static class Work
            {
                [Obfuscation(Exclude = false, Feature = "control-flow")]
                public static int Selected(int n) { int sum=0; while(n>0) { sum+=n; n--; } return sum; }
                [Obfuscation(Exclude = true, Feature = "control-flow")]
                public static int Excluded(int n) { int sum=0; while(n>0) { sum+=n; n--; } return sum; }
                public static int Outside(int n) { int sum=0; while(n>0) { sum+=n; n--; } return sum; }
            }
            """;
        try
        {
            var project = TestWorkspaceBuilder.CreateProject(input);
            var targets = new TargetSelectorSet(new[] { "M:Work.Selected(System.Int32)", "M:Work.Excluded(System.Int32)" }
                .Select(t => TargetSelector.Parse(t, new[] { "control-flow" })));
            var context = new PassContext { Solution = project.Solution, AttributeMode = mode, Targets = targets };
            context.SetOptions(new ControlFlowOptions { BasicBlocks = true, Loop = ControlFlowLoop.While });
            RNG.Seed(42);
            var output = await new ControlFlowObfuscationPass().ExecuteAsync(context);
            var root = await output.GetDocument(project.DocumentIds.Single())!.GetSyntaxRootAsync();
            foreach (var method in root!.DescendantNodes().OfType<MethodDeclarationSyntax>())
                Assert.Equal(method.Identifier.ValueText == "Selected", method.DescendantTokens().Any(t => t.ValueText.StartsWith("__rox_bb", StringComparison.Ordinal)));
            Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(await Reparse(output)));
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task NeighboringPasses_KeepSerializedRuntimeResults()
    {
        const string input = """
            public static class Work
            {
                public static string Run()
                {
                    int sum = 0;
                    for (int i = 0; i < 4; i++) { if (i == 1) continue; sum += i; }
                    return "sum=" + sum;
                }
            }
            """;
        try
        {
            var project = TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp7_3, input);
            var context = new PassContext { Solution = project.Solution };
            context.SetOptions(new ControlFlowOptions { BasicBlocks = true });
            context.SetOptions(new ConstantEncoderOptions { EncodeProbability = 100 });
            var pipeline = ObfuscationPipeline.Build(ObfuscationPipeline.CreateDefaultRegistry(),
                enableOnly: new[] { "delegate-proxy", "string-encrypt", "const-encode", "control-flow", "rename" });
            RNG.Seed(42);
            await pipeline.ExecuteAsync(context);
            Assert.Equal("sum=5", await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(context.Solution), "Work", "Run"));
        }
        finally { RNG.Reset(); }
    }

    [Theory]
    [InlineData(7)]
    [InlineData(1025)]
    public async Task InvalidGraphLimits_AreRejected(int limit)
        => await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            new ControlFlowPass(new ControlFlowOptions { BasicBlocks = true, MaxBasicBlocks = limit })
                .RunPassAsync(TestWorkspaceBuilder.CreateProject(Source).Solution));

    [Fact]
    public async Task SourceDefaultHandler_KeepsObservedExpressionText()
    {
        try
        {
            var project = TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp12, UntrustedDefaultHandlerFixture.Source);
            Assert.Equal("n + 1", await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Program", "Run"));
            var output = await Transform(project.Solution, 42);
            Assert.Equal("n + 1", await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(output), "Program", "Run"));
        }
        finally { RNG.Reset(); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ImplicitAndInitializerContracts_ProtectWholeDocument(int kind)
    {
        string contract = kind switch
        {
            0 => """
                public class Bag : System.Collections.IEnumerable
                {
                    public string Text = "";
                    public void Add(int value, [CallerArgumentExpression("value")] string text = "") { Text += text; }
                    public System.Collections.IEnumerator GetEnumerator() { return new int[0].GetEnumerator(); }
                }
                public static class Work
                {
                    static string Observe(Bag bag) { return bag.Text; }
                    public static string Run() { int x=1; for(int i=0;i<2;i++) x++; return Observe(new Bag { x }); }
                }
                """,
            1 => """
                public struct Numbers
                {
                    public bool MoveNext() { return false; }
                    public int Current { get { return 0; } }
                }
                public static class Ext
                {
                    public static int Line;
                    public static Numbers GetEnumerator(this int value, [CallerLineNumber] int line = 0)
                    { Line = line; return new Numbers(); }
                }
                public static class Work
                {
                    public static string Run() { foreach(int n in 1) {} return Ext.Line.ToString(); }
                }
                """,
            2 => """
                public static class Work
                {
                    static int Read([CallerLineNumber] int line=0) { return line; }
                    static int observed = Read();
                    public static string Run() { return observed.ToString(); }
                }
                """,
            _ => """
                public class LineAttribute : System.Attribute
                {
                    public int Number;
                    public LineAttribute([CallerLineNumber] int line=0) { Number=line; }
                }
                [Line]
                public static class Work
                {
                    public static string Run() { return ((LineAttribute)System.Attribute.GetCustomAttribute(typeof(Work),typeof(LineAttribute))).Number.ToString(); }
                }
                """
        };
        string input = "using System.Runtime.CompilerServices;\n"
            + "public static class Other { public static int Eligible(int n) { int sum=0; for(int i=0;i<n;i++) sum+=i; return sum; } }\n"
            + contract;
        try
        {
            var project = TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp12, input);
            var expected = await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Work", "Run");
            var result = await Transform(project.Solution, 42);
            Assert.Equal(input, (await result.GetDocument(project.DocumentIds.Single())!.GetTextAsync()).ToString());
            Assert.Equal(expected, await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(result), "Work", "Run"));
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task NestedDeclarationAttributes_ProtectDocument()
    {
        const string input = """
            using System;
            using System.Linq;
            using System.Reflection;
            using System.Runtime.CompilerServices;
            public class LineAttribute : Attribute
            {
                public int Number;
                public LineAttribute([CallerLineNumber] int line=0) { Number=line; }
            }
            public static class Other { public static int Eligible(int n) { int sum=0; for(int i=0;i<n;i++) sum+=i; return sum; } }
            public static class Work
            {
                public static int Run()
                {
                    [Line] static int Local() { return 1; }
                    Local();
                    return typeof(Work).GetMethods(BindingFlags.NonPublic|BindingFlags.Static)
                        .Select(m=>m.GetCustomAttribute<LineAttribute>()).Single(a=>a!=null).Number;
                }
            }
            """;
        try
        {
            var project=TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp12,input);
            var expected=await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution,"Work","Run");
            var result=await Transform(project.Solution,42);
            Assert.Equal(input,(await result.GetDocument(project.DocumentIds.Single())!.GetTextAsync()).ToString());
            Assert.Equal(expected,await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(result),"Work","Run"));
        }
        finally { RNG.Reset(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImplicitPatternDisposal_PreservesCallerLine(bool declaration)
    {
        string use = declaration ? "using var resource = new Resource();" : "using(new Resource()) {}";
        string input = """
            using System.Runtime.CompilerServices;
            public ref struct Resource
            {
                public void Dispose([CallerLineNumber] int line=0) { Work.Line=line; }
            }
            public static class Other { public static int Eligible(int n) { int sum=0; for(int i=0;i<n;i++) sum+=i; return sum; } }
            public static class Work
            {
                public static int Line;
                static void Use() { USE }
                public static int Run() { Use(); return Line; }
            }
            """.Replace("USE", use);
        try
        {
            var project=TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp12, input);
            var expected=await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution,"Work","Run");
            var result=await Transform(project.Solution,42);
            Assert.Equal(input,(await result.GetDocument(project.DocumentIds.Single())!.GetTextAsync()).ToString());
            Assert.Equal(expected,await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(result),"Work","Run"));
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task ReentrancyConcurrencyAndVoidFallthrough_PreserveResults()
    {
        const string input = """
            using System.Threading.Tasks;
            public static class Work
            {
                static int Recursive(int n)
                {
                    int sum = n;
                    for (int i = 0; i < 2; i++) sum += i;
                    if (n > 0) sum += Recursive(n - 1);
                    return sum;
                }
                static void Change(ref int n)
                {
                    n += 1;
                    if (n > 1) n += 2;
                    n += 3;
                }
                public static string Run()
                {
                    int[] results = new int[16];
                    Parallel.For(0, results.Length, i => { results[i] = Recursive(i % 5); Change(ref results[i]); });
                    return string.Join(",", results);
                }
            }
            """;
        try
        {
            var project = TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp7_3, input);
            var expected = await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Work", "Run");
            var result = await Transform(project.Solution, 42);
            var root = await result.GetDocument(project.DocumentIds.Single())!.GetSyntaxRootAsync();
            var recursive = root!.DescendantNodes().OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.ValueText == "Recursive");
            Assert.Empty(recursive.DescendantNodes().OfType<ForStatementSyntax>());
            Assert.Equal(expected, await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(result), "Work", "Run"));
        }
        finally { RNG.Reset(); }
    }

    private static bool IsLoop(StatementSyntax statement) => statement is WhileStatementSyntax or DoStatementSyntax or ForStatementSyntax;
    private static async Task<Solution> Transform(Solution input, int seed, int limit = 128)
    {
        RNG.Seed(seed);
        return await new ControlFlowPass(new ControlFlowOptions
        {
            BasicBlocks = true, MaxBasicBlocks = limit, Loop = ControlFlowLoop.While
        }).RunPassAsync(input);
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
}
