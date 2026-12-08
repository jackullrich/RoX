using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RoX.CustomPasses;
using RoX.PassTesting;
using Xunit;

namespace RoX.Tests;

/// <summary>
/// Runs the real RoX executable, as an agent or a person would: <c>test-pass</c> on the
/// sample fixture, and <c>--diagnostics-format json</c>. These start <c>dotnet restore</c>
/// and <c>dotnet build</c>, so they take tens of seconds each.
/// </summary>
[Trait("Category", "EndToEnd")]
public sealed class PassTestCommandTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(10);

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "RoX.sln")))
            directory = directory.Parent;

        Assert.NotNull(directory);
        return directory!.FullName;
    }

    private static string RoXExecutable()
        => Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "RoX.exe" : "RoX");

    private static string Fixture() => Path.Combine(RepositoryRoot(), "samples", "fixtures", "Demo");

    private static string Sample(string name) => Path.Combine(RepositoryRoot(), "samples", "passes", name);

    private static Task<ProcessOutcome> RunRoXAsync(params string[] arguments)
        => ProcessRunner.RunAsync(RoXExecutable(), arguments, RepositoryRoot(), Timeout, CancellationToken.None);

    /// <summary>Parses stdout as exactly one JSON document; anything else on stdout fails the test.</summary>
    private static JsonElement ParseSingleDocument(ProcessOutcome outcome)
    {
        using var document = JsonDocument.Parse(outcome.StandardOutput);
        return document.RootElement.Clone();
    }

    [Fact]
    public async Task TestPass_PassesForTheHelperSample_AndReportsEveryCheck()
    {
        var outcome = await RunRoXAsync(
            "test-pass", Fixture(),
            "--pass-file", Sample("BoolHelperPass.cs"),
            "--run", "dotnet run --project Demo -c Release --no-build",
            "--diagnostics-format", "json");

        var root = ParseSingleDocument(outcome);
        Assert.True(outcome.ExitCode == 0, outcome.StandardOutput + outcome.StandardError);
        Assert.Equal("test-pass", root.GetProperty("command").GetString());
        Assert.True(root.GetProperty("ok").GetBoolean());

        var test = root.GetProperty("test");
        Assert.Equal(1337, test.GetProperty("seed").GetInt32());
        Assert.Equal(new[] { "bool-helper" }, test.GetProperty("passes").EnumerateArray().Select(pass => pass.GetString()));
        foreach (var check in test.GetProperty("checks").EnumerateObject())
            Assert.Equal((check.Name, PassTestStatus.Passed), (check.Name, check.Value.GetProperty("status").GetString()));

        // A temporary work directory is removed when everything passed.
        // Removal can fail when a scanner holds a file; the report then says it was kept.
        var kept = test.GetProperty("workDirectoryKept").GetBoolean();
        Assert.Equal(kept, Directory.Exists(test.GetProperty("workDirectory").GetString()));
        if (!kept)
            Assert.False(test.TryGetProperty("outputDirectory", out _));
    }

    [Fact]
    public async Task LegacyStringEncryption_IsReproducibleAcrossProcessesAndVariesBySeed()
    {
        var temp = Directory.CreateTempSubdirectory("rox-legacy-strings-");
        try
        {
            const int documents = 24;
            var fixture = Directory.CreateDirectory(Path.Combine(temp.FullName, "fixture")).FullName;
            var project = Directory.CreateDirectory(Path.Combine(fixture, "Demo")).FullName;
            File.WriteAllText(Path.Combine(fixture, "Demo.slnx"),
                """<Solution><Project Path="Demo/Demo.csproj" /></Solution>""");
            File.WriteAllText(Path.Combine(project, "Demo.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <OutputType>Exe</OutputType>
                  </PropertyGroup>
                </Project>
                """);
            File.WriteAllLines(Path.Combine(project, "Program.cs"),
                Enumerable.Range(0, documents).Select(i => $"Document{i:D2}.Print();"));

            var sourceFiles = Enumerable.Range(0, documents).Select(i => $"Document{i:D2}.cs").ToArray();
            for (var i = 0; i < sourceFiles.Length; i++)
            {
                var statements = Enumerable.Range(0, 64)
                    .Select(j => $"        System.Console.WriteLine(\"document {i:D2}, literal {j:D2}\");");
                File.WriteAllLines(Path.Combine(project, sourceFiles[i]), new[]
                {
                    $"internal static class Document{i:D2} {{",
                    "    internal static void Print() {",
                }.Concat(statements).Concat(new[] { "    }", "}" }));
            }

            var work = Path.Combine(temp.FullName, "work");
            var outcome = await RunRoXAsync(
                "test-pass", fixture, "--pass", "string-encrypt", "--seed", "303", "--runs", "4",
                "--run", "dotnet run --project Demo -c Release --no-build", "--work-dir", work,
                "--diagnostics-format", "json", "--", "--string-encrypt-profile", "legacy");
            Assert.True(outcome.ExitCode == 0, outcome.StandardOutput + outcome.StandardError);

            var test = ParseSingleDocument(outcome).GetProperty("test");
            var checks = test.GetProperty("checks");
            foreach (var check in checks.EnumerateObject())
                Assert.Equal((check.Name, PassTestStatus.Passed), (check.Name, check.Value.GetProperty("status").GetString()));

            var output = test.GetProperty("outputDirectory").GetString()!;
            var rewritten = TreeComparer.Compare(fixture, output);
            foreach (var file in sourceFiles)
                Assert.Contains(rewritten, difference => difference.Path == "Demo/" + file && difference.Kind == "different");

            var restoredInput = Path.Combine(work, "input");
            var sameSeed = Path.Combine(temp.FullName, "same-seed");
            var otherSeed = Path.Combine(temp.FullName, "other-seed");
            foreach (var (seed, destination) in new[] { ("303", sameSeed), ("304", otherSeed) })
            {
                var transform = await RunRoXAsync(restoredInput, destination, "--enable", "string-encrypt",
                    "--string-encrypt-profile", "legacy", "--seed", seed);
                Assert.True(transform.ExitCode == 0, transform.StandardOutput + transform.StandardError);
            }

            Assert.Empty(TreeComparer.Compare(output, sameSeed));
            Assert.Contains(TreeComparer.Compare(output, otherSeed),
                difference => difference.Path == "Demo/" + sourceFiles[0] && difference.Kind == "different");
        }
        finally
        {
            PassTestRunner.TryDelete(temp.FullName);
        }
    }

    [Fact]
    public async Task TestPass_ReportsABehaviorChange_AndKeepsTheWorkDirectory()
    {
        var passDirectory = Directory.CreateTempSubdirectory("rox-broken-pass-");
        var workDirectory = Path.Combine(Path.GetTempPath(), "rox-test-pass-e2e-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            // Swap the branches without negating the condition.
            var source = File.ReadAllText(Sample("SwapIfElsePass.cs"))
                .Replace("\"swap-if-else\"", "\"broken-swap\"", StringComparison.Ordinal)
                .Replace(".WithCondition(negated.WithTriviaFrom(visited.Condition))", "", StringComparison.Ordinal);
            var passPath = Path.Combine(passDirectory.FullName, "BrokenSwap.cs");
            File.WriteAllText(passPath, source);

            var outcome = await RunRoXAsync(
                "test-pass", Fixture(),
                "--pass-file", passPath,
                "--run", "dotnet run --project Demo -c Release --no-build",
                "--work-dir", workDirectory,
                "--diagnostics-format", "json");

            var root = ParseSingleDocument(outcome);
            Assert.Equal(1, outcome.ExitCode);
            Assert.False(root.GetProperty("ok").GetBoolean());
            var checks = root.GetProperty("test").GetProperty("checks");
            Assert.Equal(PassTestStatus.Passed, checks.GetProperty("outputBuild").GetProperty("status").GetString());
            Assert.Equal(PassTestStatus.Failed, checks.GetProperty("behavior").GetProperty("status").GetString());
            Assert.Contains(
                root.GetProperty("diagnostics").EnumerateArray(),
                diagnostic => diagnostic.GetProperty("id").GetString() == PassDiagnosticIds.BehaviorChanged);

            // A --work-dir is never deleted, so the output can be inspected.
            Assert.True(File.Exists(Path.Combine(workDirectory, "out", "Demo", "Program.cs")));
        }
        finally
        {
            passDirectory.Delete(recursive: true);
            PassTestRunner.TryDelete(workDirectory);
        }
    }

    [Fact]
    public async Task DiagnosticsJson_ReportsCompileErrorsAsTheOnlyThingOnStdout()
    {
        var passDirectory = Directory.CreateTempSubdirectory("rox-bad-pass-");
        try
        {
            var passPath = Path.Combine(passDirectory.FullName, "Bad.cs");
            File.WriteAllText(passPath, File.ReadAllText(Sample("SwapIfElsePass.cs"))
                .Replace("var probability = 100;", "var probability = \"x\";", StringComparison.Ordinal));

            var outcome = await RunRoXAsync("--list-passes", "--pass-file", passPath, "--diagnostics-format", "json");

            var root = ParseSingleDocument(outcome);
            Assert.Equal(1, outcome.ExitCode);
            Assert.False(root.GetProperty("ok").GetBoolean());
            var error = root.GetProperty("diagnostics").EnumerateArray().First();
            Assert.Equal("CS0029", error.GetProperty("id").GetString());
            Assert.Equal(PassDiagnosticStages.Load, error.GetProperty("stage").GetString());
            Assert.Equal(passPath, error.GetProperty("file").GetString());
            Assert.True(error.GetProperty("line").GetInt32() > 0);

            // The human-readable form still goes to stderr.
            Assert.Contains("error CS0029", outcome.StandardError);
        }
        finally
        {
            passDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task DiagnosticsJson_CoversHelpAndParseErrors()
    {
        var help = await RunRoXAsync("--help", "--diagnostics-format", "json");
        Assert.Equal(0, help.ExitCode);
        Assert.True(ParseSingleDocument(help).GetProperty("ok").GetBoolean());
        Assert.Contains("test-pass", help.StandardError);

        var parseError = await RunRoXAsync("test-pass", "--diagnostics-format", "json");
        Assert.NotEqual(0, parseError.ExitCode);
        var root = ParseSingleDocument(parseError);
        Assert.False(root.GetProperty("ok").GetBoolean());
        Assert.Contains(
            root.GetProperty("diagnostics").EnumerateArray(),
            diagnostic => diagnostic.GetProperty("id").GetString() == PassDiagnosticIds.InvalidUsage);
    }

    [Fact]
    public async Task TestPass_RejectsRootArgumentsAndReservedOptions()
    {
        var withRootArgument = await RunRoXAsync("somewhere", "test-pass", Fixture(), "--pass", "rename");
        Assert.Equal(1, withRootArgument.ExitCode);
        Assert.Contains("does not take <source-dir>", withRootArgument.StandardError);

        var reserved = await RunRoXAsync("test-pass", Fixture(), "--pass", "rename", "--", "--seed", "5");
        Assert.Equal(1, reserved.ExitCode);
        Assert.Contains("sets --seed itself", reserved.StandardError);

        var colon = await RunRoXAsync("test-pass", Fixture(), "--pass", "rename", "--", "--seed:5");
        Assert.Equal(1, colon.ExitCode);
        Assert.Contains("sets --seed:5 itself", colon.StandardError);

        // A main-command option before test-pass would bind to the main command and be ignored.
        var before = await RunRoXAsync("--seed", "5", "test-pass", Fixture(), "--pass", "rename");
        Assert.Equal(1, before.ExitCode);
        Assert.Contains("before test-pass would be ignored", before.StandardError);
    }

    [Fact]
    public async Task TestPass_BuildsRunOneWhenALaterRunDiffers()
    {
        // String hash codes differ per process, so each run writes a different comment.
        var passDirectory = Directory.CreateTempSubdirectory("rox-hash-pass-");
        var workDirectory = Path.Combine(Path.GetTempPath(), "rox-test-pass-e2e-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var passPath = Path.Combine(passDirectory.FullName, "HashPass.cs");
            File.WriteAllText(passPath, HashCommentPass);

            var outcome = await RunRoXAsync(
                "test-pass", Fixture(),
                "--pass-file", passPath,
                "--work-dir", workDirectory,
                "--diagnostics-format", "json");

            var root = ParseSingleDocument(outcome);
            Assert.Equal(1, outcome.ExitCode);
            var test = root.GetProperty("test");
            var checks = test.GetProperty("checks");
            Assert.Equal(PassTestStatus.Failed, checks.GetProperty("deterministic").GetProperty("status").GetString());
            Assert.Equal(PassTestStatus.Passed, checks.GetProperty("outputBuild").GetProperty("status").GetString());
            Assert.Equal(Path.Combine(workDirectory, "out.1"), test.GetProperty("outputDirectory").GetString());
            Assert.Contains(
                root.GetProperty("diagnostics").EnumerateArray(),
                diagnostic => diagnostic.GetProperty("id").GetString() == PassDiagnosticIds.Nondeterministic
                    && diagnostic.TryGetProperty("file", out var file)
                    && File.Exists(file.GetString()));
        }
        finally
        {
            passDirectory.Delete(recursive: true);
            PassTestRunner.TryDelete(workDirectory);
        }
    }

    [Fact]
    public async Task TestPass_BuildsTheOutputsOwnSolutions_WithRenameFiles()
    {
        var workDirectory = Path.Combine(Path.GetTempPath(), "rox-test-pass-e2e-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var outcome = await RunRoXAsync(
                "test-pass", Fixture(),
                "--pass-file", Sample("BoolHelperPass.cs"),
                "--work-dir", workDirectory,
                "--diagnostics-format", "json",
                "--", "--rename-files");

            var root = ParseSingleDocument(outcome);
            Assert.True(outcome.ExitCode == 0, outcome.StandardOutput + outcome.StandardError);
            var output = root.GetProperty("test").GetProperty("outputDirectory").GetString()!;
            Assert.False(File.Exists(Path.Combine(output, "Demo.sln")), "--rename-files did not rename the solution");
            Assert.Single(Program.FindSolutions(output));
        }
        finally
        {
            PassTestRunner.TryDelete(workDirectory);
        }
    }

    private const string HashCommentPass = """
        using System.Linq;
        using System.Threading.Tasks;
        using Microsoft.CodeAnalysis;
        using Microsoft.CodeAnalysis.CSharp;
        using RoX;

        public sealed class HashCommentPass : IObfuscationPass
        {
            public string Name => "Hash comment";
            public string CliName => "hash-comment";
            public string Description => "Writes a per-process hash code into a comment";
            public bool EnabledByDefault => true;

            public async Task<Solution> ExecuteAsync(PassContext context)
            {
                var solution = context.Solution;
                foreach (var project in solution.Projects.ToList())
                {
                    foreach (var id in context.GetPassInputDocuments(project.Id))
                    {
                        var document = solution.GetDocument(id)!;
                        var root = await document.GetSyntaxRootAsync();
                        var comment = SyntaxFactory.Comment("// " + "rox".GetHashCode() + "\n");
                        solution = solution.WithDocumentSyntaxRoot(id, root!.WithLeadingTrivia(root.GetLeadingTrivia().Insert(0, comment)));
                    }
                }

                return solution;
            }
        }
        """;
}
