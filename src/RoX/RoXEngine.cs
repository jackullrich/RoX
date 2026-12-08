using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.Formatting;
using System.Xml.Linq;

namespace RoX
{
    public class RoXEngine
    {
        private static async Task<Solution> FormatSolutionAsync(
            Solution originalSolution,
            Solution solution,
            CancellationToken cancellationToken = default)
        {
            Solution newSln = solution;
            var changedDocIds = new HashSet<DocumentId>(
                solution.GetChanges(originalSolution)
                    .GetProjectChanges()
                    .SelectMany(change => change.GetChangedDocuments().Concat(change.GetAddedDocuments())));

            foreach (var docId in changedDocIds)
            {
                var doc = newSln.GetDocument(docId);
                if (doc == null) continue;

                var docRoot = await doc.GetSyntaxRootAsync(cancellationToken);
                if (docRoot == null) continue;

                SyntaxNode upd = Formatter.Format(docRoot, newSln.Workspace);
                newSln = newSln.WithDocumentSyntaxRoot(docId, upd);
            }

            return newSln;
        }

        public static Task ObfuscateSolutionAsync(
            string slnPath,
            ObfuscationPipeline pipeline,
            PassContext context)
            => OpenSolutionAsync(
                slnPath,
                (workspace, solution) => ExecuteAndApplyAsync(workspace, solution, pipeline, context),
                context.CancellationToken);

        /// <summary>
        /// Opens <paramref name="slnPath"/> with MSBuildWorkspace, falling back to the
        /// legacy loader, and hands the loaded solution to <paramref name="use"/>.
        /// </summary>
        internal static async Task OpenSolutionAsync(
            string slnPath,
            Func<Workspace, Solution, Task> use,
            CancellationToken cancellationToken)
        {
            // Help MSBuildWorkspace resolve .NET Framework projects cleanly
            var properties = new Dictionary<string, string>
            {
                ["CheckForSystemRuntimeDependency"] = "true",
                ["DesignTimeBuild"] = "true",
                ["BuildingInsideVisualStudio"] = "true",
                ["SkipCompilerExecution"] = "true",
                ["RunAnalyzers"] = "false",
                ["RunAnalyzersDuringBuild"] = "false",
            };

            var openedSolution = false;
            try
            {
                using (var workspace = MSBuildWorkspace.Create(properties))
                {
                    workspace.RegisterWorkspaceFailedHandler((args) =>
                    {
                        if (args.Diagnostic.Kind == WorkspaceDiagnosticKind.Failure)
                            Console.WriteLine($"[!] Workspace: {args.Diagnostic.Message}");
                    });

                    Console.WriteLine($"[+] Opening solution: {slnPath}");
                    var loadClock = System.Diagnostics.Stopwatch.StartNew();
                    Solution newSln = await workspace.OpenSolutionAsync(slnPath, cancellationToken: cancellationToken);
                    openedSolution = true;
                    ObfuscationPipeline.LogElapsed("Loading the solution", loadClock);

                    // Strip analyzer/source-generator references so the runtime doesn't
                    // try to load assemblies that aren't present (e.g. ComInterfaceGenerator)
                    foreach (var projId in newSln.ProjectIds)
                    {
                        var p = newSln.GetProject(projId);
                        if (p == null) continue;
                        foreach (var ar in p.AnalyzerReferences.ToList())
                            p = p.RemoveAnalyzerReference(ar);
                        newSln = p.Solution;
                    }

                    await use(workspace, newSln);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException
                && !openedSolution
                && LegacySolutionLoader.CanLoad(slnPath))
            {
                Console.WriteLine($"[!] MSBuildWorkspace failed: {ex.GetType().Name}: {ex.Message}");
                Console.WriteLine("[+] Falling back to legacy C# project loader");

                using (var workspace = LegacySolutionLoader.Load(slnPath))
                {
                    await use(workspace, workspace.CurrentSolution);
                }
            }
        }

        private static async Task ExecuteAndApplyAsync(
            Workspace workspace,
            Solution solution,
            ObfuscationPipeline pipeline,
            PassContext context)
        {
            context.Solution = solution;
            await pipeline.ExecuteAsync(context);
            var newSln = context.Solution;

            var stageClock = System.Diagnostics.Stopwatch.StartNew();
            if (context.FormatOutput)
            {
                Console.WriteLine("[+] Formatting changed documents...");
                newSln = await FormatSolutionAsync(solution, newSln, context.CancellationToken);
                ObfuscationPipeline.LogElapsed("Formatting", stageClock);
                stageClock.Restart();
            }

            if (context.SuppressObfuscationWarnings)
            {
                Console.WriteLine("[+] Suppressing obfuscation-induced warnings in emitted files...");
                newSln = await WarningSuppression.ObfuscationWarningSuppressor.ApplyAsync(
                    solution, newSln, context.CancellationToken);
                ObfuscationPipeline.LogElapsed("Warning suppression", stageClock);
                stageClock.Restart();
            }

            // Snapshot original document IDs so we know which docs are injected
            var originalDocIds = new HashSet<DocumentId>(
                solution.Projects.SelectMany(p => p.DocumentIds));

            newSln = RestoreAnalyzerReferences(workspace.CurrentSolution, newSln);

            if (!workspace.TryApplyChanges(newSln))
                throw new InvalidOperationException("Failed to apply changes to workspace.");

            await PersistDocumentChangesAsync(solution, newSln, context.CancellationToken);
            EnsureInjectedCompileEntries(newSln, originalDocIds);

            // SDK-style projects auto-include *.cs via default glob, but
            // TryApplyChanges also adds explicit <Compile Include="..."> for
            // new documents, causing NETSDK1022 duplicate items. Remove them.
            RemoveInjectedCompileEntries(newSln, originalDocIds);

            RecordOutputFiles(context.OutputFiles, solution, newSln, evaluated: workspace is MSBuildWorkspace);

            ObfuscationPipeline.LogElapsed("Applying and writing changes", stageClock);
            Console.WriteLine("[+] Changes applied successfully");
        }

        /// <summary>
        /// Gives every project the analyzer references the workspace holds for it.
        /// <see cref="OpenSolutionAsync"/> drops them from the solution the passes see.
        /// Applied as a project change, that drop makes the workspace delete
        /// <c>&lt;Analyzer&gt;</c> items from the project file, and it throws when an item
        /// was declared by an imported SDK file, as Microsoft.NET.Sdk.Web does.
        /// </summary>
        internal static Solution RestoreAnalyzerReferences(Solution workspaceSolution, Solution solution)
        {
            foreach (var projectId in solution.ProjectIds)
            {
                var loaded = workspaceSolution.GetProject(projectId);
                var project = solution.GetProject(projectId);
                if (loaded == null || project == null)
                    continue;

                if (!project.AnalyzerReferences.SequenceEqual(loaded.AnalyzerReferences))
                    solution = project.WithAnalyzerReferences(loaded.AnalyzerReferences).Solution;
            }

            return solution;
        }

        /// <param name="evaluated">
        /// Whether MSBuild evaluated the projects. The legacy loader only reads literal
        /// properties, so its assembly names are not trustworthy evaluated values.
        /// </param>
        private static void RecordOutputFiles(
            FileRenaming.OutputFileInventory inventory,
            Solution originalSolution,
            Solution solution,
            bool evaluated)
        {
            foreach (var project in solution.Projects)
            {
                if (project.FilePath == null || project.Language != LanguageNames.CSharp)
                    continue;

                var original = originalSolution.GetProject(project.Id) ?? project;
                inventory.AddProject(project.FilePath, new FileRenaming.ProjectFacts(
                    evaluated ? original.AssemblyName : null,
                    evaluated ? original.DefaultNamespace : null));

                foreach (var document in project.Documents)
                {
                    if (document.FilePath != null)
                        inventory.AddDocument(document.FilePath);
                }
            }
        }

        private static async Task PersistDocumentChangesAsync(
            Solution originalSolution,
            Solution solution,
            CancellationToken cancellationToken)
        {
            var changedDocumentIds = solution.GetChanges(originalSolution)
                .GetProjectChanges()
                .SelectMany(change => change.GetChangedDocuments().Concat(change.GetAddedDocuments()))
                .Distinct()
                .ToArray();

            var documentsByPath = changedDocumentIds
                .Select(solution.GetDocument)
                .Where(document => document?.FilePath != null)
                .Cast<Document>()
                .GroupBy(document => Path.GetFullPath(document.FilePath!), StringComparer.OrdinalIgnoreCase);

            foreach (var pathGroup in documentsByPath)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var texts = new List<Microsoft.CodeAnalysis.Text.SourceText>();
                foreach (var document in pathGroup)
                    texts.Add(await document.GetTextAsync(cancellationToken));

                var firstText = texts[0];
                if (texts.Skip(1).Any(text => !text.ContentEquals(firstText)))
                {
                    throw new InvalidOperationException(
                        $"Linked documents produced conflicting output for '{pathGroup.Key}'.");
                }

                var directory = Path.GetDirectoryName(pathGroup.Key);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);

                using (var writer = new StreamWriter(
                    pathGroup.Key,
                    false,
                    firstText.Encoding ?? new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
                {
                    firstText.Write(writer, cancellationToken);
                }
            }
        }

        private static void EnsureInjectedCompileEntries(
            Solution solution,
            HashSet<DocumentId> originalDocIds)
        {
            foreach (var proj in solution.Projects)
            {
                if (proj.FilePath == null) continue;
                if (IsSdkStyleProject(proj.FilePath)) continue;

                var projDir = Path.GetDirectoryName(proj.FilePath);
                if (projDir == null) continue;

                var lines = File.ReadAllLines(proj.FilePath).ToList();
                var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var line in lines)
                {
                    var trimmed = line.TrimStart();
                    if (!trimmed.StartsWith("<Compile Include=\"", StringComparison.Ordinal))
                        continue;

                    var startQuote = trimmed.IndexOf('"') + 1;
                    var endQuote = trimmed.IndexOf('"', startQuote);
                    if (endQuote > startQuote)
                        existing.Add(trimmed.Substring(startQuote, endQuote - startQuote));
                }

                var injected = new List<string>();
                foreach (var doc in proj.Documents)
                {
                    if (originalDocIds.Contains(doc.Id)) continue;
                    if (doc.FilePath == null) continue;

                    var relativePath = Path.GetRelativePath(projDir, doc.FilePath);
                    if (existing.Add(relativePath))
                        injected.Add(relativePath);
                }

                if (injected.Count == 0) continue;

                var insertIndex = FindCompileItemGroupInsertIndex(lines);
                var compileLines = injected
                    .Select(path => $"    <Compile Include=\"{path}\" />")
                    .ToList();

                if (insertIndex >= 0)
                {
                    lines.InsertRange(insertIndex, compileLines);
                }
                else
                {
                    var projectEnd = lines.FindLastIndex(l => l.TrimStart().StartsWith("</Project>", StringComparison.Ordinal));
                    if (projectEnd < 0)
                        projectEnd = lines.Count;

                    var itemGroup = new List<string> { "  <ItemGroup>" };
                    itemGroup.AddRange(compileLines);
                    itemGroup.Add("  </ItemGroup>");
                    lines.InsertRange(projectEnd, itemGroup);
                }

                File.WriteAllLines(proj.FilePath, lines);
            }
        }

        private static int FindCompileItemGroupInsertIndex(List<string> lines)
        {
            var inItemGroup = false;
            var itemGroupHasCompile = false;
            for (var i = 0; i < lines.Count; i++)
            {
                var trimmed = lines[i].TrimStart();
                if (trimmed.StartsWith("<ItemGroup", StringComparison.Ordinal))
                {
                    inItemGroup = true;
                    itemGroupHasCompile = false;
                    continue;
                }

                if (inItemGroup && trimmed.StartsWith("<Compile Include=\"", StringComparison.Ordinal))
                    itemGroupHasCompile = true;

                if (inItemGroup && trimmed.StartsWith("</ItemGroup>", StringComparison.Ordinal))
                {
                    if (itemGroupHasCompile)
                        return i;

                    inItemGroup = false;
                }
            }

            return -1;
        }

        internal static bool IsSdkStyleProject(string projFilePath)
        {
            var project = XDocument.Load(projFilePath, LoadOptions.PreserveWhitespace).Root;
            if (project == null || project.Name.LocalName != "Project")
                return false;

            var sdkAttribute = project.Attributes()
                .FirstOrDefault(attribute => attribute.Name.LocalName == "Sdk");
            if (sdkAttribute != null && !string.IsNullOrWhiteSpace(sdkAttribute.Value))
                return true;

            return project.Elements().Any(element =>
                element.Name.LocalName == "Sdk"
                && (!string.IsNullOrWhiteSpace(element.Attribute("Name")?.Value)
                    || !string.IsNullOrWhiteSpace(element.Value)));
        }

        private static void RemoveInjectedCompileEntries(
            Solution solution, HashSet<DocumentId> originalDocIds)
        {
            foreach (var proj in solution.Projects)
            {
                if (proj.FilePath == null) continue;

                // Old-style projects need explicit <Compile Include>; only strip from SDK-style
                if (!IsSdkStyleProject(proj.FilePath)) continue;

                var projDir = Path.GetDirectoryName(proj.FilePath);
                if (projDir == null) continue;

                // Collect relative paths of documents we injected into this project
                var injected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var doc in proj.Documents)
                {
                    if (originalDocIds.Contains(doc.Id)) continue;
                    if (doc.FilePath == null) continue;
                    injected.Add(Path.GetRelativePath(projDir, doc.FilePath));
                }

                if (injected.Count == 0) continue;

                // Read .csproj, strip matching <Compile Include="..."/> entries
                var lines = File.ReadAllLines(proj.FilePath).ToList();
                var cleaned = new List<string>();
                bool modified = false;

                for (int i = 0; i < lines.Count; i++)
                {
                    var trimmed = lines[i].TrimStart();

                    // Match bare <Compile Include="X" /> where X is one of our files
                    if (trimmed.StartsWith("<Compile Include=\"", StringComparison.Ordinal))
                    {
                        var startQuote = trimmed.IndexOf('"') + 1;
                        var endQuote = trimmed.IndexOf('"', startQuote);
                        if (endQuote > startQuote)
                        {
                            var include = trimmed.Substring(startQuote, endQuote - startQuote);
                            if (injected.Contains(include))
                            {
                                modified = true;
                                continue; // drop this line
                            }
                        }
                    }

                    // Drop empty <ItemGroup> / </ItemGroup> pairs left behind
                    if (trimmed == "<ItemGroup>" && i + 1 < lines.Count
                        && lines[i + 1].TrimStart() == "</ItemGroup>")
                    {
                        i++; // skip both lines
                        modified = true;
                        continue;
                    }

                    cleaned.Add(lines[i]);
                }

                if (modified)
                    File.WriteAllLines(proj.FilePath, cleaned);
            }
        }
    }
}
