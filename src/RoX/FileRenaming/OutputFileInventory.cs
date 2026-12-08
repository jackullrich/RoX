using System;
using System.Collections.Generic;
using System.IO;

namespace RoX.FileRenaming
{
    /// <summary>
    /// Evaluated project facts that cannot be recovered from the project file alone,
    /// keyed by the full project path.
    /// </summary>
    public sealed record ProjectFacts(string? AssemblyName, string? RootNamespace);

    /// <summary>
    /// What the engine learned while loading each solution, collected across every
    /// solution in the run so files can be renamed once all of them have been written.
    /// </summary>
    public sealed class OutputFileInventory
    {
        private readonly Dictionary<string, ProjectFacts> _projects = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _documents = new(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyDictionary<string, ProjectFacts> Projects => _projects;
        public IReadOnlyCollection<string> Documents => _documents;

        public void AddProject(string projectPath, ProjectFacts facts)
            => _projects.TryAdd(Path.GetFullPath(projectPath), facts);

        public void AddDocument(string documentPath)
            => _documents.Add(Path.GetFullPath(documentPath));
    }
}
