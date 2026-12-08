using RoX.CustomPasses;
using System;
using System.Collections.Generic;
using System.CommandLine;
using System.IO;
using System.Linq;

namespace RoX.PassTesting
{
    /// <summary>
    /// <c>RoX test-pass &lt;fixture-dir&gt;</c>: runs passes on a copy of a fixture with a fixed
    /// seed and checks that the output builds, is identical across two runs, and (with
    /// <c>--run</c>) behaves like the original.
    /// </summary>
    internal static class TestPassCommand
    {
        // Options the kit sets itself on the transform runs.
        private static readonly HashSet<string> ReservedOptions = new(StringComparer.OrdinalIgnoreCase)
        {
            "--enable", "--disable", "--seed", "--diagnostics-format", "--pass-file", "--pass-dir",
            "--pass-option", "--allow-unseeded-custom-passes", "--plan", "--dry-run", "--list-passes",
            "--force", "--help", "-h", "-?", "/?", "/h", "--version",
        };

        public static Command Create(Argument<string> rootSourceArgument, Argument<string> rootDestinationArgument)
        {
            var fixtureArg = new Argument<string>("fixture-dir")
            {
                Description = "Directory with a .sln or .slnx to test the passes on. It is copied; the original is never changed",
            };
            var extraArgs = new Argument<string[]>("rox-options")
            {
                Description = "Further options for the transform runs, after --, e.g. -- --suppress-warnings --target T:Demo.Program",
                Arity = ArgumentArity.ZeroOrMore,
            };

            var passFileOpt = new Option<string[]>("--pass-file") { Description = "C# source file declaring custom passes (repeatable)" };
            var passDirOpt = new Option<string[]>("--pass-dir")
            {
                Description = "Directory of C# custom pass sources, searched recursively (repeatable)",
            };
            var passOptionOpt = new Option<string[]>("--pass-option")
            {
                Description = "Setting for a custom pass, as <pass>:<key>=<value> (repeatable)",
            };
            var allowUnseededOpt = new Option<bool>("--allow-unseeded-custom-passes")
            {
                Description = "Report ROXPASS001 as a warning instead of an error",
            };
            var passOpt = new Option<string[]>("--pass")
            {
                Description = "Pass to run, by CLI name; repeatable or comma-separated. Default: every loaded custom pass. "
                    + "Built-in passes run with their default options",
                AllowMultipleArgumentsPerToken = true,
            };
            var seedOpt = new Option<int>("--seed") { Description = "Seed for every transform run", DefaultValueFactory = _ => 1337 };
            var runsOpt = new Option<int>("--runs")
            {
                Description = "Separate transform runs to compare (at least 2). Nondeterminism that varies per process, such as "
                    + "string hash codes, can match by chance; more runs make that less likely",
                DefaultValueFactory = _ => 2,
            };
            var runOpt = new Option<string?>("--run")
            {
                Description = "Command run from the root of the fixture copy before and after the passes, e.g. "
                    + "\"dotnet run --project App -c Release --no-build\". Its exit code and stdout are compared",
            };
            var compareOpt = new Option<string>("--compare")
            {
                Description = "What --run compares: stdout (exit code and stdout) or exit (exit code only, for test runners that print timings)",
                DefaultValueFactory = _ => "stdout",
            };
            compareOpt.AcceptOnlyFromAmong("stdout", "exit");
            var timeoutOpt = new Option<int>("--run-timeout")
            {
                Description = "Seconds each restore, transform, build or --run command may take",
                DefaultValueFactory = _ => 300,
            };
            var workDirOpt = new Option<string?>("--work-dir")
            {
                Description = "Where to keep the copies and logs. Must not exist or be empty. Default: a new temporary directory",
            };
            var keepOpt = new Option<bool>("--keep") { Description = "Keep the temporary work directory even when every check passes" };

            var command = new Command(
                "test-pass",
                "Run passes on a copy of a fixture with a fixed seed and check that the output builds, that two runs "
                + "give identical output, and (with --run) that it behaves like the original")
            {
                Arguments = { fixtureArg, extraArgs },
                Options =
                {
                    passFileOpt, passDirOpt, passOptionOpt, allowUnseededOpt, passOpt, seedOpt, runsOpt,
                    runOpt, compareOpt, timeoutOpt, workDirOpt, keepOpt,
                },
            };

            command.SetAction(async (parse, cancellationToken) =>
            {
                if (parse.GetValue(rootSourceArgument) != null || parse.GetValue(rootDestinationArgument) != null)
                {
                    return Program.Fail("test-pass does not take <source-dir> or <dest-dir>. "
                        + "Use: RoX test-pass <fixture-dir> [options]. A directory named test-pass needs a path, such as .\\test-pass.");
                }

                // Options of the main command written before test-pass would bind to it and be
                // ignored; pass them after -- instead.
                var rootOptions = parse.RootCommandResult.Children
                    .OfType<System.CommandLine.Parsing.OptionResult>()
                    .Where(result => !result.Implicit && result.Option.Name != "--diagnostics-format")
                    .Select(result => result.IdentifierToken?.Value ?? result.Option.Name)
                    .ToList();
                if (rootOptions.Count > 0)
                {
                    return Program.Fail($"{string.Join(", ", rootOptions)} before test-pass would be ignored. "
                        + "After test-pass, use its own --pass (instead of --enable), --seed, --pass-file, --pass-dir, "
                        + "--pass-option and --allow-unseeded-custom-passes; put other options for the transform after --, "
                        + "as in: RoX test-pass <fixture-dir> --seed 5 -- --target ... "
                        + "(--disable, --force, --plan, --dry-run and --list-passes cannot be used with test-pass).");
                }

                var fixturePath = parse.GetRequiredValue(fixtureArg);
                string fixture;
                try
                {
                    fixture = Path.GetFullPath(fixturePath);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    return Program.Fail($"Invalid fixture path: {ex.Message}");
                }

                if (!Directory.Exists(fixture))
                {
                    return Program.Fail($"Fixture directory not found: {fixture}", PassDiagnosticIds.FixtureFailed, PassDiagnosticStages.Fixture);
                }

                var passFiles = (parse.GetValue(passFileOpt) ?? Array.Empty<string>()).Select(Path.GetFullPath).ToList();
                var passDirs = (parse.GetValue(passDirOpt) ?? Array.Empty<string>()).Select(Path.GetFullPath).ToList();
                var passOptions = parse.GetValue(passOptionOpt) ?? Array.Empty<string>();
                var allowUnseeded = parse.GetValue(allowUnseededOpt);

                // Load here as well, so load problems are reported once and before any copying.
                CustomPassSet customPasses;
                IReadOnlyList<IObfuscationPass> registry;
                try
                {
                    customPasses = CustomPassLoader.LoadFromFiles(passFiles, passDirs, allowUnseeded);
                    registry = ObfuscationPipeline.CreateRegistry(customPasses.Passes.Select(loaded => loaded.Pass).ToList());
                    Program.ParseCustomPassSettings(passOptions, customPasses);
                }
                catch (Exception ex) when (ex is CustomPassLoadException
                    or ArgumentException
                    or IOException
                    or UnauthorizedAccessException
                    or NotSupportedException)
                {
                    return Program.FailLoad(ex);
                }

                RunReport.Current?.SetCustomPasses(customPasses);
                foreach (var warning in customPasses.Warnings)
                    Console.Error.WriteLine($"[!] {warning}");

                var inFixture = customPasses.Sources.FirstOrDefault(source => Program.IsInside(source.Path, fixture));
                if (inFixture != null)
                {
                    return Program.Fail(
                        $"Custom pass file '{inFixture.Path}' is inside the fixture directory. Keep pass files outside it.",
                        PassDiagnosticIds.PassFileInSource,
                        PassDiagnosticStages.Load,
                        file: inFixture.Path);
                }

                var requested = (parse.GetValue(passOpt) ?? Array.Empty<string>())
                    .SelectMany(value => value.Split(','))
                    .Select(value => value.Trim())
                    .Where(value => value.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (requested.Count == 0)
                    requested = customPasses.Passes.Select(loaded => loaded.Pass.CliName).ToList();
                if (requested.Count == 0)
                {
                    return Program.Fail("No pass to test. Load a custom pass with --pass-file/--pass-dir or name one with --pass.");
                }

                var known = registry.ToDictionary(pass => pass.CliName, StringComparer.OrdinalIgnoreCase);
                var unknown = requested.Where(name => !known.ContainsKey(name)).ToList();
                if (unknown.Count > 0)
                {
                    return Program.Fail($"Unknown pass name(s) for --pass: {string.Join(", ", unknown)}. "
                        + $"Known passes: {string.Join(", ", registry.Select(pass => pass.CliName))}.");
                }

                // Registry order, the order the main command runs them in.
                requested = registry.Select(pass => pass.CliName)
                    .Where(name => requested.Contains(name, StringComparer.OrdinalIgnoreCase))
                    .ToList();

                var extra = parse.GetValue(extraArgs) ?? Array.Empty<string>();
                var reserved = extra.Where(argument => ReservedOptions.Contains(argument.Split('=', ':')[0])).ToList();
                if (reserved.Count > 0)
                {
                    return Program.Fail($"test-pass sets {string.Join(", ", reserved.Distinct())} itself; "
                        + "use the test-pass options instead.");
                }

                var runs = parse.GetValue(runsOpt);
                if (runs < 2)
                {
                    return Program.Fail("--runs must be at least 2.");
                }

                var timeoutSeconds = parse.GetValue(timeoutOpt);
                if (timeoutSeconds < 1)
                {
                    return Program.Fail("--run-timeout must be at least 1 second.");
                }

                var workPath = parse.GetValue(workDirOpt);
                var temporary = string.IsNullOrWhiteSpace(workPath);
                string work;
                try
                {
                    work = temporary
                        ? Path.Combine(Path.GetTempPath(), "rox-test-pass-" + Guid.NewGuid().ToString("N")[..12])
                        : Path.GetFullPath(workPath!);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    return Program.Fail($"Invalid --work-dir: {ex.Message}");
                }

                if (Directory.Exists(work) && Directory.EnumerateFileSystemEntries(work).Any())
                {
                    return Program.Fail($"--work-dir {work} is not empty. Choose a new or empty directory.");
                }

                if (Program.IsInside(work, fixture) || Program.IsInside(fixture, work))
                {
                    return Program.Fail($"--work-dir {work} must not be the fixture directory, inside it, or contain it.");
                }

                var request = new PassTestRequest
                {
                    FixtureDirectory = fixture,
                    WorkDirectory = work,
                    DeleteWorkDirectoryOnSuccess = temporary && !parse.GetValue(keepOpt),
                    Passes = requested,
                    Seed = parse.GetValue(seedOpt),
                    Runs = runs,
                    PassFiles = passFiles,
                    PassDirectories = passDirs,
                    PassOptions = passOptions,
                    AllowUnseededCustomPasses = allowUnseeded,
                    ExtraArguments = extra,
                    RunCommand = string.IsNullOrWhiteSpace(parse.GetValue(runOpt)) ? null : parse.GetValue(runOpt),
                    Compare = parse.GetValue(compareOpt) == "exit" ? PassTestCompareMode.Exit : PassTestCompareMode.Stdout,
                    CommandTimeout = TimeSpan.FromSeconds(timeoutSeconds),
                };

                Console.WriteLine($"[+] Testing {string.Join(", ", requested)} on {fixture} with seed {request.Seed}");
                Console.WriteLine($"[+] Work directory: {work}");

                PassTestReport report;
                try
                {
                    report = await PassTestRunner.RunAsync(request, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    Program.Fail("Operation cancelled.", PassDiagnosticIds.Failed, PassDiagnosticStages.Run);
                    return 130;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                    or System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    return Program.Fail($"test-pass failed: {ex.GetType().Name}: {ex.Message}", PassDiagnosticIds.Failed, PassDiagnosticStages.Run);
                }

                if (RunReport.Current is { } runReport)
                {
                    runReport.Test = report;
                    runReport.AddRange(report.Diagnostics);
                }

                PrintSummary(report);
                return report.Ok ? 0 : 1;
            });

            return command;
        }

        private static void PrintSummary(PassTestReport report)
        {
            Console.WriteLine();
            void Line(string name, PassTestCheck check)
            {
                var mark = check.Status switch
                {
                    PassTestStatus.Passed => "[+]",
                    PassTestStatus.Failed => "[-]",
                    _ => "[ ]",
                };
                var extra = check.Reason != null ? $": {check.Reason}" : string.Empty;
                Console.WriteLine($"{mark} {name,-14} {check.Status}{extra}");
            }

            Line("restore", report.Checks.Restore);
            Line("transform", report.Checks.Transform);
            Line("deterministic", report.Checks.Deterministic);
            Line("baselineBuild", report.Checks.BaselineBuild);
            Line("baselineRun", report.Checks.BaselineRun);
            Line("outputBuild", report.Checks.OutputBuild);
            Line("behavior", report.Checks.Behavior);

            foreach (var diagnostic in report.Diagnostics.Where(diagnostic => diagnostic.IsError).DistinctBy(diagnostic => diagnostic.ToDisplayString()).Take(30))
                Console.Error.WriteLine($"[-] {diagnostic.ToDisplayString()}");

            Console.WriteLine();
            Console.WriteLine(report.Ok ? "[+] All checks passed." : "[-] Some checks failed.");
            Console.WriteLine(report.WorkDirectoryKept
                ? $"[+] Kept {report.WorkDirectory} (logs in its logs folder)."
                : "[+] Removed the work directory.");
        }
    }
}
