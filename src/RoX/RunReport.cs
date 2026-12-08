using RoX.CustomPasses;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace RoX
{
    /// <summary>
    /// The single JSON document <c>--diagnostics-format json</c> writes to stdout when a
    /// command ends. Everything else the command prints goes to stderr in that mode.
    /// <see cref="Current"/> is null in the default text mode, so callers record into it
    /// with <c>RunReport.Current?.Add(...)</c>.
    /// </summary>
    internal sealed class RunReport
    {
        internal const int SchemaVersion = 1;

        private static readonly AsyncLocal<RunReport?> CurrentReport = new();

        internal static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            // Readable quotes and angle brackets; the document is read by programs, not embedded in HTML.
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        };

        private readonly List<PassDiagnostic> _diagnostics = new();
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);

        private RunReport(string command)
        {
            Command = command;
        }

        public static RunReport? Current => CurrentReport.Value;

        public string Command { get; }

        public List<SourceEntry> Sources { get; } = new();

        public List<CustomPassEntry> CustomPasses { get; } = new();

        /// <summary><c>--list-passes</c> and <c>--dry-run</c>.</summary>
        public List<PassEntry>? Passes { get; private set; }

        /// <summary>A completed or partial run: what each pass did in each solution.</summary>
        public List<SolutionEntry>? Solutions { get; private set; }

        /// <summary><c>--plan</c>.</summary>
        public object? Plan { get; set; }

        /// <summary><c>test-pass</c>.</summary>
        public object? Test { get; set; }

        public IReadOnlyList<PassDiagnostic> Diagnostics => _diagnostics;

        public static Scope Begin(string command)
        {
            var report = new RunReport(command);
            var previous = CurrentReport.Value;
            CurrentReport.Value = report;
            return new Scope(report, previous);
        }

        public void Add(PassDiagnostic diagnostic)
        {
            ArgumentNullException.ThrowIfNull(diagnostic);
            if (_seen.Add(diagnostic.ToDisplayString() + "\u0000" + diagnostic.Stage))
                _diagnostics.Add(diagnostic);
        }

        public void AddRange(IEnumerable<PassDiagnostic> diagnostics)
        {
            foreach (var diagnostic in diagnostics)
                Add(diagnostic);
        }

        public void SetCustomPasses(CustomPassSet set)
        {
            Sources.Clear();
            Sources.AddRange(set.Sources.Select(source => new SourceEntry(source.Path, source.Sha256)));
            CustomPasses.Clear();
            CustomPasses.AddRange(set.Passes.Select(loaded => new CustomPassEntry(
                loaded.Pass.CliName,
                loaded.TypeName,
                loaded.Pass.Phase,
                loaded.Pass.EnabledByDefault,
                loaded.SourcePath)));
            AddRange(set.WarningDiagnostics);
        }

        public void SetPasses(IEnumerable<PassEntry> passes) => Passes = passes.ToList();

        public void AddSolution(string path, IEnumerable<PassRunResult> results, ISet<string> customNames)
        {
            Solutions ??= new List<SolutionEntry>();
            Solutions.Add(new SolutionEntry(
                path,
                results.Select(result => new PassOutcome(
                    result.CliName,
                    result.Ran ? "ran" : "skipped",
                    result.SkipReason,
                    customNames.Contains(result.CliName))).ToList()));
        }

        public static PassEntry DescribePass(IObfuscationPass pass, bool custom, string? status, string? reason)
            => new(pass.CliName, pass.Name, pass.Phase, pass.EnabledByDefault, custom, status, reason);

        /// <summary>Records a failure from loading custom passes, registering them, or reading <c>--pass-option</c>.</summary>
        public static void AddLoadFailure(Exception exception)
        {
            var report = Current;
            if (report == null)
                return;

            if (exception is CustomPassLoadException load)
            {
                report.AddRange(load.Diagnostics);
                return;
            }

            var id = PassDiagnostic.GetTag(exception)
                ?? (exception is IOException or UnauthorizedAccessException
                    ? PassDiagnosticIds.SourceNotFound
                    : PassDiagnosticIds.InvalidUsage);
            report.Add(PassDiagnostic.Error(id, PassDiagnosticStages.Load, exception.Message));
        }

        /// <summary>
        /// A diagnostic for an exception that stopped a run. When a custom pass threw, the
        /// location is the first stack frame in one of its source files (the loader emits a
        /// PDB, so frames carry lines).
        /// </summary>
        public static PassDiagnostic DescribeRunFailure(Exception exception, string? failedPass, CustomPassSet? customPasses)
        {
            ArgumentNullException.ThrowIfNull(exception);
            var cause = Unwrap(exception);
            var id = PassDiagnostic.GetTag(cause)
                ?? PassDiagnostic.GetTag(exception)
                ?? (failedPass != null ? PassDiagnosticIds.PassThrew : PassDiagnosticIds.Failed);

            var message = failedPass != null
                ? $"Pass '{failedPass}' threw {cause.GetType().FullName}: {cause.Message}"
                : $"{cause.GetType().FullName}: {cause.Message}";

            var diagnostic = PassDiagnostic.Error(id, PassDiagnosticStages.Run, message) with
            {
                Pass = failedPass,
                Detail = cause.ToString(),
            };

            var sourcePaths = new HashSet<string>(
                customPasses?.Sources.Select(source => source.Path) ?? Enumerable.Empty<string>(),
                StringComparer.OrdinalIgnoreCase);
            if (sourcePaths.Count == 0)
                return diagnostic;

            foreach (var frame in new StackTrace(cause, fNeedFileInfo: true).GetFrames())
            {
                var file = frame.GetFileName();
                if (file == null || !sourcePaths.Contains(file))
                    continue;

                var line = frame.GetFileLineNumber();
                var column = frame.GetFileColumnNumber();
                return diagnostic with
                {
                    File = file,
                    Line = line > 0 ? line : null,
                    Column = line > 0 && column > 0 ? column : null,
                };
            }

            return diagnostic;
        }

        private static Exception Unwrap(Exception exception)
        {
            while (true)
            {
                switch (exception)
                {
                    case AggregateException { InnerExceptions.Count: 1 } aggregate:
                        exception = aggregate.InnerExceptions[0];
                        continue;
                    case TargetInvocationException { InnerException: { } inner }:
                        exception = inner;
                        continue;
                    default:
                        return exception;
                }
            }
        }

        /// <summary>
        /// The final document. <c>ok</c> always equals <c>exitCode == 0</c>, and a failure
        /// always carries at least one error diagnostic.
        /// </summary>
        public string ToJson(int exitCode, IEnumerable<string>? parseErrors = null)
        {
            foreach (var error in parseErrors ?? Enumerable.Empty<string>())
                Add(PassDiagnostic.Error(PassDiagnosticIds.InvalidUsage, PassDiagnosticStages.Cli, error));

            if (exitCode != 0 && !_diagnostics.Any(diagnostic => diagnostic.IsError))
            {
                Add(PassDiagnostic.Error(
                    PassDiagnosticIds.Failed,
                    PassDiagnosticStages.Cli,
                    $"The command failed with exit code {exitCode}; see stderr for details."));
            }

            var document = new Document(
                SchemaVersion,
                Command,
                exitCode == 0,
                exitCode,
                Sources,
                CustomPasses,
                Passes,
                Solutions,
                _diagnostics,
                Plan,
                Test);
            return JsonSerializer.Serialize(document, JsonOptions);
        }

        internal sealed record SourceEntry(string Path, string Sha256);

        internal sealed record CustomPassEntry(string CliName, string TypeName, PassPhase Phase, bool EnabledByDefault, string Source);

        internal sealed record PassEntry(
            string CliName,
            string Name,
            PassPhase Phase,
            bool EnabledByDefault,
            bool Custom,
            string? Status,
            string? Reason);

        internal sealed record PassOutcome(string CliName, string Status, string? Reason, bool Custom);

        internal sealed record SolutionEntry(string Path, IReadOnlyList<PassOutcome> Passes);

        private sealed record Document(
            int Version,
            string Command,
            bool Ok,
            int ExitCode,
            IReadOnlyList<SourceEntry> Sources,
            IReadOnlyList<CustomPassEntry> CustomPasses,
            IReadOnlyList<PassEntry>? Passes,
            IReadOnlyList<SolutionEntry>? Solutions,
            IReadOnlyList<PassDiagnostic> Diagnostics,
            object? Plan,
            object? Test);

        internal sealed class Scope : IDisposable
        {
            private readonly RunReport? _previous;

            internal Scope(RunReport report, RunReport? previous)
            {
                Report = report;
                _previous = previous;
            }

            public RunReport Report { get; }

            public void Dispose() => CurrentReport.Value = _previous;
        }
    }
}
