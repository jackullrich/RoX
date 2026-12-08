using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using System.Threading.Tasks;

namespace RoX
{
    public sealed class ObfuscationPipeline
    {
        private readonly List<IObfuscationPass> _passes;

        private ObfuscationPipeline(List<IObfuscationPass> passes)
        {
            _passes = passes;
        }

        public IReadOnlyList<IObfuscationPass> Passes => _passes;

        public async Task ExecuteAsync(PassContext context)
        {
            context.InitializeTargetPolicy(context.Solution);
            if (!context.Targets.IsEmpty)
            {
                var unmatched = await context.Targets.ResolveAsync(
                    context.Solution,
                    context.GetTargetRoot(context.Solution),
                    context.CancellationToken);
                foreach (var selector in unmatched)
                    Console.WriteLine($"[!] --target '{selector.Text}' matches nothing in this solution.");
            }
            var stageClock = System.Diagnostics.Stopwatch.StartNew();
            await AnalyzeRenameSafetyAsync(context);
            LogElapsed("Rename-safety analysis", stageClock);
            var executedFeatures = new List<(string CliName, bool EnabledByDefault)>();
            context.PassResults.Clear();
            context.FailedPass = null;

            foreach (var pass in _passes)
            {
                if (string.Equals(pass.CliName, "ns-flatten", StringComparison.OrdinalIgnoreCase)
                    && context.RenameSafetyAnalysis is
                    {
                        Mode: not RoXRenamer.RenameSafetyMode.Aggressive,
                        PreservedSymbolKeys.Count: > 0
                    })
                {
                    Console.WriteLine(
                        "[!] Skipping pass 'ns-flatten': balanced/strict rename safety "
                        + "has protected source names that namespace rewriting would invalidate. "
                        + "Use --rename-safety aggressive to allow namespace flattening.");
                    context.PassResults.Add(new PassRunResult(
                        pass.CliName, false, "balanced/strict rename safety protects names that namespace rewriting would invalidate"));
                    continue;
                }

                if (context.AttributeMode != ObfuscationAttributeMode.Ignore)
                {
                    if (pass.AttributeTargeting == AttributeTargetingSupport.Unsupported)
                    {
                        Console.WriteLine(
                            $"[!] Skipping pass '{pass.CliName}': it does not yet support attribute targeting.");
                        context.PassResults.Add(new PassRunResult(pass.CliName, false, "it does not yet support attribute targeting"));
                        continue;
                    }

                    if (pass.AttributeTargeting == AttributeTargetingSupport.GlobalOnly)
                    {
                        Console.WriteLine(
                            $"[!] Skipping global pass '{pass.CliName}' in attribute-aware mode.");
                        context.PassResults.Add(new PassRunResult(
                            pass.CliName, false, "it is a global pass and --attribute-mode is not ignore"));
                        continue;
                    }
                }

                if (GetTargetSkipReason(pass, context.Targets) is { } skipReason)
                {
                    Console.WriteLine($"[!] Skipping pass '{pass.CliName}': {skipReason}.");
                    context.PassResults.Add(new PassRunResult(pass.CliName, false, skipReason));
                    continue;
                }

                Console.WriteLine($"[+] Running pass: {pass.Name}...");
                var passClock = System.Diagnostics.Stopwatch.StartNew();
                context.BeginPass();
                try
                {
                    var before = context.Solution;
                    var result = await pass.ExecuteAsync(context)
                        ?? throw new InvalidOperationException($"Pass '{pass.CliName}' returned no solution.");
                    CheckDocumentPaths(before, result);
                    context.Solution = result;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Name the pass and stop. context.Solution still holds the snapshot from
                    // before this pass, and the caller must not treat the run as complete.
                    context.FailedPass = pass.CliName;
                    Console.Error.WriteLine($"[-] Pass '{pass.CliName}' failed; stopping the run.");
                    throw;
                }
                finally
                {
                    context.EndPass();
                }
                executedFeatures.Add((pass.CliName, pass.EnabledByDefault));
                context.PassResults.Add(new PassRunResult(pass.CliName, true, null));
                context.RegisterGeneratedDocuments(context.Solution);
                LogElapsed($"Pass '{pass.CliName}'", passClock);
            }

            if (context.AttributeMode != ObfuscationAttributeMode.Ignore
                && executedFeatures.Count > 0)
            {
                context.Solution = await ObfuscationAttributeStripper.StripAsync(
                    context.Solution,
                    executedFeatures,
                    context.CancellationToken);
            }
        }

        /// <summary>
        /// Logs how long a stage took. The time goes to the log only: nothing RoX
        /// writes to the output tree depends on it.
        /// </summary>
        internal static void LogElapsed(string stage, System.Diagnostics.Stopwatch clock)
        {
            Console.WriteLine(FormattableString.Invariant($"[+] {stage} took {clock.Elapsed.TotalSeconds:F1} s"));
        }

        /// <summary>
        /// A document a pass adds without a file path or outside its project's directory, or an
        /// existing document whose path changes, is not written where the pass expects (or at
        /// all). Stop instead of producing output that silently lacks it.
        /// </summary>
        internal static void CheckDocumentPaths(Solution before, Solution after)
        {
            foreach (var project in after.Projects)
            {
                if (project.FilePath == null)
                    continue;

                var projectDirectory = Path.GetDirectoryName(Path.GetFullPath(project.FilePath));

                foreach (var document in project.Documents)
                {
                    var original = before.GetDocument(document.Id);
                    string? problem = null;
                    if (original == null)
                    {
                        if (document.FilePath == null)
                        {
                            problem = $"added document '{document.Name}' to project '{project.Name}' without a file path, "
                                + "so it would not be written as a file of the project. Use PassContext.AddGeneratedDocument.";
                        }
                        else if (projectDirectory != null && !IsUnder(Path.GetFullPath(document.FilePath), projectDirectory))
                        {
                            problem = $"added document '{document.FilePath}' outside the directory of project '{project.Name}' "
                                + $"('{projectDirectory}'). Use PassContext.AddGeneratedDocument.";
                        }
                    }
                    else if (!string.Equals(original.FilePath, document.FilePath, StringComparison.OrdinalIgnoreCase))
                    {
                        problem = $"changed the path of '{original.FilePath ?? original.Name}' to '{document.FilePath ?? "(none)"}'; "
                            + "RoX writes documents back to their original paths only.";
                    }

                    if (problem != null)
                    {
                        throw CustomPasses.PassDiagnostic.Tag(
                            new InvalidOperationException("The pass " + problem),
                            CustomPasses.PassDiagnosticIds.BadDocumentPath);
                    }
                }
            }
        }

        private static bool IsUnder(string path, string root)
        {
            var prefix = root.EndsWith(Path.DirectorySeparatorChar) || root.EndsWith(Path.AltDirectorySeparatorChar)
                ? root
                : root + Path.DirectorySeparatorChar;
            return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        private async Task AnalyzeRenameSafetyAsync(PassContext context)
        {
            context.RenameSafetyAnalysis = null;
            if (!_passes.Any(pass => string.Equals(
                    pass.CliName,
                    "rename",
                    StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            var options = context.GetOptions<RenamerOptions>();
            Console.WriteLine($"[+] Analyzing rename safety ({options.SafetyMode.ToString().ToLowerInvariant()})...");

            var analysis = await RoXRenamer.ReflectionContractAnalyzer.AnalyzeAsync(
                context.Solution,
                options.SafetyMode,
                context.CancellationToken);
            context.RenameSafetyAnalysis = analysis;

            Console.WriteLine(
                $"[+] Rename safety: preserving {analysis.PreservedSymbolKeys.Count} name contract(s); "
                + $"{analysis.Diagnostics.Count} unresolved contract diagnostic(s)");

            foreach (var diagnostic in analysis.Diagnostics)
            {
                var location = string.IsNullOrWhiteSpace(diagnostic.FilePath)
                    ? string.Empty
                    : $" ({diagnostic.FilePath})";
                Console.WriteLine($"[!] {diagnostic.Id}: {diagnostic.Message}{location}");
            }

            if (!string.IsNullOrWhiteSpace(options.SafetyReportPath))
            {
                RoXRenamer.RenameSafetyReportDocument.FromAnalysis(analysis)
                    .Save(options.SafetyReportPath);
                Console.WriteLine($"[+] Wrote rename safety report: {options.SafetyReportPath}");
            }
        }

        public static ObfuscationPipeline Build(
            IReadOnlyList<IObfuscationPass> registry,
            IReadOnlyList<string>? enableOnly = null,
            IReadOnlyList<string>? disable = null)
        {
            if (enableOnly is { Count: > 0 } && disable is { Count: > 0 })
            {
                throw new ArgumentException(
                    "--enable and --disable cannot be used together.");
            }

            var knownNames = new HashSet<string>(
                registry.Select(pass => pass.CliName),
                StringComparer.OrdinalIgnoreCase);

            ValidatePassNames(enableOnly, knownNames, "enable");
            ValidatePassNames(disable, knownNames, "disable");

            List<IObfuscationPass> selected;

            if (enableOnly != null && enableOnly.Count > 0)
            {
                // Only run explicitly enabled passes, in registry order
                var enableSet = new HashSet<string>(enableOnly, StringComparer.OrdinalIgnoreCase);
                selected = registry.Where(p => enableSet.Contains(p.CliName)).ToList();
            }
            else if (disable != null && disable.Count > 0)
            {
                // Run all defaults minus disabled
                var disableSet = new HashSet<string>(disable, StringComparer.OrdinalIgnoreCase);
                selected = registry.Where(p => p.EnabledByDefault && !disableSet.Contains(p.CliName)).ToList();
            }
            else
            {
                // Run all defaults
                selected = registry.Where(p => p.EnabledByDefault).ToList();
            }

            return new ObfuscationPipeline(selected);
        }

        private static void ValidatePassNames(
            IReadOnlyList<string>? names,
            HashSet<string> knownNames,
            string optionName)
        {
            if (names == null)
                return;

            var unknown = names
                .Where(name => !knownNames.Contains(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (unknown.Length > 0)
            {
                throw new ArgumentException(
                    $"Unknown pass name(s) for --{optionName}: {string.Join(", ", unknown)}. "
                    + $"Known passes: {string.Join(", ", knownNames.OrderBy(name => name, StringComparer.OrdinalIgnoreCase))}.");
            }
        }

        /// <summary>
        /// The built-in registry with custom passes placed by phase: each one runs after
        /// the last pass, built-in or custom, whose phase is not later than its own. Custom
        /// passes of one phase therefore keep the order they were given in.
        /// </summary>
        public static IReadOnlyList<IObfuscationPass> CreateRegistry(
            IReadOnlyList<IObfuscationPass>? customPasses)
            => MergeCustomPasses(CreateDefaultRegistry(), customPasses);

        public static IReadOnlyList<IObfuscationPass> MergeCustomPasses(
            IReadOnlyList<IObfuscationPass> registry,
            IReadOnlyList<IObfuscationPass>? customPasses)
        {
            ArgumentNullException.ThrowIfNull(registry);
            if (customPasses == null || customPasses.Count == 0)
                return registry;

            var merged = registry.ToList();
            var names = new HashSet<string>(
                registry.Select(pass => pass.CliName),
                StringComparer.OrdinalIgnoreCase);

            foreach (var pass in customPasses)
            {
                var cliName = pass.CliName;
                if (!IsValidCustomCliName(cliName))
                {
                    throw CustomPasses.PassDiagnostic.Tag(
                        new ArgumentException(
                            $"Custom pass '{pass.GetType().FullName}' has CLI name '{cliName}'. "
                            + "Use lowercase letters, digits and single hyphens, starting with a letter; "
                            + "'all' and 'default' are reserved."),
                        CustomPasses.PassDiagnosticIds.InvalidName);
                }

                if (!names.Add(cliName))
                {
                    throw CustomPasses.PassDiagnostic.Tag(
                        new ArgumentException(
                            $"Custom pass '{pass.GetType().FullName}' reuses the pass name '{cliName}'."),
                        CustomPasses.PassDiagnosticIds.DuplicateName);
                }

                if (!Enum.IsDefined(pass.Phase))
                {
                    throw CustomPasses.PassDiagnostic.Tag(
                        new ArgumentException(
                            $"Custom pass '{cliName}' declares an unknown phase ({(int)pass.Phase})."),
                        CustomPasses.PassDiagnosticIds.UnknownPhase);
                }

                var index = merged.FindLastIndex(existing => existing.Phase <= pass.Phase) + 1;
                merged.Insert(index, pass);
            }

            return merged;
        }

        private static bool IsValidCustomCliName(string? name)
        {
            if (string.IsNullOrEmpty(name)
                || name is "all" or "default"
                || name[0] is < 'a' or > 'z'
                || name[^1] == '-')
            {
                return false;
            }

            for (var i = 1; i < name.Length; i++)
            {
                var c = name[i];
                var valid = c is >= 'a' and <= 'z' or >= '0' and <= '9'
                    || (c == '-' && name[i - 1] != '-');
                if (!valid)
                    return false;
            }

            return true;
        }

        /// <summary>
        /// Why <paramref name="pass"/> would not run under the attribute mode and
        /// <c>--target</c> selectors, or null when it runs. Rename-safety skips are
        /// decided at run time and are not included.
        /// </summary>
        public static string? GetSkipReason(
            IObfuscationPass pass,
            ObfuscationAttributeMode attributeMode,
            TargetSelectorSet targets)
        {
            if (attributeMode != ObfuscationAttributeMode.Ignore)
            {
                if (pass.AttributeTargeting == AttributeTargetingSupport.Unsupported)
                    return "it does not yet support attribute targeting";
                if (pass.AttributeTargeting == AttributeTargetingSupport.GlobalOnly)
                    return "it is a global pass and --attribute-mode is not ignore";
            }

            return GetTargetSkipReason(pass, targets);
        }

        /// <summary>
        /// Why strict <c>--target</c> scoping keeps <paramref name="pass"/> from running,
        /// or null when it runs. A global pass cannot be narrowed, so it runs only when
        /// a <c>*</c> selector applies to it.
        /// </summary>
        public static string? GetTargetSkipReason(IObfuscationPass pass, TargetSelectorSet targets)
        {
            if (targets.IsEmpty)
                return null;
            if (targets.For(pass.CliName).Count == 0)
                return "no --target applies to it";
            if (pass.AttributeTargeting != AttributeTargetingSupport.Targetable && !targets.CoversEverything(pass.CliName))
                return $"it rewrites the whole solution; add --target {pass.CliName}=* to run it";
            return null;
        }

        public static IReadOnlyList<IObfuscationPass> CreateDefaultRegistry()
        {
            return new List<IObfuscationPass>
            {
                new CodeFixes.FixUnbracedIfStatementsPass(),
                new AssemblyVersion.AssemblyInformationRandomizerPass(),

                // Code-generating passes run first so their helper documents are
                // available to the later structural and naming passes.
                new VMObfuscation.VMObfuscationPass(),
                new PInvoke.PInvokeObfuscationPass(),
                new MethodMultiplexing.MethodMultiplexingPass(),
                new DelegateProxy.DelegateProxyObfuscationPass(),
                new CoordinatedState.CoordinatedStatePass(),
                new RuntimeArithmetic.RuntimeArithmeticPass(),
                new EncodedLocals.EncodedIntegerLocalsPass(),
                new StringEncryption.StringEncryptionPass(),
                new ConstantEncoding.ConstantEncodingPass(),

                new ControlFlow.OpaquePredicateObfuscationPass(),
                new ControlFlow.ControlFlowObfuscationPass(),
                new NamespaceFlattening.NamespaceFlattenObfuscationPass(),
                new RoXRenamer.RenamerPass(),
            };
        }
    }
}
