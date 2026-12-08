using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoX.MethodMultiplexing;
using Xunit;

namespace RoX.Tests;

[Collection("Global RNG")]
public sealed class MethodMuxDispatchTests
{
    private const string Source = """
        public static class Work
        {
            static int effects;
            static int Next(int value) { effects++; return value; }
            private static int First(int value)
            {
                int sum=0;
                for(int i=0;i<value;i++) { if(i==2) continue; sum+=i; }
                if(value>1) sum+=Second(value-1);
                return sum;
            }
            private static int Second(int amount)
            {
                int sum=1;
                int i=amount;
                while(i>0) { sum+=i; i--; if(i==2) break; }
                if(amount>1) sum+=First(amount-1);
                return sum;
            }
            public static int Run() { effects=0; int result=First(Next(5))+Second(Next(4)); return result*100+effects; }
        }
        """;

    [Theory]
    [InlineData(MethodMuxDispatch.EncodedSwitch)]
    [InlineData(MethodMuxDispatch.IfElse)]
    [InlineData(MethodMuxDispatch.Interleaved)]
    public async Task Profiles_SelectTheCorrectBodyAndPreserveRecursion(MethodMuxDispatch profile)
    {
        try
        {
            var project=TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp7_3,Source);
            project=project.WithCompilationOptions(((CSharpCompilationOptions)project.CompilationOptions!).WithOverflowChecks(true));
            var expected=await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution,"Work","Run");
            RNG.Seed(1337);
            var pass=new MethodMultiplexer { Dispatch=profile };
            var output=await pass.RunPassAsync(project.Solution);
            Assert.True(pass.MergedGroupCount>0);
            Assert.Equal(0,pass.RolledBackProjectCount);
            Assert.Equal(expected,await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(output),"Work","Run"));
            var root=await output.GetDocument(project.DocumentIds.Single())!.GetSyntaxRootAsync();
            Assert.DoesNotContain(root!.DescendantNodes().OfType<MethodDeclarationSyntax>(),m=>m.Identifier.ValueText is "First" or "Second");
            if(profile==MethodMuxDispatch.Interleaved)
            {
                Assert.True(pass.InterleavedGroupCount>0);
                Assert.Empty(root.DescendantNodes().OfType<ForStatementSyntax>());
                Assert.Contains(root.DescendantTokens(),t=>t.ValueText.StartsWith("__rox_bb",StringComparison.Ordinal));
            }
            if(profile==MethodMuxDispatch.IfElse) Assert.Empty(root.DescendantNodes().OfType<SwitchStatementSyntax>());
        }
        finally { RNG.Reset(); }
    }

    [Theory]
    [InlineData(MethodMuxDispatch.EncodedSwitch)]
    [InlineData(MethodMuxDispatch.IfElse)]
    [InlineData(MethodMuxDispatch.Interleaved)]
    public async Task UnknownWireSelectors_Throw(MethodMuxDispatch profile)
    {
        const string input="public static class Work { private static int A(int n) {return n+1;} private static int B(int n) {return n-1;} public static int Run() {return A(1)+B(1);} }";
        try
        {
            RNG.Seed(42);
            var pass=new MethodMultiplexer { Dispatch=profile };
            var output=await Reparse(await pass.RunPassAsync(TestWorkspaceBuilder.CreateProject(input).Solution));
            Assert.Equal(1,pass.MergedGroupCount);
            var compilation=(await output.Projects.Single().GetCompilationAsync())!;
            using var pe=new MemoryStream();
            Assert.True(compilation.Emit(pe).Success);
            var method=Assembly.Load(pe.ToArray()).GetType("Work")!.GetMethods(BindingFlags.NonPublic|BindingFlags.Static).Single();
            foreach(int selector in new[]{int.MinValue,-1,0,int.MaxValue})
            {
                var failure=Assert.Throws<TargetInvocationException>(()=>method.Invoke(null,new object[]{selector,5}));
                Assert.IsType<InvalidOperationException>(failure.InnerException);
            }
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task InterleavingBudget_FallsBackToEncodedSwitch()
    {
        try
        {
            var project=TestWorkspaceBuilder.CreateProject(Source);
            var expected=await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution,"Work","Run");
            RNG.Seed(42);
            var pass=new MethodMultiplexer { Dispatch=MethodMuxDispatch.Interleaved,MaxBlocks=8 };
            var output=await pass.RunPassAsync(project.Solution);
            Assert.True(pass.MergedGroupCount>0);
            Assert.Equal(0,pass.InterleavedGroupCount);
            Assert.Equal(expected,await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(output),"Work","Run"));
        }
        finally { RNG.Reset(); }
    }

    [Theory]
    [InlineData(MethodMuxDispatch.EncodedSwitch)]
    [InlineData(MethodMuxDispatch.IfElse)]
    [InlineData(MethodMuxDispatch.Interleaved)]
    public async Task SeedsAndNeighboringPasses_AreStable(MethodMuxDispatch profile)
    {
        async Task<Solution> Run(int seed)
        {
            var project=TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp7_3,Source);
            var context=new PassContext { Solution=project.Solution };
            context.SetOptions(new MethodMuxOptions { Dispatch=profile });
            var pipeline=ObfuscationPipeline.Build(ObfuscationPipeline.CreateDefaultRegistry(),
                enableOnly:new[]{"method-mux","string-encrypt","const-encode","control-flow","rename"});
            RNG.Seed(seed);
            await pipeline.ExecuteAsync(context);
            return context.Solution;
        }
        try
        {
            var first=await Run(42);
            Assert.Equal(await Text(first),await Text(await Run(42)));
            Assert.NotEqual(await Text(first),await Text(await Run(43)));
            var original=TestWorkspaceBuilder.CreateProject(Source);
            Assert.Equal(await TestWorkspaceBuilder.CompileAndInvokeAsync(original.Solution,"Work","Run"),
                await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(first),"Work","Run"));
        }
        finally { RNG.Reset(); }
    }

    [Theory]
    [InlineData(MethodMuxDispatch.EncodedSwitch)]
    [InlineData(MethodMuxDispatch.IfElse)]
    [InlineData(MethodMuxDispatch.Interleaved)]
    public async Task SourceContractInUntouchedSibling_PreservesDocument(MethodMuxDispatch profile)
    {
        const string observer="using System.Runtime.CompilerServices; public static class Work { static int Line([CallerLineNumber]int n=0){return n;} public static int Run(){return A(1)+B(1)+Line();} private static int A(int n){return n+1;} private static int B(int n){return n-1;} }";
        try
        {
            RNG.Seed(42);
            var project=TestWorkspaceBuilder.CreateProject(observer);
            var pass=new MethodMultiplexer { Dispatch=profile };
            var output=await pass.RunPassAsync(project.Solution);
            Assert.Equal(0,pass.MergedGroupCount);
            Assert.Equal(observer,await Text(output));
        }
        finally { RNG.Reset(); }
    }

    [Theory]
    [InlineData(MethodMuxDispatch.EncodedSwitch)]
    [InlineData(MethodMuxDispatch.IfElse)]
    [InlineData(MethodMuxDispatch.Interleaved)]
    public async Task InstanceVoidCleanupAndParallelInvocations_KeepEffects(MethodMuxDispatch profile)
    {
        const string input="""
            using System;
            using System.Threading.Tasks;
            public class Counter
            {
                int total;
                private void Accumulate(int amount) { try { for(int i=0;i<amount;i++) total+=i; } finally { total+=7; } }
                private void Remove(int value) { if(value<0) throw new ArgumentException(); total-=value; }
                public int Run() { Accumulate(4); try { Remove(-1); } catch(ArgumentException) { total+=10; } Remove(3); return total; }
            }
            public static class Work
            {
                public static string Run() { var values=new int[16]; Parallel.For(0,16,i=>values[i]=new Counter().Run()); return string.Join(",",values); }
            }
            """;
        try
        {
            var project=TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp7_3,input);
            var expected=await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution,"Work","Run");
            RNG.Seed(42);
            var pass=new MethodMultiplexer { Dispatch=profile };
            var output=await pass.RunPassAsync(project.Solution);
            Assert.Equal(1,pass.MergedGroupCount);
            Assert.Equal(0,pass.RolledBackProjectCount);
            Assert.Equal(expected,await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(output),"Work","Run"));
        }
        finally { RNG.Reset(); }
    }

    [Theory]
    [InlineData(MethodMuxDispatch.EncodedSwitch)]
    [InlineData(MethodMuxDispatch.IfElse)]
    [InlineData(MethodMuxDispatch.Interleaved)]
    public async Task StrictTargetsAndAttributes_StillSelectOnlyEligibleGroup(MethodMuxDispatch profile)
    {
        const string input="""
            using System.Reflection;
            [Obfuscation(Exclude=false,Feature="method-mux")]
            public static class Selected
            {
                private static int A(int n) {int sum=n; if(n>0)sum++; return sum;}
                private static int B(int n) {int sum=n; if(n>0)sum--; return sum;}
                public static int Run() {return A(1)+B(1);}
            }
            public static class Outside
            {
                private static int A(int n) {return n+1;}
                private static int B(int n) {return n-1;}
                public static int Run() {return A(1)+B(1);}
            }
            public static class Work {public static int Run() {return Selected.Run()+Outside.Run();}}
            """;
        try
        {
            var project=TestWorkspaceBuilder.CreateProject(input);
            var context=new PassContext { Solution=project.Solution,AttributeMode=ObfuscationAttributeMode.Require,
                Targets=new TargetSelectorSet(new[]{TargetSelector.Parse("T:Selected",new[]{"method-mux"})}) };
            context.SetOptions(new MethodMuxOptions { Dispatch=profile });
            RNG.Seed(42);
            var pass=new MethodMultiplexingPass();
            var output=await pass.ExecuteAsync(context);
            Assert.Equal(1,pass.LastRun!.MergedGroupCount);
            var root=await output.Projects.Single().Documents.Single().GetSyntaxRootAsync();
            var outside=root!.DescendantNodes().OfType<ClassDeclarationSyntax>().Single(c=>c.Identifier.ValueText=="Outside");
            Assert.Equal(2,outside.Members.OfType<MethodDeclarationSyntax>().Count(m=>m.Identifier.ValueText is "A" or "B"));
            Assert.Equal(4,await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(output),"Work","Run"));
        }
        finally { RNG.Reset(); }
    }

    [Theory]
    [InlineData(7)]
    [InlineData(1025)]
    public async Task InvalidLimits_AreRejected(int limit)
        => await Assert.ThrowsAsync<ArgumentOutOfRangeException>(()=>new MethodMultiplexer
        { Dispatch=MethodMuxDispatch.Interleaved,MaxBlocks=limit }.RunPassAsync(TestWorkspaceBuilder.CreateProject(Source).Solution));

    [Theory]
    [InlineData(MethodMuxDispatch.EncodedSwitch)]
    [InlineData(MethodMuxDispatch.IfElse)]
    [InlineData(MethodMuxDispatch.Interleaved)]
    public async Task SourceObserverInSeparateCallsiteDocument_RefusesGroup(MethodMuxDispatch profile)
    {
        const string declaration="public static partial class Work {private static int A(int n){return n+1;} private static int B(int n){return n-1;}}";
        const string caller="using System.Runtime.CompilerServices; public static partial class Work {static int Line([CallerLineNumber]int n=0){return n;} public static int Run(){return A(1)+B(1)+Line();}}";
        try
        {
            var project=TestWorkspaceBuilder.CreateProject(declaration,caller);
            RNG.Seed(42);
            var pass=new MethodMultiplexer { Dispatch=profile };
            var output=await pass.RunPassAsync(project.Solution);
            Assert.Equal(0,pass.MergedGroupCount);
            Assert.Contains(pass.Refusals,r=>r.Reason==MethodMuxRefusalReason.SourceTextContract);
            Assert.Equal(declaration+caller,await Text(output));
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task NonNumericCaseAliases_FallBackAndUnrelatedSwitchIsUnchanged()
    {
        const string input="""
            public static class Work
            {
                private static string A(string value) {return value;}
                private static string B(string text) {return text;}
                public static string Run() {return A("a")+B("b");}
                public static int Other(int n) {switch(n){case 0:{return 1;}case 1:{return 2;}default:throw new System.ArgumentException();}}
            }
            """;
        try
        {
            var project=TestWorkspaceBuilder.CreateProject(input);
            var before=await project.Documents.Single().GetSyntaxRootAsync();
            string original=before!.DescendantNodes().OfType<MethodDeclarationSyntax>().Single(m=>m.Identifier.ValueText=="Other").ToFullString();
            RNG.Seed(42);
            var pass=new MethodMultiplexer { Dispatch=MethodMuxDispatch.Interleaved };
            var output=await pass.RunPassAsync(project.Solution);
            Assert.Equal(1,pass.MergedGroupCount);
            Assert.Equal(0,pass.InterleavedGroupCount);
            var after=await output.Projects.Single().Documents.Single().GetSyntaxRootAsync();
            Assert.Equal(original,after!.DescendantNodes().OfType<MethodDeclarationSyntax>().Single(m=>m.Identifier.ValueText=="Other").ToFullString());
            Assert.Equal("ab",await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(output),"Work","Run"));
        }
        finally { RNG.Reset(); }
    }

    private static async Task<string> Text(Solution solution)
    {
        string text="";
        foreach(var document in solution.Projects.Single().Documents.OrderBy(d=>d.Name,StringComparer.Ordinal))
            text+=await document.GetTextAsync();
        return text;
    }
    private static async Task<Solution> Reparse(Solution solution)
    {
        foreach(var doc in solution.Projects.Single().Documents.ToArray())
            solution=solution.WithDocumentSyntaxRoot(doc.Id,CSharpSyntaxTree.ParseText(await doc.GetTextAsync(),
                (CSharpParseOptions)doc.Project.ParseOptions!).GetRoot());
        return solution;
    }
}
