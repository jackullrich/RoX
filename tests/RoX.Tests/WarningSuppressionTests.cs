using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using RoX.WarningSuppression;
using Xunit;

namespace RoX.Tests;

public class WarningSuppressionTests
{
    [Fact]
    public void Prepend_AddsSuppressionPragmaAtTop()
    {
        var root = CSharpSyntaxTree
            .ParseText("namespace Demo;\npublic class C { }")
            .GetRoot();

        var updated = ObfuscationWarningSuppressor.Prepend(root);

        Assert.NotNull(updated);
        Assert.StartsWith("#pragma warning disable CS8600", updated!.ToFullString().TrimStart());
    }

    [Fact]
    public void Prepend_ReturnsNullWhenPragmaAlreadyPresent()
    {
        var root = CSharpSyntaxTree
            .ParseText("#pragma warning disable CS8600, CS8602\nnamespace Demo;\npublic class C { }")
            .GetRoot();

        Assert.Null(ObfuscationWarningSuppressor.Prepend(root));
    }

    [Fact]
    public async Task ApplyAsync_OnlyTouchesChangedDocuments()
    {
        var project = TestWorkspaceBuilder.CreateProject(
            "namespace Demo;\npublic class A { }",
            "namespace Demo;\npublic class B { }");
        var original = project.Solution;

        var documents = project.Documents.OrderBy(d => d.Name).ToList();
        var changedId = documents[0].Id;
        var unchangedId = documents[1].Id;

        var modified = original.WithDocumentText(
            changedId,
            SourceText.From("namespace Demo;\npublic class A { public int X; }"));

        var result = await ObfuscationWarningSuppressor.ApplyAsync(original, modified);

        var changedText = (await result.GetDocument(changedId)!.GetTextAsync()).ToString();
        var unchangedText = (await result.GetDocument(unchangedId)!.GetTextAsync()).ToString();

        Assert.StartsWith("#pragma warning disable CS8600", changedText.TrimStart());
        Assert.DoesNotContain("CS8600", unchangedText);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(result));
    }

    [Fact]
    public async Task ApplyAsync_SuppressesNullableErrorsUnderWarningsAsErrors()
    {
        // A non-nullable auto-property the constructor never assigns is CS8618; with
        // nullable warnings promoted to errors this fails to build until the pragma
        // takes effect.
        const string source = "namespace Demo;\npublic class Dto { public string Name { get; set; } }";

        var project = WarningsAsErrors(
            TestWorkspaceBuilder.CreateProject(source),
            nullable: true);

        var original = project.Solution;
        var docId = project.DocumentIds.Single();
        var modified = original.WithDocumentText(docId, SourceText.From(source + "\n// obfuscated"));

        Assert.Contains(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(modified), d => d.Id == "CS8618");

        var result = await ObfuscationWarningSuppressor.ApplyAsync(original, modified);

        Assert.DoesNotContain(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(result), d => d.Id == "CS8618");
    }

    [Fact]
    public async Task ApplyAsync_SuppressesNullableWarningsInsideExplicitEnableRegions()
    {
        // Mirrors Seatbelt: the source re-enables nullable in its own region, so a
        // top-level #nullable disable would be overridden there. The pragma suppresses
        // by warning code regardless of the surrounding nullable context.
        const string source =
            "#nullable enable\nnamespace Demo;\npublic class C { public static void M() { string s = null; System.Console.WriteLine(s); } }";

        var project = WarningsAsErrors(TestWorkspaceBuilder.CreateProject(source));

        var original = project.Solution;
        var docId = project.DocumentIds.Single();
        var modified = original.WithDocumentText(docId, SourceText.From(source + "\n// obfuscated"));

        Assert.Contains(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(modified), d => d.Id == "CS8600");

        var result = await ObfuscationWarningSuppressor.ApplyAsync(original, modified);

        Assert.DoesNotContain(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(result), d => d.Id == "CS8600");
    }

    [Fact]
    public async Task ApplyAsync_SuppressesUnassignedFieldWarning()
    {
        // Obfuscation routes ref/marshalled interop structs through wrappers, so their
        // fields look never-assigned (CS0649). This is the non-nullable case the flag
        // was generalized to cover.
        const string source =
            "namespace Demo;\ninternal class C { private int _x; public int Read() => _x; }";

        var project = WarningsAsErrors(TestWorkspaceBuilder.CreateProject(source));

        var original = project.Solution;
        var docId = project.DocumentIds.Single();
        var modified = original.WithDocumentText(docId, SourceText.From(source + "\n// obfuscated"));

        Assert.Contains(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(modified), d => d.Id == "CS0649");

        var result = await ObfuscationWarningSuppressor.ApplyAsync(original, modified);

        Assert.DoesNotContain(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(result), d => d.Id == "CS0649");
    }

    private static Project WarningsAsErrors(Project project, bool nullable = false)
    {
        var options = (CSharpCompilationOptions)project.CompilationOptions!;
        options = options.WithGeneralDiagnosticOption(ReportDiagnostic.Error);
        if (nullable)
            options = options.WithNullableContextOptions(NullableContextOptions.Enable);
        return project.WithCompilationOptions(options);
    }
}
