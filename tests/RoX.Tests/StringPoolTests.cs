using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using RoX.StringEncryption;
using Xunit;

namespace RoX.Tests;

[Collection("Global RNG")]
public sealed class StringPoolTests
{
    private const string Source = """
        using System;
        using System.Threading.Tasks;
        public static class PoolWork
        {
            const string Fixed = "fixed";
            static int effects;
            public static string Sink(string text) { return text; }
            static string Recurse(int n)
            {
                if (n == 0) return "\uD800\0\uDC00\uD83D\uDE00";
                string first = "first";
                string second = "second";
                return first + Recurse(n - 1) + second;
            }
            static string One(int i)
            {
                string a = "alpha";
                string b = "beta";
                string c = Sink("sink");
                bool same = a == "alpha";
                bool equal = "beta".Equals(b);
                string skip = (i == 3 && ++effects > 0) ? "yes" : "no";
                string empty = "";
                char surrogate = '\uDFFF';
                try { if (i == 7) throw new Exception("failure"); }
                catch (Exception e) { c = e.Message; }
                finally { c += "finally"; }
                return a + b + c + same + equal + skip + empty + surrogate + Recurse(2);
            }
            public static string Run()
            {
                effects = 0;
                string[] results = new string[16];
                Parallel.For(0, results.Length, i => { results[i] = One(i); });
                return string.Join("|", results) + effects + Fixed;
            }
        }
        """;

    [Theory]
    [InlineData(42, 100, LanguageVersion.CSharp7_3)]
    [InlineData(1337, 0, LanguageVersion.CSharp7_3)]
    [InlineData(1701, 100, LanguageVersion.CSharp12)]
    [InlineData(99, 50, LanguageVersion.CSharp12)]
    public async Task Pool_PreservesCodeUnitsAndIndependentCalls(int seed, int state, LanguageVersion language)
    {
        try
        {
            var project = TestWorkspaceBuilder.CreateProject(language, Source);
            project = project.WithCompilationOptions(((CSharpCompilationOptions)project.CompilationOptions!).WithOverflowChecks(true));
            var expected = await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "PoolWork", "Run");
            async Task<Solution> Transform()
            {
                RNG.Seed(seed);
                return await new StringEncryptor().EncryptAsync(project.Solution, new StringEncryptionOptions
                {
                    Profile = StringEncryptionProfile.Pooled, StateProbability = state,
                    CompareProbability = 100, SinkProbability = 100
                });
            }
            var output = await Transform();
            var again = await Transform();
            var first = output.Projects.Single().Documents.ToArray();
            var second = again.Projects.Single().Documents.ToArray();
            Assert.Equal(first.Length, second.Length);
            foreach (var pair in first.Zip(second))
                Assert.Equal((await pair.First.GetTextAsync()).ToString(), (await pair.Second.GetTextAsync()).ToString());
            string helper = (await first.Single(d => d.Name != "Test1.cs").GetTextAsync()).ToString();
            Assert.Contains("byte[] _pool", helper);
            Assert.DoesNotContain("string[] _p", helper);
            Assert.DoesNotContain("Encoding.Unicode", helper);
            var source = (await first.Single(d => d.Name == "Test1.cs").GetTextAsync()).ToString();
            Assert.Contains("const string Fixed = \"fixed\"", source);
            Assert.DoesNotContain("\"alpha\"", source);
            Assert.Contains("._x", source);
            Assert.Contains("._q", source);
            Assert.Contains("._r", source);
            if (state == 100) Assert.Contains("ref __rox_s", source);
            if (state == 0) Assert.DoesNotContain("ref __rox_s", source);
            foreach (var doc in first)
                output = output.WithDocumentSyntaxRoot(doc.Id, CSharpSyntaxTree.ParseText((await doc.GetTextAsync()).ToString(), (CSharpParseOptions)doc.Project.ParseOptions!).GetRoot());
            Assert.Equal(expected, await TestWorkspaceBuilder.CompileAndInvokeAsync(output, "PoolWork", "Run"));
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task Pool_RespectsStrictTargetsAndExclusionAttributes()
    {
        const string input = """
            using System.Reflection;
            public static class Work
            {
                public static string Selected() { return "selected-secret"; }
                [Obfuscation(Exclude = true, Feature = "string-encrypt")]
                public static string Excluded() { return "excluded-secret"; }
                public static string Outside() { return "outside-secret"; }
                public static string Run() { return Selected() + Excluded() + Outside(); }
            }
            """;
        try
        {
            RNG.Seed(42);
            var project = TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp7_3, input);
            var targets = new TargetSelectorSet(new[] { "M:Work.Selected", "M:Work.Excluded" }
                .Select(s => TargetSelector.Parse(s, new[] { "string-encrypt" })));
            var policy = new ObfuscationTargetPolicy(new SymbolFilterConfig(), ObfuscationAttributeMode.Honor, targets);
            var result = await new StringEncryptor().EncryptAsync(project.Solution,
                new StringEncryptionOptions { Profile = StringEncryptionProfile.Pooled }, default, policy);
            string text = (await result.GetDocument(project.DocumentIds.Single())!.GetTextAsync()).ToString();
            Assert.DoesNotContain("\"selected-secret\"", text);
            Assert.Contains("\"excluded-secret\"", text);
            Assert.Contains("\"outside-secret\"", text);
            Assert.Equal(await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Work", "Run"),
                await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(result), "Work", "Run"));
        }
        finally { RNG.Reset(); }
    }

    [Fact]
    public async Task Pool_InteractsWithNeighboringPasses()
    {
        const string input = """
            public static class Work
            {
                public static string Run()
                {
                    string a = "alpha";
                    string b = "beta";
                    int n = a.Length + b.Length;
                    if (n != 9) return "wrong";
                    return a + b + n;
                }
            }
            """;
        try
        {
            var project = TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp7_3, input);
            var context = new PassContext { Solution = project.Solution };
            context.SetOptions(new StringEncryptionOptions { Profile = StringEncryptionProfile.Pooled, StateProbability = 100 });
            context.SetOptions(new ConstantEncoderOptions { EncodeProbability = 100 });
            context.SetOptions(new RenamerOptions { Mode = RoX.RoXRenamer.RenameMode.Sequential });
            RNG.Seed(42);
            var pipeline = ObfuscationPipeline.Build(ObfuscationPipeline.CreateDefaultRegistry(),
                enableOnly: new[] { "delegate-proxy", "string-encrypt", "const-encode", "control-flow", "rename" });
            await pipeline.ExecuteAsync(context);
            Assert.Equal("alphabeta9", await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(context.Solution), "Work", "Run"));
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
    [Theory]
    [InlineData(StringEncryptionProfile.Pooled)]
    [InlineData(StringEncryptionProfile.Mixed)]
    [InlineData(StringEncryptionProfile.Legacy)]
    public async Task SourceDefaultHandler_PreservesObservedExpressionText(StringEncryptionProfile profile)
    {
        try
        {
            var project = TestWorkspaceBuilder.CreateProject(LanguageVersion.CSharp12, UntrustedDefaultHandlerFixture.Source);
            RNG.Seed(42);
            var output = await new StringEncryptor().EncryptAsync(project.Solution, new StringEncryptionOptions { Profile = profile });
            Assert.Equal("n + 1", await TestWorkspaceBuilder.CompileAndInvokeAsync(await Reparse(output), "Program", "Run"));
            string text = (await output.GetDocument(project.DocumentIds.Single())!.GetTextAsync()).ToString();
            Assert.DoesNotContain("\"default-handler-other\"", text);
        }
        finally { RNG.Reset(); }
    }

}
