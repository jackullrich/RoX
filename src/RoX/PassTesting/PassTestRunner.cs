using RoX.CustomPasses;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace RoX.PassTesting
{
    public enum PassTestCompareMode
    {
        /// <summary>Exit code and stdout must match.</summary>
        Stdout,

        /// <summary>Only the exit code must match (test runners that print timings).</summary>
        Exit,
    }

    /// <summary>What <c>RoX test-pass</c> runs.</summary>
    public sealed record PassTestRequest
    {
        public required string FixtureDirectory { get; init; }
        public required string WorkDirectory { get; init; }

        /// <summary>Delete <see cref="WorkDirectory"/> when every check passed.</summary>
        public bool DeleteWorkDirectoryOnSuccess { get; init; }

        /// <summary>CLI names of the passes to run (they become <c>--enable</c>).</summary>
        public required IReadOnlyList<string> Passes { get; init; }

        public int Seed { get; init; } = 1337;

        /// <summary>
        /// How many separate transform runs are compared (at least 2). Each run is a new
        /// process, so more runs catch more of the nondeterminism that varies per process.
        /// </summary>
        public int Runs { get; init; } = 2;

        public IReadOnlyList<string> PassFiles { get; init; } = Array.Empty<string>();
        public IReadOnlyList<string> PassDirectories { get; init; } = Array.Empty<string>();
        public IReadOnlyList<string> PassOptions { get; init; } = Array.Empty<string>();
        public bool AllowUnseededCustomPasses { get; init; }

        /// <summary>More options for the main command, such as <c>--target</c> or <c>--suppress-warnings</c>.</summary>
        public IReadOnlyList<string> ExtraArguments { get; init; } = Array.Empty<string>();

        /// <summary>A command run before and after, from the root of the copy; null skips the behaviour check.</summary>
        public string? RunCommand { get; init; }

        public PassTestCompareMode Compare { get; init; } = PassTestCompareMode.Stdout;
        public TimeSpan CommandTimeout { get; init; } = TimeSpan.FromMinutes(5);
    }

    public static class PassTestStatus
    {
        public const string Passed = "passed";
        public const string Failed = "failed";
        public const string Skipped = "skipped";
    }

    /// <summary>One step of <c>test-pass</c>.</summary>
    public sealed record PassTestCheck
    {
        public string Status { get; init; } = PassTestStatus.Skipped;

        /// <summary>Why it failed or was skipped.</summary>
        public string? Reason { get; init; }

        /// <summary>Full output of the step's command, when it ran one.</summary>
        public string? Log { get; init; }

        /// <summary><c>transform</c>: files the passes changed, added or removed relative to the input.</summary>
        public int? ChangedFiles { get; init; }

        /// <summary><c>deterministic</c>: files that differ between the two runs.</summary>
        public IReadOnlyList<TreeDifference>? Differences { get; init; }

        /// <summary><c>baselineRun</c> / <c>behavior</c>: the command's result.</summary>
        public CommandResult? Original { get; init; }

        /// <summary><c>behavior</c>: the command's result on the output.</summary>
        public CommandResult? Output { get; init; }

        internal static PassTestCheck Pass(string? log = null) => new() { Status = PassTestStatus.Passed, Log = log };

        internal static PassTestCheck Fail(string reason, string? log = null) => new() { Status = PassTestStatus.Failed, Reason = reason, Log = log };

        internal static PassTestCheck Skip(string reason) => new() { Status = PassTestStatus.Skipped, Reason = reason };
    }

    /// <param name="StdoutFile">Where the full stdout was saved.</param>
    public sealed record CommandResult(int ExitCode, bool TimedOut, string StdoutFile);

    /// <summary>The checks, in the order they run.</summary>
    public sealed record PassTestChecks
    {
        public PassTestCheck Restore { get; set; } = PassTestCheck.Skip("not run");
        public PassTestCheck Transform { get; set; } = PassTestCheck.Skip("not run");
        public PassTestCheck Deterministic { get; set; } = PassTestCheck.Skip("not run");
        public PassTestCheck BaselineBuild { get; set; } = PassTestCheck.Skip("not run");
        public PassTestCheck BaselineRun { get; set; } = PassTestCheck.Skip("no --run command");
        public PassTestCheck OutputBuild { get; set; } = PassTestCheck.Skip("not run");
        public PassTestCheck Behavior { get; set; } = PassTestCheck.Skip("no --run command");

        internal IEnumerable<PassTestCheck> All()
            => new[] { Restore, Transform, Deterministic, BaselineBuild, BaselineRun, OutputBuild, Behavior };
    }

    /// <summary>The <c>test</c> object of the JSON report.</summary>
    public sealed record PassTestReport
    {
        public required int Seed { get; init; }
        public required int Runs { get; init; }
        public required IReadOnlyList<string> Passes { get; init; }
        public string? RunCommand { get; init; }
        public required string WorkDirectory { get; init; }

        /// <summary>The transformed tree that was built and run, when it was kept.</summary>
        public string? OutputDirectory { get; set; }

        public bool WorkDirectoryKept { get; set; }
        public PassTestChecks Checks { get; } = new();

        [System.Text.Json.Serialization.JsonIgnore]
        public List<PassDiagnostic> Diagnostics { get; } = new();

        public bool Ok => Checks.All().All(check => check.Status != PassTestStatus.Failed)
            && Checks.Transform.Status == PassTestStatus.Passed
            && !Diagnostics.Any(diagnostic => diagnostic.IsError);
    }

    /// <summary>
    /// The disk-based half of the test kit. Each transform is a separate run of the main
    /// command (the same executable and arguments a user would run), so the comparison of
    /// two runs also covers state that only differs between processes, such as string hash
    /// codes and the global RNG.
    /// </summary>
    internal static class PassTestRunner
    {
        public static async Task<PassTestReport> RunAsync(PassTestRequest request, CancellationToken cancellationToken)
        {
            var report = new PassTestReport
            {
                Seed = request.Seed,
                Runs = request.Runs,
                Passes = request.Passes,
                RunCommand = request.RunCommand,
                WorkDirectory = request.WorkDirectory,
            };

            var work = request.WorkDirectory;
            var input = Path.Combine(work, "input");
            var output = Path.Combine(work, "out");
            var firstOutput = Path.Combine(work, "out.1");
            var scratch = Path.Combine(work, "run");
            var logs = Path.Combine(work, "logs");

            try
            {
                Directory.CreateDirectory(work);
                Directory.CreateDirectory(logs);
                await RunChecksAsync(request, report, input, output, firstOutput, scratch, logs, cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A file problem in the work directory (a locked file, a full disk) is a failed
                // test, reported like any other, not a crash that loses the checks run so far.
                report.Diagnostics.Add(PassDiagnostic.Error(
                    PassDiagnosticIds.Failed, PassDiagnosticStages.Fixture,
                    "test-pass could not read or write its work directory: " + ex.Message) with { Detail = ex.ToString() });
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                // Usually a transform report without the expected shape.
                report.Diagnostics.Add(PassDiagnostic.Error(
                    PassDiagnosticIds.Failed, PassDiagnosticStages.Run,
                    "test-pass stopped: " + ex.Message) with { Detail = ex.ToString() });
            }
            finally
            {
                TryDelete(scratch);
            }

            if (report.OutputDirectory != null && !Directory.Exists(report.OutputDirectory))
                report.OutputDirectory = null;
            if (report.Ok && request.DeleteWorkDirectoryOnSuccess)
            {
                report.WorkDirectoryKept = !TryDelete(work);
                if (!report.WorkDirectoryKept)
                    report.OutputDirectory = null;
            }
            else
            {
                report.WorkDirectoryKept = true;
            }

            return report;
        }

        private static async Task RunChecksAsync(
            PassTestRequest request,
            PassTestReport report,
            string input,
            string output,
            string firstOutput,
            string scratch,
            string logs,
            CancellationToken cancellationToken)
        {
            var checks = report.Checks;
            if (request.RunCommand != null)
            {
                checks.BaselineRun = PassTestCheck.Skip("an earlier check failed");
                checks.Behavior = PassTestCheck.Skip("an earlier check failed");
            }

            // ── Restore ── Without restore, MSBuildWorkspace resolves no references, passes
            // skip unresolved code as they must, and every later check would pass vacuously.
            TreeComparer.CopyWithoutBuildOutput(request.FixtureDirectory, input);
            File.Delete(Path.Combine(input, Program.OutputMarkerFileName));
            var solutions = Program.FindSolutions(input);
            if (solutions.Length == 0)
            {
                checks.Restore = PassTestCheck.Fail("The fixture contains no .sln or .slnx file.");
                report.Diagnostics.Add(FixtureError("The fixture contains no .sln or .slnx file."));
                return;
            }

            var restoreLog = Path.Combine(logs, "restore.log");
            foreach (var solution in solutions)
            {
                var restored = await ProcessRunner.RunAsync(
                    ProcessRunner.DotnetPath,
                    new[] { "restore", solution, "-nologo", "-tl:off", "-nodeReuse:false" },
                    input,
                    request.CommandTimeout,
                    cancellationToken);
                AppendLog(restoreLog, "dotnet restore " + solution, restored);
                if (restored.ExitCode != 0 || restored.TimedOut)
                {
                    checks.Restore = PassTestCheck.Fail(DescribeExit("dotnet restore", restored), restoreLog);
                    report.Diagnostics.Add(FixtureError($"dotnet restore failed for {Relative(input, solution)}."));
                    report.Diagnostics.AddRange(BuildOutputParser.ParseErrors(restored.StandardOutput, PassDiagnosticStages.Fixture));
                    return;
                }
            }

            checks.Restore = PassTestCheck.Pass(restoreLog);

            // ── Transform twice, into the same path, with the same seed ──
            var firstLog = Path.Combine(logs, "transform-1.log");
            var first = await TransformAsync(request, report, input, output, firstLog, cancellationToken);
            report.OutputDirectory = output;
            if (first.Failure != null)
            {
                checks.Transform = PassTestCheck.Fail(first.Failure, firstLog);
                checks.Deterministic = PassTestCheck.Skip("the transform failed");
                return;
            }

            var changed = TreeComparer.Compare(input, output, new HashSet<string> { Program.OutputMarkerFileName });
            if (changed.Count == 0)
            {
                var reason = "The passes ran but changed no file, so nothing was tested. "
                    + "Make the fixture contain code the passes rewrite.";
                checks.Transform = PassTestCheck.Fail(reason, firstLog) with { ChangedFiles = 0 };
                report.Diagnostics.Add(PassDiagnostic.Error(PassDiagnosticIds.NoChange, PassDiagnosticStages.Run, reason));
                checks.Deterministic = PassTestCheck.Skip("nothing changed");
                return;
            }

            checks.Transform = PassTestCheck.Pass(firstLog) with { ChangedFiles = changed.Count };

            // The tree that is built and run: the last run's output when all runs agree, else
            // run 1's, which is the one that exists whatever a later run did.
            var built = output;
            MoveWithRetry(output, firstOutput);
            for (var run = 2; run <= request.Runs; run++)
            {
                var runLog = Path.Combine(logs, $"transform-{run}.log");
                TryDelete(output);
                var again = await TransformAsync(request, report, input, output, runLog, cancellationToken);
                if (again.Failure != null)
                {
                    checks.Deterministic = PassTestCheck.Fail($"Run {run} failed: " + again.Failure, runLog);
                    report.Diagnostics.Add(PassDiagnostic.Error(
                        PassDiagnosticIds.Nondeterministic,
                        PassDiagnosticStages.Deterministic,
                        $"The first run succeeded and run {run}, with the same seed, failed."));
                    built = firstOutput;
                    break;
                }

                var differences = TreeComparer.Compare(firstOutput, output);
                if (differences.Count == 0)
                {
                    checks.Deterministic = PassTestCheck.Pass(runLog);
                    if (run == request.Runs)
                        TryDelete(firstOutput);
                    continue;
                }

                built = firstOutput;

                checks.Deterministic = PassTestCheck.Fail(
                    $"{differences.Count} file(s) differ between run 1 and run {run} with seed {request.Seed}; "
                    + $"compare {firstOutput} with {output}.",
                    runLog) with { Differences = differences };
                foreach (var difference in differences.Take(50))
                {
                    report.Diagnostics.Add(PassDiagnostic.Error(
                        PassDiagnosticIds.Nondeterministic,
                        PassDiagnosticStages.Deterministic,
                        difference.Kind == "different"
                            ? $"Run 1 and run {run} with seed {request.Seed} wrote different text."
                            : $"Only one of run 1 and run {run} with seed {request.Seed} wrote this file ({difference.Kind}).")
                    with
                    {
                        File = Path.Combine(
                            difference.Kind == "onlyInFirst" ? firstOutput : output,
                            difference.Path.Replace('/', Path.DirectorySeparatorChar)),
                        Line = difference.Line,
                    });
                }

                break;
            }

            report.OutputDirectory = built;

            // ── Baseline: the untransformed fixture, built and run from the scratch path ──
            var baselineBuildLog = Path.Combine(logs, "baseline-build.log");
            var baselineBuild = await BuildAsync(input, scratch, solutions.Select(path => Relative(input, path)).ToList(),
                request.CommandTimeout, baselineBuildLog, cancellationToken);
            if (baselineBuild.Failure != null)
            {
                checks.BaselineBuild = PassTestCheck.Fail(baselineBuild.Failure, baselineBuildLog);
                report.Diagnostics.Add(FixtureError("The fixture does not build before any pass runs: " + baselineBuild.Failure));
                report.Diagnostics.AddRange(BuildOutputParser.ParseErrors(
                    baselineBuild.Output, PassDiagnosticStages.Fixture, path => MapPath(path, scratch, input)));
                return;
            }

            checks.BaselineBuild = PassTestCheck.Pass(baselineBuildLog);

            ProcessOutcome? baselineRun = null;
            CommandResult? baselineResult = null;
            if (request.RunCommand != null)
            {
                baselineRun = await ProcessRunner.RunShellAsync(request.RunCommand, scratch, request.CommandTimeout, cancellationToken);
                baselineResult = SaveRun(baselineRun, Path.Combine(logs, "baseline-run"));
                if (baselineRun.TimedOut)
                {
                    checks.BaselineRun = PassTestCheck.Fail("The command timed out on the original fixture.") with { Original = baselineResult };
                    report.Diagnostics.Add(PassDiagnostic.Error(
                        PassDiagnosticIds.TimedOut, PassDiagnosticStages.Fixture,
                        $"'{request.RunCommand}' did not finish within {request.CommandTimeout.TotalSeconds:0} s on the original fixture."));
                    return;
                }

                if (baselineRun.StreamsLeftOpen)
                {
                    var reason = StreamsLeftOpenReason(request.RunCommand, "the original fixture");
                    checks.BaselineRun = PassTestCheck.Fail(reason) with { Original = baselineResult };
                    report.Diagnostics.Add(PassDiagnostic.Error(PassDiagnosticIds.TimedOut, PassDiagnosticStages.Fixture, reason));
                    return;
                }

                checks.BaselineRun = PassTestCheck.Pass() with { Original = baselineResult };
            }

            TryDelete(scratch);

            // ── Output: the transformed tree, built and run from the same scratch path ──
            var outputBuildLog = Path.Combine(logs, "output-build.log");
            // The output's own solutions: --rename-files may have renamed them.
            var outputSolutions = Program.FindSolutions(built).Select(path => Relative(built, path)).ToList();
            if (outputSolutions.Count != solutions.Length)
            {
                var reason = $"The output has {outputSolutions.Count} solution file(s) and the input {solutions.Length}.";
                checks.OutputBuild = PassTestCheck.Fail(reason);
                report.Diagnostics.Add(PassDiagnostic.Error(PassDiagnosticIds.OutputBuildFailed, PassDiagnosticStages.OutputBuild, reason));
                return;
            }

            var outputBuild = await BuildAsync(built, scratch, outputSolutions,
                request.CommandTimeout, outputBuildLog, cancellationToken);
            if (outputBuild.Failure != null)
            {
                checks.OutputBuild = PassTestCheck.Fail(outputBuild.Failure, outputBuildLog);
                report.Diagnostics.Add(PassDiagnostic.Error(
                    PassDiagnosticIds.OutputBuildFailed, PassDiagnosticStages.OutputBuild,
                    "The transformed output does not build: " + outputBuild.Failure));
                report.Diagnostics.AddRange(BuildOutputParser.ParseErrors(
                    outputBuild.Output, PassDiagnosticStages.OutputBuild, path => MapPath(path, scratch, built)));
                if (request.RunCommand != null)
                    checks.Behavior = PassTestCheck.Skip("the output does not build");
                return;
            }

            checks.OutputBuild = PassTestCheck.Pass(outputBuildLog);

            if (request.RunCommand == null || baselineRun == null || baselineResult == null)
                return;

            var outputRun = await ProcessRunner.RunShellAsync(request.RunCommand, scratch, request.CommandTimeout, cancellationToken);
            var outputResult = SaveRun(outputRun, Path.Combine(logs, "output-run"));
            if (outputRun.TimedOut)
            {
                checks.Behavior = PassTestCheck.Fail("The command timed out on the output.") with { Original = baselineResult, Output = outputResult };
                report.Diagnostics.Add(PassDiagnostic.Error(
                    PassDiagnosticIds.TimedOut, PassDiagnosticStages.Behavior,
                    $"'{request.RunCommand}' did not finish within {request.CommandTimeout.TotalSeconds:0} s on the output."));
                return;
            }

            if (outputRun.StreamsLeftOpen)
            {
                var reason = StreamsLeftOpenReason(request.RunCommand, "the output");
                checks.Behavior = PassTestCheck.Fail(reason) with { Original = baselineResult, Output = outputResult };
                report.Diagnostics.Add(PassDiagnostic.Error(PassDiagnosticIds.TimedOut, PassDiagnosticStages.Behavior, reason));
                return;
            }

            var mismatch = DescribeMismatch(baselineRun, outputRun, request.Compare);
            if (mismatch == null)
            {
                checks.Behavior = PassTestCheck.Pass() with { Original = baselineResult, Output = outputResult };
                return;
            }

            checks.Behavior = PassTestCheck.Fail(mismatch) with { Original = baselineResult, Output = outputResult };
            report.Diagnostics.Add(PassDiagnostic.Error(PassDiagnosticIds.BehaviorChanged, PassDiagnosticStages.Behavior, mismatch)
                with { Detail = $"original stdout: {baselineResult.StdoutFile}\noutput stdout: {outputResult.StdoutFile}" });
        }

        // Without the whole stdout there is nothing to compare, so this is never a pass.
        private static string StreamsLeftOpenReason(string command, string tree)
            => $"'{command}' ended on {tree}, but a process it started kept its output open, so its output "
                + "could not be read in full. Make the command wait for the processes it starts.";

        internal static string? DescribeMismatch(ProcessOutcome original, ProcessOutcome output, PassTestCompareMode mode)
        {
            if (original.ExitCode != output.ExitCode)
                return $"Exit code changed from {original.ExitCode} to {output.ExitCode}.";

            if (mode == PassTestCompareMode.Exit)
                return null;

            var before = Normalize(original.StandardOutput).Split('\n');
            var after = Normalize(output.StandardOutput).Split('\n');
            var count = Math.Min(before.Length, after.Length);
            for (var i = 0; i < count; i++)
            {
                if (!string.Equals(before[i], after[i], StringComparison.Ordinal))
                    return $"stdout differs at line {i + 1}: expected \"{Clip(before[i])}\", got \"{Clip(after[i])}\".";
            }

            return before.Length == after.Length
                ? null
                : $"stdout has {before.Length} line(s) before and {after.Length} after.";
        }

        private sealed record TransformResult(string? Failure);

        private static async Task<TransformResult> TransformAsync(
            PassTestRequest request,
            PassTestReport report,
            string input,
            string output,
            string log,
            CancellationToken cancellationToken)
        {
            var (fileName, prefix) = SelfInvocation();
            var arguments = new List<string>(prefix) { input, output, "--seed", request.Seed.ToString(System.Globalization.CultureInfo.InvariantCulture) };
            arguments.Add("--enable");
            arguments.Add(string.Join(",", request.Passes));
            foreach (var file in request.PassFiles)
            {
                arguments.Add("--pass-file");
                arguments.Add(file);
            }

            foreach (var directory in request.PassDirectories)
            {
                arguments.Add("--pass-dir");
                arguments.Add(directory);
            }

            foreach (var option in request.PassOptions)
            {
                arguments.Add("--pass-option");
                arguments.Add(option);
            }

            if (request.AllowUnseededCustomPasses)
                arguments.Add("--allow-unseeded-custom-passes");
            arguments.AddRange(request.ExtraArguments);
            arguments.Add("--diagnostics-format");
            arguments.Add("json");

            // From the caller's directory, so relative paths among the extra options
            // (--rename-map-out, --rename-map-in) mean what they would on the main command.
            var outcome = await ProcessRunner.RunAsync(
                fileName, arguments, Environment.CurrentDirectory, request.CommandTimeout, cancellationToken);
            File.WriteAllText(log, "> " + string.Join(" ", arguments.Select(Quote)) + Environment.NewLine + outcome.StandardError);

            if (outcome.TimedOut)
            {
                report.Diagnostics.Add(PassDiagnostic.Error(
                    PassDiagnosticIds.TimedOut, PassDiagnosticStages.Run,
                    $"The transform did not finish within {request.CommandTimeout.TotalSeconds:0} s."));
                return new TransformResult("The transform timed out.");
            }

            JsonElement root;
            try
            {
                using var document = JsonDocument.Parse(outcome.StandardOutput);
                root = document.RootElement.Clone();
            }
            catch (JsonException)
            {
                report.Diagnostics.Add(PassDiagnostic.Error(
                    PassDiagnosticIds.Failed, PassDiagnosticStages.Run,
                    $"The transform exited with {outcome.ExitCode} and did not write a JSON report.") with { Detail = Tail(outcome.StandardError) });
                return new TransformResult($"The transform exited with {outcome.ExitCode}; see {log}.");
            }

            if (root.TryGetProperty("diagnostics", out var diagnostics))
            {
                foreach (var element in diagnostics.EnumerateArray())
                {
                    var diagnostic = element.Deserialize<PassDiagnostic>(RunReport.JsonOptions);
                    if (diagnostic != null)
                        report.Diagnostics.Add(diagnostic);
                }
            }

            if (outcome.ExitCode != 0)
                return new TransformResult($"The transform exited with {outcome.ExitCode}; see the diagnostics and {log}.");

            // Every requested pass must have run in every solution: the pipeline skips some
            // passes with only a log line (attribute modes, targets, rename safety).
            var skipped = new List<string>();
            var solutionCount = 0;
            if (root.TryGetProperty("solutions", out var solutions) && solutions.ValueKind == JsonValueKind.Array)
            {
                foreach (var solution in solutions.EnumerateArray())
                {
                    solutionCount++;
                    var ran = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var pass in solution.GetProperty("passes").EnumerateArray())
                    {
                        var name = pass.GetProperty("cliName").GetString() ?? "";
                        if (pass.GetProperty("status").GetString() == "ran")
                            ran.Add(name);
                        else if (request.Passes.Contains(name, StringComparer.OrdinalIgnoreCase))
                            skipped.Add($"{name} in {solution.GetProperty("path").GetString()}: "
                                + (pass.TryGetProperty("reason", out var reason) ? reason.GetString() : "skipped"));
                    }

                    foreach (var requested in request.Passes.Where(name => !ran.Contains(name)))
                    {
                        if (!skipped.Any(entry => entry.StartsWith(requested + " ", StringComparison.OrdinalIgnoreCase)))
                            skipped.Add($"{requested} in {solution.GetProperty("path").GetString()}: did not run");
                    }
                }
            }

            if (solutionCount == 0)
                skipped.Add("no solution was processed");

            if (skipped.Count > 0)
            {
                foreach (var entry in skipped)
                {
                    report.Diagnostics.Add(PassDiagnostic.Error(
                        PassDiagnosticIds.PassSkipped, PassDiagnosticStages.Run, "A requested pass did not run: " + entry));
                }

                return new TransformResult("A requested pass did not run: " + string.Join("; ", skipped));
            }

            return new TransformResult(null);
        }

        private sealed record BuildResult(string? Failure, string Output);

        private static async Task<BuildResult> BuildAsync(
            string tree,
            string scratch,
            IReadOnlyList<string> solutions,
            TimeSpan timeout,
            string log,
            CancellationToken cancellationToken)
        {
            // A leftover tree would mix the baseline into the output build.
            if (!TryDelete(scratch))
                throw new IOException($"Could not clear {scratch}; a file in it is in use (a process started by --run may still be running).");
            TreeComparer.CopyWithoutBuildOutput(tree, scratch);
            var combined = new System.Text.StringBuilder();
            foreach (var solution in solutions)
            {
                var outcome = await ProcessRunner.RunAsync(
                    ProcessRunner.DotnetPath,
                    new[]
                    {
                        "build", Path.Combine(scratch, solution), "-c", "Release", "-nologo", "-tl:off",
                        "-nodeReuse:false", "-p:UseSharedCompilation=false", "-clp:NoSummary",
                    },
                    scratch,
                    timeout,
                    cancellationToken);
                AppendLog(log, "dotnet build " + solution, outcome);
                combined.AppendLine(outcome.StandardOutput);
                if (outcome.ExitCode != 0 || outcome.TimedOut)
                    return new BuildResult($"{DescribeExit("dotnet build " + solution, outcome)}; see {log}.", combined.ToString());
            }

            return new BuildResult(null, combined.ToString());
        }

        /// <summary>How to start this RoX again: the apphost directly, or <c>dotnet RoX.dll</c>.</summary>
        internal static (string FileName, IReadOnlyList<string> Prefix) SelfInvocation()
        {
            var processPath = Environment.ProcessPath ?? throw new InvalidOperationException("The RoX executable path is unknown.");
            var name = Path.GetFileNameWithoutExtension(processPath);
            if (string.Equals(name, "dotnet", StringComparison.OrdinalIgnoreCase))
                return (processPath, new[] { typeof(Program).Assembly.Location });
            return (processPath, Array.Empty<string>());
        }

        private static CommandResult SaveRun(ProcessOutcome outcome, string basePath)
        {
            var stdoutFile = basePath + ".stdout.txt";
            File.WriteAllText(stdoutFile, outcome.StandardOutput);
            File.WriteAllText(basePath + ".stderr.txt", outcome.StandardError);
            return new CommandResult(outcome.ExitCode, outcome.TimedOut, stdoutFile);
        }

        private static void AppendLog(string log, string title, ProcessOutcome outcome)
        {
            File.AppendAllText(
                log,
                $"> {title}{Environment.NewLine}{outcome.StandardOutput}{outcome.StandardError}"
                + $"{Environment.NewLine}(exit {outcome.ExitCode}{(outcome.TimedOut ? ", timed out" : string.Empty)}){Environment.NewLine}");
        }

        private static string DescribeExit(string command, ProcessOutcome outcome)
            => outcome.TimedOut ? $"{command} timed out" : $"{command} exited with {outcome.ExitCode}";

        private static PassDiagnostic FixtureError(string message)
            => PassDiagnostic.Error(PassDiagnosticIds.FixtureFailed, PassDiagnosticStages.Fixture, message);

        private static string MapPath(string path, string from, string to)
        {
            var full = path;
            try
            {
                full = Path.GetFullPath(path);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return path;
            }

            var prefix = Path.GetFullPath(from).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(to, full[prefix.Length..])
                : path;
        }

        private static string Relative(string root, string path) => Path.GetRelativePath(root, path);

        private static string Normalize(string text) => text.Replace("\r\n", "\n");

        private static string Clip(string text) => text.Length <= 200 ? text : text[..200] + "...";

        private static string Tail(string text)
        {
            var lines = text.Split('\n');
            return string.Join('\n', lines.Skip(Math.Max(0, lines.Length - 40)));
        }

        private static string Quote(string argument)
            => argument.Length == 0 || argument.Any(char.IsWhiteSpace) ? "\"" + argument + "\"" : argument;

        // A virus scanner or indexer can hold a file of a tree that was just written.
        private static void MoveWithRetry(string from, string to)
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    Directory.Move(from, to);
                    return;
                }
                catch (Exception ex) when (attempt < 4 && ex is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(200 * (attempt + 1));
                }
            }
        }

        /// <returns>Whether the directory is gone.</returns>
        internal static bool TryDelete(string directory)
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                if (!Directory.Exists(directory))
                    return true;
                try
                {
                    Directory.Delete(directory, recursive: true);
                    return true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(200 * (attempt + 1));
                }
            }

            return !Directory.Exists(directory);
        }
    }
}
