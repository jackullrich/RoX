using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;

namespace RoX.CustomPasses
{
    /// <summary>One C# source file that declares, or helps declare, custom passes.</summary>
    public sealed record CustomPassSource(string Path, string Text);

    /// <summary>Identity of a loaded source file, for logs and run manifests.</summary>
    public sealed record CustomPassSourceInfo(string Path, string Sha256);

    /// <summary>A pass instance created from a custom source file.</summary>
    public sealed record LoadedCustomPass(IObfuscationPass Pass, string TypeName, string SourcePath);

    public sealed class CustomPassSet
    {
        public static CustomPassSet Empty { get; } = new(
            Array.Empty<LoadedCustomPass>(),
            Array.Empty<CustomPassSourceInfo>(),
            Array.Empty<PassDiagnostic>());

        internal CustomPassSet(
            IReadOnlyList<LoadedCustomPass> passes,
            IReadOnlyList<CustomPassSourceInfo> sources,
            IReadOnlyList<PassDiagnostic> warnings)
        {
            Passes = passes;
            Sources = sources;
            WarningDiagnostics = warnings;
            Warnings = warnings.Select(warning => warning.ToDisplayString()).ToList();
        }

        /// <summary>Passes in load order: source order first, then type name.</summary>
        public IReadOnlyList<LoadedCustomPass> Passes { get; }

        public IReadOnlyList<CustomPassSourceInfo> Sources { get; }

        /// <summary>Compiler warnings and downgraded determinism findings, one display line each.</summary>
        public IReadOnlyList<string> Warnings { get; }

        /// <summary>The same warnings as <see cref="Warnings"/>, structured.</summary>
        public IReadOnlyList<PassDiagnostic> WarningDiagnostics { get; }
    }

    /// <summary>
    /// Thrown when custom pass sources cannot be turned into runnable passes. The run
    /// must stop: skipping a pass quietly would produce output that looks protected
    /// and is not.
    /// </summary>
    public sealed class CustomPassLoadException : Exception
    {
        /// <summary>A single problem; the message is the diagnostic's message.</summary>
        public CustomPassLoadException(PassDiagnostic diagnostic)
            : base(diagnostic?.Message)
        {
            ArgumentNullException.ThrowIfNull(diagnostic);
            Diagnostics = new[] { diagnostic };
            Details = Array.Empty<string>();
        }

        /// <summary>A summary followed by one detail line per diagnostic.</summary>
        public CustomPassLoadException(string summary, IReadOnlyList<PassDiagnostic> diagnostics)
            : base(Compose(summary, diagnostics))
        {
            ArgumentNullException.ThrowIfNull(diagnostics);
            Diagnostics = diagnostics;
            Details = diagnostics.Select(diagnostic => diagnostic.ToDisplayString()).ToList();
        }

        /// <summary>One line per problem, in <c>path(line,col): error ID: message</c> form where a location exists.</summary>
        public IReadOnlyList<string> Details { get; }

        /// <summary>Every problem, structured. Never empty.</summary>
        public IReadOnlyList<PassDiagnostic> Diagnostics { get; }

        private static string Compose(string summary, IReadOnlyList<PassDiagnostic>? diagnostics)
            => diagnostics is { Count: > 0 }
                ? summary + Environment.NewLine + string.Join(
                    Environment.NewLine,
                    diagnostics.Select(diagnostic => diagnostic.ToDisplayString()))
                : summary;
    }

    /// <summary>
    /// Compiles custom passes from C# source against the running RoX assembly and its
    /// Roslyn, so a pass always matches the host it runs in. All sources given to one
    /// call are compiled into a single assembly and may share helper types.
    /// </summary>
    public static class CustomPassLoader
    {
        /// <summary>Diagnostic id for randomness or clock use that <c>--seed</c> does not control.</summary>
        public const string UnseededRandomnessId = PassDiagnosticIds.UnseededRandomness;

        private static readonly Lazy<IReadOnlyList<MetadataReference>> References = new(CreateReferences);

        private static readonly HashSet<string> UnseededTypes = new(StringComparer.Ordinal)
        {
            "System.Random",
            "System.Security.Cryptography.RandomNumberGenerator",
            "System.Security.Cryptography.RNGCryptoServiceProvider",
        };

        private static readonly HashSet<string> UnseededMembers = new(StringComparer.Ordinal)
        {
            "System.Guid.NewGuid",
            "System.Guid.CreateVersion7",
            "System.DateTime.Now",
            "System.DateTime.UtcNow",
            "System.DateTime.Today",
            "System.DateTimeOffset.Now",
            "System.DateTimeOffset.UtcNow",
            "System.Environment.TickCount",
            "System.Environment.TickCount64",
        };

        public static CustomPassSet LoadFromFiles(
            IEnumerable<string>? files,
            IEnumerable<string>? directories = null,
            bool allowUnseededRandomness = false)
        {
            var paths = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var file in files ?? Array.Empty<string>())
            {
                var fullPath = Path.GetFullPath(file);
                if (!File.Exists(fullPath))
                    throw SourceProblem($"Custom pass file not found: {fullPath}", fullPath);

                if (seen.Add(fullPath))
                    paths.Add(fullPath);
            }

            foreach (var directory in directories ?? Array.Empty<string>())
            {
                var fullDirectory = Path.GetFullPath(directory);
                if (!Directory.Exists(fullDirectory))
                    throw SourceProblem($"Custom pass directory not found: {fullDirectory}", fullDirectory);

                var found = Directory
                    .EnumerateFiles(fullDirectory, "*.cs", SearchOption.AllDirectories)
                    .OrderBy(path => path, StringComparer.Ordinal)
                    .ToList();
                if (found.Count == 0)
                    throw SourceProblem($"Custom pass directory contains no .cs files: {fullDirectory}", fullDirectory);

                foreach (var path in found)
                {
                    if (seen.Add(path))
                        paths.Add(path);
                }
            }

            if (paths.Count == 0)
                return CustomPassSet.Empty;

            // Hash the bytes on disk so the logged value matches what sha256sum reports.
            var sources = new List<CustomPassSource>();
            var sourceInfos = new List<CustomPassSourceInfo>();
            foreach (var path in paths)
            {
                byte[] bytes;
                try
                {
                    bytes = File.ReadAllBytes(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw SourceProblem($"Custom pass file could not be read: {path}: {ex.Message}", path);
                }

                using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8);
                sources.Add(new CustomPassSource(path, reader.ReadToEnd()));
                sourceInfos.Add(new CustomPassSourceInfo(
                    path,
                    Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()));
            }

            return Load(sources, sourceInfos, allowUnseededRandomness);
        }

        public static CustomPassSet LoadFromSources(
            IReadOnlyList<CustomPassSource> sources,
            bool allowUnseededRandomness = false)
        {
            ArgumentNullException.ThrowIfNull(sources);
            if (sources.Count == 0)
                return CustomPassSet.Empty;

            var sourceInfos = sources
                .Select(source => new CustomPassSourceInfo(source.Path, Sha256Hex(source.Text)))
                .ToList();
            return Load(sources, sourceInfos, allowUnseededRandomness);
        }

        private static CustomPassSet Load(
            IReadOnlyList<CustomPassSource> sources,
            IReadOnlyList<CustomPassSourceInfo> sourceInfos,
            bool allowUnseededRandomness)
        {

            var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
            var trees = sources
                .Select(source => CSharpSyntaxTree.ParseText(
                    SourceText.From(source.Text, Encoding.UTF8),
                    parseOptions,
                    source.Path))
                .ToList();

            // The assembly name follows the content so equal sources give an equal assembly.
            var contentId = Sha256Hex(string.Join("\n", sourceInfos.Select(info => info.Sha256)))[..16];
            var compilation = CSharpCompilation.Create(
                "RoX.CustomPasses." + contentId,
                trees,
                References.Value,
                new CSharpCompilationOptions(
                    OutputKind.DynamicallyLinkedLibrary,
                    optimizationLevel: OptimizationLevel.Release,
                    nullableContextOptions: NullableContextOptions.Enable,
                    deterministic: true));

            var diagnostics = compilation.GetDiagnostics();
            var errors = diagnostics
                .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                .Select(diagnostic => PassDiagnostic.FromRoslyn(diagnostic, PassDiagnosticStages.Load))
                .ToList();
            if (errors.Count > 0)
                throw new CustomPassLoadException("Custom pass sources did not compile.", errors);

            var warnings = diagnostics
                .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Warning)
                .Select(diagnostic => PassDiagnostic.FromRoslyn(diagnostic, PassDiagnosticStages.Load))
                .ToList();

            var unseeded = FindUnseededRandomness(compilation, allowUnseededRandomness);
            if (unseeded.Count > 0)
            {
                if (!allowUnseededRandomness)
                {
                    throw new CustomPassLoadException(
                        "Custom pass sources use randomness or clocks that --seed does not control. "
                        + "Draw from RoX.RNG so the same seed reproduces the same output.",
                        unseeded);
                }

                warnings.AddRange(unseeded);
            }

            using var peStream = new MemoryStream();
            using var pdbStream = new MemoryStream();
            var emitResult = compilation.Emit(
                peStream,
                pdbStream,
                options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));
            if (!emitResult.Success)
            {
                throw new CustomPassLoadException(
                    "Custom pass sources did not compile.",
                    emitResult.Diagnostics
                        .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                        .Select(diagnostic => PassDiagnostic.FromRoslyn(diagnostic, PassDiagnosticStages.Load))
                        .ToList());
            }

            peStream.Position = 0;
            pdbStream.Position = 0;

            // RoX and Roslyn are not resolved here, so they come from the default context
            // and the pass sees the same IObfuscationPass and Solution types as the host.
            var loadContext = new AssemblyLoadContext("RoX.CustomPasses." + contentId);
            var assembly = loadContext.LoadFromStream(peStream, pdbStream);

            var sourceOrder = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < sources.Count; i++)
                sourceOrder.TryAdd(sources[i].Path, i);

            var problems = new List<PassDiagnostic>();
            var loaded = new List<(int Order, LoadedCustomPass Pass)>();

            foreach (var type in assembly.GetTypes().OrderBy(candidate => candidate.FullName, StringComparer.Ordinal))
            {
                if (!type.IsClass || type.IsAbstract || !typeof(IObfuscationPass).IsAssignableFrom(type))
                    continue;

                var typeName = type.FullName ?? type.Name;
                var sourcePath = compilation.GetTypeByMetadataName(typeName)?
                    .Locations.FirstOrDefault(location => location.IsInSource)?
                    .SourceTree?.FilePath ?? sources[0].Path;

                if (!type.IsPublic && !type.IsNestedPublic)
                {
                    problems.Add(TypeProblem(sourcePath, $"pass type '{typeName}' must be public."));
                    continue;
                }

                if (type.GetConstructor(Type.EmptyTypes) == null)
                {
                    problems.Add(TypeProblem(sourcePath, $"pass type '{typeName}' needs a public parameterless constructor."));
                    continue;
                }

                IObfuscationPass pass;
                try
                {
                    pass = (IObfuscationPass)Activator.CreateInstance(type)!;
                }
                catch (Exception ex)
                {
                    var inner = ex.InnerException ?? ex;
                    problems.Add(TypeProblem(
                        sourcePath,
                        $"constructing pass type '{typeName}' threw {inner.GetType().Name}: {inner.Message}"));
                    continue;
                }

                loaded.Add((
                    sourceOrder.TryGetValue(sourcePath, out var order) ? order : int.MaxValue,
                    new LoadedCustomPass(pass, typeName, sourcePath)));
            }

            if (problems.Count > 0)
                throw new CustomPassLoadException("Custom pass types could not be loaded.", problems);

            if (loaded.Count == 0)
            {
                throw new CustomPassLoadException(PassDiagnostic.Error(
                    PassDiagnosticIds.NoPassType,
                    PassDiagnosticStages.Load,
                    "No custom pass was found in "
                    + string.Join(", ", sources.Select(source => source.Path))
                    + ". Declare a public, non-abstract class that implements "
                    + "RoX.IObfuscationPass and has a public parameterless constructor."));
            }

            var passes = loaded
                .OrderBy(entry => entry.Order)
                .ThenBy(entry => entry.Pass.TypeName, StringComparer.Ordinal)
                .Select(entry => entry.Pass)
                .ToList();

            return new CustomPassSet(passes, sourceInfos, warnings);
        }

        private static CustomPassLoadException SourceProblem(string message, string path)
            => new(PassDiagnostic.Error(PassDiagnosticIds.SourceNotFound, PassDiagnosticStages.Load, message) with { File = path });

        private static PassDiagnostic TypeProblem(string sourcePath, string message)
            => PassDiagnostic.Error(PassDiagnosticIds.UnusablePassType, PassDiagnosticStages.Load, message) with { File = sourcePath };

        private static List<PassDiagnostic> FindUnseededRandomness(CSharpCompilation compilation, bool allowed)
        {
            var findings = new List<PassDiagnostic>();
            var reportedLines = new HashSet<(string Path, int Line)>();

            foreach (var tree in compilation.SyntaxTrees)
            {
                var model = compilation.GetSemanticModel(tree);
                foreach (var node in tree.GetRoot().DescendantNodes())
                {
                    if (node is not (SimpleNameSyntax or BaseObjectCreationExpressionSyntax))
                        continue;

                    var symbol = model.GetSymbolInfo(node).Symbol;
                    var offender = DescribeUnseededSymbol(symbol);
                    if (offender == null)
                        continue;

                    var position = node.GetLocation().GetLineSpan();
                    var line = position.StartLinePosition.Line + 1;
                    if (!reportedLines.Add((tree.FilePath, line)))
                        continue;

                    findings.Add(new PassDiagnostic(
                        UnseededRandomnessId,
                        allowed ? PassDiagnosticSeverity.Warning : PassDiagnosticSeverity.Error,
                        PassDiagnosticStages.Load,
                        $"'{offender}' is not controlled by --seed; use RoX.RNG instead.")
                    {
                        File = tree.FilePath,
                        Line = line,
                        Column = position.StartLinePosition.Character + 1,
                    });
                }
            }

            return findings;
        }

        private static string? DescribeUnseededSymbol(ISymbol? symbol)
        {
            if (symbol == null)
                return null;

            var type = symbol as INamedTypeSymbol ?? symbol.ContainingType;
            if (type == null)
                return null;

            var typeName = type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
            if (UnseededTypes.Contains(typeName))
                return typeName;

            if (symbol is INamedTypeSymbol)
                return null;

            var memberName = typeName + "." + symbol.Name;
            return UnseededMembers.Contains(memberName) ? memberName : null;
        }

        private static IReadOnlyList<MetadataReference> CreateReferences()
        {
            var paths = new List<string>();
            if (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is string trustedAssemblies)
            {
                paths.AddRange(trustedAssemblies.Split(
                    Path.PathSeparator,
                    StringSplitOptions.RemoveEmptyEntries));
            }

            var hostPath = typeof(IObfuscationPass).Assembly.Location;
            if (!string.IsNullOrEmpty(hostPath))
                paths.Add(hostPath);

            var references = paths
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(File.Exists)
                .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
                .ToList();

            if (references.Count == 0 || string.IsNullOrEmpty(hostPath))
            {
                throw new CustomPassLoadException(PassDiagnostic.Error(
                    PassDiagnosticIds.Failed,
                    PassDiagnosticStages.Load,
                    "Custom passes need RoX and its dependencies as files on disk to compile against. "
                    + "Single-file and trimmed builds of RoX cannot load custom passes."));
            }

            return references;
        }

        private static string Sha256Hex(string text)
            => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }
}
