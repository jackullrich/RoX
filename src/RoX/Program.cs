using Microsoft.Build.Locator;
using System;
using System.Collections.Generic;
using System.CommandLine;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using RoX.RoXRenamer;

namespace RoX
{
    class Program
    {
        internal static void CopyDirectory(string sourceDir, string destinationDir)
        {
            var dir = new DirectoryInfo(sourceDir);

            if (!dir.Exists)
                throw new DirectoryNotFoundException($"Source directory not found: {dir.FullName}");

            Directory.CreateDirectory(destinationDir);

            foreach (FileInfo file in dir.GetFiles())
            {
                string targetFilePath = Path.Combine(destinationDir, file.Name);

                // Open with FileShare.ReadWrite so we can copy files that are
                // held open by other processes (editors, build tools, etc.)
                using (var sourceStream = new FileStream(
                    file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var destStream = new FileStream(
                    targetFilePath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    sourceStream.CopyTo(destStream);
                }
            }

            foreach (DirectoryInfo subDir in dir.GetDirectories())
            {
                string newDestinationDir = Path.Combine(destinationDir, subDir.Name);
                CopyDirectory(subDir.FullName, newDestinationDir);
            }
        }

        static async Task<int> Main(string[] args)
        {
            // ── Arguments ──
            var sourceArg = new Argument<string>("source-dir")
            {
                Description = "Source directory to obfuscate",
                Arity = ArgumentArity.ZeroOrOne,
            };
            var destArg = new Argument<string>("dest-dir")
            {
                Description = "Destination directory for obfuscated output",
                Arity = ArgumentArity.ZeroOrOne,
            };

            // ── Pass control ──
            var enableOpt = new Option<string[]>("--enable")
            {
                Description = "Comma-separated passes to enable (overrides defaults)",
                AllowMultipleArgumentsPerToken = true,
            };
            var disableOpt = new Option<string[]>("--disable")
            {
                Description = "Comma-separated passes to disable",
                AllowMultipleArgumentsPerToken = true,
            };
            var listPassesOpt = new Option<bool>("--list-passes") { Description = "List all available passes and exit" };
            var dryRunOpt = new Option<bool>("--dry-run") { Description = "Show which passes would run without executing" };
            var planOpt = new Option<bool>("--plan")
            {
                Description = "Load <source-dir> read-only, resolve --target selectors and print the run plan as JSON to stdout "
                    + "(logs go to stderr). Nothing is written; exits 1 if a target matches nothing",
            };
            var forceOpt = new Option<bool>("--force")
            {
                Description = "Allow replacing a non-empty <dest-dir> that RoX did not create",
            };
            var formatOutputOpt = new Option<bool>("--format-output") { Description = "Format rewritten documents before saving (slower)" };
            var suppressWarningsOpt = new Option<bool>("--suppress-warnings", "--suppress-nullable")
            {
                Description = "Suppress obfuscation-induced compiler warnings (nullable, unused/unreachable code, unassigned interop fields) so warnings-as-errors projects still build",
            };
            var seedOpt = new Option<int?>("--seed")
            {
                Description = "Seed all randomness for a reproducible obfuscation run (e.g. to reproduce a CI failure)",
            };
            var renameFilesOpt = new Option<bool>("--rename-files")
            {
                Description = "Give C# source, .csproj and .sln/.slnx files random names and rewrite the references to them",
            };
            var renameFilesMapOutOpt = new Option<string?>("--rename-files-map-out")
            {
                Description = "Write the --rename-files old-to-new file name map as JSON to this path",
            };

            // ── Custom passes ── (one value per flag; repeat the flag for more)
            var passFileOpt = new Option<string[]>("--pass-file")
            {
                Description = "C# source file declaring custom passes, compiled against RoX at startup (repeatable)",
            };
            var passDirOpt = new Option<string[]>("--pass-dir")
            {
                Description = "Directory of C# source files declaring custom passes, searched recursively (repeatable)",
            };
            var passOptionOpt = new Option<string[]>("--pass-option")
            {
                Description = "Setting for a custom pass, as <pass>:<key>=<value> (repeatable)",
            };
            var allowUnseededPassesOpt = new Option<bool>("--allow-unseeded-custom-passes")
            {
                Description = "Report randomness or clock use in custom passes that --seed does not control as a warning instead of an error",
            };

            // ── Strict targeting ──
            var targetOpt = new Option<string[]>("--target")
            {
                Description = "Obfuscate only this target (repeatable): '*', a documentation ID such as T:Demo.Program or "
                    + "M:Demo.Program.Run(System.Int32) (globs allowed), file:<glob> or project:<glob>. "
                    + "Prefix with <pass>= to scope a single pass, e.g. vm=M:Demo.Crypto.Derive(System.Byte[]). "
                    + "Passes no target applies to are skipped",
            };

            // ── Symbol filtering ──
            var includeNsOpt = new Option<string[]>("--include-ns")
            {
                Description = "Namespace include globs",
                AllowMultipleArgumentsPerToken = true,
            };
            var excludeNsOpt = new Option<string[]>("--exclude-ns")
            {
                Description = "Namespace exclude globs",
                AllowMultipleArgumentsPerToken = true,
            };
            var includeTypeOpt = new Option<string[]>("--include-type")
            {
                Description = "Type include globs",
                AllowMultipleArgumentsPerToken = true,
            };
            var excludeTypeOpt = new Option<string[]>("--exclude-type")
            {
                Description = "Type exclude globs",
                AllowMultipleArgumentsPerToken = true,
            };
            var includeMethodOpt = new Option<string[]>("--include-method")
            {
                Description = "Method include globs",
                AllowMultipleArgumentsPerToken = true,
            };
            var excludeMethodOpt = new Option<string[]>("--exclude-method")
            {
                Description = "Method exclude globs",
                AllowMultipleArgumentsPerToken = true,
            };
            var includeFieldOpt = new Option<string[]>("--include-field")
            {
                Description = "Field include globs",
                AllowMultipleArgumentsPerToken = true,
            };
            var excludeFieldOpt = new Option<string[]>("--exclude-field")
            {
                Description = "Field exclude globs",
                AllowMultipleArgumentsPerToken = true,
            };
            var attributeModeOpt = new Option<string>("--attribute-mode")
            {
                Description = "System.Reflection.ObfuscationAttribute handling: ignore, honor, require",
                DefaultValueFactory = _ => "ignore",
            };

            // ── Per-pass options ──
            var delegateProxyProbOpt = new Option<int>("--delegate-proxy-probability")
            {
                Description = "Delegate proxy probability (0-100)",
                DefaultValueFactory = _ => 50,
            };
            var delegateProxyProfileOpt = new Option<string>("--delegate-proxy-profile")
            {
                Description = "Delegate proxy profile: direct, table, mixed",
                DefaultValueFactory = _ => "direct",
            };
            var opaquePredProbOpt = new Option<int>("--opaque-pred-probability")
            {
                Description = "Opaque predicate wrap probability (0-100)",
                DefaultValueFactory = _ => 65,
            };
            var controlFlowSuppressOpt = new Option<bool>("--control-flow-suppress-warnings")
            {
                Description = "Suppress CS0162 warnings in control flow pass",
                DefaultValueFactory = _ => true,
            };
            var controlFlowBasicBlocksOpt = new Option<bool>("--control-flow-basic-blocks")
            {
                Description = "Lower eligible conditionals and loops into explicit basic blocks (opt-in)",
            };
            var controlFlowMaxBlocksOpt = new Option<int>("--control-flow-max-blocks")
            {
                Description = "Maximum graph blocks per method in basic-block mode (8-1024)",
                DefaultValueFactory = _ => 128,
            };
            var controlFlowDispatcherOpt = new Option<ControlFlowDispatcher>("--control-flow-dispatcher")
            {
                Description = "Dispatcher leaves: mixed, switch, ifelse",
                DefaultValueFactory = _ => ControlFlowDispatcher.Mixed,
            };
            var controlFlowDepthOpt = new Option<int>("--control-flow-depth")
            {
                Description = "Maximum dispatcher routing depth (1-4)",
                DefaultValueFactory = _ => 2,
            };
            var controlFlowStatesOpt = new Option<int>("--control-flow-state-variables")
            {
                Description = "Number of XOR-split state variables (1-4)",
                DefaultValueFactory = _ => 2,
            };
            var controlFlowLoopOpt = new Option<ControlFlowLoop>("--control-flow-loop")
            {
                Description = "Dispatcher loop: mixed, while, for, dowhile",
                DefaultValueFactory = _ => ControlFlowLoop.Mixed,
            };
            var controlFlowConditionOpt = new Option<ControlFlowCondition>("--control-flow-condition")
            {
                Description = "Loop condition: mixed, true, statenotequal, statenonnegative",
                DefaultValueFactory = _ => ControlFlowCondition.Mixed,
            };
            var constEncodeProfileOpt = new Option<string>("--const-encode-profile")
            {
                Description = "Constant encoding profile: stateful, masked, mba",
                DefaultValueFactory = _ => "stateful",
            };
            var constEncodeProbOpt = new Option<int>("--const-encode-probability")
            {
                Description = "Constant encoding probability (0-100)",
                DefaultValueFactory = _ => 50,
            };
            var constEncodeMinAbsOpt = new Option<int>("--const-encode-min-abs")
            {
                Description = "Skip constants below this absolute value",
                DefaultValueFactory = _ => 2,
            };
            var constEncodeMinBasesOpt = new Option<int>("--const-encode-min-bases")
            {
                Description = "Minimum MBA bases",
                DefaultValueFactory = _ => 4,
            };
            var constEncodeMaxBasesOpt = new Option<int>("--const-encode-max-bases")
            {
                Description = "Maximum MBA bases",
                DefaultValueFactory = _ => 8,
            };
            var constEncodeStateProbOpt = new Option<int>("--const-encode-state-probability")
            {
                Description = "Stateful constant reconstruction probability (0-100)",
                DefaultValueFactory = _ => 100,
            };
            var arithmeticProbabilityOpt = new Option<int>("--runtime-arithmetic-probability")
            {
                Description = "Runtime arithmetic probability (0-100)",
                DefaultValueFactory = _ => 50,
            };
            var arithmeticMaxSitesOpt = new Option<int>("--runtime-arithmetic-max-sites")
            {
                Description = "Maximum rewritten arithmetic expressions per document (1-1024)",
                DefaultValueFactory = _ => 128,
            };
            var encodedLocalsProbabilityOpt = new Option<int>("--encoded-locals-probability")
            {
                Description = "Eligible uint local encoding probability (0-100)",
                DefaultValueFactory = _ => 50,
            };
            var encodedLocalsMaxOpt = new Option<int>("--encoded-locals-max-per-method")
            {
                Description = "Maximum encoded uint locals per method (1-16)",
                DefaultValueFactory = _ => 4,
            };
            var stringEncryptProfileOpt = new Option<string>("--string-encrypt-profile")
            {
                Description = "String encryption profile: mixed, legacy, pooled",
                DefaultValueFactory = _ => "mixed",
            };
            var stringEncryptStateProbOpt = new Option<int>("--string-encrypt-state-probability")
            {
                Description = "State-bound string wrapper probability (0-100)",
                DefaultValueFactory = _ => 70,
            };
            var stringEncryptSinkProbOpt = new Option<int>("--string-encrypt-sink-probability")
            {
                Description = "String sink proxy probability (0-100)",
                DefaultValueFactory = _ => 35,
            };
            var stringEncryptCompareProbOpt = new Option<int>("--string-encrypt-compare-probability")
            {
                Description = "String compare proxy probability (0-100)",
                DefaultValueFactory = _ => 60,
            };
            var vmProbOpt = new Option<int>("--vm-probability")
            {
                Description = "VM virtualization probability (0-100)",
                DefaultValueFactory = _ => 100,
            };
            var vmInstructionProfileOpt = new Option<VMInstructionProfile>("--vm-instruction-profile")
            {
                Description = "VM instruction encoding: plain or diverse",
                DefaultValueFactory = _ => VMInstructionProfile.Plain,
            };
            var vmReportOpt = new Option<string?>("--vm-report") { Description = "Write per-method VM coverage and rejection reasons as JSON" };
            var vmMinStmtsOpt = new Option<int>("--vm-min-statements")
            {
                Description = "Minimum statements for VM eligibility",
                DefaultValueFactory = _ => 3,
            };
            var renameModeOpt = new Option<string>("--rename-mode")
            {
                Description = "Rename mode: random, sequential, unicode, reversible",
                DefaultValueFactory = _ => "random",
            };
            var renameSafetyOpt = new Option<string>("--rename-safety")
            {
                Description = "Rename safety: balanced, strict, aggressive",
                DefaultValueFactory = _ => "balanced",
            };
            var renameSafetyReportOpt = new Option<string?>("--rename-safety-report")
            {
                Description = "Write a JSON report of reflection/API name contracts preserved by the renamer",
            };
            var renameMapOutOpt = new Option<string?>("--rename-map-out") { Description = "Write a JSON rename map to this path" };
            var renameMapInOpt = new Option<string?>("--rename-map-in") { Description = "Reuse names from a JSON rename map at this path" };
            var renameSeedOpt = new Option<string?>("--rename-seed") { Description = "Seed for deterministic random/reversible rename modes" };

            // ── Root command ──
            var rootCommand = new RootCommand("RoX - Roslyn-based Obfuscation eXperiment")
            {
                Arguments = { sourceArg, destArg },
                Options =
                {
                    enableOpt, disableOpt, listPassesOpt, dryRunOpt, planOpt, forceOpt, formatOutputOpt, suppressWarningsOpt, seedOpt, renameFilesOpt, renameFilesMapOutOpt,
                    passFileOpt, passDirOpt, passOptionOpt, allowUnseededPassesOpt,
                    targetOpt,
                    includeNsOpt, excludeNsOpt, includeTypeOpt, excludeTypeOpt,
                    includeMethodOpt, excludeMethodOpt, includeFieldOpt, excludeFieldOpt,
                    attributeModeOpt,
                    delegateProxyProbOpt, delegateProxyProfileOpt, opaquePredProbOpt, controlFlowSuppressOpt,
                    controlFlowBasicBlocksOpt, controlFlowMaxBlocksOpt,
                    controlFlowDispatcherOpt, controlFlowDepthOpt, controlFlowStatesOpt, controlFlowLoopOpt, controlFlowConditionOpt,
                    constEncodeProfileOpt, constEncodeProbOpt, constEncodeMinAbsOpt, constEncodeMinBasesOpt, constEncodeMaxBasesOpt, constEncodeStateProbOpt,
                    arithmeticProbabilityOpt, arithmeticMaxSitesOpt,
                    encodedLocalsProbabilityOpt, encodedLocalsMaxOpt,
                    stringEncryptProfileOpt, stringEncryptStateProbOpt, stringEncryptSinkProbOpt, stringEncryptCompareProbOpt,
                    vmProbOpt, vmMinStmtsOpt, vmReportOpt, vmInstructionProfileOpt,
                    renameModeOpt, renameSafetyOpt, renameSafetyReportOpt,
                    renameMapOutOpt, renameMapInOpt, renameSeedOpt,
                },
            };

            // ── method-mux options (declared and registered together) ──
            var methodMuxProbOpt = new Option<int>("--method-mux-probability")
            {
                Description = "Method multiplexing probability per eligible group (0-100)",
                DefaultValueFactory = _ => 100,
            };
            var methodMuxMaxGroupOpt = new Option<int>("--method-mux-max-group")
            {
                Description = "Maximum methods merged into one multiplexed method (at least 2)",
                DefaultValueFactory = _ => 4,
            };
            rootCommand.Options.Add(methodMuxProbOpt);
            rootCommand.Options.Add(methodMuxMaxGroupOpt);
            var methodMuxDispatchOpt = new Option<MethodMuxDispatch>("--method-mux-dispatch")
            {
                Description = "Method dispatch: plain, encodedswitch, ifelse, interleaved",
                DefaultValueFactory = _ => MethodMuxDispatch.Plain,
            };
            var methodMuxBlocksOpt = new Option<int>("--method-mux-max-blocks")
            {
                Description = "Maximum combined graph blocks per interleaved group (8-1024)",
                DefaultValueFactory = _ => 128,
            };
            rootCommand.Options.Add(methodMuxDispatchOpt);
            rootCommand.Options.Add(methodMuxBlocksOpt);

            var coordinatedStatementsOpt = new Option<int>("--coordinated-max-statements")
            {
                Description = "Maximum top-level statements per coordinated region (2-64)",
                DefaultValueFactory = _ => 16,
            };
            var coordinatedSitesOpt = new Option<int>("--coordinated-max-sites")
            {
                Description = "Maximum coordinated literal sites per method (2-128)",
                DefaultValueFactory = _ => 32,
            };
            rootCommand.Options.Add(coordinatedStatementsOpt);
            rootCommand.Options.Add(coordinatedSitesOpt);

            // ── Machine-readable diagnostics (root command and subcommands) ──
            var diagnosticsFormatOpt = new Option<string>("--diagnostics-format")
            {
                Description = "text (default) or json. With json, stdout carries exactly one JSON document describing the result "
                    + "and every log line goes to stderr; exit codes are unchanged",
                DefaultValueFactory = _ => "text",
            };
            diagnosticsFormatOpt.AcceptOnlyFromAmong("text", "json");
            diagnosticsFormatOpt.Recursive = true;
            rootCommand.Options.Add(diagnosticsFormatOpt);

            rootCommand.Subcommands.Add(PassTesting.TestPassCommand.Create(sourceArg, destArg));

            rootCommand.SetAction(async (parse, cancellationToken) =>
            {
                // Custom passes are compiled before anything else so --list-passes and
                // --dry-run show them, and so a pass that does not load stops the run.
                CustomPasses.CustomPassSet customPasses;
                IReadOnlyList<IObfuscationPass> registry;
                Dictionary<string, Dictionary<string, string>> customPassSettings;
                try
                {
                    customPasses = CustomPasses.CustomPassLoader.LoadFromFiles(
                        parse.GetValue(passFileOpt),
                        parse.GetValue(passDirOpt),
                        parse.GetValue(allowUnseededPassesOpt));
                    registry = ObfuscationPipeline.CreateRegistry(
                        customPasses.Passes.Select(loaded => loaded.Pass).ToList());
                    customPassSettings = ParseCustomPassSettings(
                        parse.GetValue(passOptionOpt),
                        customPasses);
                }
                catch (Exception ex) when (ex is CustomPasses.CustomPassLoadException
                    or ArgumentException
                    or IOException
                    or UnauthorizedAccessException
                    or NotSupportedException)
                {
                    return FailLoad(ex);
                }

                RunReport.Current?.SetCustomPasses(customPasses);

                var customPassNames = new HashSet<string>(
                    customPasses.Passes.Select(loaded => loaded.Pass.CliName),
                    StringComparer.OrdinalIgnoreCase);

                // --list-passes
                if (parse.GetValue(listPassesOpt))
                {
                    RunReport.Current?.SetPasses(registry.Select(pass => RunReport.DescribePass(
                        pass, customPassNames.Contains(pass.CliName), status: null, reason: null)));
                    Console.WriteLine("Available passes:");
                    Console.WriteLine();
                    foreach (var pass in registry)
                    {
                        var defaultStr = pass.EnabledByDefault ? "ON " : "OFF";
                        var customStr = customPassNames.Contains(pass.CliName) ? " [custom]" : string.Empty;
                        Console.WriteLine($"  [{defaultStr}] {pass.CliName,-20} {pass.Name}{customStr}");
                        Console.WriteLine($"        {pass.Description}");
                    }
                    return 0;
                }

                if (customPasses.Passes.Count > 0)
                {
                    Console.WriteLine(
                        "[!] Custom passes run as code with full access to the source tree. Load only files you have reviewed.");
                    foreach (var source in customPasses.Sources)
                        Console.WriteLine($"[+] Custom pass source: {source.Path} (sha256 {source.Sha256})");
                    foreach (var loaded in customPasses.Passes)
                    {
                        Console.WriteLine(
                            $"[+] Custom pass: {loaded.Pass.CliName} ({loaded.TypeName}, phase {loaded.Pass.Phase})");
                    }
                    foreach (var warning in customPasses.Warnings)
                        Console.WriteLine($"[!] {warning}");
                }

                // Parse enable/disable lists (split on commas)
                var enableRaw = parse.GetValue(enableOpt) ?? Array.Empty<string>();
                var disableRaw = parse.GetValue(disableOpt) ?? Array.Empty<string>();
                var enableList = ParseValueList(enableRaw);
                var disableList = ParseValueList(disableRaw);

                // Build pipeline
                ObfuscationPipeline pipeline;
                try
                {
                    pipeline = ObfuscationPipeline.Build(
                        registry,
                        enableList.Count > 0 ? enableList : null,
                        disableList.Count > 0 ? disableList : null);
                }
                catch (ArgumentException ex)
                {
                    return Fail($"{ex.Message}");
                }

                var attributeModeText = parse.GetValue(attributeModeOpt) ?? "ignore";
                if (!Enum.TryParse<ObfuscationAttributeMode>(
                        attributeModeText,
                        ignoreCase: true,
                        out var attributeMode)
                    || !Enum.IsDefined(attributeMode))
                {
                    return Fail($"Invalid attribute mode: {attributeModeText}. Expected ignore, honor, or require.");
                }

                TargetSelectorSet targets;
                try
                {
                    var passNames = registry.Select(pass => pass.CliName).ToList();
                    targets = new TargetSelectorSet(
                        (parse.GetValue(targetOpt) ?? Array.Empty<string>())
                            .Select(text => TargetSelector.Parse(text, passNames)));
                }
                catch (FormatException ex)
                {
                    return Fail($"{ex.Message}");
                }

                // A target for a pass that will not run is almost certainly a mistake.
                var notRunning = targets.Selectors
                    .Where(selector => selector.Pass != null
                        && !pipeline.Passes.Any(pass => pass.CliName == selector.Pass))
                    .ToList();
                if (notRunning.Count > 0)
                {
                    foreach (var selector in notRunning)
                    {
                        Console.Error.WriteLine(
                            $"[-] --target '{selector.Text}' is for pass '{selector.Pass}', which is not enabled. "
                            + "Add it with --enable or remove it from --disable.");
                        RunReport.Current?.Add(CustomPasses.PassDiagnostic.Error(
                            CustomPasses.PassDiagnosticIds.InvalidUsage,
                            CustomPasses.PassDiagnosticStages.Cli,
                            $"--target '{selector.Text}' is for pass '{selector.Pass}', which is not enabled."));
                    }
                    return 1;
                }

                // --dry-run
                if (parse.GetValue(dryRunOpt))
                {
                    RunReport.Current?.SetPasses(pipeline.Passes.Select(pass =>
                    {
                        var reason = ObfuscationPipeline.GetSkipReason(pass, attributeMode, targets);
                        return RunReport.DescribePass(
                            pass, customPassNames.Contains(pass.CliName), reason == null ? "wouldRun" : "skipped", reason);
                    }));
                    Console.WriteLine("Passes that would run:");
                    foreach (var pass in pipeline.Passes)
                    {
                        var note = ObfuscationPipeline.GetSkipReason(pass, attributeMode, targets) is { } reason
                            ? $" (skipped: {reason})"
                            : targets.IsEmpty
                                ? string.Empty
                                : $" (targets: {string.Join(" ", targets.For(pass.CliName).Select(selector => selector.Text))})";
                        Console.WriteLine($"  {pass.CliName,-20} {pass.Name}{note}");
                    }

                    if (parse.GetValue(renameFilesOpt))
                        Console.WriteLine("Then: rename source, project and solution files");
                    return 0;
                }

                // Validate source/dest args
                var sourcePath = parse.GetValue(sourceArg);
                var destinationPath = parse.GetValue(destArg);

                // --plan: JSON on stdout, every log line on stderr, nothing written.
                if (parse.GetValue(planOpt))
                {
                    if (string.IsNullOrWhiteSpace(sourcePath) || !Directory.Exists(sourcePath))
                    {
                        return Fail("--plan requires an existing <source-dir>.");
                    }

                    var stdout = Console.Out;
                    Console.SetOut(Console.Error);
                    try
                    {
                        RegisterMSBuild();
                        var plan = await RunPlanner.CreateAsync(
                            Path.GetFullPath(sourcePath),
                            pipeline,
                            attributeMode,
                            targets,
                            cancellationToken);
                        if (RunReport.Current is { } planReport)
                        {
                            // The same document --plan prints, embedded as is.
                            using var planJson = System.Text.Json.JsonDocument.Parse(RunPlanner.ToJson(plan));
                            planReport.Plan = planJson.RootElement.Clone();
                        }
                        else
                            stdout.WriteLine(RunPlanner.ToJson(plan));
                        if (!plan.Ok)
                        {
                            RunReport.Current?.Add(CustomPasses.PassDiagnostic.Error(
                                CustomPasses.PassDiagnosticIds.InvalidUsage,
                                CustomPasses.PassDiagnosticStages.Cli,
                                plan.Solutions.Count == 0
                                    ? "No .sln or .slnx file was found in the source directory."
                                    : "A --target selector matches nothing; see the plan's targets."));
                        }
                        return plan.Ok ? 0 : 1;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        return Fail($"Planning failed: {ex.GetType().Name}: {ex.Message}", CustomPasses.PassDiagnosticIds.Failed);
                    }
                    finally
                    {
                        Console.SetOut(stdout);
                    }
                }

                if (string.IsNullOrWhiteSpace(sourcePath)
                    || string.IsNullOrWhiteSpace(destinationPath))
                {
                    Console.Error.WriteLine("Error: <source-dir> and <dest-dir> are required.");
                    Console.Error.WriteLine();
                    Console.Error.WriteLine("Usage: RoX <source-dir> <dest-dir> [options]");
                    Console.Error.WriteLine();
                    Console.Error.WriteLine("Run 'RoX --help' for full usage information.");
                    RunReport.Current?.Add(CustomPasses.PassDiagnostic.Error(
                        CustomPasses.PassDiagnosticIds.InvalidUsage,
                        CustomPasses.PassDiagnosticStages.Cli,
                        "<source-dir> and <dest-dir> are required."));
                    return 1;
                }

                DirectoryInfo sourceDir;
                DirectoryInfo destDir;
                try
                {
                    sourceDir = new DirectoryInfo(Path.GetFullPath(sourcePath));
                    destDir = new DirectoryInfo(Path.GetFullPath(destinationPath));
                }
                catch (Exception ex) when (ex is ArgumentException
                    or NotSupportedException
                    or PathTooLongException)
                {
                    return Fail($"Invalid source or destination path: {ex.Message}");
                }

                if (!sourceDir.Exists)
                {
                    return Fail($"Source directory not found: {sourceDir.FullName}");
                }

                if (!TryValidateDirectoryRelationship(sourceDir.FullName, destDir.FullName, out var pathError))
                {
                    return Fail($"{pathError}");
                }

                // A pass file inside the source tree would be copied to the destination and
                // could be compiled into the target by a default *.cs glob.
                var passSourceInTree = customPasses.Sources.FirstOrDefault(source =>
                    IsNestedPath(NormalizeDirectoryPath(source.Path), NormalizeDirectoryPath(sourceDir.FullName)));
                if (passSourceInTree != null)
                {
                    return Fail(
                        $"Custom pass file '{passSourceInTree.Path}' is inside the source directory. "
                        + "Keep pass files outside the tree being obfuscated.",
                        CustomPasses.PassDiagnosticIds.PassFileInSource,
                        CustomPasses.PassDiagnosticStages.Load,
                        file: passSourceInTree.Path);
                }

                // The destination is deleted before the copy; refuse to delete anything
                // RoX did not create.
                if (GetDestinationReplaceError(destDir.FullName, parse.GetValue(forceOpt)) is { } replaceError)
                {
                    return Fail($"{replaceError}");
                }

                // Seed all randomness before any pass runs, for reproducible output.
                var seed = parse.GetValue(seedOpt);
                if (seed.HasValue)
                {
                    RNG.Seed(seed.Value);
                    Console.WriteLine($"[+] RNG seeded with {seed.Value}");
                }

                // Build symbol filter
                var symbolFilter = new SymbolFilterConfig
                {
                    IncludeNamespaces = ParseGlobList(parse.GetValue(includeNsOpt)),
                    ExcludeNamespaces = ParseGlobList(parse.GetValue(excludeNsOpt)),
                    IncludeTypes = ParseGlobList(parse.GetValue(includeTypeOpt)),
                    ExcludeTypes = ParseGlobList(parse.GetValue(excludeTypeOpt)),
                    IncludeMethods = ParseGlobList(parse.GetValue(includeMethodOpt)),
                    ExcludeMethods = ParseGlobList(parse.GetValue(excludeMethodOpt)),
                    IncludeFields = ParseGlobList(parse.GetValue(includeFieldOpt)),
                    ExcludeFields = ParseGlobList(parse.GetValue(excludeFieldOpt)),
                };

                // Build per-pass options
                var passContext = new PassContext
                {
                    Solution = null!,  // Set by RoXEngine after opening the solution
                    CancellationToken = cancellationToken,
                    SymbolFilter = symbolFilter,
                    Targets = targets,
                    TargetRoot = destDir.FullName,
                    AttributeMode = attributeMode,
                    FormatOutput = parse.GetValue(formatOutputOpt),
                    SuppressObfuscationWarnings = parse.GetValue(suppressWarningsOpt),
                };

                foreach (var (passName, settings) in customPassSettings)
                    passContext.SetPassSettings(passName, settings);

                var delegateProxyProbability = parse.GetValue(delegateProxyProbOpt);
                var opaquePredicateProbability = parse.GetValue(opaquePredProbOpt);
                var constEncodeProbability = parse.GetValue(constEncodeProbOpt);
                var constEncodeMinAbs = parse.GetValue(constEncodeMinAbsOpt);
                var constEncodeMinBases = parse.GetValue(constEncodeMinBasesOpt);
                var constEncodeMaxBases = parse.GetValue(constEncodeMaxBasesOpt);
                var constEncodeStateProbability = parse.GetValue(constEncodeStateProbOpt);
                var stringEncryptStateProbability = parse.GetValue(stringEncryptStateProbOpt);
                var stringEncryptSinkProbability = parse.GetValue(stringEncryptSinkProbOpt);
                var stringEncryptCompareProbability = parse.GetValue(stringEncryptCompareProbOpt);
                var vmProbability = parse.GetValue(vmProbOpt);
                var vmMinStatements = parse.GetValue(vmMinStmtsOpt);
                var vmInstructionProfile = parse.GetValue(vmInstructionProfileOpt);

                var invalidOption = new[]
                {
                    ValidatePercentage("--delegate-proxy-probability", delegateProxyProbability),
                    ValidatePercentage("--opaque-pred-probability", opaquePredicateProbability),
                    ValidatePercentage("--const-encode-probability", constEncodeProbability),
                    ValidatePercentage("--const-encode-state-probability", constEncodeStateProbability),
                    ValidatePercentage("--string-encrypt-state-probability", stringEncryptStateProbability),
                    ValidatePercentage("--string-encrypt-sink-probability", stringEncryptSinkProbability),
                    ValidatePercentage("--string-encrypt-compare-probability", stringEncryptCompareProbability),
                    ValidatePercentage("--vm-probability", vmProbability),
                    constEncodeMinAbs < 0 ? "--const-encode-min-abs must be non-negative." : null,
                    constEncodeMinBases < 1 ? "--const-encode-min-bases must be at least 1." : null,
                    constEncodeMaxBases < constEncodeMinBases
                        ? "--const-encode-max-bases must be greater than or equal to --const-encode-min-bases."
                        : null,
                    vmMinStatements < 1 ? "--vm-min-statements must be at least 1." : null,
                    !Enum.IsDefined(vmInstructionProfile) ? "--vm-instruction-profile must be plain or diverse." : null,
                }.FirstOrDefault(message => message != null);

                if (invalidOption != null)
                {
                    return Fail($"{invalidOption}");
                }

                var delegateProxyProfileText = parse.GetValue(delegateProxyProfileOpt) ?? "direct";
                if (!TryParseDelegateProxyProfile(delegateProxyProfileText, out var delegateProxyProfile))
                {
                    return Fail($"Invalid delegate proxy profile: {delegateProxyProfileText}. Expected direct, table, or mixed.");
                }

                passContext.SetOptions(new DelegateProxyOptions
                {
                    ProxyProbability = delegateProxyProbability,
                    Profile = delegateProxyProfile,
                });
                passContext.SetOptions(new OpaquePredicateOptions
                {
                    WrapProbability = opaquePredicateProbability,
                });
                var controlFlowOptions = new ControlFlowOptions
                {
                    SuppressWarnings = parse.GetValue(controlFlowSuppressOpt),
                    BasicBlocks = parse.GetValue(controlFlowBasicBlocksOpt),
                    MaxBasicBlocks = parse.GetValue(controlFlowMaxBlocksOpt),
                    Dispatcher = parse.GetValue(controlFlowDispatcherOpt),
                    Depth = parse.GetValue(controlFlowDepthOpt),
                    StateVariables = parse.GetValue(controlFlowStatesOpt),
                    Loop = parse.GetValue(controlFlowLoopOpt),
                    Condition = parse.GetValue(controlFlowConditionOpt),
                };
                try
                {
                    controlFlowOptions.Validate();
                }
                catch (ArgumentOutOfRangeException ex)
                {
                    return Fail($"Invalid control flow options: {ex.Message}");
                }
                passContext.SetOptions(controlFlowOptions);
                var constProfileText = parse.GetValue(constEncodeProfileOpt) ?? "stateful";
                if (!Enum.TryParse<ConstantEncodingProfile>(constProfileText, ignoreCase: true, out var constProfile))
                {
                    return Fail($"Invalid constant encoding profile: {constProfileText}");
                }

                passContext.SetOptions(new ConstantEncoderOptions
                {
                    Profile = constProfile,
                    EncodeProbability = constEncodeProbability,
                    MinAbsValue = constEncodeMinAbs,
                    MinBases = constEncodeMinBases,
                    MaxBases = constEncodeMaxBases,
                    StateProbability = constEncodeStateProbability,
                });

                var arithmeticOptions = new RuntimeArithmeticOptions
                {
                    Probability = parse.GetValue(arithmeticProbabilityOpt),
                    MaxSitesPerDocument = parse.GetValue(arithmeticMaxSitesOpt),
                };
                try { arithmeticOptions.Validate(); }
                catch (ArgumentOutOfRangeException ex)
                {
                    return Fail($"Invalid runtime arithmetic options: {ex.Message}");
                }
                passContext.SetOptions(arithmeticOptions);

                var encodedLocalsOptions = new EncodedIntegerLocalsOptions
                {
                    Probability = parse.GetValue(encodedLocalsProbabilityOpt),
                    MaxLocalsPerMethod = parse.GetValue(encodedLocalsMaxOpt),
                };
                try { encodedLocalsOptions.Validate(); }
                catch (ArgumentOutOfRangeException ex)
                {
                    return Fail($"Invalid encoded local options: {ex.Message}");
                }
                passContext.SetOptions(encodedLocalsOptions);
                var stringProfileText = parse.GetValue(stringEncryptProfileOpt) ?? "mixed";
                if (!Enum.TryParse<StringEncryptionProfile>(stringProfileText, ignoreCase: true, out var stringProfile))
                {
                    return Fail($"Invalid string encryption profile: {stringProfileText}");
                }

                passContext.SetOptions(new StringEncryptionOptions
                {
                    Profile = stringProfile,
                    StateProbability = stringEncryptStateProbability,
                    SinkProbability = stringEncryptSinkProbability,
                    CompareProbability = stringEncryptCompareProbability,
                });

                passContext.SetOptions(new VMOptions
                {
                    Probability = vmProbability,
                    MinStatements = vmMinStatements,
                    InstructionProfile = parse.GetValue(vmInstructionProfileOpt),
                    ReportPath = ResolveOptionalPath(parse.GetValue(vmReportOpt)),
                });

                var coordinatedStatements = parse.GetValue(coordinatedStatementsOpt);
                var coordinatedSites = parse.GetValue(coordinatedSitesOpt);
                if (coordinatedStatements is < 2 or > 64 || coordinatedSites is < 2 or > 128)
                {
                    return Fail("Coordinated limits require 2-64 statements and 2-128 sites.");
                }
                passContext.SetOptions(new CoordinatedStateOptions { MaxStatements = coordinatedStatements, MaxSites = coordinatedSites });

                var methodMuxProbability = parse.GetValue(methodMuxProbOpt);
                var methodMuxMaxGroup = parse.GetValue(methodMuxMaxGroupOpt);
                var methodMuxBlocks = parse.GetValue(methodMuxBlocksOpt);
                var invalidMethodMuxOption = ValidatePercentage("--method-mux-probability", methodMuxProbability)
                    ?? (methodMuxMaxGroup < 2 ? "--method-mux-max-group must be at least 2." : null)
                    ?? (methodMuxBlocks is < 8 or > 1024 ? "--method-mux-max-blocks must be between 8 and 1024." : null);
                if (invalidMethodMuxOption != null)
                {
                    return Fail($"{invalidMethodMuxOption}");
                }

                passContext.SetOptions(new MethodMuxOptions
                {
                    Probability = methodMuxProbability,
                    MaxGroupSize = methodMuxMaxGroup,
                    Dispatch = parse.GetValue(methodMuxDispatchOpt),
                    MaxBlocks = methodMuxBlocks,
                });

                var renameModeText = parse.GetValue(renameModeOpt) ?? "random";
                if (!Enum.TryParse<RenameMode>(renameModeText, ignoreCase: true, out var renameMode))
                {
                    return Fail($"Invalid rename mode: {renameModeText}");
                }

                var renameSafetyText = parse.GetValue(renameSafetyOpt) ?? "balanced";
                if (!TryParseRenameSafetyMode(renameSafetyText, out var renameSafetyMode))
                {
                    return Fail($"Invalid rename safety mode: {renameSafetyText}");
                }

                var renameSeed = parse.GetValue(renameSeedOpt);
                if (renameMode == RenameMode.Reversible && string.IsNullOrWhiteSpace(renameSeed))
                {
                    return Fail("--rename-seed is required when --rename-mode reversible is used.");
                }

                var renamerOptions = new RenamerOptions
                {
                    Mode = renameMode,
                    SafetyMode = renameSafetyMode,
                    SafetyReportPath = ResolveOptionalPath(parse.GetValue(renameSafetyReportOpt)),
                    MapOutPath = ResolveOptionalPath(parse.GetValue(renameMapOutOpt)),
                    MapInPath = ResolveOptionalPath(parse.GetValue(renameMapInOpt)),
                    Seed = renameSeed,
                };
                passContext.SetOptions(renamerOptions);

                var renameFilesMapPath = ResolveOptionalPath(parse.GetValue(renameFilesMapOutOpt));
                if (renameFilesMapPath != null && !parse.GetValue(renameFilesOpt))
                {
                    return Fail("--rename-files-map-out requires --rename-files.");
                }

                try
                {
                    RegisterMSBuild();

                    // Copy source → dest
                    if (destDir.Exists)
                        destDir.Delete(true);

                    Console.WriteLine($"[+] Copying {sourceDir.FullName} → {destDir.FullName}");
                    CopyDirectory(sourceDir.FullName, destDir.FullName);
                    File.WriteAllText(Path.Combine(destDir.FullName, OutputMarkerFileName), OutputMarkerText);

                    var slnCollection = FindSolutions(destDir.FullName);

                    if (slnCollection.Length == 0)
                    {
                        return Fail("No .sln or .slnx files found in destination directory");
                    }

                    Console.WriteLine($"[+] Found {slnCollection.Length} solution(s)");
                    Console.WriteLine($"[+] Running {pipeline.Passes.Count} pass(es): {string.Join(", ", pipeline.Passes.Select(p => p.CliName))}");
                    Console.WriteLine();

                    for (var solutionIndex = 0; solutionIndex < slnCollection.Length; solutionIndex++)
                    {
                        var sln = slnCollection[solutionIndex];
                        passContext.SetOptions(new RenamerOptions
                        {
                            Mode = renamerOptions.Mode,
                            SafetyMode = renamerOptions.SafetyMode,
                            SafetyReportPath = GetRenameSafetyReportPath(
                                renamerOptions.SafetyReportPath,
                                sln,
                                solutionIndex,
                                slnCollection.Length),
                            MapOutPath = renamerOptions.MapOutPath,
                            MapInPath = renamerOptions.MapInPath,
                            Seed = renamerOptions.Seed,
                        });
                        passContext.SetOptions(new VMOptions
                        {
                            Probability = vmProbability,
                            MinStatements = vmMinStatements,
                    InstructionProfile = parse.GetValue(vmInstructionProfileOpt),
                            ReportPath = GetRenameSafetyReportPath(
                                ResolveOptionalPath(parse.GetValue(vmReportOpt)),
                                sln, solutionIndex, slnCollection.Length),
                        });
                        await RoXEngine.ObfuscateSolutionAsync(sln, pipeline, passContext);
                        RunReport.Current?.AddSolution(
                            Path.GetRelativePath(destDir.FullName, sln),
                            passContext.PassResults,
                            customPassNames);
                    }

                    // Most likely a typo or a stale ID: report it instead of quietly
                    // obfuscating less than was asked for.
                    if (targets.Unmatched.Count > 0)
                    {
                        foreach (var selector in targets.Unmatched)
                        {
                            var suggestions = targets.GetSuggestions(selector);
                            Console.Error.WriteLine(
                                $"[-] --target '{selector.Text}' matched nothing in any solution."
                                + (suggestions.Count > 0 ? $" Did you mean: {string.Join(", ", suggestions.Take(5))}" : string.Empty));
                            RunReport.Current?.Add(CustomPasses.PassDiagnostic.Error(
                                CustomPasses.PassDiagnosticIds.InvalidUsage,
                                CustomPasses.PassDiagnosticStages.Run,
                                $"--target '{selector.Text}' matched nothing in any solution."));
                        }
                        return 1;
                    }

                    // After every solution: projects and sources can be shared between solutions.
                    if (parse.GetValue(renameFilesOpt))
                    {
                        Console.WriteLine("[+] Renaming source, project and solution files...");
                        var renameResult = FileRenaming.OutputFileRenamer.Apply(destDir.FullName, slnCollection, passContext.OutputFiles);
                        foreach (var kind in Enum.GetValues<FileRenaming.OutputFileKind>())
                        {
                            var renamedCount = renameResult.Renamed.Count(file => file.Kind == kind);
                            var keptCount = renameResult.Kept.Count(file => file.Kind == kind);
                            Console.WriteLine($"    {kind,-8} renamed {renamedCount}, kept {keptCount}");
                        }

                        if (renameFilesMapPath != null)
                        {
                            FileRenaming.OutputFileRenamer.WriteMap(renameResult, destDir.FullName, renameFilesMapPath);
                            Console.WriteLine($"[+] Wrote file rename map to {renameFilesMapPath}");
                        }
                    }

                    Console.WriteLine();
                    Console.WriteLine("[+] Done!");
                }
                catch (OperationCanceledException)
                {
                    Console.Error.WriteLine("[-] Operation cancelled.");
                    RunReport.Current?.Add(CustomPasses.PassDiagnostic.Error(
                        CustomPasses.PassDiagnosticIds.Failed, CustomPasses.PassDiagnosticStages.Run, "Operation cancelled."));
                    return 130;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[-] Operation failed: {ex.GetType().Name}: {ex.Message}");
                    RunReport.Current?.Add(RunReport.DescribeRunFailure(ex, passContext.FailedPass, customPasses));
                    return 1;
                }

                return 0;
            });

            var parseResult = rootCommand.Parse(DisambiguateDirectoryArguments(args));
            if (!WantsJsonDiagnostics(parseResult, diagnosticsFormatOpt))
                return await parseResult.InvokeAsync();

            // One JSON document on stdout, whatever happens: help, parse errors and log lines
            // all go to stderr while the command runs. Child processes started by the command
            // redirect their own output, so nothing else reaches file descriptor 1.
            using var scope = RunReport.Begin(parseResult.CommandResult.Command == rootCommand
                ? "run"
                : parseResult.CommandResult.Command.Name);
            var stdout = Console.Out;
            Console.SetOut(Console.Error);
            int exitCode;
            try
            {
                exitCode = await parseResult.InvokeAsync();
            }
            finally
            {
                Console.Out.Flush();
                Console.SetOut(stdout);
            }

            var json = scope.Report.ToJson(exitCode, parseResult.Errors.Select(error => error.Message));
            if (Console.IsOutputRedirected)
            {
                // JSON readers expect UTF-8, and a redirected Console.Out uses the console code
                // page, which cannot hold every path. Write the bytes directly.
                stdout.Flush();
                using var raw = Console.OpenStandardOutput();
                raw.Write(new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(json + Environment.NewLine));
                raw.Flush();
            }
            else
            {
                stdout.WriteLine(json);
                stdout.Flush();
            }

            return exitCode;
        }

        /// <summary>
        /// Reports a failure on stderr, records it for <c>--diagnostics-format json</c>, and returns exit code 1.
        /// </summary>
        internal static int Fail(
            string message,
            string id = CustomPasses.PassDiagnosticIds.InvalidUsage,
            string stage = CustomPasses.PassDiagnosticStages.Cli,
            string? file = null)
        {
            Console.Error.WriteLine($"[-] {message}");
            RunReport.Current?.Add(CustomPasses.PassDiagnostic.Error(id, stage, message) with { File = file });
            return 1;
        }

        /// <summary>A custom pass load, registration or <c>--pass-option</c> failure.</summary>
        internal static int FailLoad(Exception exception)
        {
            Console.Error.WriteLine($"[-] {exception.Message}");
            RunReport.AddLoadFailure(exception);
            return 1;
        }

        private static bool WantsJsonDiagnostics(ParseResult parseResult, Option<string> option)
        {
            var value = parseResult.GetResult(option)?.Tokens.LastOrDefault()?.Value;
            return string.Equals(value, "json", StringComparison.OrdinalIgnoreCase);
        }

        private static string[] DisambiguateDirectoryArguments(string[] args)
        {
            var executableName = Path.GetFileNameWithoutExtension(Environment.ProcessPath);
            if (string.IsNullOrEmpty(executableName))
                return args;

            var normalized = (string[])args.Clone();
            for (var i = 0; i < normalized.Length; i++)
            {
                var value = normalized[i];
                if (string.IsNullOrWhiteSpace(value)
                    || value.StartsWith("-", StringComparison.Ordinal)
                    || value.EndsWith(Path.DirectorySeparatorChar)
                    || value.EndsWith(Path.AltDirectorySeparatorChar))
                {
                    continue;
                }

                var leafName = Path.GetFileName(value);
                if (string.Equals(leafName, executableName, StringComparison.OrdinalIgnoreCase))
                    normalized[i] = value + Path.DirectorySeparatorChar;
            }

            return normalized;
        }

        private static List<string> ParseGlobList(string[]? values)
        {
            return values == null ? new List<string>() : ParseValueList(values);
        }

        private static List<string> ParseValueList(IEnumerable<string> values)
        {
            return values
                .SelectMany(value => value.Split(','))
                .Select(value => value.Trim())
                .Where(value => value.Length > 0)
                .ToList();
        }

        /// <summary>
        /// Parses <c>--pass-option &lt;pass&gt;:&lt;key&gt;=&lt;value&gt;</c> values. Settings may only
        /// address a custom pass that was loaded, so a typo fails instead of being ignored.
        /// </summary>
        internal static Dictionary<string, Dictionary<string, string>> ParseCustomPassSettings(
            IEnumerable<string>? values,
            CustomPasses.CustomPassSet customPasses)
        {
            var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            if (values == null)
                return result;

            var known = new HashSet<string>(
                customPasses.Passes.Select(loaded => loaded.Pass.CliName),
                StringComparer.OrdinalIgnoreCase);

            foreach (var value in values)
            {
                var colon = value.IndexOf(':');
                var equals = colon < 0 ? -1 : value.IndexOf('=', colon + 1);
                if (colon <= 0 || equals <= colon + 1)
                {
                    throw CustomPasses.PassDiagnostic.Tag(
                        new ArgumentException($"Invalid --pass-option '{value}'. Expected <pass>:<key>=<value>."),
                        CustomPasses.PassDiagnosticIds.InvalidPassOption);
                }

                var passName = value[..colon].Trim();
                var key = value[(colon + 1)..equals].Trim();
                if (!known.Contains(passName))
                {
                    throw CustomPasses.PassDiagnostic.Tag(
                        new ArgumentException($"--pass-option names '{passName}', which is not a loaded custom pass."),
                        CustomPasses.PassDiagnosticIds.InvalidPassOption);
                }

                if (!result.TryGetValue(passName, out var settings))
                {
                    settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    result[passName] = settings;
                }

                settings[key] = value[(equals + 1)..];
            }

            return result;
        }

        private static string? ResolveOptionalPath(string? path)
        {
            return string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path);
        }

        internal static bool TryParseDelegateProxyProfile(string value, out DelegateProxyProfile profile)
        {
            var normalized = value.Trim();
            return Enum.TryParse(normalized, ignoreCase: true, out profile)
                && Enum.IsDefined(profile)
                && string.Equals(
                    Enum.GetName(profile),
                    normalized,
                    StringComparison.OrdinalIgnoreCase);
        }

        internal static bool TryParseRenameSafetyMode(string value, out RenameSafetyMode mode)
        {
            var normalized = value.Trim();
            return Enum.TryParse(normalized, ignoreCase: true, out mode)
                && Enum.IsDefined(mode)
                && string.Equals(
                    Enum.GetName(mode),
                    normalized,
                    StringComparison.OrdinalIgnoreCase);
        }

        internal static string? GetRenameSafetyReportPath(
            string? configuredPath,
            string solutionPath,
            int solutionIndex,
            int solutionCount)
        {
            if (string.IsNullOrWhiteSpace(configuredPath) || solutionCount <= 1)
                return configuredPath;

            if (solutionIndex < 0 || solutionIndex >= solutionCount)
                throw new ArgumentOutOfRangeException(nameof(solutionIndex));

            var directory = Path.GetDirectoryName(configuredPath);
            var extension = Path.GetExtension(configuredPath);
            var reportName = Path.GetFileNameWithoutExtension(configuredPath);
            if (string.IsNullOrWhiteSpace(reportName))
                reportName = "rename-safety";

            var solutionName = Path.GetFileNameWithoutExtension(solutionPath);
            if (string.IsNullOrWhiteSpace(solutionName))
                solutionName = "solution";

            var fileName = $"{reportName}.{solutionIndex + 1}-{solutionName}{extension}";
            return string.IsNullOrEmpty(directory)
                ? fileName
                : Path.Combine(directory, fileName);
        }

        private static string? ValidatePercentage(string optionName, int value)
        {
            return value is < 0 or > 100
                ? $"{optionName} must be between 0 and 100."
                : null;
        }

        internal static bool TryValidateDirectoryRelationship(
            string sourcePath,
            string destinationPath,
            out string? error)
        {
            var source = NormalizeDirectoryPath(sourcePath);
            var destination = NormalizeDirectoryPath(destinationPath);

            if (PathsEqual(source, destination))
            {
                error = "Source and destination directories must be different.";
                return false;
            }

            if (IsNestedPath(destination, source))
            {
                error = "Destination directory cannot be inside the source directory.";
                return false;
            }

            if (IsNestedPath(source, destination))
            {
                error = "Destination directory cannot contain the source directory.";
                return false;
            }

            error = null;
            return true;
        }

        internal const string OutputMarkerFileName = ".rox-output";

        private const string OutputMarkerText =
            "Created by RoX. RoX deletes and recreates this directory when it is used as <dest-dir> again.\n";

        /// <summary>
        /// Why an existing <paramref name="destinationPath"/> must not be deleted, or null.
        /// An empty directory or one carrying RoX's marker file can be replaced; anything
        /// else needs <c>--force</c>. A drive root, the home directory or a directory
        /// containing it is never replaced.
        /// </summary>
        internal static string? GetDestinationReplaceError(string destinationPath, bool force)
        {
            var destination = NormalizeDirectoryPath(destinationPath);
            if (!Directory.Exists(destination))
                return null;

            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (PathsEqual(destination, Path.GetPathRoot(destination) ?? string.Empty)
                || (home.Length > 0
                    && (PathsEqual(destination, NormalizeDirectoryPath(home)) || IsNestedPath(NormalizeDirectoryPath(home), destination))))
            {
                return $"Refusing to replace {destination}: it is a drive root or contains the home directory.";
            }

            if (force
                || File.Exists(Path.Combine(destination, OutputMarkerFileName))
                || !Directory.EnumerateFileSystemEntries(destination).Any())
            {
                return null;
            }

            return $"Destination directory {destination} is not empty and was not created by RoX; it would be deleted. "
                + "Choose another directory, or pass --force to replace it.";
        }

        /// <summary>The .sln and .slnx files under <paramref name="directory"/>, in a stable order.</summary>
        internal static string[] FindSolutions(string directory)
            => Directory.GetFiles(directory, "*.sln*", SearchOption.AllDirectories)
                .Where(path => path.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)
                    || path.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray();

        /// <summary>Whether <paramref name="path"/> is <paramref name="directory"/> or lies inside it.</summary>
        internal static bool IsInside(string path, string directory)
        {
            var candidate = NormalizeDirectoryPath(path);
            var parent = NormalizeDirectoryPath(directory);
            return PathsEqual(candidate, parent) || IsNestedPath(candidate, parent);
        }

        private static string NormalizeDirectoryPath(string path)
        {
            var fullPath = Path.GetFullPath(path);
            var root = Path.GetPathRoot(fullPath);
            return PathsEqual(fullPath, root ?? string.Empty)
                ? fullPath
                : fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        private static bool IsNestedPath(string candidate, string parent)
        {
            var prefix = parent.EndsWith(Path.DirectorySeparatorChar)
                || parent.EndsWith(Path.AltDirectorySeparatorChar)
                    ? parent
                    : parent + Path.DirectorySeparatorChar;

            return candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        private static bool PathsEqual(string left, string right)
        {
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }

        private static void RegisterMSBuild()
        {
            if (MSBuildLocator.IsRegistered)
                return;

            var compatibleVs = MSBuildLocator.QueryVisualStudioInstances()
                .Where(i => i.Version.Major <= 17)
                .OrderByDescending(i => i.Version)
                .FirstOrDefault();

            if (compatibleVs != null)
            {
                MSBuildLocator.RegisterInstance(compatibleVs);
                Console.WriteLine($"[+] Registered MSBuild {compatibleVs.Version} from {compatibleVs.MSBuildPath}");
                return;
            }

            var sdkMsbuildPath = TryFindDotnetSdkMsbuildPath();
            if (!string.IsNullOrEmpty(sdkMsbuildPath))
            {
                MSBuildLocator.RegisterMSBuildPath(sdkMsbuildPath);
                Console.WriteLine($"[+] Registered SDK MSBuild from {sdkMsbuildPath}");
                return;
            }

            MSBuildLocator.RegisterDefaults();
            Console.WriteLine("[+] Registered default MSBuild instance");
        }

        private static string? TryFindDotnetSdkMsbuildPath()
        {
            var dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
            if (string.IsNullOrWhiteSpace(dotnetRoot))
            {
                var dotnetFromPath = ResolveCommandPath("dotnet.exe") ?? ResolveCommandPath("dotnet");
                if (!string.IsNullOrWhiteSpace(dotnetFromPath))
                    dotnetRoot = Path.GetDirectoryName(dotnetFromPath);
            }

            if (string.IsNullOrWhiteSpace(dotnetRoot))
            {
                var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                var fallbackRoot = Path.Combine(programFiles, "dotnet");
                if (Directory.Exists(fallbackRoot))
                    dotnetRoot = fallbackRoot;
            }

            if (string.IsNullOrWhiteSpace(dotnetRoot))
                return null;

            var sdkRoot = Path.Combine(dotnetRoot, "sdk");
            if (!Directory.Exists(sdkRoot))
                return null;

            var candidate = new DirectoryInfo(sdkRoot)
                .GetDirectories()
                .OrderByDescending(d => ParseSdkVersion(d.Name))
                .ThenByDescending(d => d.Name, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault(d => File.Exists(Path.Combine(d.FullName, "MSBuild.dll")));

            return candidate?.FullName;
        }

        private static Version ParseSdkVersion(string directoryName)
        {
            var versionPart = directoryName.Split('-')[0];
            return Version.TryParse(versionPart, out var version)
                ? version
                : new Version(0, 0);
        }

        private static string? ResolveCommandPath(string commandName)
        {
            var pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (string.IsNullOrWhiteSpace(pathEnv))
                return null;

            foreach (var rawEntry in pathEnv.Split(Path.PathSeparator))
            {
                var entry = rawEntry.Trim();
                if (entry.Length == 0)
                    continue;

                try
                {
                    var candidate = Path.Combine(entry, commandName);
                    if (File.Exists(candidate))
                        return candidate;
                }
                catch
                {
                    // Ignore malformed PATH entries.
                }
            }

            return null;
        }
    }
}
