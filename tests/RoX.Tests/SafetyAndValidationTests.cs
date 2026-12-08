using System;
using System.IO;
using System.Linq;
using Xunit;

namespace RoX.Tests;

public sealed class SafetyAndValidationTests
{
    [Fact]
    public void DirectoryValidation_RejectsEqualAndNestedTrees()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "rox-safety-root"));
        var source = Path.Combine(root, "source");
        var childDestination = Path.Combine(source, "output");
        var siblingDestination = Path.Combine(root, "output");

        Assert.False(Program.TryValidateDirectoryRelationship(source, source, out _));
        Assert.False(Program.TryValidateDirectoryRelationship(source, childDestination, out _));
        Assert.False(Program.TryValidateDirectoryRelationship(source, root, out _));
        Assert.True(Program.TryValidateDirectoryRelationship(source, siblingDestination, out var error));
        Assert.Null(error);
    }

    [Fact]
    public void DestinationReplace_RequiresEmptyMarkedOrForced()
    {
        var root = Path.Combine(Path.GetTempPath(), "rox-dest-" + Guid.NewGuid().ToString("N"));
        try
        {
            Assert.Null(Program.GetDestinationReplaceError(root, force: false));

            Directory.CreateDirectory(root);
            Assert.Null(Program.GetDestinationReplaceError(root, force: false));

            File.WriteAllText(Path.Combine(root, "notes.txt"), "keep me");
            var error = Program.GetDestinationReplaceError(root, force: false);
            Assert.Contains("--force", error);
            Assert.Null(Program.GetDestinationReplaceError(root, force: true));

            File.WriteAllText(Path.Combine(root, Program.OutputMarkerFileName), "");
            Assert.Null(Program.GetDestinationReplaceError(root, force: false));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void DestinationReplace_NeverAllowsRootOrHome()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Contains("home directory", Program.GetDestinationReplaceError(home, force: true));
        Assert.Contains("drive root", Program.GetDestinationReplaceError(Path.GetPathRoot(home)!, force: true));
    }

    [Fact]
    public void PipelineBuild_RejectsUnknownAndConflictingPassSelections()
    {
        var registry = ObfuscationPipeline.CreateDefaultRegistry();

        var unknown = Assert.Throws<ArgumentException>(() =>
            ObfuscationPipeline.Build(registry, enableOnly: new[] { "rnmae" }));
        Assert.Contains("Unknown pass", unknown.Message);

        var conflicting = Assert.Throws<ArgumentException>(() =>
            ObfuscationPipeline.Build(
                registry,
                enableOnly: new[] { registry.First().CliName },
                disable: new[] { registry.Last().CliName }));
        Assert.Contains("cannot be used together", conflicting.Message);
    }

    [Fact]
    public void IsSdkStyleProject_ParsesProjectXmlBeyondFirstThreeLines()
    {
        var directory = Directory.CreateTempSubdirectory("rox-sdk-test-");
        try
        {
            var projectPath = Path.Combine(directory.FullName, "Commented.csproj");
            File.WriteAllText(projectPath, """
                <?xml version="1.0" encoding="utf-8"?>
                <!-- license line one -->
                <!-- license line two -->
                <!-- license line three -->
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                </Project>
                """);

            Assert.True(RoXEngine.IsSdkStyleProject(projectPath));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
