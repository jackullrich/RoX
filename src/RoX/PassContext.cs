using Microsoft.CodeAnalysis;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace RoX
{
    /// <summary>What the pipeline did with one pass.</summary>
    internal sealed record PassRunResult(string CliName, bool Ran, string? SkipReason);

    public sealed class PassContext
    {
        public required Solution Solution { get; set; }
        public CancellationToken CancellationToken { get; init; }
        public SymbolFilterConfig SymbolFilter { get; init; } = new();
        public ObfuscationAttributeMode AttributeMode { get; init; }
        public bool FormatOutput { get; init; }

        /// <summary>
        /// <c>--target</c> selectors. Empty means no strict scoping; otherwise each pass
        /// touches only code inside a selector that applies to it.
        /// </summary>
        public TargetSelectorSet Targets { get; init; } = TargetSelectorSet.Empty;

        /// <summary>
        /// Directory that <c>file:</c> selectors are relative to (the run's output
        /// root). Defaults to the solution's directory.
        /// </summary>
        public string? TargetRoot { get; init; }

        internal string GetTargetRoot(Solution? solution)
            => TargetRoot ?? System.IO.Path.GetDirectoryName(solution?.FilePath) ?? "";

        /// <summary>
        /// Reflection and serialization name contracts captured from the original
        /// solution before any obfuscation pass can hide them.
        /// </summary>
        internal RoXRenamer.RenameSafetyAnalysisResult? RenameSafetyAnalysis { get; set; }

        private ObfuscationTargetPolicy? _targetPolicy;

        /// <summary>
        /// Per-solution policy shared by all passes so attribute and CLI targeting
        /// semantics are implemented once.
        /// </summary>
        public ObfuscationTargetPolicy TargetPolicy
            => _targetPolicy ??= new ObfuscationTargetPolicy(SymbolFilter, AttributeMode, Targets, GetTargetRoot(Solution));

        /// <summary>
        /// When set, emitted files get a leading <c>#pragma warning disable</c> for the
        /// warnings obfuscation legitimately introduces (nullable flow analysis, unused
        /// /unreachable code, unassigned interop fields) so projects that build with
        /// warnings-as-errors still compile the obfuscated output.
        /// </summary>
        public bool SuppressObfuscationWarnings { get; init; }

        /// <summary>
        /// Projects and documents of every solution processed in this run, recorded for
        /// the optional file-renaming stage that runs after all solutions are written.
        /// </summary>
        public FileRenaming.OutputFileInventory OutputFiles { get; } = new();

        private readonly Dictionary<Type, object> _passOptions = new();

        public void SetOptions<T>(T options) where T : class
            => _passOptions[typeof(T)] = options;

        public T GetOptions<T>() where T : class, new()
            => _passOptions.TryGetValue(typeof(T), out var val) ? (T)val : new T();

        private readonly Dictionary<string, IReadOnlyDictionary<string, string>> _passSettings
            = new(StringComparer.OrdinalIgnoreCase);

        private static readonly IReadOnlyDictionary<string, string> NoPassSettings
            = new Dictionary<string, string>();

        /// <summary>
        /// Untyped settings for a pass, keyed by its CLI name. This is how a custom pass
        /// receives <c>--pass-option name:key=value</c>, since the host cannot know its
        /// option types.
        /// </summary>
        public void SetPassSettings(string cliName, IReadOnlyDictionary<string, string> settings)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(cliName);
            ArgumentNullException.ThrowIfNull(settings);
            _passSettings[cliName] = settings;
        }

        public IReadOnlyDictionary<string, string> GetPassSettings(string cliName)
            => _passSettings.TryGetValue(cliName, out var settings) ? settings : NoPassSettings;

        internal void InitializeTargetPolicy(Solution solution)
        {
            _targetPolicy = new ObfuscationTargetPolicy(SymbolFilter, AttributeMode, Targets, GetTargetRoot(solution));
            _targetPolicy.Reset(solution);
        }

        // ── Helper documents ──

        private Solution? _passStartSolution;
        private Solution? _lazyPassStartSolution;
        private readonly HashSet<DocumentId> _addedByCurrentPass = new();

        /// <summary>What each pass of the last pipeline run did, in order.</summary>
        internal List<PassRunResult> PassResults { get; } = new();

        /// <summary>CLI name of the pass that threw, when the last pipeline run failed.</summary>
        internal string? FailedPass { get; set; }

        /// <summary>
        /// Adds a C# helper document to <paramref name="project"/> and registers it as
        /// generated, the way built-in generators do. Later passes treat it as support code
        /// (always selected, whatever <c>--target</c> and the symbol filters say), and
        /// <see cref="GetPassInputDocuments"/> never returns it to the pass that added it.
        /// </summary>
        /// <param name="project">The project, taken from the solution the pass is building.</param>
        /// <param name="fileName">
        /// A plain <c>*.cs</c> file name. When that name is taken by a document of the solution or
        /// a file on disk, <c>_2</c>, <c>_3</c>, ... is appended, so the result is the same for the
        /// same input. The file is placed in the project's directory.
        /// </param>
        /// <returns>The new document. Continue from <c>document.Project.Solution</c>.</returns>
        public Document AddGeneratedDocument(Project project, string fileName, SyntaxNode root)
        {
            ArgumentNullException.ThrowIfNull(root);
            var (name, path) = ResolveGeneratedDocumentPath(project, fileName);
            return Register(project.AddDocument(name, root, filePath: path));
        }

        /// <inheritdoc cref="AddGeneratedDocument(Project, string, SyntaxNode)"/>
        public Document AddGeneratedDocument(Project project, string fileName, string text)
        {
            ArgumentNullException.ThrowIfNull(text);
            var (name, path) = ResolveGeneratedDocumentPath(project, fileName);
            return Register(project.AddDocument(name, text, filePath: path));
        }

        /// <summary>
        /// Whether <paramref name="documentId"/> is a helper added during this run, by this pass
        /// or an earlier one, rather than a document of the input solution.
        /// </summary>
        public bool IsGeneratedDocument(DocumentId documentId)
        {
            ArgumentNullException.ThrowIfNull(documentId);
            return _addedByCurrentPass.Contains(documentId) || TargetPolicy.IsGeneratedDocument(documentId);
        }

        /// <summary>
        /// The documents of <paramref name="projectId"/> as they were when the current pass
        /// started, sorted by file path (or name) with ordinal comparison. Documents the pass
        /// adds are never included, so a pass cannot rewrite its own helper; helpers from
        /// earlier passes are, as they are for built-in passes. Iterate this instead of
        /// <c>project.DocumentIds</c> to get both the snapshot and a stable order.
        /// </summary>
        public IReadOnlyList<DocumentId> GetPassInputDocuments(ProjectId projectId)
        {
            ArgumentNullException.ThrowIfNull(projectId);
            var snapshot = _passStartSolution ?? (_lazyPassStartSolution ??= Solution);
            var project = snapshot.GetProject(projectId);
            if (project == null)
                return Array.Empty<DocumentId>();

            return project.Documents
                .Where(document => !_addedByCurrentPass.Contains(document.Id))
                .OrderBy(document => document.FilePath ?? document.Name, StringComparer.Ordinal)
                .ThenBy(document => document.Name, StringComparer.Ordinal)
                .Select(document => document.Id)
                .ToList();
        }

        internal Solution? PassStartSolution => _passStartSolution;

        internal void BeginPass()
        {
            _passStartSolution = Solution;
            _lazyPassStartSolution = null;
            _addedByCurrentPass.Clear();
        }

        internal void EndPass()
        {
            _passStartSolution = null;
            _lazyPassStartSolution = null;
            _addedByCurrentPass.Clear();
        }

        private Document Register(Document document)
        {
            _addedByCurrentPass.Add(document.Id);
            TargetPolicy.RegisterGeneratedDocument(document.Id);
            return document;
        }

        // What Windows refuses in a file name, both path separators included. The list is
        // fixed because Path.GetInvalidFileNameChars is only '/' and NUL on Linux, and a
        // pass has to get the same answer on every OS.
        private static readonly char[] InvalidFileNameChars =
            Enumerable.Range(0, 32).Select(code => (char)code).Concat("\"<>|:*?\\/").ToArray();

        private static (string Name, string? Path) ResolveGeneratedDocumentPath(Project project, string fileName)
        {
            ArgumentNullException.ThrowIfNull(project);
            ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

            if (project.Language != LanguageNames.CSharp)
                throw new ArgumentException($"Project '{project.Name}' is not a C# project.", nameof(project));

            var stem = System.IO.Path.GetFileNameWithoutExtension(fileName);
            if (!string.Equals(System.IO.Path.GetFileName(fileName), fileName, StringComparison.Ordinal)
                || !fileName.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(stem)
                || fileName.IndexOfAny(InvalidFileNameChars) >= 0)
            {
                throw new ArgumentException(
                    $"'{fileName}' is not a plain C# file name such as Helper.cs.", nameof(fileName));
            }

            var directory = project.FilePath == null ? null : System.IO.Path.GetDirectoryName(project.FilePath);
            var takenPaths = new HashSet<string>(
                project.Solution.Projects
                    .SelectMany(candidate => candidate.Documents)
                    .Where(document => document.FilePath != null)
                    .Select(document => System.IO.Path.GetFullPath(document.FilePath!)),
                StringComparer.OrdinalIgnoreCase);
            var takenNames = new HashSet<string>(
                project.Documents.Select(document => document.Name),
                StringComparer.OrdinalIgnoreCase);

            for (var attempt = 1; attempt <= 1000; attempt++)
            {
                var name = attempt == 1 ? stem + ".cs" : $"{stem}_{attempt}.cs";
                if (takenNames.Contains(name))
                    continue;

                if (directory == null)
                    return (name, null);

                var path = System.IO.Path.GetFullPath(System.IO.Path.Combine(directory, name));
                if (!takenPaths.Contains(path) && !System.IO.File.Exists(path))
                    return (name, path);
            }

            throw new InvalidOperationException(
                $"No free file name based on '{fileName}' in project '{project.Name}'.");
        }

        internal void RegisterGeneratedDocument(DocumentId documentId)
            => TargetPolicy.RegisterGeneratedDocument(documentId);

        internal void RegisterGeneratedDocuments(Solution solution)
            => TargetPolicy.RegisterGeneratedDocuments(solution);

        internal void RegisterGeneratedDocuments(IEnumerable<DocumentId> documentIds)
            => TargetPolicy.RegisterGeneratedDocuments(documentIds);
    }
}
