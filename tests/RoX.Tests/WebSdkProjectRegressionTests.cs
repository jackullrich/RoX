using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using RoX.PassTesting;
using Xunit;

namespace RoX.Tests;

/// <summary>
/// Runs the real RoX executable on a solution that contains a Microsoft.NET.Sdk.Web
/// project. Found by the runtime corpus check on Markdig, whose solution has one.
/// Starts <c>dotnet restore</c>, so it takes several seconds.
/// </summary>
[Trait("Category", "EndToEnd")]
public sealed class WebSdkProjectRegressionTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

    private static string RoXExecutable()
        => Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "RoX.exe" : "RoX");

    // The Web SDK declares its <Analyzer> items in an imported props file. RoX drops
    // analyzer references from the loaded solution; applying that as a project change
    // made the workspace try to delete those items and throw "Cannot modify an
    // evaluated object originating in an imported file", after every pass had run and
    // before anything was written.
    [Fact]
    public async Task Run_WritesOutputForSolutionWithWebSdkProject()
    {
        var work = Directory.CreateTempSubdirectory("rox-web-sdk-");
        try
        {
            var source = Path.Combine(work.FullName, "source");
            var destination = Path.Combine(work.FullName, "output");
            var project = Path.Combine(source, "Site");
            Directory.CreateDirectory(project);

            File.WriteAllText(Path.Combine(source, "Site.slnx"), """
                <Solution>
                  <Project Path="Site/Site.csproj" />
                </Solution>
                """);
            File.WriteAllText(Path.Combine(project, "Site.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk.Web">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(project, "Program.cs"), """
                namespace Site;

                public static class Program
                {
                    public static int Main(string[] args)
                    {
                        if (args.Length > 3)
                            return 1;
                        return 0;
                    }
                }
                """);

            var restore = await ProcessRunner.RunAsync(
                "dotnet", new[] { "restore", Path.Combine(source, "Site.slnx"), "--nologo" },
                source, Timeout, CancellationToken.None);
            Assert.True(restore.ExitCode == 0, restore.StandardOutput + restore.StandardError);

            var outcome = await ProcessRunner.RunAsync(
                RoXExecutable(),
                new[] { source, destination, "--enable", "fix-unbraced", "--seed", "7" },
                work.FullName, Timeout, CancellationToken.None);

            Assert.True(outcome.ExitCode == 0, outcome.StandardOutput + outcome.StandardError);
            var rewritten = File.ReadAllText(Path.Combine(destination, "Site", "Program.cs"));
            Assert.Matches(@"if \(args\.Length > 3\)\s*\{\s*return 1;\s*\}", rewritten);

            // The project file is not the place to drop analyzers: it is left as written.
            Assert.Equal(
                File.ReadAllText(Path.Combine(project, "Site.csproj")),
                File.ReadAllText(Path.Combine(destination, "Site", "Site.csproj")));
        }
        finally
        {
            try { work.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
