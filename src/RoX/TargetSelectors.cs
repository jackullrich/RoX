using Microsoft.CodeAnalysis;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace RoX
{
    public enum TargetSelectorKind
    {
        /// <summary><c>*</c>: everything.</summary>
        All,

        /// <summary>A Roslyn documentation comment ID such as <c>M:Demo.C.Run(System.Int32)</c>.</summary>
        Symbol,

        /// <summary><c>file:&lt;glob&gt;</c>, relative to the run root.</summary>
        File,

        /// <summary><c>project:&lt;glob&gt;</c>, matched against project names.</summary>
        Project,
    }

    /// <summary>
    /// One <c>--target</c> value: what it selects and, optionally, the single pass it
    /// applies to (<c>vm=M:Demo.C.Run</c>).
    /// </summary>
    public sealed record TargetSelector(string Text, string? Pass, TargetSelectorKind Kind, string Pattern)
    {
        private static readonly char[] Wildcards = { '*', '?' };

        public bool IsGlob => Pattern.IndexOfAny(Wildcards) >= 0;

        public static TargetSelector Parse(string text, IEnumerable<string> passNames)
        {
            var value = text.Trim();
            string? pass = null;

            // A pass prefix never contains ':', which keeps "file:a=b.cs" a file selector.
            var equals = value.IndexOf('=');
            if (equals > 0 && value.IndexOf(':', 0, equals) < 0)
            {
                var name = value[..equals].Trim();
                pass = passNames.FirstOrDefault(known => string.Equals(known, name, StringComparison.OrdinalIgnoreCase))
                    ?? throw new FormatException(
                        $"--target '{text}': unknown pass '{name}'. Run --list-passes for pass names.");
                value = value[(equals + 1)..].Trim();
            }

            if (value == "*")
                return new TargetSelector(text, pass, TargetSelectorKind.All, value);
            if (TryStripPrefix(value, "file:", out var file))
                return new TargetSelector(text, pass, TargetSelectorKind.File, file.Replace('\\', '/'));
            if (TryStripPrefix(value, "project:", out var project))
                return new TargetSelector(text, pass, TargetSelectorKind.Project, project);
            if (value.Length > 2 && value[1] == ':' && "NTMFPE".Contains(value[0]))
                return new TargetSelector(text, pass, TargetSelectorKind.Symbol, value);

            throw new FormatException(
                $"--target '{text}': expected '*', a documentation ID such as 'T:Demo.Program' or "
                + "'M:Demo.Program.Run(System.Int32)', 'file:<glob>' or 'project:<glob>', "
                + "optionally prefixed with '<pass>='.");
        }

        /// <summary>Documentation IDs are case-sensitive, like the C# names they encode.</summary>
        internal bool MatchesId(string id)
            => IsGlob
                ? FileSystemName.MatchesSimpleExpression(Pattern, id, ignoreCase: false)
                : string.Equals(Pattern, id, StringComparison.Ordinal);

        /// <summary>
        /// Patterns with a '/' match the whole root-relative path; others match the file
        /// name alone, so <c>file:Crypto.cs</c> works wherever the file lives.
        /// </summary>
        internal bool MatchesFile(string relativePath)
            => FileSystemName.MatchesSimpleExpression(
                Pattern,
                Pattern.Contains('/') ? relativePath : Path.GetFileName(relativePath),
                ignoreCase: true);

        internal bool MatchesProject(string projectName)
            => FileSystemName.MatchesSimpleExpression(Pattern, projectName, ignoreCase: true);

        private static bool TryStripPrefix(string value, string prefix, out string rest)
        {
            rest = value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? value[prefix.Length..].Trim() : "";
            return rest.Length > 0;
        }
    }

    /// <summary>
    /// All <c>--target</c> selectors of a run. When any are given, scoping is strict:
    /// a pass touches only code inside a selector that applies to it, and a pass that
    /// no selector applies to does not run. Match tracking spans every solution of the
    /// run so selectors that matched nothing can be reported at the end.
    /// </summary>
    public sealed class TargetSelectorSet
    {
        // Preprocessing for the other passes, so it follows the union of their scopes.
        private static readonly HashSet<string> SupportPasses = new(StringComparer.OrdinalIgnoreCase) { "fix-unbraced" };

        // Passes that rewrite assembly metadata or namespace declarations, not
        // statements, so they need no preprocessing. `asm-info=*` (asm-info
        // can only be targeted globally) must not widen fix-unbraced to every method.
        private static readonly HashSet<string> NonStatementPasses = new(StringComparer.OrdinalIgnoreCase) { "asm-info", "ns-flatten" };

        private readonly HashSet<TargetSelector> _matched = new();
        private readonly Dictionary<TargetSelector, SortedSet<string>> _matches = new();
        private readonly Dictionary<TargetSelector, List<string>> _suggestions = new();

        public TargetSelectorSet(IEnumerable<TargetSelector> selectors)
        {
            Selectors = selectors.Distinct().ToList();
        }

        public static TargetSelectorSet Empty { get; } = new(Array.Empty<TargetSelector>());

        public IReadOnlyList<TargetSelector> Selectors { get; }

        public bool IsEmpty => Selectors.Count == 0;

        public IReadOnlyList<TargetSelector> For(string passCliName)
            => SupportPasses.Contains(passCliName)
                ? Selectors
                    .Where(selector => selector.Pass == null || !NonStatementPasses.Contains(selector.Pass))
                    .ToList()
                : Selectors
                    .Where(selector => selector.Pass == null
                        || string.Equals(selector.Pass, passCliName, StringComparison.OrdinalIgnoreCase))
                    .ToList();

        public bool CoversEverything(string passCliName)
            => For(passCliName).Any(selector => selector.Kind == TargetSelectorKind.All);

        /// <summary>Selectors that matched nothing in any solution resolved so far.</summary>
        public IReadOnlyList<TargetSelector> Unmatched
            => Selectors.Where(selector => !_matched.Contains(selector)).ToList();

        /// <summary>
        /// Declaration IDs that share an unmatched exact selector's simple name or its
        /// containing type or namespace.
        /// </summary>
        public IReadOnlyCollection<string> GetSuggestions(TargetSelector selector)
            => _suggestions.TryGetValue(selector, out var found) ? found : Array.Empty<string>();

        /// <summary>
        /// What a selector named directly in the solutions resolved so far: declaration
        /// IDs, root-relative file paths or project names. Empty for <c>*</c>.
        /// </summary>
        public IReadOnlyCollection<string> GetMatches(TargetSelector selector)
            => _matches.TryGetValue(selector, out var found) ? found : Array.Empty<string>();

        /// <summary>
        /// Records which selectors match something in <paramref name="solution"/> and
        /// returns those that do not.
        /// </summary>
        internal async Task<IReadOnlyList<TargetSelector>> ResolveAsync(
            Solution solution,
            string root,
            CancellationToken cancellationToken)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var files = new List<string>();
            var projects = new List<string>();
            foreach (var project in solution.Projects.Where(project => project.Language == LanguageNames.CSharp))
            {
                projects.Add(project.Name);
                files.AddRange(project.Documents
                    .Where(document => document.FilePath != null)
                    .Select(document => GetRelativePath(root, document.FilePath!)));

                var compilation = await project.GetCompilationAsync(cancellationToken);
                if (compilation != null)
                    CollectDeclarationIds(compilation.Assembly.GlobalNamespace, ids);
            }

            var unmatched = new List<TargetSelector>();
            foreach (var selector in Selectors)
            {
                var found = (selector.Kind switch
                {
                    TargetSelectorKind.Symbol => ids.Where(selector.MatchesId),
                    TargetSelectorKind.File => files.Where(selector.MatchesFile),
                    TargetSelectorKind.Project => projects.Where(selector.MatchesProject),
                    _ => Enumerable.Empty<string>(),
                }).ToList();

                if (!_matches.TryGetValue(selector, out var matches))
                    _matches[selector] = matches = new SortedSet<string>(StringComparer.Ordinal);
                matches.UnionWith(found);

                if (selector.Kind == TargetSelectorKind.All || found.Count > 0)
                {
                    _matched.Add(selector);
                    continue;
                }

                unmatched.Add(selector);
                if (selector.Kind == TargetSelectorKind.Symbol && !selector.IsGlob)
                {
                    // Same-name IDs (other overloads, other types) first, then the
                    // container's other members.
                    var (container, name) = (GetContainer(selector.Pattern), GetSimpleName(selector.Pattern));
                    var candidates = ids.Where(id => GetSimpleName(id) == name).Order(StringComparer.Ordinal)
                        .Concat(ids.Where(id => GetContainer(id) == container).Order(StringComparer.Ordinal));
                    if (!_suggestions.TryGetValue(selector, out var list))
                        _suggestions[selector] = list = new List<string>();
                    list.AddRange(candidates.Where(id => !list.Contains(id)).Distinct().ToList());
                }
            }

            return unmatched;
        }

        internal static string GetRelativePath(string root, string path)
            => (root.Length > 0 ? Path.GetRelativePath(root, path) : path).Replace('\\', '/');

        /// <summary>
        /// The documentation ID of a symbol that a selector can name, or null for
        /// symbols without one (locals, parameters, lambdas, local functions).
        /// </summary>
        internal static string? GetDeclarationId(ISymbol symbol)
        {
            symbol = symbol.OriginalDefinition;
            var named = symbol switch
            {
                INamespaceSymbol ns => !ns.IsGlobalNamespace,
                IMethodSymbol method => method.MethodKind is not (MethodKind.LocalFunction or MethodKind.AnonymousFunction),
                INamedTypeSymbol or IFieldSymbol or IPropertySymbol or IEventSymbol => true,
                _ => false,
            };
            if (!named)
                return null;

            // Roslyn appends "~ReturnType" to some method IDs; the compiler's XML-doc
            // format (what people and agents write) keeps it only for conversion operators.
            var id = DocumentationCommentId.CreateDeclarationId(symbol);
            var returnType = id?.IndexOf('~') ?? -1;
            return returnType >= 0 && symbol is IMethodSymbol { MethodKind: not MethodKind.Conversion }
                ? id![..returnType]
                : id;
        }

        private static void CollectDeclarationIds(INamespaceOrTypeSymbol container, HashSet<string> ids)
        {
            foreach (var member in container.GetMembers())
            {
                if (GetDeclarationId(member) is { } id)
                    ids.Add(id);
                if (member is INamespaceOrTypeSymbol nested)
                    CollectDeclarationIds(nested, ids);
            }
        }

        // "M:Demo.C.Run(System.Int32)" → "Run"; "T:Demo.Box`1" → "Box".
        private static string GetSimpleName(string id)
        {
            var end = id.IndexOf('(');
            var name = end < 0 ? id : id[..end];
            name = name[(Math.Max(name.LastIndexOf('.'), 1) + 1)..];
            var arity = name.IndexOf('`');
            return arity < 0 ? name : name[..arity];
        }

        // "M:Demo.C.Run(System.Int32)" → "Demo.C"; "T:Demo.C" → "Demo".
        private static string GetContainer(string id)
        {
            var end = id.IndexOf('(');
            var name = end < 0 ? id[2..] : id[2..end];
            var dot = name.LastIndexOf('.');
            return dot < 0 ? "" : name[..dot];
        }
    }
}
