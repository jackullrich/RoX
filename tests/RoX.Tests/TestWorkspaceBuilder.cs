using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace RoX.Tests;

internal static class TestWorkspaceBuilder
{
    internal sealed record TestProjectSpec(
        string Name,
        IReadOnlyList<string> Sources,
        IReadOnlyList<string>? ProjectReferences = null);

    public static Project CreateProject(params string[] sources)
        => CreateProject(LanguageVersion.Preview, sources);

    public static Project CreateProject(LanguageVersion languageVersion, params string[] sources)
    {
        var workspace = new AdhocWorkspace();
        var projectId = ProjectId.CreateNewId();
        var solution = workspace.CurrentSolution
            .AddProject(ProjectInfo.Create(
                projectId,
                VersionStamp.Create(),
                "RoX.TestProject",
                "RoX.TestProject",
                LanguageNames.CSharp,
                parseOptions: new CSharpParseOptions(languageVersion),
                compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)));

        foreach (var reference in GetMetadataReferences())
            solution = solution.AddMetadataReference(projectId, reference);

        for (var i = 0; i < sources.Length; i++)
        {
            var documentId = DocumentId.CreateNewId(projectId);
            solution = solution.AddDocument(
                documentId,
                $"Test{i + 1}.cs",
                SourceText.From(sources[i]));
        }

        return solution.Projects.Single();
    }

    public static Solution CreateSolution(params TestProjectSpec[] projects)
    {
        var workspace = new AdhocWorkspace();
        var solution = workspace.CurrentSolution;
        var projectIds = new Dictionary<string, ProjectId>(StringComparer.Ordinal);

        foreach (var project in projects)
        {
            var projectId = ProjectId.CreateNewId();
            projectIds[project.Name] = projectId;

            solution = solution.AddProject(ProjectInfo.Create(
                projectId,
                VersionStamp.Create(),
                project.Name,
                project.Name,
                LanguageNames.CSharp,
                parseOptions: new CSharpParseOptions(LanguageVersion.Preview),
                compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)));

            foreach (var reference in GetMetadataReferences())
                solution = solution.AddMetadataReference(projectId, reference);

            for (var i = 0; i < project.Sources.Count; i++)
            {
                var documentId = DocumentId.CreateNewId(projectId);
                solution = solution.AddDocument(
                    documentId,
                    $"{project.Name}.{i + 1}.cs",
                    SourceText.From(project.Sources[i]));
            }
        }

        foreach (var project in projects)
        {
            if (project.ProjectReferences == null)
                continue;

            var projectId = projectIds[project.Name];
            foreach (var referencedProject in project.ProjectReferences)
            {
                solution = solution.AddProjectReference(
                    projectId,
                    new ProjectReference(projectIds[referencedProject]));
            }
        }

        return solution;
    }

    /// <summary>
    /// Compiles the single-project solution to an in-memory assembly, loads it, and
    /// invokes a public static method, returning its result. Used to assert that
    /// obfuscated output not only compiles but behaves identically to the original.
    /// </summary>
    public static async Task<object?> CompileAndInvokeAsync(
        Solution solution, string typeFullName, string methodName)
    {
        var project = solution.Projects.Single();
        var compilation = await project.GetCompilationAsync()
            ?? throw new InvalidOperationException("Failed to create compilation.");

        // Unique name so repeated loads in the same test host don't collide.
        compilation = compilation.WithAssemblyName("RoXTest_" + Guid.NewGuid().ToString("N"));

        using var peStream = new MemoryStream();
        var emitResult = compilation.Emit(peStream);
        if (!emitResult.Success)
        {
            var errors = string.Join(
                "\n",
                emitResult.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
            throw new InvalidOperationException($"Emit failed:\n{errors}");
        }

        var assembly = System.Reflection.Assembly.Load(peStream.ToArray());
        var type = assembly.GetType(typeFullName, throwOnError: false);
        if (type == null)
        {
            var available = string.Join(", ", assembly.GetTypes().Select(t => t.FullName));
            throw new InvalidOperationException(
                $"Type {typeFullName} not found. Available: {available}");
        }

        var method = type.GetMethod(
            methodName,
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            ?? throw new InvalidOperationException($"Method {typeFullName}.{methodName} not found.");

        return method.Invoke(null, null);
    }

    public static async Task<IReadOnlyList<Diagnostic>> GetErrorDiagnosticsAsync(Solution solution)
    {
        var diagnostics = new List<Diagnostic>();

        foreach (var project in solution.Projects)
        {
            var compilation = await project.GetCompilationAsync();
            if (compilation == null)
                throw new InvalidOperationException($"Failed to create compilation for project '{project.Name}'.");

            diagnostics.AddRange(compilation.GetDiagnostics()
                .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        }

        return diagnostics;
    }

    private static IEnumerable<MetadataReference> GetMetadataReferences()
    {
        var tpa = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string;
        if (string.IsNullOrWhiteSpace(tpa))
            throw new InvalidOperationException("Trusted platform assemblies were not available.");

        return tpa.Split(Path.PathSeparator)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => MetadataReference.CreateFromFile(path));
    }
}
