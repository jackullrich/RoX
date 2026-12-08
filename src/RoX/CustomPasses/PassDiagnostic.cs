using Microsoft.CodeAnalysis;
using System;
using System.Collections;
using System.Globalization;
using System.Text.Json.Serialization;

namespace RoX.CustomPasses
{
    /// <summary>
    /// One problem found while loading, running or testing passes, in a form a program can
    /// read. <see cref="ToDisplayString"/> gives the familiar <c>path(line,col): error ID: message</c>
    /// line used by the human-readable output.
    /// </summary>
    public sealed record PassDiagnostic
    {
        public PassDiagnostic(string id, string severity, string stage, string message)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
            ArgumentException.ThrowIfNullOrWhiteSpace(severity);
            ArgumentException.ThrowIfNullOrWhiteSpace(stage);
            Id = id;
            Severity = severity;
            Stage = stage;
            Message = message ?? string.Empty;
        }

        /// <summary>A compiler id (<c>CS0029</c>, <c>MSB3021</c>, ...) or one of <see cref="PassDiagnosticIds"/>.</summary>
        public string Id { get; init; }

        /// <summary><c>error</c> or <c>warning</c>.</summary>
        public string Severity { get; init; }

        /// <summary>Where it happened; see <see cref="PassDiagnosticStages"/>.</summary>
        public string Stage { get; init; }

        public string Message { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? File { get; init; }

        /// <summary>1-based.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? Line { get; init; }

        /// <summary>1-based.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? Column { get; init; }

        /// <summary>CLI name of the pass involved, when known.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Pass { get; init; }

        /// <summary>More text, such as an exception's stack trace or a build's output tail.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Detail { get; init; }

        [JsonIgnore]
        public bool IsError => string.Equals(Severity, PassDiagnosticSeverity.Error, StringComparison.Ordinal);

        public static PassDiagnostic Error(string id, string stage, string message)
            => new(id, PassDiagnosticSeverity.Error, stage, message);

        public static PassDiagnostic Warning(string id, string stage, string message)
            => new(id, PassDiagnosticSeverity.Warning, stage, message);

        public static PassDiagnostic FromRoslyn(Diagnostic diagnostic, string stage)
        {
            ArgumentNullException.ThrowIfNull(diagnostic);
            var result = new PassDiagnostic(
                diagnostic.Id,
                diagnostic.Severity == DiagnosticSeverity.Error ? PassDiagnosticSeverity.Error : PassDiagnosticSeverity.Warning,
                stage,
                diagnostic.GetMessage(CultureInfo.InvariantCulture));

            if (!diagnostic.Location.IsInSource)
                return result;

            var span = diagnostic.Location.GetLineSpan();
            return result with
            {
                File = string.IsNullOrEmpty(span.Path) ? null : span.Path,
                Line = span.StartLinePosition.Line + 1,
                Column = span.StartLinePosition.Character + 1,
            };
        }

        /// <summary><c>path(line,col): severity ID: message</c>, dropping the parts that are unknown.</summary>
        public string ToDisplayString()
        {
            var location = File == null
                ? string.Empty
                : Line == null
                    ? File + ": "
                    : $"{File}({Line},{Column ?? 1}): ";
            return $"{location}{Severity} {Id}: {Message}";
        }

        public override string ToString() => ToDisplayString();

        internal const string ExceptionDataKey = "RoX.DiagnosticId";

        /// <summary>Tags an exception with a diagnostic id without changing its type.</summary>
        internal static TException Tag<TException>(TException exception, string id)
            where TException : Exception
        {
            exception.Data[ExceptionDataKey] = id;
            return exception;
        }

        internal static string? GetTag(Exception exception)
            => exception.Data is IDictionary data && data.Contains(ExceptionDataKey)
                ? data[ExceptionDataKey] as string
                : null;
    }

    public static class PassDiagnosticSeverity
    {
        public const string Error = "error";
        public const string Warning = "warning";
    }

    public static class PassDiagnosticStages
    {
        /// <summary>Command line usage.</summary>
        public const string Cli = "cli";

        /// <summary>Compiling and instantiating custom pass sources, checking names and settings.</summary>
        public const string Load = "load";

        /// <summary>Running the pipeline.</summary>
        public const string Run = "run";

        /// <summary><c>test-pass</c>: preparing, restoring or building the original fixture.</summary>
        public const string Fixture = "fixture";

        /// <summary><c>test-pass</c>: comparing two runs with the same seed.</summary>
        public const string Deterministic = "deterministic";

        /// <summary><c>test-pass</c>: building the transformed output.</summary>
        public const string OutputBuild = "outputBuild";

        /// <summary><c>test-pass</c>: comparing the <c>--run</c> command before and after.</summary>
        public const string Behavior = "behavior";
    }

    /// <summary>Ids of diagnostics RoX itself reports. Compiler and build ids pass through unchanged.</summary>
    public static class PassDiagnosticIds
    {
        /// <summary>Randomness or clock use that <c>--seed</c> does not control.</summary>
        public const string UnseededRandomness = "ROXPASS001";

        /// <summary>A pass file or directory is missing, empty or unreadable.</summary>
        public const string SourceNotFound = "ROXPASS002";

        /// <summary>No pass type was found in the sources.</summary>
        public const string NoPassType = "ROXPASS003";

        /// <summary>A pass type is not public, has no public parameterless constructor, or its constructor threw.</summary>
        public const string UnusablePassType = "ROXPASS004";

        /// <summary>A CLI name is invalid or reserved.</summary>
        public const string InvalidName = "ROXPASS005";

        /// <summary>A CLI name is already taken.</summary>
        public const string DuplicateName = "ROXPASS006";

        /// <summary>A pass declares an unknown phase.</summary>
        public const string UnknownPhase = "ROXPASS007";

        /// <summary>A <c>--pass-option</c> is malformed or names a pass that is not loaded.</summary>
        public const string InvalidPassOption = "ROXPASS008";

        /// <summary>A pass file is inside the directory being transformed.</summary>
        public const string PassFileInSource = "ROXPASS009";

        /// <summary>A pass threw while running.</summary>
        public const string PassThrew = "ROXPASS010";

        /// <summary>A pass added or moved a document to a place RoX would not write correctly.</summary>
        public const string BadDocumentPath = "ROXPASS011";

        /// <summary><c>test-pass</c>: the fixture could not be prepared, restored or built before any pass ran.</summary>
        public const string FixtureFailed = "ROXTEST001";

        /// <summary><c>test-pass</c>: the <c>--run</c> command behaved differently after the passes.</summary>
        public const string BehaviorChanged = "ROXTEST002";

        /// <summary><c>test-pass</c>: two runs with the same seed gave different output.</summary>
        public const string Nondeterministic = "ROXTEST003";

        /// <summary><c>test-pass</c>: a command did not finish in time.</summary>
        public const string TimedOut = "ROXTEST004";

        /// <summary><c>test-pass</c>: the passes changed no file, so nothing was tested.</summary>
        public const string NoChange = "ROXTEST005";

        /// <summary><c>test-pass</c>: a requested pass was skipped by the pipeline.</summary>
        public const string PassSkipped = "ROXTEST006";

        /// <summary><c>test-pass</c>: the transformed output did not build.</summary>
        public const string OutputBuildFailed = "ROXTEST007";

        /// <summary>Invalid command line usage.</summary>
        public const string InvalidUsage = "ROXCLI001";

        /// <summary>Any other failure.</summary>
        public const string Failed = "ROX0001";
    }
}
