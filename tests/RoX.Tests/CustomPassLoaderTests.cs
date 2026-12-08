using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using RoX.CustomPasses;
using Xunit;

namespace RoX.Tests;

// Seeds the global RNG in places, so it shares the collection that isolates RNG tests.
[Collection("Global RNG")]
public sealed class CustomPassLoaderTests
{
    private const string Target = """
        namespace Demo;

        public static class Program
        {
            private static int Classify(int value)
            {
                if (value > 10) { return 1; } else { return 2; }
            }

            public static int Run()
            {
                var total = 0;
                for (var i = 0; i < 40; i++)
                {
                    if (i % 3 == 0) { total += Classify(i); } else { total -= i; }
                    if (i is > 5 and < 9) { total += 100; } else { total += 1; }
                    if (i == 7) { total *= 2; } else if (i == 8) { total += 3; } else { total -= 1; }
                }
                return total;
            }
        }
        """;

    private static string PassSource(
        string body = "",
        string cliName = "test-pass",
        string modifiers = "public sealed",
        string members = "")
        => $$"""
            using System.Threading.Tasks;
            using Microsoft.CodeAnalysis;
            using RoX;

            {{modifiers}} class TestPass : IObfuscationPass
            {
                {{members}}
                public string Name => "Test";
                public string CliName => "{{cliName}}";
                public string Description => "Test pass";
                public bool EnabledByDefault => true;

                public Task<Solution> ExecuteAsync(PassContext context)
                {
                    {{body}}
                    return Task.FromResult(context.Solution);
                }
            }
            """;

    private static CustomPassSet Load(string source, bool allowUnseeded = false)
        => CustomPassLoader.LoadFromSources(
            new[] { new CustomPassSource("TestPass.cs", source) },
            allowUnseeded);

    private static string SamplePassPath()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "RoX.sln")))
            directory = directory.Parent;

        Assert.NotNull(directory);
        return Path.Combine(directory!.FullName, "samples", "passes", "SwapIfElsePass.cs");
    }

    private static async Task<(Solution Solution, string Text)> RunAsync(
        IObfuscationPass pass,
        IReadOnlyDictionary<string, string>? settings = null)
    {
        var project = TestWorkspaceBuilder.CreateProject(Target);
        var context = new PassContext { Solution = project.Solution };
        if (settings != null)
            context.SetPassSettings(pass.CliName, settings);

        await ObfuscationPipeline.Build(new[] { pass }).ExecuteAsync(context);
        var text = (await context.Solution.Projects.Single().Documents.Single().GetTextAsync()).ToString();
        return (context.Solution, text);
    }

    [Fact]
    public async Task SamplePass_LoadsFromDisk_AndPreservesBehavior()
    {
        var set = CustomPassLoader.LoadFromFiles(new[] { SamplePassPath() });
        var loaded = Assert.Single(set.Passes);
        Assert.Equal("swap-if-else", loaded.Pass.CliName);
        Assert.Equal(PassPhase.Prepare, loaded.Pass.Phase);
        Assert.Equal("RoX.Samples.SwapIfElsePass", loaded.TypeName);

        var original = await TestWorkspaceBuilder.CompileAndInvokeAsync(
            TestWorkspaceBuilder.CreateProject(Target).Solution, "Demo.Program", "Run");

        var (solution, text) = await RunAsync(loaded.Pass);

        Assert.Contains("!(value > 10)", text);
        Assert.Contains("!(i is > 5 and < 9)", text);
        // The else-if chain is not two blocks, so it keeps its original form.
        Assert.Contains("if (i == 7)", text);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(solution));
        Assert.Equal(original, await TestWorkspaceBuilder.CompileAndInvokeAsync(solution, "Demo.Program", "Run"));
    }

    [Fact]
    public async Task SamplePass_ReadsItsSettings()
    {
        var pass = CustomPassLoader.LoadFromFiles(new[] { SamplePassPath() }).Passes.Single().Pass;

        var (_, text) = await RunAsync(pass, new Dictionary<string, string> { ["probability"] = "0" });

        Assert.DoesNotContain("!(", text);
    }

    [Fact]
    public async Task SamplePass_IsReproducibleUnderOneSeed()
    {
        var pass = CustomPassLoader.LoadFromFiles(new[] { SamplePassPath() }).Passes.Single().Pass;
        var settings = new Dictionary<string, string> { ["probability"] = "50" };

        try
        {
            RNG.Seed(1337);
            var (_, first) = await RunAsync(pass, settings);

            RNG.Seed(1337);
            var (_, second) = await RunAsync(pass, settings);

            Assert.Equal(first, second);
        }
        finally
        {
            RNG.Reset();
        }
    }

    [Fact]
    public void LoadFromFiles_HashesTheBytesOnDisk()
    {
        var directory = Directory.CreateTempSubdirectory("rox-custom-pass-");
        try
        {
            var path = Path.Combine(directory.FullName, "TestPass.cs");
            File.WriteAllText(path, PassSource());

            var set = CustomPassLoader.LoadFromFiles(null, new[] { directory.FullName });

            var source = Assert.Single(set.Sources);
            Assert.Equal(path, source.Path);
            Assert.Equal(
                Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant(),
                source.Sha256);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void LoadFromFiles_FailsForMissingPaths()
    {
        var missing = Path.Combine(Path.GetTempPath(), "rox-missing-" + Guid.NewGuid().ToString("N"));

        Assert.Throws<CustomPassLoadException>(() => CustomPassLoader.LoadFromFiles(new[] { missing + ".cs" }));
        Assert.Throws<CustomPassLoadException>(() => CustomPassLoader.LoadFromFiles(null, new[] { missing }));
        Assert.Empty(CustomPassLoader.LoadFromFiles(null).Passes);
    }

    [Fact]
    public void Sources_AreCompiledTogether_AndMayShareHelpers()
    {
        var set = CustomPassLoader.LoadFromSources(new[]
        {
            new CustomPassSource("TestPass.cs", PassSource(body: "Helper.Touch();")),
            new CustomPassSource("Helper.cs", "internal static class Helper { public static void Touch() { } }"),
        });

        Assert.Equal("test-pass", Assert.Single(set.Passes).Pass.CliName);
        Assert.Equal(2, set.Sources.Count);
    }

    [Fact]
    public void CompileErrors_NameTheFileAndLine()
    {
        var exception = Assert.Throws<CustomPassLoadException>(
            () => Load(PassSource(body: "int broken = \"not a number\";")));

        Assert.Contains(exception.Details, detail =>
            detail.Contains("TestPass.cs(", StringComparison.Ordinal)
            && detail.Contains("error CS0029", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("var value = new System.Random().Next();")]
    [InlineData("var value = System.Random.Shared.Next();")]
    [InlineData("var value = System.Guid.NewGuid();")]
    [InlineData("var value = System.DateTime.UtcNow.Ticks;")]
    [InlineData("var value = System.Environment.TickCount64;")]
    [InlineData("var bytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(4);")]
    public void UnseededRandomness_IsAnErrorUnlessAllowed(string body)
    {
        var source = PassSource(body: body);

        var exception = Assert.Throws<CustomPassLoadException>(() => Load(source));
        Assert.Contains(exception.Details, detail =>
            detail.Contains(CustomPassLoader.UnseededRandomnessId, StringComparison.Ordinal)
            && detail.Contains("TestPass.cs(", StringComparison.Ordinal));

        var allowed = Load(source, allowUnseeded: true);
        Assert.Single(allowed.Passes);
        Assert.Contains(allowed.Warnings, warning =>
            warning.Contains(CustomPassLoader.UnseededRandomnessId, StringComparison.Ordinal));
    }

    [Fact]
    public void SeededRandomness_IsAccepted()
    {
        var set = Load(PassSource(body: "var value = RNG.NextInt32(10) + (RNG.CoinFlip() ? 1 : 0);"));

        Assert.Single(set.Passes);
        Assert.DoesNotContain(set.Warnings, warning =>
            warning.Contains(CustomPassLoader.UnseededRandomnessId, StringComparison.Ordinal));
    }

    [Fact]
    public void SourcesWithoutAPass_AreRejected()
    {
        Assert.Throws<CustomPassLoadException>(
            () => Load("public static class NotAPass { }"));
    }

    [Fact]
    public void NonPublicPass_IsRejected()
    {
        var exception = Assert.Throws<CustomPassLoadException>(
            () => Load(PassSource(modifiers: "internal sealed")));

        Assert.Contains(exception.Details, detail => detail.Contains("must be public", StringComparison.Ordinal));
    }

    [Fact]
    public void PassWithoutParameterlessConstructor_IsRejected()
    {
        var exception = Assert.Throws<CustomPassLoadException>(
            () => Load(PassSource(members: "public TestPass(int value) { }")));

        Assert.Contains(exception.Details, detail =>
            detail.Contains("parameterless constructor", StringComparison.Ordinal));
    }

    [Fact]
    public void PassWhoseConstructorThrows_IsRejected()
    {
        var exception = Assert.Throws<CustomPassLoadException>(
            () => Load(PassSource(members: "public TestPass() { throw new System.InvalidOperationException(\"boom\"); }")));

        Assert.Contains(exception.Details, detail => detail.Contains("boom", StringComparison.Ordinal));
    }

    [Fact]
    public void DefaultRegistry_PhasesNeverGoBackwards()
    {
        var phases = ObfuscationPipeline.CreateDefaultRegistry().Select(pass => pass.Phase).ToList();

        Assert.Equal(phases.OrderBy(phase => phase).ToList(), phases);
        Assert.Equal(PassPhase.Prepare, phases.First());
        Assert.Equal(PassPhase.Naming, phases.Last());
    }

    [Fact]
    public void CustomPasses_AreInsertedAtTheEndOfTheirPhase()
    {
        var prepare = new FakePass("custom-prepare", PassPhase.Prepare);
        var generateA = new FakePass("custom-generate-a", PassPhase.Generate);
        var generateB = new FakePass("custom-generate-b", PassPhase.Generate);
        var structure = new FakePass("custom-structure", PassPhase.Structure);
        var naming = new FakePass("custom-naming", PassPhase.Naming);

        // Given out of phase order on purpose.
        var order = ObfuscationPipeline
            .CreateRegistry(new IObfuscationPass[] { naming, generateA, structure, prepare, generateB })
            .Select(pass => pass.CliName)
            .ToList();

        int IndexOf(string name) => order.IndexOf(name);

        Assert.InRange(IndexOf("custom-prepare"), IndexOf("asm-info") + 1, IndexOf("vm") - 1);
        Assert.InRange(IndexOf("custom-generate-a"), IndexOf("const-encode") + 1, IndexOf("opaque-pred") - 1);
        Assert.Equal(IndexOf("custom-generate-a") + 1, IndexOf("custom-generate-b"));
        Assert.InRange(IndexOf("custom-structure"), IndexOf("control-flow") + 1, IndexOf("ns-flatten") - 1);
        Assert.Equal(order.Count - 1, IndexOf("custom-naming"));
        Assert.True(IndexOf("rename") < IndexOf("custom-naming"));
    }

    [Theory]
    [InlineData("rename")]
    [InlineData("RENAME")]
    [InlineData("all")]
    [InlineData("default")]
    [InlineData("Bad_Name")]
    [InlineData("9lives")]
    [InlineData("double--hyphen")]
    [InlineData("trailing-")]
    [InlineData("")]
    public void CustomPasses_WithUnusableNames_AreRejected(string cliName)
    {
        Assert.Throws<ArgumentException>(
            () => ObfuscationPipeline.CreateRegistry(new IObfuscationPass[] { new FakePass(cliName, PassPhase.Generate) }));
    }

    [Fact]
    public void CustomPasses_MayNotShareAName()
    {
        Assert.Throws<ArgumentException>(() => ObfuscationPipeline.CreateRegistry(new IObfuscationPass[]
        {
            new FakePass("twice", PassPhase.Generate),
            new FakePass("twice", PassPhase.Structure),
        }));
    }

    [Fact]
    public async Task FailingPass_StopsThePipeline_AndKeepsThePreviousSnapshot()
    {
        var set = Load(PassSource(body: "if (context != null) throw new System.InvalidOperationException(\"custom pass failed\");"));
        var later = new FakePass("later", PassPhase.Naming);
        var project = TestWorkspaceBuilder.CreateProject(Target);
        var context = new PassContext { Solution = project.Solution };
        var pipeline = ObfuscationPipeline.Build(new[] { set.Passes.Single().Pass, later });

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => pipeline.ExecuteAsync(context));

        Assert.Equal("custom pass failed", exception.Message);
        Assert.Same(project.Solution, context.Solution);
        Assert.Equal(0, later.ExecutionCount);
    }

    [Fact]
    public void PassSettings_ParseAndValidateAgainstLoadedPasses()
    {
        var set = Load(PassSource());

        var parsed = Program.ParseCustomPassSettings(
            new[] { "test-pass:probability=40", "TEST-PASS:label=a=b" },
            set);

        var settings = Assert.Single(parsed).Value;
        Assert.Equal("40", settings["probability"]);
        Assert.Equal("a=b", settings["label"]);

        Assert.Throws<ArgumentException>(() => Program.ParseCustomPassSettings(new[] { "other:key=value" }, set));
        Assert.Throws<ArgumentException>(() => Program.ParseCustomPassSettings(new[] { "test-pass:novalue" }, set));
        Assert.Throws<ArgumentException>(() => Program.ParseCustomPassSettings(new[] { "nokey" }, set));
        Assert.Empty(Program.ParseCustomPassSettings(null, set));
    }

    private sealed class FakePass : IObfuscationPass
    {
        public FakePass(string cliName, PassPhase phase)
        {
            CliName = cliName;
            Phase = phase;
        }

        public string Name => CliName;
        public string CliName { get; }
        public string Description => "Test pass";
        public bool EnabledByDefault => true;
        public PassPhase Phase { get; }
        public int ExecutionCount { get; private set; }

        public Task<Solution> ExecuteAsync(PassContext context)
        {
            ExecutionCount++;
            return Task.FromResult(context.Solution);
        }
    }
}
