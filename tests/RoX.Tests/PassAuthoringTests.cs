using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using RoX.CustomPasses;
using RoX.PassTesting;
using Xunit;

namespace RoX.Tests;

// Runs passes that draw from the global RNG.
[Collection("Global RNG")]
public sealed class PassAuthoringTests
{
    private const string Target = """
        namespace Demo;

        public static class Program
        {
            private static bool Flag = true;

            private static int Score(bool a, bool b) => (a ? 1 : 0) + (b ? 10 : 0);

            private static bool IsBig(int value)
            {
                if (value > 10) { return true; }
                return false;
            }

            public static int Run()
            {
                var total = 0;
                var seen = false;
                for (var i = 0; i < 20; i++)
                {
                    if (IsBig(i)) { seen = true; }
                    total += Score(true, false) + Score(seen, Flag);
                }
                return total;
            }
        }
        """;

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "RoX.sln")))
            directory = directory.Parent;

        Assert.NotNull(directory);
        return directory!.FullName;
    }

    private static string SamplePath(string fileName)
        => Path.Combine(RepositoryRoot(), "samples", "passes", fileName);

    // ── Generated documents ──

    [Fact]
    public async Task AddGeneratedDocument_RegistersTheHelper_AndHidesItFromTheSamePass()
    {
        var pass = new AddingPass("adder", PassPhase.Generate);
        var later = new RecordingPass("later", PassPhase.Naming);
        var project = TestWorkspaceBuilder.CreateProject(Target);
        var context = new PassContext { Solution = project.Solution };

        await ObfuscationPipeline.Build(new IObfuscationPass[] { pass, later }).ExecuteAsync(context);

        var helper = Assert.Single(context.Solution.Projects.Single().Documents, document => document.Name == "Helper.cs");
        Assert.True(context.IsGeneratedDocument(helper.Id));
        Assert.False(context.IsGeneratedDocument(project.DocumentIds.Single()));

        // The adding pass saw only the input document, before and after adding.
        Assert.Equal(new[] { project.DocumentIds.Single() }, pass.InputsBefore);
        Assert.Equal(new[] { project.DocumentIds.Single() }, pass.InputsAfter);
        Assert.True(pass.HelperWasGeneratedDuringPass);

        // The next pass sees the helper as an input, as built-in passes see earlier helpers.
        Assert.Contains(helper.Id, later.Inputs);
    }

    [Fact]
    public async Task GeneratedHelpers_AreSelectedEvenWhenTargetsExcludeEverythingElse()
    {
        var pass = new AddingPass("adder", PassPhase.Generate);
        var later = new RecordingPass("later", PassPhase.Naming);
        var project = TestWorkspaceBuilder.CreateProject(Target);
        var targets = new TargetSelectorSet(new[]
        {
            TargetSelector.Parse("T:Nothing.Here", new[] { "adder", "later" }),
        });
        var context = new PassContext { Solution = project.Solution, Targets = targets };

        await ObfuscationPipeline.Build(new IObfuscationPass[] { pass, later }).ExecuteAsync(context);

        var helper = context.Solution.Projects.Single().Documents.Single(document => document.Name == "Helper.cs");
        var root = await helper.GetSyntaxRootAsync();
        var model = await helper.GetSemanticModelAsync();
        Assert.True(context.TargetPolicy.IsSelected(helper.Id, root!.DescendantNodes().First(), model, "later", true));
        var inputDocument = project.Documents.Single();
        var inputClass = (await inputDocument.GetSyntaxRootAsync())!.DescendantNodes()
            .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ClassDeclarationSyntax>().First();
        Assert.False(context.TargetPolicy.IsSelected(
            inputDocument.Id, inputClass, await inputDocument.GetSemanticModelAsync(), "later", true));
    }

    [Fact]
    public void AddGeneratedDocument_PicksAFreeNameNextToTheProject()
    {
        var directory = Directory.CreateTempSubdirectory("rox-generated-");
        try
        {
            var projectPath = Path.Combine(directory.FullName, "Demo.csproj");
            var solution = CreateProjectOnDisk(projectPath, ("Helper.cs", "class A { }"));
            File.WriteAllText(Path.Combine(directory.FullName, "Helper_2.cs"), "// a file the workspace does not know about");
            var context = new PassContext { Solution = solution };
            var project = solution.Projects.Single();

            var added = context.AddGeneratedDocument(project, "Helper.cs", "class B { }");
            var again = context.AddGeneratedDocument(added.Project, "Helper.cs", "class C { }");

            Assert.Equal(Path.Combine(directory.FullName, "Helper_3.cs"), added.FilePath);
            Assert.Equal(Path.Combine(directory.FullName, "Helper_4.cs"), again.FilePath);
            Assert.True(context.IsGeneratedDocument(added.Id));
            Assert.True(context.IsGeneratedDocument(again.Id));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("Helper")]
    [InlineData("Helper.txt")]
    [InlineData("sub/Helper.cs")]
    [InlineData("..\\Helper.cs")]
    [InlineData("Hel:per.cs")]
    [InlineData(".cs")]
    [InlineData(" ")]
    public void AddGeneratedDocument_RejectsNamesThatAreNotPlainCSharpFiles(string fileName)
    {
        var project = TestWorkspaceBuilder.CreateProject(Target);
        var context = new PassContext { Solution = project.Solution };

        Assert.ThrowsAny<ArgumentException>(() => context.AddGeneratedDocument(project, fileName, "class X { }"));
    }

    [Fact]
    public void GetPassInputDocuments_OutsideThePipeline_IsSortedAndExcludesAddedDocuments()
    {
        var project = TestWorkspaceBuilder.CreateProject("class B { }", "class A { }");
        var context = new PassContext { Solution = project.Solution };

        var added = context.AddGeneratedDocument(project, "Helper.cs", "class H { }");
        var inputs = context.GetPassInputDocuments(project.Id);

        Assert.Equal(
            project.Documents.OrderBy(document => document.Name, StringComparer.Ordinal).Select(document => document.Id),
            inputs);
        Assert.DoesNotContain(added.Id, inputs);
    }

    [Fact]
    public async Task Pipeline_StopsWhenAPassAddsADocumentWithoutAPath()
    {
        var directory = Directory.CreateTempSubdirectory("rox-generated-");
        try
        {
            var solution = CreateProjectOnDisk(Path.Combine(directory.FullName, "Demo.csproj"), ("Program.cs", "class A { }"));
            var context = new PassContext { Solution = solution, TargetRoot = directory.FullName };
            var pass = new RawAddingPass("raw", filePath: null);

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => ObfuscationPipeline.Build(new IObfuscationPass[] { pass }).ExecuteAsync(context));

            Assert.Equal(PassDiagnosticIds.BadDocumentPath, PassDiagnostic.GetTag(exception));
            Assert.Equal("raw", context.FailedPass);
            Assert.Same(solution, context.Solution);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Pipeline_StopsWhenAPassAddsADocumentOutsideItsProject()
    {
        var directory = Directory.CreateTempSubdirectory("rox-generated-");
        try
        {
            var solution = CreateProjectOnDisk(Path.Combine(directory.FullName, "Demo.csproj"), ("Program.cs", "class A { }"));
            var context = new PassContext { Solution = solution, TargetRoot = directory.FullName };
            var outside = Path.Combine(Path.GetDirectoryName(directory.FullName)!, "Escaped.cs");
            var pass = new RawAddingPass("raw", outside);

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => ObfuscationPipeline.Build(new IObfuscationPass[] { pass }).ExecuteAsync(context));

            Assert.Equal(PassDiagnosticIds.BadDocumentPath, PassDiagnostic.GetTag(exception));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ProcessRunner_ReturnsWhenAProcessItStartedKeepsTheOutputOpen()
    {
        // The shell exits at once; the process it started holds the inherited pipes for about 8 s.
        var command = OperatingSystem.IsWindows()
            ? "start /b ping -n 9 127.0.0.1 & exit 7"
            : "sleep 8 & exit 7";
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var outcome = await ProcessRunner.RunShellAsync(
            command,
            Path.GetTempPath(),
            TimeSpan.FromMinutes(2),
            System.Threading.CancellationToken.None,
            streamGrace: TimeSpan.FromSeconds(2));

        Assert.False(outcome.TimedOut);
        Assert.Equal(7, outcome.ExitCode);
        Assert.True(outcome.StreamsLeftOpen);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(7), stopwatch.Elapsed.ToString());
    }

    [Fact]
    public async Task Pipeline_AcceptsAHelperNextToAProjectOutsideTheTargetRoot()
    {
        // A solution can include a project from outside the copied tree; built-in passes put
        // their helpers next to the project, and the guard must not stop them.
        var directory = Directory.CreateTempSubdirectory("rox-generated-");
        try
        {
            var projectDirectory = Directory.CreateDirectory(Path.Combine(directory.FullName, "shared"));
            var root = Directory.CreateDirectory(Path.Combine(directory.FullName, "root"));
            var solution = CreateProjectOnDisk(Path.Combine(projectDirectory.FullName, "Demo.csproj"), ("Program.cs", "class A { }"));
            var context = new PassContext { Solution = solution, TargetRoot = root.FullName };
            var pass = new RawAddingPass("raw", Path.Combine(projectDirectory.FullName, "Helper.cs"));

            await ObfuscationPipeline.Build(new IObfuscationPass[] { pass }).ExecuteAsync(context);

            Assert.Contains(context.Solution.Projects.Single().Documents, document => document.FilePath == pass.FilePath);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Pipeline_RecordsWhichPassesRanAndWhichWereSkipped()
    {
        var ran = new RecordingPass("ran", PassPhase.Generate);
        var skipped = new RecordingPass("skipped", PassPhase.Generate);
        var project = TestWorkspaceBuilder.CreateProject(Target);
        var targets = new TargetSelectorSet(new[] { TargetSelector.Parse("ran=*", new[] { "ran", "skipped" }) });
        var context = new PassContext { Solution = project.Solution, Targets = targets };

        await ObfuscationPipeline.Build(new IObfuscationPass[] { ran, skipped }).ExecuteAsync(context);

        Assert.Collection(
            context.PassResults,
            result => Assert.Equal(("ran", true), (result.CliName, result.Ran)),
            result =>
            {
                Assert.Equal(("skipped", false), (result.CliName, result.Ran));
                Assert.NotNull(result.SkipReason);
            });
    }

    // ── The helper-injecting sample ──

    [Fact]
    public async Task BoolHelperSample_LoadsFromDisk_InjectsAGeneratedHelper_AndPreservesBehavior()
    {
        var path = SamplePath("BoolHelperPass.cs");
        var set = CustomPassLoader.LoadFromFiles(new[] { path });
        var loaded = Assert.Single(set.Passes);
        Assert.Equal("bool-helper", loaded.Pass.CliName);
        Assert.Equal(PassPhase.Prepare, loaded.Pass.Phase);

        var input = TestWorkspaceBuilder.CreateProject(Target).Solution;
        var result = await PassTestKit.RunInMemoryAsync(
            input,
            () => CustomPassLoader.LoadFromFiles(new[] { path }).Passes.Select(pass => pass.Pass).ToList());

        Assert.True(result.Ok, string.Join(Environment.NewLine, result.Diagnostics));
        var output = result.Output!;
        var documents = output.Projects.Single().Documents.ToList();
        Assert.Equal(2, documents.Count);
        var helper = documents.Single(document => document.Name.StartsWith("RoXBool", StringComparison.Ordinal));
        var program = (await documents.Single(document => document != helper).GetTextAsync()).ToString();
        Assert.Contains(Path.GetFileNameWithoutExtension(helper.Name), program);
        Assert.Contains("return false;", Target);
        Assert.DoesNotContain("return false;", program);

        Assert.Equal(
            await TestWorkspaceBuilder.CompileAndInvokeAsync(input, "Demo.Program", "Run"),
            await TestWorkspaceBuilder.CompileAndInvokeAsync(output, "Demo.Program", "Run"));
    }

    [Fact]
    public async Task BoolHelperSample_KeepsLiteralsThatAnAttributedParameterCanSee()
    {
        const string source = """
            using System.Runtime.CompilerServices;

            namespace Demo
            {
                public static class Checks
                {
                    public static bool Check(bool value, [CallerArgumentExpression("value")] string text = "") => value;
                    public static bool Make(bool value) => value;
                    public static bool Checked(this bool value, [CallerArgumentExpression("value")] string text = "") => value;
                    public static bool Plain(bool value) => value;
                }

                public static class Program
                {
                    public static string Run()
                    {
                        var a = Checks.Check(true);
                        var b = Checks.Check(Checks.Make(false));
                        var c = Checks.Make(true).Checked();
                        var d = Checks.Plain(true);
                        return $"{a}{b}{c}{d}";
                    }
                }
            }
            """;
        var path = SamplePath("BoolHelperPass.cs");
        var input = TestWorkspaceBuilder.CreateProject(source).Solution;

        var result = await PassTestKit.RunInMemoryAsync(
            input,
            () => CustomPassLoader.LoadFromFiles(new[] { path }).Passes.Select(pass => pass.Pass).ToList());

        Assert.True(result.Ok, string.Join(Environment.NewLine, result.Diagnostics));
        var program = (await result.Output!.Projects.Single().Documents
            .Single(document => !document.Name.StartsWith("RoXBool", StringComparison.Ordinal))
            .GetTextAsync()).ToString();
        Assert.Contains("Checks.Check(true)", program);
        Assert.Contains("Checks.Check(Checks.Make(false))", program);
        Assert.Contains("Checks.Make(true).Checked()", program);
        Assert.DoesNotContain("Checks.Plain(true)", program);
    }

    [Fact]
    public async Task BoolHelperSample_RunsUnderTheDefaultPasses()
    {
        var path = SamplePath("BoolHelperPass.cs");
        var input = TestWorkspaceBuilder.CreateProject(Target).Solution;

        var result = await PassTestKit.RunInMemoryAsync(
            input,
            () => ObfuscationPipeline.CreateRegistry(
                    CustomPassLoader.LoadFromFiles(new[] { path }).Passes.Select(pass => pass.Pass).ToList())
                .Where(pass => pass.EnabledByDefault)
                .ToList());

        Assert.True(result.Ok, string.Join(Environment.NewLine, result.Diagnostics));
        Assert.Equal(
            await TestWorkspaceBuilder.CompileAndInvokeAsync(input, "Demo.Program", "Run"),
            await TestWorkspaceBuilder.CompileAndInvokeAsync(result.Output!, "Demo.Program", "Run"));
    }

    // ── In-memory test kit ──

    [Fact]
    public async Task TestKit_ReportsNondeterminism()
    {
        var input = TestWorkspaceBuilder.CreateProject(Target).Solution;

        var result = await PassTestKit.RunInMemoryAsync(input, () => new IObfuscationPass[] { new CountingPass() });

        Assert.False(result.Ok);
        Assert.NotEmpty(result.NondeterministicDocuments);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Id == PassDiagnosticIds.Nondeterministic);
    }

    [Fact]
    public async Task TestKit_ReportsOutputCompileErrorsWithLocations()
    {
        var input = TestWorkspaceBuilder.CreateProject(Target).Solution;

        var result = await PassTestKit.RunInMemoryAsync(input, () => new IObfuscationPass[] { new BreakingPass() });

        Assert.False(result.Ok);
        var error = Assert.Single(result.CompileErrors, diagnostic => diagnostic.Id == "CS0103");
        Assert.Equal(PassDiagnosticStages.OutputBuild, error.Stage);
        Assert.NotNull(error.Line);
    }

    [Fact]
    public async Task TestKit_RefusesInputThatDoesNotCompile_AndOutputThatDidNotChange()
    {
        var broken = TestWorkspaceBuilder.CreateProject("class A { void M() { Missing(); } }").Solution;
        var brokenResult = await PassTestKit.RunInMemoryAsync(broken, () => new IObfuscationPass[] { new RecordingPass("noop", PassPhase.Generate) });
        Assert.Contains(brokenResult.Diagnostics, diagnostic => diagnostic.Id == PassDiagnosticIds.FixtureFailed);

        var fine = TestWorkspaceBuilder.CreateProject(Target).Solution;
        var unchanged = await PassTestKit.RunInMemoryAsync(fine, () => new IObfuscationPass[] { new RecordingPass("noop", PassPhase.Generate) });
        Assert.False(unchanged.Ok);
        Assert.Contains(unchanged.Diagnostics, diagnostic => diagnostic.Id == PassDiagnosticIds.NoChange);
    }

    [Fact]
    public async Task TestKit_RunsPassesThatAreOffByDefault()
    {
        var input = TestWorkspaceBuilder.CreateProject(Target).Solution;

        var result = await PassTestKit.RunInMemoryAsync(input, () => new IObfuscationPass[] { new AddingPass("off", PassPhase.Generate, enabledByDefault: false) });

        Assert.True(result.Ok, string.Join(Environment.NewLine, result.Diagnostics));
        Assert.Contains(result.ChangedDocuments, document => document.EndsWith("Helper.cs", StringComparison.Ordinal));
    }

    // ── Structured diagnostics ──

    [Fact]
    public void LoaderDiagnostics_CarryIdsAndLocations()
    {
        var source = """
            using System.Threading.Tasks;
            using Microsoft.CodeAnalysis;
            using RoX;

            public sealed class TestPass : IObfuscationPass
            {
                public string Name => "Test";
                public string CliName => "test-pass";
                public string Description => "Test pass";
                public bool EnabledByDefault => true;
                public Task<Solution> ExecuteAsync(PassContext context)
                {
                    int broken = "text";
                    return Task.FromResult(context.Solution);
                }
            }
            """;

        var exception = Assert.Throws<CustomPassLoadException>(
            () => CustomPassLoader.LoadFromSources(new[] { new CustomPassSource("TestPass.cs", source) }));

        var error = Assert.Single(exception.Diagnostics);
        Assert.Equal("CS0029", error.Id);
        Assert.Equal(PassDiagnosticSeverity.Error, error.Severity);
        Assert.Equal(PassDiagnosticStages.Load, error.Stage);
        Assert.Equal("TestPass.cs", error.File);
        Assert.Equal(13, error.Line);
        Assert.Equal(22, error.Column);
        Assert.Equal(error.ToDisplayString(), Assert.Single(exception.Details));
    }

    [Fact]
    public void LoaderDiagnostics_ForMissingFiles_AndUnseededRandomness()
    {
        var missing = Path.Combine(Path.GetTempPath(), "rox-missing-" + Guid.NewGuid().ToString("N") + ".cs");
        var notFound = Assert.Throws<CustomPassLoadException>(() => CustomPassLoader.LoadFromFiles(new[] { missing }));
        Assert.Equal(PassDiagnosticIds.SourceNotFound, Assert.Single(notFound.Diagnostics).Id);
        Assert.Equal(missing, notFound.Diagnostics[0].File);

        var unseeded = Assert.Throws<CustomPassLoadException>(() => CustomPassLoader.LoadFromSources(new[]
        {
            new CustomPassSource("Random.cs", PassWithBody("var value = new System.Random().Next();")),
        }));
        var finding = Assert.Single(unseeded.Diagnostics);
        Assert.Equal(PassDiagnosticIds.UnseededRandomness, finding.Id);
        Assert.Equal("Random.cs", finding.File);
        Assert.NotNull(finding.Line);

        var allowed = CustomPassLoader.LoadFromSources(
            new[] { new CustomPassSource("Random.cs", PassWithBody("var value = new System.Random().Next();")) },
            allowUnseededRandomness: true);
        Assert.Equal(PassDiagnosticSeverity.Warning, Assert.Single(allowed.WarningDiagnostics).Severity);
    }

    [Fact]
    public void RegistrationAndSettingErrors_AreTaggedWithIds()
    {
        var invalid = Assert.Throws<ArgumentException>(() => ObfuscationPipeline.CreateRegistry(
            new IObfuscationPass[] { new RecordingPass("Bad_Name", PassPhase.Generate) }));
        Assert.Equal(PassDiagnosticIds.InvalidName, PassDiagnostic.GetTag(invalid));

        var duplicate = Assert.Throws<ArgumentException>(() => ObfuscationPipeline.CreateRegistry(
            new IObfuscationPass[] { new RecordingPass("rename", PassPhase.Generate) }));
        Assert.Equal(PassDiagnosticIds.DuplicateName, PassDiagnostic.GetTag(duplicate));

        var unknownPhase = Assert.Throws<ArgumentException>(() => ObfuscationPipeline.CreateRegistry(
            new IObfuscationPass[] { new RecordingPass("odd", (PassPhase)42) }));
        Assert.Equal(PassDiagnosticIds.UnknownPhase, PassDiagnostic.GetTag(unknownPhase));

        var option = Assert.Throws<ArgumentException>(() => Program.ParseCustomPassSettings(
            new[] { "nobody:key=value" }, CustomPassSet.Empty));
        Assert.Equal(PassDiagnosticIds.InvalidPassOption, PassDiagnostic.GetTag(option));
    }

    [Fact]
    public async Task PassExceptions_PointAtTheLineInThePassSource()
    {
        var set = CustomPassLoader.LoadFromSources(new[]
        {
            new CustomPassSource("Throws.cs", PassWithBody("if (context != null) throw new System.InvalidOperationException(\"boom\");")),
        });
        var context = new PassContext { Solution = TestWorkspaceBuilder.CreateProject(Target).Solution };

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ObfuscationPipeline.Build(set.Passes.Select(pass => pass.Pass).ToList()).ExecuteAsync(context));
        var diagnostic = RunReport.DescribeRunFailure(exception, context.FailedPass, set);

        Assert.Equal(PassDiagnosticIds.PassThrew, diagnostic.Id);
        Assert.Equal("test-pass", diagnostic.Pass);
        Assert.Equal("Throws.cs", diagnostic.File);
        Assert.Equal(13, diagnostic.Line);
        Assert.Contains("boom", diagnostic.Message);
    }

    [Fact]
    public void RunReport_OkFollowsTheExitCode_AndAFailureAlwaysHasAnError()
    {
        using (var scope = RunReport.Begin("run"))
        {
            using var json = JsonDocument.Parse(scope.Report.ToJson(1));
            var root = json.RootElement;
            Assert.False(root.GetProperty("ok").GetBoolean());
            Assert.Equal(1, root.GetProperty("exitCode").GetInt32());
            var diagnostic = Assert.Single(root.GetProperty("diagnostics").EnumerateArray());
            Assert.Equal(PassDiagnosticIds.Failed, diagnostic.GetProperty("id").GetString());
        }

        using (var scope = RunReport.Begin("run"))
        {
            using var json = JsonDocument.Parse(scope.Report.ToJson(0));
            Assert.True(json.RootElement.GetProperty("ok").GetBoolean());
            Assert.Empty(json.RootElement.GetProperty("diagnostics").EnumerateArray());
        }

        Assert.Null(RunReport.Current);
    }

    // ── Pieces of the disk-based kit ──

    [Fact]
    public void BuildOutputParser_ReadsLocatedAndUnlocatedErrors_Once()
    {
        var output = string.Join("\n",
            "  Determining projects to restore...",
            @"C:\w\run\Demo\Program.cs(12,9): error CS0103: The name 'x' does not exist in the current context [C:\w\run\Demo\Demo.csproj]",
            @"C:\w\run\Demo\Program.cs(12,9): error CS0103: The name 'x' does not exist in the current context [C:\w\run\Demo\Demo.csproj]",
            @"C:\w\run\Demo\Program.cs(3,1): warning CS0168: unused [C:\w\run\Demo\Demo.csproj]",
            @"C:\w\run\Demo\Demo.csproj : error NU1101: Unable to find package Nope. [C:\w\run\Demo.sln]",
            "MSBUILD : error MSB1009: Project file does not exist.");

        var errors = BuildOutputParser.ParseErrors(output, PassDiagnosticStages.OutputBuild, path => path.Replace(@"\run\", @"\out\"));

        Assert.Collection(
            errors,
            error =>
            {
                Assert.Equal("CS0103", error.Id);
                Assert.Equal(@"C:\w\out\Demo\Program.cs", error.File);
                Assert.Equal((12, 9), (error.Line, error.Column));
                Assert.Equal("The name 'x' does not exist in the current context", error.Message);
            },
            error =>
            {
                Assert.Equal("NU1101", error.Id);
                Assert.Equal(@"C:\w\out\Demo\Demo.csproj", error.File);
                Assert.Null(error.Line);
            },
            error =>
            {
                Assert.Equal("MSB1009", error.Id);
                Assert.Null(error.File);
            });
    }

    [Fact]
    public void TreeComparer_IgnoresBuildOutput_AndNamesTheFirstDifferentLine()
    {
        var root = Directory.CreateTempSubdirectory("rox-tree-");
        try
        {
            var left = Path.Combine(root.FullName, "left");
            var right = Path.Combine(root.FullName, "right");
            foreach (var side in new[] { left, right })
            {
                Directory.CreateDirectory(Path.Combine(side, "src", "obj"));
                File.WriteAllText(Path.Combine(side, "same.txt"), "a\nb\n");
                File.WriteAllText(Path.Combine(side, "src", "obj", "noise.txt"), Guid.NewGuid().ToString());
            }

            File.WriteAllText(Path.Combine(left, "src", "code.cs"), "one\ntwo\nthree\n");
            File.WriteAllText(Path.Combine(right, "src", "code.cs"), "one\ntwo\nTHREE\n");
            File.WriteAllText(Path.Combine(right, "extra.cs"), "");

            var differences = TreeComparer.Compare(left, right);

            Assert.Equal(
                new[] { new TreeDifference("extra.cs", "onlyInSecond", null), new TreeDifference("src/code.cs", "different", 3) },
                differences);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void DescribeMismatch_ComparesExitCodeAndNormalizedStdout()
    {
        var original = new ProcessOutcome(0, "a\r\nb\r\n", "", false);

        Assert.Null(PassTestRunner.DescribeMismatch(original, new ProcessOutcome(0, "a\nb\n", "noise", false), PassTestCompareMode.Stdout));
        Assert.Contains("line 2", PassTestRunner.DescribeMismatch(original, new ProcessOutcome(0, "a\nc\n", "", false), PassTestCompareMode.Stdout));
        Assert.Contains("Exit code", PassTestRunner.DescribeMismatch(original, new ProcessOutcome(3, "a\nb\n", "", false), PassTestCompareMode.Exit));
        Assert.Null(PassTestRunner.DescribeMismatch(original, new ProcessOutcome(0, "different", "", false), PassTestCompareMode.Exit));
    }

    // ── Helpers ──

    private static string PassWithBody(string body) => $$"""
        using System.Threading.Tasks;
        using Microsoft.CodeAnalysis;
        using RoX;

        public sealed class TestPass : IObfuscationPass
        {
            public string Name => "Test";
            public string CliName => "test-pass";
            public string Description => "Test pass";
            public bool EnabledByDefault => true;
            public Task<Solution> ExecuteAsync(PassContext context)
            {
                {{body}}
                return Task.FromResult(context.Solution);
            }
        }
        """;

    private static Solution CreateProjectOnDisk(string projectPath, params (string Name, string Text)[] documents)
    {
        var workspace = new AdhocWorkspace();
        var projectId = ProjectId.CreateNewId();
        var solution = workspace.CurrentSolution.AddProject(ProjectInfo.Create(
            projectId,
            VersionStamp.Create(),
            "Demo",
            "Demo",
            LanguageNames.CSharp,
            filePath: projectPath,
            compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)));
        var directory = Path.GetDirectoryName(projectPath)!;
        foreach (var (name, text) in documents)
        {
            solution = solution.AddDocument(
                DocumentId.CreateNewId(projectId), name, SourceText.From(text), filePath: Path.Combine(directory, name));
        }

        return solution;
    }

    private sealed class AddingPass : IObfuscationPass
    {
        private readonly bool _enabledByDefault;

        public AddingPass(string cliName, PassPhase phase, bool enabledByDefault = true)
        {
            CliName = cliName;
            Phase = phase;
            _enabledByDefault = enabledByDefault;
        }

        public string Name => CliName;
        public string CliName { get; }
        public string Description => "Adds Helper.cs";
        public bool EnabledByDefault => _enabledByDefault;
        public PassPhase Phase { get; }
        public AttributeTargetingSupport AttributeTargeting => AttributeTargetingSupport.Targetable;
        public IReadOnlyList<DocumentId> InputsBefore { get; private set; } = Array.Empty<DocumentId>();
        public IReadOnlyList<DocumentId> InputsAfter { get; private set; } = Array.Empty<DocumentId>();
        public bool HelperWasGeneratedDuringPass { get; private set; }

        public Task<Solution> ExecuteAsync(PassContext context)
        {
            var project = context.Solution.Projects.Single();
            InputsBefore = context.GetPassInputDocuments(project.Id);
            var helper = context.AddGeneratedDocument(project, "Helper.cs", "internal static class Helper { }");
            InputsAfter = context.GetPassInputDocuments(project.Id);
            HelperWasGeneratedDuringPass = context.IsGeneratedDocument(helper.Id);
            return Task.FromResult(helper.Project.Solution);
        }
    }

    private sealed class RawAddingPass : IObfuscationPass
    {
        private readonly string? _filePath;

        public RawAddingPass(string cliName, string? filePath)
        {
            CliName = cliName;
            _filePath = filePath;
        }

        public string? FilePath => _filePath;
        public string Name => CliName;
        public string CliName { get; }
        public string Description => "Adds a document directly";
        public bool EnabledByDefault => true;

        public Task<Solution> ExecuteAsync(PassContext context)
        {
            var project = context.Solution.Projects.Single();
            return Task.FromResult(project.AddDocument("Raw.cs", "class Raw { }", filePath: _filePath).Project.Solution);
        }
    }

    private sealed class RecordingPass : IObfuscationPass
    {
        public RecordingPass(string cliName, PassPhase phase)
        {
            CliName = cliName;
            Phase = phase;
        }

        public string Name => CliName;
        public string CliName { get; }
        public string Description => "Records its inputs";
        public bool EnabledByDefault => true;
        public PassPhase Phase { get; }
        public AttributeTargetingSupport AttributeTargeting => AttributeTargetingSupport.Targetable;
        public List<DocumentId> Inputs { get; } = new();

        public Task<Solution> ExecuteAsync(PassContext context)
        {
            foreach (var project in context.Solution.Projects)
                Inputs.AddRange(context.GetPassInputDocuments(project.Id));
            return Task.FromResult(context.Solution);
        }
    }

    // Static state survives between the kit's two runs: the second run writes a different comment.
    private sealed class CountingPass : IObfuscationPass
    {
        private static int s_runs;

        public string Name => "Counting";
        public string CliName => "counting";
        public string Description => "Writes a run counter";
        public bool EnabledByDefault => true;

        public async Task<Solution> ExecuteAsync(PassContext context)
        {
            var run = System.Threading.Interlocked.Increment(ref s_runs);
            var document = context.Solution.Projects.Single().Documents.Single();
            var text = await document.GetTextAsync();
            return document.WithText(SourceText.From(text + "\n// run " + run)).Project.Solution;
        }
    }

    private sealed class BreakingPass : IObfuscationPass
    {
        public string Name => "Breaking";
        public string CliName => "breaking";
        public string Description => "Adds a reference to a name that does not exist";
        public bool EnabledByDefault => true;

        public async Task<Solution> ExecuteAsync(PassContext context)
        {
            var document = context.Solution.Projects.Single().Documents.Single();
            var text = (await document.GetTextAsync()).ToString();
            return document.WithText(SourceText.From(text + "\nclass Broken { int M() => missingName; }")).Project.Solution;
        }
    }
}
