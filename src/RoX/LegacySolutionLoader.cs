#nullable enable

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.Text;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace RoX
{
    internal static class LegacySolutionLoader
    {
        private static readonly Regex SlnProjectRegex = new(
            @"Project\(""\{[^}]+\}""\)\s*=\s*""(?<name>[^""]+)"",\s*""(?<path>[^""]+\.csproj)""",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public static bool CanLoad(string slnPath)
        {
            return EnumerateProjects(slnPath).Any();
        }

        public static AdhocWorkspace Load(string slnPath)
        {
            var workspace = new AdhocWorkspace(MefHostServices.DefaultHost);
            var solution = workspace.CurrentSolution;
            var projects = EnumerateProjects(slnPath).ToList();
            var projectIds = projects.ToDictionary(p => p.ProjectPath, _ => ProjectId.CreateNewId(), StringComparer.OrdinalIgnoreCase);
            var pendingProjectReferences = new List<(ProjectId ProjectId, string ReferencePath)>();

            foreach (var project in projects)
            {
                var projectId = projectIds[project.ProjectPath];
                var info = ReadProject(project.ProjectPath);
                var projectInfo = ProjectInfo.Create(
                    projectId,
                    VersionStamp.Create(),
                    project.Name,
                    info.AssemblyName ?? project.Name,
                    LanguageNames.CSharp,
                    filePath: project.ProjectPath,
                    compilationOptions: CreateCompilationOptions(info),
                    parseOptions: CSharpParseOptions.Default
                        .WithLanguageVersion(ResolveLanguageVersion(info.LangVersion))
                        .WithPreprocessorSymbols(SplitDefines(info.DefineConstants)));

                solution = solution.AddProject(projectInfo);

                foreach (var reference in info.MetadataReferences)
                    solution = solution.AddMetadataReference(projectId, reference);

                foreach (var documentPath in info.CompileFiles)
                {
                    if (!File.Exists(documentPath))
                        continue;

                    var text = SourceText.From(File.ReadAllText(documentPath), Encoding.UTF8);
                    var docId = DocumentId.CreateNewId(projectId, Path.GetFileName(documentPath));
                    solution = solution.AddDocument(docId, Path.GetFileName(documentPath), text, filePath: documentPath);
                }

                foreach (var referencePath in info.ProjectReferences)
                    pendingProjectReferences.Add((projectId, referencePath));
            }

            foreach (var (projectId, referencePath) in pendingProjectReferences)
            {
                if (projectIds.TryGetValue(referencePath, out var referencedProjectId))
                    solution = solution.AddProjectReference(projectId, new ProjectReference(referencedProjectId));
            }

            if (!workspace.TryApplyChanges(solution))
                throw new InvalidOperationException("Failed to initialize legacy workspace.");

            return workspace;
        }

        private static CompilationOptions CreateCompilationOptions(ProjectModel project)
        {
            var outputKind = string.Equals(project.OutputType, "Library", StringComparison.OrdinalIgnoreCase)
                ? OutputKind.DynamicallyLinkedLibrary
                : OutputKind.ConsoleApplication;

            return new CSharpCompilationOptions(
                outputKind,
                optimizationLevel: project.Optimize ? OptimizationLevel.Release : OptimizationLevel.Debug,
                allowUnsafe: project.AllowUnsafe,
                assemblyIdentityComparer: DesktopAssemblyIdentityComparer.Default);
        }

        private static LanguageVersion ResolveLanguageVersion(string? langVersion)
        {
            // Honor an explicit <LangVersion> from the legacy project. Without the SDK
            // there is no reliable framework default to infer, so fall back to Latest
            // (parsing succeeds for newer source); the --lang-version flag is the lever
            // for projects that rely on the C# 7.3 framework default without stating it.
            if (!string.IsNullOrWhiteSpace(langVersion)
                && LanguageVersionFacts.TryParse(langVersion.Trim(), out var parsed))
            {
                return parsed;
            }

            return LanguageVersion.Latest;
        }

        private static IEnumerable<string> SplitDefines(string? defines)
        {
            if (string.IsNullOrWhiteSpace(defines))
                return Array.Empty<string>();

            return defines.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(d => d.Trim())
                .Where(d => d.Length > 0);
        }

        private static ProjectModel ReadProject(string projectPath)
        {
            var projectDir = Path.GetDirectoryName(projectPath) ?? Directory.GetCurrentDirectory();
            var document = XDocument.Load(projectPath);
            var configuration = GetProperty(document, "Configuration", null, null) ?? "Debug";
            var platform = GetProperty(document, "Platform", null, null) ?? "AnyCPU";

            var model = new ProjectModel
            {
                AssemblyName = GetProperty(document, "AssemblyName", configuration, platform),
                OutputType = GetProperty(document, "OutputType", configuration, platform),
                DefineConstants = GetProperty(document, "DefineConstants", configuration, platform),
                LangVersion = GetProperty(document, "LangVersion", configuration, platform),
                TargetFrameworkVersion = GetProperty(document, "TargetFrameworkVersion", configuration, platform) ?? "v4.0",
                AllowUnsafe = string.Equals(GetProperty(document, "AllowUnsafeBlocks", configuration, platform), "true", StringComparison.OrdinalIgnoreCase),
                Optimize = string.Equals(GetProperty(document, "Optimize", configuration, platform), "true", StringComparison.OrdinalIgnoreCase),
            };

            foreach (var compile in Elements(document, "Compile"))
            {
                var include = (string?)compile.Attribute("Include");
                if (string.IsNullOrWhiteSpace(include))
                    continue;

                model.CompileFiles.Add(Path.GetFullPath(Path.Combine(projectDir, include)));
            }

            foreach (var reference in Elements(document, "Reference"))
            {
                var metadataReference = ResolveReference(projectDir, reference, model.TargetFrameworkVersion);
                if (metadataReference != null)
                    model.MetadataReferences.Add(metadataReference);
            }

            AddFrameworkReference(model, "mscorlib");
            AddFrameworkReference(model, "System");
            AddFrameworkReference(model, "System.Core");

            foreach (var projectReference in Elements(document, "ProjectReference"))
            {
                var include = (string?)projectReference.Attribute("Include");
                if (!string.IsNullOrWhiteSpace(include))
                    model.ProjectReferences.Add(Path.GetFullPath(Path.Combine(projectDir, include)));
            }

            return model;
        }

        private static void AddFrameworkReference(ProjectModel model, string name)
        {
            if (model.MetadataReferences.Any(r =>
                r.Display != null &&
                string.Equals(Path.GetFileNameWithoutExtension(r.Display), name, StringComparison.OrdinalIgnoreCase)))
                return;

            var path = ResolveFrameworkReference(name, model.TargetFrameworkVersion);
            if (path != null)
                model.MetadataReferences.Add(MetadataReference.CreateFromFile(path));
        }

        private static MetadataReference? ResolveReference(string projectDir, XElement reference, string targetFrameworkVersion)
        {
            var hintPath = Elements(reference, "HintPath").FirstOrDefault()?.Value;
            if (!string.IsNullOrWhiteSpace(hintPath))
            {
                var resolvedHint = Path.GetFullPath(Path.Combine(projectDir, hintPath));
                if (File.Exists(resolvedHint))
                    return MetadataReference.CreateFromFile(resolvedHint);
            }

            var include = ((string?)reference.Attribute("Include"))?.Split(',')[0].Trim();
            if (string.IsNullOrWhiteSpace(include))
                return null;

            var frameworkPath = ResolveFrameworkReference(include, targetFrameworkVersion);
            return frameworkPath == null ? null : MetadataReference.CreateFromFile(frameworkPath);
        }

        private static string? ResolveFrameworkReference(string assemblyName, string targetFrameworkVersion)
        {
            var fileName = assemblyName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                ? assemblyName
                : assemblyName + ".dll";

            var candidates = new List<string>();
            var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            if (!string.IsNullOrWhiteSpace(programFilesX86))
            {
                candidates.Add(Path.Combine(programFilesX86, "Reference Assemblies", "Microsoft", "Framework", ".NETFramework", targetFrameworkVersion, fileName));
            }

            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (!string.IsNullOrWhiteSpace(windows))
            {
                candidates.Add(Path.Combine(windows, "Microsoft.NET", "Framework64", "v4.0.30319", fileName));
                candidates.Add(Path.Combine(windows, "Microsoft.NET", "Framework", "v4.0.30319", fileName));
            }

            return candidates.FirstOrDefault(File.Exists);
        }

        private static string? GetProperty(XDocument document, string name, string? configuration, string? platform)
        {
            string? value = null;
            foreach (var propertyGroup in Elements(document, "PropertyGroup"))
            {
                var condition = ((string?)propertyGroup.Attribute("Condition")) ?? "";
                if (condition.Length == 0)
                    value = Elements(propertyGroup, name).FirstOrDefault()?.Value ?? value;
            }

            if (configuration == null || platform == null)
                return value;

            foreach (var propertyGroup in Elements(document, "PropertyGroup"))
            {
                var condition = ((string?)propertyGroup.Attribute("Condition")) ?? "";
                if (condition.IndexOf(configuration, StringComparison.OrdinalIgnoreCase) >= 0 &&
                    condition.IndexOf(platform, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    value = Elements(propertyGroup, name).FirstOrDefault()?.Value ?? value;
                }
            }

            return value;
        }

        private static IEnumerable<XElement> Elements(XContainer container, string localName)
        {
            return container.Descendants().Where(e => e.Name.LocalName == localName);
        }

        private static IEnumerable<SlnProject> EnumerateProjects(string slnPath)
        {
            var slnDir = Path.GetDirectoryName(slnPath) ?? Directory.GetCurrentDirectory();
            foreach (var line in File.ReadLines(slnPath))
            {
                var match = SlnProjectRegex.Match(line);
                if (!match.Success)
                    continue;

                var projectPath = Path.GetFullPath(Path.Combine(slnDir, match.Groups["path"].Value));
                if (File.Exists(projectPath))
                    yield return new SlnProject(match.Groups["name"].Value, projectPath);
            }
        }

        private sealed class SlnProject
        {
            public SlnProject(string name, string projectPath)
            {
                Name = name;
                ProjectPath = projectPath;
            }

            public string Name { get; }
            public string ProjectPath { get; }
        }

        private sealed class ProjectModel
        {
            public string? AssemblyName { get; init; }
            public string? OutputType { get; init; }
            public string? DefineConstants { get; init; }
            public string? LangVersion { get; init; }
            public string TargetFrameworkVersion { get; init; } = "v4.0";
            public bool AllowUnsafe { get; init; }
            public bool Optimize { get; init; }
            public List<string> CompileFiles { get; } = new();
            public List<MetadataReference> MetadataReferences { get; } = new();
            public List<string> ProjectReferences { get; } = new();
        }
    }
}
