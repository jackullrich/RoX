using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace RoX.FileRenaming
{
    public enum OutputFileKind
    {
        Source,
        Project,
        Solution,
    }

    public sealed record RenamedOutputFile(string OldPath, string NewPath, OutputFileKind Kind);

    public sealed record KeptOutputFile(string Path, OutputFileKind Kind);

    public sealed record OutputFileRenameResult(
        IReadOnlyList<RenamedOutputFile> Renamed,
        IReadOnlyList<KeptOutputFile> Kept);

    /// <summary>
    /// Gives C# sources, project files and solution files random names after obfuscation
    /// and rewrites every build-graph reference to them: <c>Compile</c> and
    /// <c>ProjectReference</c> items, .sln/.slnx project entries and .slnf filters.
    /// The rename fails closed: a file keeps its name whenever its name occurs anywhere in
    /// a build file that is not a reference RoX can resolve and rewrite (DependentUpon,
    /// Link, comments, MSBuild properties, wildcard patterns naming it), or when a
    /// build convention pairs it with a same-named sibling such as Form1.resx.
    /// </summary>
    public static class OutputFileRenamer
    {
        private static readonly string[] ProjectFileExtensions = { ".csproj", ".vbproj", ".fsproj", ".proj" };
        private static readonly string[] ImportedMSBuildExtensions = { ".props", ".targets", ".projitems", ".shproj" };
        private static readonly string[] SolutionExtensions = { ".sln", ".slnx" };
        private const string SolutionFilterExtension = ".slnf";
        private const string ThisFileDirectory = "$(MSBuildThisFileDirectory)";

        private static readonly HashSet<string> SkippedDirectories =
            new(StringComparer.OrdinalIgnoreCase) { "bin", "obj", ".git", ".vs" };

        // Properties whose value follows the solution or project file name, so any use
        // of them would silently change meaning after a rename.
        private static readonly string[] SolutionNameProperties = { "$(SolutionName", "$(SolutionFileName", "$(SolutionPath" };
        private static readonly string[] UnsupportedProjectNameProperties = { "$(MSBuildProjectFile", "$(MSBuildProjectName." };
        private const string ProjectNameProperty = "$(MSBuildProjectName)";

        private static readonly Regex SlnProjectRegex = new(
            @"^Project\(""\{[^}]+\}""\)\s*=\s*""(?<name>[^""]*)""\s*,\s*""(?<path>[^""]*)""",
            RegexOptions.Compiled | RegexOptions.Multiline);

        // A wildcard file-name pattern such as "*" or "*.cs" matches the old and new
        // name alike; anything with literal text ("Gen*.cs") might not.
        private static readonly Regex NameAgnosticPattern = new(
            @"^\*+(\.[A-Za-z0-9_]+)?$",
            RegexOptions.Compiled);

        private readonly record struct FileReference(int Start, int Length, string TargetPath);

        private readonly record struct DisplayName(int Start, int Length, string ProjectPath);

        private readonly record struct TextEdit(int Start, int Length, string NewText);

        private sealed class BuildFile
        {
            public required string Path { get; init; }
            public required string Text { get; init; }
            public required Encoding Encoding { get; init; }
            public bool Parsed { get; set; }
            public List<FileReference> References { get; } = new();
            public List<DisplayName> DisplayNames { get; } = new();
            public List<string> WildcardPatterns { get; } = new();
        }

        public static OutputFileRenameResult Apply(
            string rootDirectory,
            IEnumerable<string> solutionPaths,
            OutputFileInventory inventory)
        {
            var root = Path.GetFullPath(rootDirectory);
            var allFiles = EnumerateFiles(root).ToList();

            var buildFiles = allFiles
                .Where(IsBuildFile)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .Select(LoadBuildFile)
                .ToList();
            var buildFilesByPath = buildFiles.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);

            var lockFileTexts = allFiles
                .Where(path => string.Equals(Path.GetFileName(path), "packages.lock.json", StringComparison.OrdinalIgnoreCase))
                .Select(File.ReadAllText)
                .ToList();

            var candidates = CollectCandidates(root, solutionPaths, inventory);
            var blockedNames = FindBlockedNames(buildFiles, candidates.Select(c => Path.GetFileName(c.Path)));
            var solutionNameObserved = buildFiles.Any(file =>
                IsMSBuildFile(file.Path) && ContainsAny(file.Text, SolutionNameProperties));

            var plan = new Dictionary<string, RenamedOutputFile>(StringComparer.OrdinalIgnoreCase);
            var kept = new List<KeptOutputFile>();
            var namesByDirectory = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            var projectStems = new HashSet<string>(
                candidates.Where(c => c.Kind == OutputFileKind.Project).Select(c => Path.GetFileNameWithoutExtension(c.Path)),
                StringComparer.OrdinalIgnoreCase);

            foreach (var (path, kind) in candidates)
            {
                var renamable = !blockedNames.Contains(Path.GetFileName(path)) && (kind switch
                {
                    OutputFileKind.Source => CanRenameSource(path),
                    OutputFileKind.Project => CanRenameProject(path, buildFilesByPath, lockFileTexts),
                    _ => !solutionNameObserved,
                });

                if (!renamable)
                {
                    kept.Add(new KeptOutputFile(path, kind));
                    continue;
                }

                var newPath = GenerateUniquePath(path, namesByDirectory, kind == OutputFileKind.Project ? projectStems : null);
                plan[path] = new RenamedOutputFile(path, newPath, kind);
            }

            foreach (var file in buildFiles)
            {
                var edits = CollectEdits(file, plan, inventory);
                if (edits.Count > 0)
                    File.WriteAllText(file.Path, ApplyEdits(file.Text, edits), file.Encoding);
            }

            foreach (var renamed in plan.Values)
            {
                // Per-user companions such as Foo.csproj.user or Foo.sln.DotSettings follow their owner.
                var companions = renamed.Kind == OutputFileKind.Source
                    ? Enumerable.Empty<string>()
                    : FindCompanionFiles(renamed.OldPath).ToList();

                File.Move(renamed.OldPath, renamed.NewPath);
                foreach (var companion in companions)
                {
                    var suffix = Path.GetFileName(companion).Substring(Path.GetFileName(renamed.OldPath).Length);
                    File.Move(companion, renamed.NewPath + suffix);
                }
            }

            return new OutputFileRenameResult(plan.Values.ToList(), kept);
        }

        private static readonly JsonSerializerOptions MapJsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        };

        /// <summary>
        /// Writes the old-to-new file name map as JSON. Paths are relative to
        /// <paramref name="rootDirectory"/> with '/' separators, so they also locate the
        /// original files in the source tree the output was copied from.
        /// </summary>
        public static void WriteMap(OutputFileRenameResult result, string rootDirectory, string mapPath)
        {
            var root = Path.GetFullPath(rootDirectory);
            string Relative(string path) => Path.GetRelativePath(root, path).Replace('\\', '/');

            var map = new
            {
                Version = 1,
                Renamed = result.Renamed
                    .OrderBy(file => file.OldPath, StringComparer.OrdinalIgnoreCase)
                    .Select(file => new { file.Kind, OldPath = Relative(file.OldPath), NewPath = Relative(file.NewPath) }),
                Kept = result.Kept
                    .OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase)
                    .Select(file => new { file.Kind, Path = Relative(file.Path) }),
            };

            var directory = Path.GetDirectoryName(Path.GetFullPath(mapPath));
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            File.WriteAllText(mapPath, JsonSerializer.Serialize(map, MapJsonOptions));
        }

        private static List<(string Path, OutputFileKind Kind)> CollectCandidates(
            string root,
            IEnumerable<string> solutionPaths,
            OutputFileInventory inventory)
        {
            IEnumerable<(string, OutputFileKind)> Pick(IEnumerable<string> paths, OutputFileKind kind, params string[] extensions)
                => paths
                    .Select(Path.GetFullPath)
                    .Where(path => IsUnderRoot(root, path)
                        && !IsInSkippedDirectory(root, path)
                        && HasExtension(path, extensions)
                        && File.Exists(path))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .Select(path => (path, kind));

            return Pick(solutionPaths, OutputFileKind.Solution, SolutionExtensions)
                .Concat(Pick(inventory.Projects.Keys, OutputFileKind.Project, ".csproj"))
                .Concat(Pick(inventory.Documents, OutputFileKind.Source, ".cs"))
                .ToList();
        }

        private static bool CanRenameSource(string path)
        {
            var fileName = Path.GetFileName(path);
            var stem = Path.GetFileNameWithoutExtension(path);

            // Foo.Designer.cs, Foo.g.cs, Foo.xaml.cs: the dotted name is itself a convention.
            if (stem.Contains('.'))
                return false;

            // Foo.resx, Foo.Designer.cs, Foo.xaml, Foo.tt... are paired with Foo.cs by name.
            var directory = Path.GetDirectoryName(path)!;
            return !Directory.EnumerateFileSystemEntries(directory)
                .Select(Path.GetFileName)
                .Any(sibling => sibling != null
                    && !string.Equals(sibling, fileName, StringComparison.OrdinalIgnoreCase)
                    && sibling.StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase));
        }

        private static bool CanRenameProject(
            string path,
            Dictionary<string, BuildFile> buildFilesByPath,
            List<string> lockFileTexts)
        {
            if (!buildFilesByPath.TryGetValue(path, out var projectFile) || !projectFile.Parsed)
                return false;

            if (ContainsAny(projectFile.Text, UnsupportedProjectNameProperties))
                return false;

            // Lock files key project references by lower-cased project name, and locked-mode
            // restore rejects a lock file that no longer matches.
            var lockKey = "\"" + Path.GetFileNameWithoutExtension(path).ToLowerInvariant() + "\"";
            return !lockFileTexts.Any(text => text.Contains(lockKey, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// A name is blocked when it occurs in a build file outside a resolved reference
        /// span, or when a non-trivial wildcard pattern matches it. Either way RoX cannot
        /// prove what the text refers to, so every file with that name keeps it.
        /// </summary>
        private static HashSet<string> FindBlockedNames(List<BuildFile> buildFiles, IEnumerable<string> candidateNames)
        {
            var names = candidateNames.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var file in buildFiles)
            {
                var referenceSpans = new HashSet<(int, int)>(file.References.Select(r => (r.Start, r.Length)));

                foreach (var name in names)
                {
                    if (blocked.Contains(name))
                        continue;

                    if (FindOccurrences(file.Text, name).Any(index => !referenceSpans.Contains((index, name.Length)))
                        || file.WildcardPatterns.Any(pattern => FileSystemName.MatchesSimpleExpression(pattern, name, ignoreCase: true)))
                    {
                        blocked.Add(name);
                    }
                }
            }

            return blocked;
        }

        private static IEnumerable<int> FindOccurrences(string text, string name)
        {
            var index = 0;
            while ((index = text.IndexOf(name, index, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                var before = index > 0 ? text[index - 1] : ' ';
                var afterIndex = index + name.Length;
                var after = afterIndex < text.Length ? text[afterIndex] : ' ';

                // "MyFoo.cs" and "Foo.csproj" are not occurrences of "Foo.cs".
                if (!IsNameChar(before) && before != '.' && before != '-' && !IsNameChar(after))
                    yield return index;

                index++;
            }
        }

        private static bool IsNameChar(char c) => char.IsLetterOrDigit(c) || c == '_';

        private static List<TextEdit> CollectEdits(
            BuildFile file,
            Dictionary<string, RenamedOutputFile> plan,
            OutputFileInventory inventory)
        {
            var edits = new List<TextEdit>();

            foreach (var reference in file.References)
            {
                if (plan.TryGetValue(reference.TargetPath, out var renamed))
                    edits.Add(new TextEdit(reference.Start, reference.Length, Path.GetFileName(renamed.NewPath)));
            }

            // A solution's display name for a project usually repeats its file name.
            foreach (var displayName in file.DisplayNames)
            {
                if (plan.TryGetValue(displayName.ProjectPath, out var renamed)
                    && string.Equals(
                        file.Text.Substring(displayName.Start, displayName.Length),
                        Path.GetFileNameWithoutExtension(displayName.ProjectPath),
                        StringComparison.OrdinalIgnoreCase))
                {
                    edits.Add(new TextEdit(displayName.Start, displayName.Length, Path.GetFileNameWithoutExtension(renamed.NewPath)));
                }
            }

            if (plan.TryGetValue(file.Path, out var self) && self.Kind == OutputFileKind.Project)
            {
                inventory.Projects.TryGetValue(file.Path, out var facts);
                edits.AddRange(PinProjectIdentity(file, facts));
            }

            return edits;
        }

        /// <summary>
        /// AssemblyName, and for SDK projects RootNamespace, default to the project file name.
        /// Pin them to the values evaluated before the rename so assembly identity,
        /// InternalsVisibleTo and manifest resource names stay the same.
        /// </summary>
        private static IEnumerable<TextEdit> PinProjectIdentity(BuildFile file, ProjectFacts? facts)
        {
            var oldStem = Path.GetFileNameWithoutExtension(file.Path);

            foreach (var index in FindAll(file.Text, ProjectNameProperty))
                yield return new TextEdit(index, ProjectNameProperty.Length, SecurityElement.Escape(oldStem));

            var document = XDocument.Parse(file.Text, LoadOptions.SetLineInfo | LoadOptions.PreserveWhitespace);
            var project = document.Root!;
            bool Declares(string property) => project.Descendants()
                .Any(element => element.Name.LocalName == property && element.Parent?.Name.LocalName == "PropertyGroup");

            var pinned = new List<(string Name, string Value)>();
            if (!Declares("AssemblyName"))
                pinned.Add(("AssemblyName", facts?.AssemblyName ?? oldStem));
            if (!Declares("RootNamespace") && RoXEngine.IsSdkStyleProject(file.Path))
                pinned.Add(("RootNamespace", facts?.RootNamespace ?? oldStem.Replace(" ", "_")));

            if (pinned.Count == 0)
                yield break;

            // Insert ahead of the project's own first PropertyGroup: after Directory.Build.props
            // (whose values are already reflected in the evaluated facts), before any property
            // in the project body that may read them.
            var newLine = file.Text.Contains("\r\n") || !file.Text.Contains('\n') ? "\r\n" : "\n";
            var lineStarts = ComputeLineStarts(file.Text);
            var firstGroup = project.Elements().FirstOrDefault(element => element.Name.LocalName == "PropertyGroup");
            var block = new StringBuilder();
            int insertAt;
            if (firstGroup != null && ((IXmlLineInfo)firstGroup).HasLineInfo())
            {
                // Insert at the tag's '<' and re-indent the existing group after the new one.
                var info = (IXmlLineInfo)firstGroup;
                var lineStart = lineStarts[info.LineNumber - 1];
                insertAt = lineStart + info.LinePosition - 2;
                var prefix = file.Text.Substring(lineStart, insertAt - lineStart);
                var indent = prefix.All(c => c == ' ' || c == '\t') ? prefix : "  ";
                AppendPropertyGroup(block, indent, pinned, newLine, openingIndented: false);
                block.Append(indent);
            }
            else
            {
                var closing = file.Text.LastIndexOf("</Project>", StringComparison.Ordinal);
                insertAt = closing < 0 ? file.Text.Length : closing;
                AppendPropertyGroup(block, "  ", pinned, newLine, openingIndented: true);
            }

            yield return new TextEdit(insertAt, 0, block.ToString());
        }

        private static void AppendPropertyGroup(
            StringBuilder block,
            string indent,
            List<(string Name, string Value)> properties,
            string newLine,
            bool openingIndented)
        {
            var innerIndent = indent + (indent.StartsWith('\t') ? "\t" : "  ");
            if (openingIndented)
                block.Append(indent);
            block.Append("<PropertyGroup>").Append(newLine);
            foreach (var (name, value) in properties)
            {
                block.Append(innerIndent).Append('<').Append(name).Append('>').Append(SecurityElement.Escape(value))
                    .Append("</").Append(name).Append('>').Append(newLine);
            }
            block.Append(indent).Append("</PropertyGroup>").Append(newLine);
        }

        private static string ApplyEdits(string text, List<TextEdit> edits)
        {
            var builder = new StringBuilder(text);
            foreach (var edit in edits.OrderByDescending(edit => edit.Start).ThenByDescending(edit => edit.Length))
            {
                builder.Remove(edit.Start, edit.Length);
                builder.Insert(edit.Start, edit.NewText);
            }

            return builder.ToString();
        }

        private static IEnumerable<string> FindCompanionFiles(string path)
        {
            var fileName = Path.GetFileName(path);
            return Directory.EnumerateFiles(Path.GetDirectoryName(path)!)
                .Where(candidate =>
                {
                    var name = Path.GetFileName(candidate);
                    return name.Length > fileName.Length + 1
                        && name.StartsWith(fileName + ".", StringComparison.OrdinalIgnoreCase);
                });
        }

        private static string GenerateUniquePath(
            string path,
            Dictionary<string, HashSet<string>> namesByDirectory,
            HashSet<string>? reservedStems)
        {
            var directory = Path.GetDirectoryName(path)!;
            if (!namesByDirectory.TryGetValue(directory, out var used))
            {
                used = new HashSet<string>(
                    Directory.EnumerateFileSystemEntries(directory).Select(entry => Path.GetFileName(entry)!),
                    StringComparer.OrdinalIgnoreCase);
                namesByDirectory[directory] = used;
            }

            var extension = Path.GetExtension(path);
            string stem;
            do
            {
                stem = RNG.NextString(12);
            } while (used.Contains(stem + extension) || (reservedStems != null && reservedStems.Contains(stem)));

            used.Add(stem + extension);
            reservedStems?.Add(stem);
            return Path.Combine(directory, stem + extension);
        }

        // ── Build file parsing ──

        private static BuildFile LoadBuildFile(string path)
        {
            var (text, encoding) = ReadText(path);
            var file = new BuildFile { Path = path, Text = text, Encoding = encoding };

            try
            {
                if (IsMSBuildFile(path))
                    ParseMSBuild(file);
                else if (HasExtension(path, ".sln"))
                    ParseSln(file);
                else if (HasExtension(path, ".slnx"))
                    ParseSlnx(file);
                else
                    ParseSlnf(file);

                file.Parsed = true;
            }
            catch (Exception ex) when (ex is XmlException or JsonException)
            {
                // Unparseable: no reference is known, so every name it mentions stays put.
                file.References.Clear();
                file.DisplayNames.Clear();
                file.WildcardPatterns.Clear();
            }

            return file;
        }

        private static void ParseMSBuild(BuildFile file)
        {
            var document = XDocument.Parse(file.Text, LoadOptions.SetLineInfo | LoadOptions.PreserveWhitespace);
            var lineStarts = ComputeLineStarts(file.Text);
            var directory = Path.GetDirectoryName(file.Path)!;

            // Relative item paths in imported files resolve against the importing project,
            // which RoX does not know; only $(MSBuildThisFileDirectory) paths are resolvable there.
            var relativeBase = HasExtension(file.Path, ProjectFileExtensions) ? directory : null;

            foreach (var element in document.Descendants())
            {
                var isReferenceItem = element.Name.LocalName is "Compile" or "ProjectReference";
                foreach (var attribute in element.Attributes())
                {
                    var attributeName = attribute.Name.LocalName;
                    if (attributeName is not ("Include" or "Update" or "Remove" or "Exclude"))
                        continue;

                    if (LocateAttributeValue(file.Text, lineStarts, attribute) is not { } value)
                        continue;

                    foreach (var (start, segment) in SplitItemSpecs(file.Text, value.Start, value.Length))
                    {
                        if (segment.IndexOfAny(new[] { '*', '?' }) >= 0)
                        {
                            var pattern = LastPathSegment(segment);
                            if (!NameAgnosticPattern.IsMatch(pattern))
                                file.WildcardPatterns.Add(pattern);
                            continue;
                        }

                        if (!isReferenceItem || attributeName == "Exclude" || segment.Contains('&'))
                            continue;

                        string? baseDirectory = relativeBase;
                        var relative = segment;
                        if (relative.StartsWith(ThisFileDirectory, StringComparison.OrdinalIgnoreCase))
                        {
                            baseDirectory = directory;
                            relative = relative.Substring(ThisFileDirectory.Length);
                        }

                        if (baseDirectory != null)
                            AddReference(file, baseDirectory, relative, start, segment.Length);
                    }
                }
            }
        }

        private static void ParseSln(BuildFile file)
        {
            var directory = Path.GetDirectoryName(file.Path)!;
            foreach (Match match in SlnProjectRegex.Matches(file.Text))
            {
                var path = match.Groups["path"];
                var target = AddReference(file, directory, path.Value, path.Index, path.Length);
                if (target != null)
                {
                    var name = match.Groups["name"];
                    file.DisplayNames.Add(new DisplayName(name.Index, name.Length, target));
                }
            }
        }

        private static void ParseSlnx(BuildFile file)
        {
            var document = XDocument.Parse(file.Text, LoadOptions.SetLineInfo | LoadOptions.PreserveWhitespace);
            var lineStarts = ComputeLineStarts(file.Text);
            var directory = Path.GetDirectoryName(file.Path)!;

            foreach (var element in document.Descendants())
            {
                var attributeName = element.Name.LocalName switch
                {
                    "Project" => "Path",
                    "BuildDependency" => "Project",
                    _ => null,
                };

                var attribute = attributeName == null ? null : element.Attribute(attributeName);
                if (attribute == null || LocateAttributeValue(file.Text, lineStarts, attribute) is not { } value)
                    continue;

                var raw = file.Text.Substring(value.Start, value.Length);
                if (!raw.Contains('&'))
                    AddReference(file, directory, raw, value.Start, value.Length);
            }
        }

        private static void ParseSlnf(BuildFile file)
        {
            // Offsets come from the UTF-8 reader, so map byte positions back to the text.
            var bytes = Encoding.UTF8.GetBytes(file.Text);
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });

            string? property = null;
            string? arrayProperty = null;
            string? solutionDirectory = null;
            var projects = new List<(string Value, int Start, int Length)>();

            while (reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.PropertyName:
                        property = reader.GetString();
                        break;
                    case JsonTokenType.StartArray:
                        arrayProperty = property;
                        break;
                    case JsonTokenType.EndArray:
                        arrayProperty = null;
                        break;
                    case JsonTokenType.String:
                        var start = Encoding.UTF8.GetCharCount(bytes, 0, (int)reader.TokenStartIndex + 1);
                        var length = Encoding.UTF8.GetCharCount(reader.ValueSpan);
                        var value = reader.GetString()!;

                        if (arrayProperty == "projects")
                        {
                            projects.Add((value, start, length));
                        }
                        else if (property == "path" && solutionDirectory == null)
                        {
                            var target = AddReference(file, Path.GetDirectoryName(file.Path)!, value, start, length);
                            solutionDirectory = target == null ? null : Path.GetDirectoryName(target);
                        }
                        break;
                }
            }

            // Filter project paths are relative to the filtered solution, not to the filter.
            if (solutionDirectory == null)
                return;

            foreach (var (value, start, length) in projects)
                AddReference(file, solutionDirectory, value, start, length);
        }

        /// <summary>
        /// Records a reference covering the file-name tail of <paramref name="rawValue"/>
        /// at <paramref name="start"/>, when the value resolves to a concrete path.
        /// </summary>
        private static string? AddReference(BuildFile file, string baseDirectory, string value, int start, int rawLength)
        {
            if (value.Length == 0 || value.Contains("$(") || value.Contains("@(") || value.Contains('%'))
                return null;

            string target;
            try
            {
                var normalized = value
                    .Replace('\\', Path.DirectorySeparatorChar)
                    .Replace('/', Path.DirectorySeparatorChar);
                target = Path.GetFullPath(Path.Combine(baseDirectory, normalized));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return null;
            }

            // The rewritten span is the file name itself, so it must appear verbatim at the end.
            var fileName = Path.GetFileName(target);
            var raw = file.Text.Substring(start, rawLength);
            if (fileName.Length == 0 || !raw.EndsWith(fileName, StringComparison.OrdinalIgnoreCase))
                return null;

            file.References.Add(new FileReference(start + rawLength - fileName.Length, fileName.Length, target));
            return target;
        }

        private static (int Start, int Length)? LocateAttributeValue(string text, int[] lineStarts, XAttribute attribute)
        {
            var info = (IXmlLineInfo)attribute;
            if (!info.HasLineInfo() || info.LineNumber > lineStarts.Length)
                return null;

            var index = lineStarts[info.LineNumber - 1] + info.LinePosition - 1;
            if (index < 0 || index >= text.Length
                || string.CompareOrdinal(text, index, attribute.Name.LocalName, 0, attribute.Name.LocalName.Length) != 0)
            {
                return null;
            }

            var equals = text.IndexOf('=', index + attribute.Name.LocalName.Length);
            if (equals < 0)
                return null;

            var quoteIndex = equals + 1;
            while (quoteIndex < text.Length && char.IsWhiteSpace(text[quoteIndex]))
                quoteIndex++;

            if (quoteIndex >= text.Length || (text[quoteIndex] != '"' && text[quoteIndex] != '\''))
                return null;

            var end = text.IndexOf(text[quoteIndex], quoteIndex + 1);
            return end < 0 ? null : (quoteIndex + 1, end - quoteIndex - 1);
        }

        private static IEnumerable<(int Start, string Segment)> SplitItemSpecs(string text, int start, int length)
        {
            var end = start + length;
            var segmentStart = start;
            for (var i = start; i <= end; i++)
            {
                if (i < end && text[i] != ';')
                    continue;

                var trimmedStart = segmentStart;
                var trimmedEnd = i;
                while (trimmedStart < trimmedEnd && char.IsWhiteSpace(text[trimmedStart])) trimmedStart++;
                while (trimmedEnd > trimmedStart && char.IsWhiteSpace(text[trimmedEnd - 1])) trimmedEnd--;

                if (trimmedEnd > trimmedStart)
                    yield return (trimmedStart, text.Substring(trimmedStart, trimmedEnd - trimmedStart));

                segmentStart = i + 1;
            }
        }

        private static string LastPathSegment(string value)
        {
            var separator = value.LastIndexOfAny(new[] { '\\', '/' });
            return separator < 0 ? value : value.Substring(separator + 1);
        }

        /// <summary>Line starts as XmlReader counts lines: CRLF, CR and LF each end one.</summary>
        private static int[] ComputeLineStarts(string text)
        {
            var starts = new List<int> { 0 };
            for (var i = 0; i < text.Length; i++)
            {
                if (text[i] == '\r')
                {
                    if (i + 1 < text.Length && text[i + 1] == '\n')
                        i++;
                    starts.Add(i + 1);
                }
                else if (text[i] == '\n')
                {
                    starts.Add(i + 1);
                }
            }

            return starts.ToArray();
        }

        // ── File system helpers ──

        private static (string Text, Encoding Encoding) ReadText(string path)
        {
            var bytes = File.ReadAllBytes(path);
            Encoding encoding;
            int preamble;
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                (encoding, preamble) = (new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), 3);
            else if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
                (encoding, preamble) = (new UnicodeEncoding(bigEndian: false, byteOrderMark: true), 2);
            else if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
                (encoding, preamble) = (new UnicodeEncoding(bigEndian: true, byteOrderMark: true), 2);
            else
                (encoding, preamble) = (new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 0);

            return (encoding.GetString(bytes, preamble, bytes.Length - preamble), encoding);
        }

        private static IEnumerable<string> EnumerateFiles(string directory)
        {
            foreach (var file in Directory.EnumerateFiles(directory))
                yield return file;

            foreach (var subdirectory in Directory.EnumerateDirectories(directory))
            {
                if (SkippedDirectories.Contains(Path.GetFileName(subdirectory)))
                    continue;

                foreach (var file in EnumerateFiles(subdirectory))
                    yield return file;
            }
        }

        private static bool IsBuildFile(string path)
            => IsMSBuildFile(path) || HasExtension(path, SolutionExtensions) || HasExtension(path, SolutionFilterExtension);

        private static bool IsMSBuildFile(string path)
            => HasExtension(path, ProjectFileExtensions) || HasExtension(path, ImportedMSBuildExtensions);

        private static bool HasExtension(string path, params string[] extensions)
            => extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

        private static bool IsUnderRoot(string root, string path)
            => path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

        private static bool IsInSkippedDirectory(string root, string path)
            => Path.GetRelativePath(root, Path.GetDirectoryName(path)!)
                .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(SkippedDirectories.Contains);

        private static bool ContainsAny(string text, IEnumerable<string> values)
            => values.Any(value => text.Contains(value, StringComparison.OrdinalIgnoreCase));

        private static IEnumerable<int> FindAll(string text, string value)
        {
            var index = 0;
            while ((index = text.IndexOf(value, index, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                yield return index;
                index += value.Length;
            }
        }
    }
}
