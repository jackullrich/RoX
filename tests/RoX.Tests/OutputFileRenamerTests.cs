using System;
using System.IO;
using System.Linq;
using RoX.FileRenaming;
using Xunit;

namespace RoX.Tests;

public sealed class OutputFileRenamerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rox-file-rename-" + Guid.NewGuid().ToString("N"));

    public OutputFileRenamerTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private string Write(string relativePath, string content)
    {
        var path = Path.Combine(_root, relativePath.Replace('\\', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private static string NewPath(OutputFileRenameResult result, string oldPath)
        => result.Renamed.Single(file => file.OldPath == oldPath).NewPath;

    private const string SdkProject = "<Project Sdk=\"Microsoft.NET.Sdk\">\r\n  <PropertyGroup>\r\n    <TargetFramework>net10.0</TargetFramework>\r\n  </PropertyGroup>\r\n</Project>\r\n";

    [Fact]
    public void SdkSolution_RenamesEverythingAndRewritesReferences()
    {
        var app = Write(@"App\App.csproj", SdkProject.Replace(
            "</Project>",
            "  <ItemGroup>\r\n    <ProjectReference Include=\"..\\Core\\Core.csproj\" />\r\n  </ItemGroup>\r\n</Project>"));
        var core = Write(@"Core\Core.csproj", SdkProject);
        var program = Write(@"App\Program.cs", "class Program { static void Main() { } }");
        var service = Write(@"Core\Service.cs", "public class Service { }");
        var userFile = Write(@"Core\Core.csproj.user", "<Project />");
        var sln = Write("Sample.sln",
            "Project(\"{9A19103F-16F7-4668-BE54-9A1E7A4F7556}\") = \"App\", \"App\\App.csproj\", \"{11111111-1111-1111-1111-111111111111}\"\r\nEndProject\r\n" +
            "Project(\"{9A19103F-16F7-4668-BE54-9A1E7A4F7556}\") = \"Core\", \"Core\\Core.csproj\", \"{22222222-2222-2222-2222-222222222222}\"\r\nEndProject\r\n");

        var inventory = new OutputFileInventory();
        inventory.AddProject(app, new ProjectFacts("App", "App"));
        inventory.AddProject(core, new ProjectFacts("Acme.Core", "Acme.Core"));
        inventory.AddDocument(program);
        inventory.AddDocument(service);

        var result = OutputFileRenamer.Apply(_root, new[] { sln }, inventory);

        Assert.Empty(result.Kept);
        Assert.Equal(5, result.Renamed.Count);
        Assert.All(result.Renamed, file => Assert.False(File.Exists(file.OldPath)));
        Assert.All(result.Renamed, file => Assert.True(File.Exists(file.NewPath)));

        var newApp = NewPath(result, app);
        var newCore = NewPath(result, core);
        var newCoreStem = Path.GetFileNameWithoutExtension(newCore);
        var slnText = File.ReadAllText(NewPath(result, sln));
        Assert.Contains($"= \"{newCoreStem}\", \"Core\\{newCoreStem}.csproj\"", slnText);
        Assert.DoesNotContain("App.csproj", slnText);

        var appText = File.ReadAllText(newApp);
        Assert.Contains($"<ProjectReference Include=\"..\\Core\\{newCoreStem}.csproj\" />", appText);
        Assert.Contains("<AssemblyName>App</AssemblyName>", appText);

        // Evaluated values are pinned ahead of the project's own first PropertyGroup, CRLF kept.
        var coreText = File.ReadAllText(newCore);
        Assert.StartsWith(
            "<Project Sdk=\"Microsoft.NET.Sdk\">\r\n  <PropertyGroup>\r\n    <AssemblyName>Acme.Core</AssemblyName>\r\n    <RootNamespace>Acme.Core</RootNamespace>\r\n  </PropertyGroup>\r\n  <PropertyGroup>\r\n    <TargetFramework>",
            coreText);

        Assert.False(File.Exists(userFile));
        Assert.True(File.Exists(newCore + ".user"));
    }

    [Fact]
    public void LegacyProject_RewritesCompileItemsAndKeepsConventionPairedFiles()
    {
        var project = Write(@"Legacy\Legacy.csproj",
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" +
            "<Project ToolsVersion=\"15.0\" xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\">\n" +
            "  <PropertyGroup>\n    <AssemblyName>Legacy</AssemblyName>\n    <RootNamespace>Legacy</RootNamespace>\n  </PropertyGroup>\n" +
            "  <ItemGroup>\n" +
            "    <Compile Include=\"Helpers\\Util.cs\" />\n" +
            "    <Compile Include=\"Form1.cs\">\n      <SubType>Form</SubType>\n    </Compile>\n" +
            "    <Compile Include=\"Form1.Designer.cs\">\n      <DependentUpon>Form1.cs</DependentUpon>\n    </Compile>\n" +
            "    <EmbeddedResource Include=\"Form1.resx\" />\n" +
            "  </ItemGroup>\n</Project>\n");
        var util = Write(@"Legacy\Helpers\Util.cs", "class Util { }");
        var form = Write(@"Legacy\Form1.cs", "partial class Form1 { }");
        var designer = Write(@"Legacy\Form1.Designer.cs", "partial class Form1 { }");
        Write(@"Legacy\Form1.resx", "<root />");

        var inventory = new OutputFileInventory();
        inventory.AddProject(project, new ProjectFacts(null, null));
        foreach (var document in new[] { util, form, designer })
            inventory.AddDocument(document);

        var result = OutputFileRenamer.Apply(_root, Array.Empty<string>(), inventory);

        var newUtil = NewPath(result, util);
        var projectText = File.ReadAllText(NewPath(result, project));
        Assert.Contains($"<Compile Include=\"Helpers\\{Path.GetFileName(newUtil)}\" />", projectText);
        Assert.Contains("<DependentUpon>Form1.cs</DependentUpon>", projectText);
        Assert.Contains(result.Kept, file => file.Path == form);
        Assert.Contains(result.Kept, file => file.Path == designer);

        // Explicit AssemblyName/RootNamespace already pin identity; LF endings preserved.
        Assert.Equal(1, projectText.Split("<AssemblyName>").Length - 1);
        Assert.DoesNotContain("\r\n", projectText);
    }

    [Fact]
    public void NamesMentionedOutsideRewritableReferences_AreKept()
    {
        var project = Write(@"App\App.csproj", SdkProject.Replace(
            "</Project>",
            "  <ItemGroup>\r\n    <None Include=\"Notes.cs\" />\r\n    <Compile Remove=\"Gen*.cs\" />\r\n  </ItemGroup>\r\n</Project>"));
        var notes = Write(@"App\Notes.cs", "class Notes { }");
        var generated = Write(@"App\GenTables.cs", "class GenTables { }");
        var plain = Write(@"App\Plain.cs", "class Plain { }");

        var inventory = new OutputFileInventory();
        inventory.AddProject(project, new ProjectFacts("App", "App"));
        foreach (var document in new[] { notes, generated, plain })
            inventory.AddDocument(document);

        var result = OutputFileRenamer.Apply(_root, Array.Empty<string>(), inventory);

        Assert.Contains(result.Kept, file => file.Path == notes);
        Assert.Contains(result.Kept, file => file.Path == generated);
        Assert.Contains(result.Renamed, file => file.OldPath == plain);
    }

    [Fact]
    public void NameDependentProperties_KeepProjectsAndSolutions()
    {
        var selfReferencing = Write(@"A\A.csproj", SdkProject.Replace(
            "</Project>",
            "  <Target Name=\"Show\"><Message Text=\"$(MSBuildProjectFile)\" /></Target>\r\n</Project>"));
        var aliased = Write(@"B\B.csproj", SdkProject.Replace(
            "</PropertyGroup>",
            "  <PackageId>Acme.$(MSBuildProjectName)</PackageId>\r\n  </PropertyGroup>"));
        Write("Directory.Build.props", "<Project><PropertyGroup><OutDir>$(SolutionDir)out\\$(SolutionName)\\</OutDir></PropertyGroup></Project>");
        var sln = Write("Sample.sln", "");

        var inventory = new OutputFileInventory();
        inventory.AddProject(selfReferencing, new ProjectFacts("A", "A"));
        inventory.AddProject(aliased, new ProjectFacts("B", "B"));

        var result = OutputFileRenamer.Apply(_root, new[] { sln }, inventory);

        Assert.Contains(result.Kept, file => file.Path == selfReferencing);
        Assert.Contains(result.Kept, file => file.Path == sln);

        // $(MSBuildProjectName) inside the renamed project keeps its old value.
        var aliasedText = File.ReadAllText(NewPath(result, aliased));
        Assert.Contains("<PackageId>Acme.B</PackageId>", aliasedText);
    }

    [Fact]
    public void WriteMap_RecordsRelativeOldAndNewPaths()
    {
        var project = Write(@"src\Lib\Lib.csproj", SdkProject);
        var source = Write(@"src\Lib\Widget.cs", "class Widget { }");
        var designer = Write(@"src\Lib\Panel.Designer.cs", "partial class Panel { }");

        var inventory = new OutputFileInventory();
        inventory.AddProject(project, new ProjectFacts("Lib", "Lib"));
        inventory.AddDocument(source);
        inventory.AddDocument(designer);

        var result = OutputFileRenamer.Apply(_root, Array.Empty<string>(), inventory);
        var mapPath = Path.Combine(_root, "maps", "files.json");
        OutputFileRenamer.WriteMap(result, _root, mapPath);

        using var map = System.Text.Json.JsonDocument.Parse(File.ReadAllText(mapPath));
        Assert.Equal(1, map.RootElement.GetProperty("version").GetInt32());

        var renamed = map.RootElement.GetProperty("renamed").EnumerateArray()
            .ToDictionary(entry => entry.GetProperty("oldPath").GetString()!, entry => entry);
        Assert.Equal("project", renamed["src/Lib/Lib.csproj"].GetProperty("kind").GetString());
        Assert.Equal(
            "src/Lib/" + Path.GetFileName(NewPath(result, project)),
            renamed["src/Lib/Lib.csproj"].GetProperty("newPath").GetString());
        Assert.Equal("source", renamed["src/Lib/Widget.cs"].GetProperty("kind").GetString());

        var kept = Assert.Single(map.RootElement.GetProperty("kept").EnumerateArray());
        Assert.Equal("src/Lib/Panel.Designer.cs", kept.GetProperty("path").GetString());
    }

    [Fact]
    public void SlnxAndSolutionFilter_AreRewritten()
    {
        var project = Write(@"src\Lib\Lib.csproj", SdkProject);
        var slnx = Write("All.slnx", "<Solution>\n  <Project Path=\"src/Lib/Lib.csproj\" />\n</Solution>\n");
        var slnf = Write("Subset.slnf", "{\n  \"solution\": {\n    \"path\": \"All.slnx\",\n    \"projects\": [ \"src\\\\Lib\\\\Lib.csproj\" ]\n  }\n}\n");

        var inventory = new OutputFileInventory();
        inventory.AddProject(project, new ProjectFacts("Lib", "Lib"));

        var result = OutputFileRenamer.Apply(_root, new[] { slnx }, inventory);

        var newProject = Path.GetFileName(NewPath(result, project));
        var newSlnx = NewPath(result, slnx);
        Assert.Contains($"<Project Path=\"src/Lib/{newProject}\" />", File.ReadAllText(newSlnx));

        var filterText = File.ReadAllText(slnf);
        Assert.Contains($"\"path\": \"{Path.GetFileName(newSlnx)}\"", filterText);
        Assert.Contains($"\"src\\\\Lib\\\\{newProject}\"", filterText);
    }
}
