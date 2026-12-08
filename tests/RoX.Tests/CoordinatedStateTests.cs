using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoX.CoordinatedState;
using Xunit;

namespace RoX.Tests;

[Collection("Global RNG")]
public sealed class CoordinatedStateTests
{
    private const string Source="""
        public static class Work
        {
            static int effects;
            static int Add(int value) { effects++; return value; }
            static string Text(string value) { effects+=3; return value; }
            public static string Run()
            {
                int n=Add(7);
                string text=Text("hello");
                n+=Add(5);
                return text+":"+n+":"+effects;
            }
        }
        """;

    [Theory]
    [InlineData(LanguageVersion.CSharp7_3)]
    [InlineData(LanguageVersion.CSharp12)]
    public async Task DecodersAndDispatcher_UseSameInvocationState(LanguageVersion version)
    {
        try
        {
            var project=TestWorkspaceBuilder.CreateProject(version,Source);
            project=project.WithCompilationOptions(((CSharpCompilationOptions)project.CompilationOptions!).WithOverflowChecks(true));
            var expected=await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution,"Work","Run");
            var (output,pass)=await Transform(project.Solution,42);
            Assert.Equal(1,pass.CoordinatedMethods);
            Assert.Equal(1,pass.SharedStrings);
            Assert.Equal(2,pass.SharedIntegers);
            Assert.Equal(expected,await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(output),"Work","Run"));
            var root=await output.Projects.Single().Documents.First().GetSyntaxRootAsync();
            var run=root!.DescendantNodes().OfType<MethodDeclarationSyntax>().Single(m=>m.Identifier.ValueText=="Run");
            var calls=run.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Where(i=>i.Expression is MemberAccessExpressionSyntax m && m.Name.Identifier.ValueText is "I" or "S").ToArray();
            Assert.Equal(3,calls.Length);
            var state=calls[0].ArgumentList.Arguments[0].Expression;
            Assert.Contains(state.DescendantNodesAndSelf().OfType<BinaryExpressionSyntax>(),b=>b.IsKind(SyntaxKind.ExclusiveOrExpression));
            Assert.All(calls,c=>Assert.Equal(state.ToString(),c.ArgumentList.Arguments[0].Expression.ToString()));
            var loop=Assert.Single(run.DescendantNodes().OfType<WhileStatementSyntax>());
            Assert.Contains(state.ToString(),loop.Condition.ToString());
            Assert.DoesNotContain("hello",run.ToFullString());
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task ConstantFoldingOverloadsAndLiteralIdentity_ArePreserved()
    {
        const string input="""
            public static class Work
            {
                static string Pick(byte n) {return "byte";}
                static string Pick(long n) {return "long";}
                public static string Run()
                {
                    int n=3;
                    string text="a";
                    string joined="a"+"b";
                    int negative=-7;
                    return Pick(1+2)+":"+object.ReferenceEquals(joined,"ab")+":"+object.ReferenceEquals(text,"a")+":"+negative+":"+(n is 3);
                }
            }
            """;
        try
        {
            var project=TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp7_3,input);
            var expected=await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution,"Work","Run");
            var (output,pass)=await Transform(project.Solution,42);
            Assert.Equal(1,pass.CoordinatedMethods);
            Assert.Equal(1,pass.SharedStrings);
            Assert.Equal(1,pass.SharedIntegers);
            Assert.Equal("byte:True:True:-7:True",expected);
            Assert.Equal(expected,await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(output),"Work","Run"));
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task RawUtf16RepeatedAndEmptyStrings_PreserveExactContents()
    {
        const string input="""
            public static class Work
            {
                public static string Run()
                {
                    int n=2;
                    string first="\uD800\0\uDC00";
                    string second="\uD800\0\uDC00";
                    string empty="";
                    return object.ReferenceEquals(first,second)+":"+(int)first[0]+":"+(int)first[1]+":"+(int)first[n]+":"+empty.Length;
                }
            }
            """;
        try
        {
            var project=TestWorkspaceBuilder.CreateProject(input);
            var expected=await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution,"Work","Run");
            var (output,pass)=await Transform(project.Solution,1337);
            Assert.Equal(1,pass.CoordinatedMethods);
            Assert.Equal(2,pass.SharedStrings);
            Assert.Equal(expected,await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(output),"Work","Run"));
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task CallerTextContracts_KeepWholeDocument()
    {
        const string input="using System.Runtime.CompilerServices; public static class Work {static string Echo(int n,[CallerArgumentExpression(\"n\")]string t=\"\"){return t;} public static string Run(){int n=3;string s=\"hello\";return Echo(n)+s;} }";
        try
        {
            var project=TestWorkspaceBuilder.CreateProject(input);
            var (output,pass)=await Transform(project.Solution,42);
            Assert.Equal(0,pass.CoordinatedMethods);
            Assert.Equal(input,(await output.Projects.Single().Documents.Single().GetTextAsync()).ToString());
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task SourceInternPoolObserver_RefusesWholeSolution()
    {
        try
        {
            var solution=TestWorkspaceBuilder.CreateSolution(
                new("Library",new[]{Source}),
                new("Observer",new[]{"public static class Observe {public static System.Func<string,string> Read=string.IsInterned;}"}));
            var (output,pass)=await Transform(solution,42);
            Assert.Equal(0,pass.CoordinatedMethods);
            Assert.NotNull(pass.SkipReason);
            Assert.Same(solution,output);
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task NeighboringPasses_PreserveCoordinatedRuntime()
    {
        try
        {
            var project=TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp7_3,Source);
            var context=new PassContext {Solution=project.Solution};
            var registry=ObfuscationPipeline.CreateDefaultRegistry();
            var coordinated=Assert.IsType<CoordinatedStatePass>(registry.Single(p=>p.CliName=="coordinated-state"));
            var pipeline=ObfuscationPipeline.Build(registry,enableOnly:new[]{"delegate-proxy","coordinated-state","string-encrypt","const-encode","control-flow","rename"});
            RNG.Seed(42);await pipeline.ExecuteAsync(context);
            Assert.True(coordinated.CoordinatedMethods>0);
            Assert.Equal("hello:12:5",await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(context.Solution),"Work","Run"));
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task SourceStringShadow_CannotReplaceCoreDecoderOperations()
    {
        const string input="""
            namespace System { public static class String { public static string Empty=>"bad"; public static string Intern(string value)=>"tampered"; } }
            public static class Work { public static string Run(){int n=1;string text="hello";return text+n;} }
            """;
        try
        {
            var project=TestWorkspaceBuilder.CreateProject(input);
            project=project.WithCompilationOptions(((CSharpCompilationOptions)project.CompilationOptions!).WithNullableContextOptions(NullableContextOptions.Enable));
            var (output,pass)=await Transform(project.Solution,42);
            Assert.Equal(1,pass.CoordinatedMethods);
            Assert.Equal("hello1",await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(output),"Work","Run"));
            var compilation=(await output.Projects.Single().GetCompilationAsync())!;
            Assert.DoesNotContain(compilation.GetDiagnostics(),d=>d.Severity is DiagnosticSeverity.Warning or DiagnosticSeverity.Error);
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task RecursionConcurrencyAndExceptionalExits_KeepInvocationStateIndependent()
    {
        const string input="""
            using System;
            using System.Threading.Tasks;
            public static class Work
            {
                static int Fail(){throw new InvalidOperationException("expected");}
                static int Recursive(int n)
                {
                    int one=1;
                    string mark="r";
                    int value=n>0?Recursive(n-one):0;
                    return value+one+mark.Length;
                }
                static string Choose(bool fail)
                {
                    int n=3;
                    string text="ok";
                    int value=fail?Fail():n;
                    return text+value;
                }
                public static string Run()
                {
                    var values=new int[16];
                    Parallel.For(0,values.Length,i=>values[i]=Recursive(i%5));
                    try{Choose(true);}catch(InvalidOperationException){}
                    return Choose(false)+":"+string.Join(",",values);
                }
            }
            """;
        try
        {
            var project=TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp7_3,input);
            var expected=await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution,"Work","Run");
            var (output,pass)=await Transform(project.Solution,42);
            Assert.Equal(2,pass.CoordinatedMethods);
            Assert.Equal(expected,await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(output),"Work","Run"));
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task OmittedAndSkippedCalls_KeepIndependentLiteralSites()
    {
        const string input="""
            using System.Diagnostics;
            public static class Work
            {
                static int effects;
                [Conditional("ABSENT")]static void Omit(int n,string text){effects+=n+text.Length;}
                static int Value(int n){effects++;return n;}
                public static string Run()
                {
                    int n=2;
                    string text="live";
                    Omit(11,"drop");
                    int value=false?Value(13):n;
                    return text+value+":"+effects;
                }
            }
            """;
        try
        {
            foreach(bool emitted in new[]{false,true})
            {
                var project=TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp7_3,input);
                if(emitted)project=project.WithParseOptions(((CSharpParseOptions)project.ParseOptions!).WithPreprocessorSymbols("ABSENT"));
                var expected=await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution,"Work","Run");
                var (output,pass)=await Transform(project.Solution,42);
                Assert.Equal(1,pass.CoordinatedMethods);
                Assert.Equal(1,pass.SharedIntegers);
                Assert.Equal(1,pass.SharedStrings);
                Assert.Equal(expected,await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(output),"Work","Run"));
            }
        }
        finally { RNG.Reset(); }
    }

    [Theory]
    [InlineData("int n=1;string text=\"x\";while(n<2)n++;return text+n;")]
    [InlineData("int n=1;string text=\"x\";if(n>0)n++;return text+n;")]
    [InlineData("int n=1;string text=\"x\";try{n++;}finally{n++;}return text+n;")]
    [InlineData("int n=1;string text=\"x\";ref int alias=ref n;alias++;return text+n;")]
    [InlineData("int n=1;string text=\"x\";System.Func<int> get=()=>n;return text+get();")]
    public async Task UnsupportedRegionsAndAliases_AreUnchanged(string body)
    {
        string input="public static class Work {public static string Run(){"+body+"}}";
        try
        {
            var project=TestWorkspaceBuilder.CreateProject(input);
            var (output,pass)=await Transform(project.Solution,42);
            Assert.Equal(0,pass.CoordinatedMethods);
            Assert.Equal(input,(await output.Projects.Single().Documents.Single().GetTextAsync()).ToString());
        }
        finally { RNG.Reset(); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MethodBudgets_KeepOversizedMethodsUnchanged(bool statements)
    {
        try
        {
            var project=TestWorkspaceBuilder.CreateProject(Source);
            var context=new PassContext{Solution=project.Solution};
            context.SetOptions(new CoordinatedStateOptions {MaxStatements=statements?2:16,MaxSites=statements?32:2});
            RNG.Seed(42);var pass=new CoordinatedStatePass();var output=await pass.ExecuteAsync(context);
            Assert.Equal(0,pass.CoordinatedMethods);
            Assert.Equal(Source,(await output.Projects.Single().Documents.Single().GetTextAsync()).ToString());
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task RequireAndStrictTargets_KeepUnselectedMethods()
    {
        const string input="""
            using System.Reflection;
            public static class Work
            {
                [Obfuscation(Exclude=false,Feature="coordinated-state")]
                public static string Selected(){int n=1;string text="a";return text+n;}
                [Obfuscation(Exclude=true,Feature="coordinated-state")]
                public static string Excluded(){int n=2;string text="b";return text+n;}
                public static string Outside(){int n=3;string text="c";return text+n;}
                public static string Run()=>Selected()+Excluded()+Outside();
            }
            """;
        try
        {
            var project=TestWorkspaceBuilder.CreateProject(input);
            var context=new PassContext {Solution=project.Solution,AttributeMode=ObfuscationAttributeMode.Require,
                Targets=new TargetSelectorSet(new[]{"M:Work.Selected","M:Work.Excluded"}.Select(n=>TargetSelector.Parse(n,new[]{"coordinated-state"})))};
            RNG.Seed(42);var pass=new CoordinatedStatePass();var output=await pass.ExecuteAsync(context);
            Assert.Equal(1,pass.CoordinatedMethods);
            Assert.Equal("a1b2c3",await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(output),"Work","Run"));
            var root=await output.Projects.Single().Documents.First().GetSyntaxRootAsync();
            Assert.All(root!.DescendantNodes().OfType<MethodDeclarationSyntax>(),m=>
                Assert.Equal(m.Identifier.ValueText=="Selected",m.DescendantNodes().OfType<WhileStatementSyntax>().Any()));
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task FixedSeeds_AreReproducible()
    {
        async Task<string> Run(int seed)
        {
            var (output,_)=await Transform(TestWorkspaceBuilder.CreateProject(Source).Solution,seed);
            string text="";foreach(var doc in output.Projects.Single().Documents)text+=await doc.GetTextAsync();return text;
        }
        try {Assert.Equal(await Run(42),await Run(42));Assert.NotEqual(await Run(42),await Run(43));}
        finally {RNG.Reset();}
    }

    [Fact]
    public async Task DecodeDoesNotResetLastPInvokeError()
    {
        const string input="""
            using System.Runtime.InteropServices;
            public static class Work
            {
                public static string Run()
                {
                    Marshal.SetLastPInvokeError(7331);
                    int n=1;
                    string text="preserve-last-error";
                    int error=Marshal.GetLastPInvokeError();
                    return text+n+":"+error;
                }
            }
            """;
        try
        {
            var project=TestWorkspaceBuilder.CreateProject(input);
            var (output,pass)=await Transform(project.Solution,42);
            Assert.Equal(1,pass.CoordinatedMethods);
            Assert.Equal("preserve-last-error1:7331",await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(output),"Work","Run"));
        }
        finally {RNG.Reset();}
    }

    [Fact]
    public async Task ProjectPayloadBudget_IsBoundedInUtf16CodeUnits()
    {
        string payload=new string('q',4096);
        string input="public static class Work {"+string.Join("",Enumerable.Range(0,5).Select(i=>
            "public static int M"+i+"(){int n=1;string text=\""+payload+"\";return n+text.Length;}"))+"}";
        try
        {
            var (output,pass)=await Transform(TestWorkspaceBuilder.CreateProject(input).Solution,42);
            Assert.Equal(4,pass.CoordinatedMethods);
            Assert.Equal(4,pass.SharedStrings);
            var helper=await output.Projects.Single().Documents.Single(d=>d.Name.StartsWith("CoordinatedState",StringComparison.Ordinal)).GetSyntaxRootAsync();
            Assert.Equal(16384,helper!.DescendantNodes().OfType<InitializerExpressionSyntax>().Sum(i=>i.Expressions.Count));
            Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(await Reparse(output)));
        }
        finally {RNG.Reset();}
    }

    [Fact]
    public async Task ProjectSiteBudget_BoundsCallsEvenWithManyArgumentsPerPayload()
    {
        string parameters=string.Join(",",Enumerable.Range(0,60).Select(i=>"int a"+i));
        string args=string.Join(",",Enumerable.Range(1,60));
        string input="public static class Work {static int Consume("+parameters+"){return a0;}"
            +string.Join("",Enumerable.Range(0,20).Select(i=>"public static int M"+i+"(){int n=1;string text=\"x\";return n+text.Length+Consume("+args+");}"))+"}";
        try
        {
            var project=TestWorkspaceBuilder.CreateProject(input);
            var context=new PassContext {Solution=project.Solution};
            context.SetOptions(new CoordinatedStateOptions {MaxSites=128});
            RNG.Seed(42);var pass=new CoordinatedStatePass();var output=await pass.ExecuteAsync(context);
            Assert.Equal(16,pass.CoordinatedMethods);
            Assert.Equal(992,pass.SharedStrings+pass.SharedIntegers);
            var root=await output.Projects.Single().Documents.First().GetSyntaxRootAsync();
            Assert.Equal(992,root!.DescendantNodes().OfType<InvocationExpressionSyntax>().Count(i=>
                i.Expression is MemberAccessExpressionSyntax m&&m.Name.Identifier.ValueText is "I" or "S"));
            Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(await Reparse(output)));
        }
        finally {RNG.Reset();}
    }

    [Fact]
    public async Task OversizedString_RemainsOnIndependentPath()
    {
        string input="public static class Work {public static string Run(){int n=1;string text=\""+new string('q',4097)+"\";return text+n;}}";
        try
        {
            var (output,pass)=await Transform(TestWorkspaceBuilder.CreateProject(input).Solution,42);
            Assert.Equal(0,pass.CoordinatedMethods);
            Assert.Equal(input,(await output.Projects.Single().Documents.Single().GetTextAsync()).ToString());
        }
        finally {RNG.Reset();}
    }

    [Fact]
    public async Task ShadowedMethodImplAttribute_IsRefusedEvenWhenWarningsAreSuppressed()
    {
        const string input="""
            namespace System.Runtime.CompilerServices {public class MethodImplAttribute:global::System.Attribute {public MethodImplAttribute(MethodImplOptions value){}}}
            public static class Work {public static string Run(){int n=1;string text="safe";return text+n;}}
            """;
        try
        {
            var project=TestWorkspaceBuilder.CreateProject(input);
            project=project.WithCompilationOptions(((CSharpCompilationOptions)project.CompilationOptions!).WithSpecificDiagnosticOptions(
                new System.Collections.Generic.Dictionary<string,ReportDiagnostic>{{"CS0436",ReportDiagnostic.Suppress}}));
            var (output,pass)=await Transform(project.Solution,42);
            Assert.Equal(0,pass.CoordinatedMethods);
            Assert.Equal(input,(await output.Projects.Single().Documents.Single().GetTextAsync()).ToString());
        }
        finally {RNG.Reset();}
    }

    [Fact]
    public async Task ShadowedMethodImplOptions_CannotRemoveNoInlining()
    {
        const string input="""
            namespace System.Runtime.CompilerServices {public static class MethodImplOptions {public const short NoInlining=0;}}
            public static class Work {public static string Run(){int n=1;string text="safe";return text+n;}}
            """;
        try
        {
            var project=TestWorkspaceBuilder.CreateProject(input);
            project=project.WithCompilationOptions(((CSharpCompilationOptions)project.CompilationOptions!).WithSpecificDiagnosticOptions(
                new System.Collections.Generic.Dictionary<string,ReportDiagnostic>{{"CS0436",ReportDiagnostic.Suppress}}));
            var (output,pass)=await Transform(project.Solution,42);
            Assert.Equal(0,pass.CoordinatedMethods);
            Assert.Equal(input,(await output.Projects.Single().Documents.Single().GetTextAsync()).ToString());
        }
        finally {RNG.Reset();}
    }

    [Theory]
    [InlineData(1,32)]
    [InlineData(65,32)]
    [InlineData(16,1)]
    [InlineData(16,129)]
    public async Task InvalidLimits_AreRejected(int statements,int sites)
    {
        var context=new PassContext {Solution=TestWorkspaceBuilder.CreateProject(Source).Solution};
        context.SetOptions(new CoordinatedStateOptions{MaxStatements=statements,MaxSites=sites});
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(()=>new CoordinatedStatePass().ExecuteAsync(context));
    }

    [Fact]
    public void Registry_KeepsCoordinationOptInBeforeIndependentGenerators()
    {
        var registry=ObfuscationPipeline.CreateDefaultRegistry();
        var names=registry.Select(p=>p.CliName).ToList();
        var pass=registry.Single(p=>p.CliName=="coordinated-state");
        Assert.False(pass.EnabledByDefault);
        Assert.Equal(PassPhase.Generate,pass.Phase);
        Assert.Equal(8,registry.Count(p=>p.EnabledByDefault));
        Assert.True(names.IndexOf("delegate-proxy")<names.IndexOf(pass.CliName));
        Assert.True(names.IndexOf(pass.CliName)<names.IndexOf("string-encrypt"));
        Assert.True(names.IndexOf(pass.CliName)<names.IndexOf("const-encode"));
    }

    private static async Task<(Solution Solution,CoordinatedStatePass Pass)> Transform(Solution solution,int seed)
    {
        var context=new PassContext {Solution=solution};
        var pass=new CoordinatedStatePass();
        RNG.Seed(seed);
        return(await pass.ExecuteAsync(context),pass);
    }
    private static async Task<Solution> Reparse(Solution solution)
    {
        foreach(var project in solution.Projects)
        foreach(var doc in project.Documents)
            solution=solution.WithDocumentSyntaxRoot(doc.Id,CSharpSyntaxTree.ParseText(await doc.GetTextAsync(),
                (CSharpParseOptions)doc.Project.ParseOptions!).GetRoot());
        return solution;
    }
}
