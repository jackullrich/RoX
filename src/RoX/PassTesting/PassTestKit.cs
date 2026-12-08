using Microsoft.CodeAnalysis;
using RoX.CustomPasses;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace RoX.PassTesting
{
    /// <summary>Settings for <see cref="PassTestKit.RunInMemoryAsync"/>.</summary>
    public sealed record PassTestKitOptions
    {
        public int Seed { get; init; } = 1337;
        public ObfuscationAttributeMode AttributeMode { get; init; } = ObfuscationAttributeMode.Ignore;
        public TargetSelectorSet Targets { get; init; } = TargetSelectorSet.Empty;
        public SymbolFilterConfig SymbolFilter { get; init; } = new();

        /// <summary>
        /// Called on each fresh context before the run, for <see cref="PassContext.SetPassSettings"/>
        /// and <see cref="PassContext.SetOptions{T}"/>.
        /// </summary>
        public Action<PassContext>? Configure { get; init; }
    }

    /// <summary>The result of <see cref="PassTestKit.RunInMemoryAsync"/>.</summary>
    public sealed record InMemoryPassTestResult
    {
        /// <summary>The solution after the first run, or null when it failed.</summary>
        public Solution? Output { get; init; }

        /// <summary>Documents (as <c>project/path-or-name</c>) the first run changed or added.</summary>
        public IReadOnlyList<string> ChangedDocuments { get; init; } = Array.Empty<string>();

        /// <summary>Documents whose text differed between the two runs, or that only one run produced.</summary>
        public IReadOnlyList<string> NondeterministicDocuments { get; init; } = Array.Empty<string>();

        /// <summary>Compiler errors of the input (<c>fixture</c>) and of the output (<c>outputBuild</c>).</summary>
        public IReadOnlyList<PassDiagnostic> CompileErrors { get; init; } = Array.Empty<PassDiagnostic>();

        /// <summary>Everything that went wrong, including <see cref="CompileErrors"/>.</summary>
        public IReadOnlyList<PassDiagnostic> Diagnostics { get; init; } = Array.Empty<PassDiagnostic>();

        public bool Ok => Output != null && Diagnostics.All(diagnostic => !diagnostic.IsError);
    }

    /// <summary>
    /// The in-memory half of the test kit, for xUnit tests of a pass. It runs the passes
    /// twice on the same input with the same seed, compares every document, and compiles
    /// the result with Roslyn. It runs in the calling process, so it cannot see
    /// nondeterminism that only shows between processes (string hash codes, for example)
    /// and does not check anything on disk; <c>RoX test-pass</c> does both. Behaviour
    /// checks are the caller's: it owns the entry point. RNG is global, so do not run this
    /// concurrently with other code that uses <see cref="RNG"/>.
    /// </summary>
    public static class PassTestKit
    {
        /// <param name="createPasses">
        /// Creates the passes. It is called once per run so instance state cannot leak from
        /// the first run into the second. Every pass returned runs, ordered by phase.
        /// </param>
        public static async Task<InMemoryPassTestResult> RunInMemoryAsync(
            Solution input,
            Func<IReadOnlyList<IObfuscationPass>> createPasses,
            PassTestKitOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(input);
            ArgumentNullException.ThrowIfNull(createPasses);
            options ??= new PassTestKitOptions();

            var diagnostics = new List<PassDiagnostic>();
            var inputErrors = await GetCompileErrorsAsync(input, PassDiagnosticStages.Fixture, cancellationToken);
            if (inputErrors.Count > 0)
            {
                diagnostics.Add(PassDiagnostic.Error(
                    PassDiagnosticIds.FixtureFailed,
                    PassDiagnosticStages.Fixture,
                    "The input does not compile before any pass runs; passes skip unresolved code, so the test would prove nothing."));
                diagnostics.AddRange(inputErrors);
                return new InMemoryPassTestResult { CompileErrors = inputErrors, Diagnostics = diagnostics };
            }

            var first = await RunOnceAsync(input, createPasses, options, cancellationToken);
            if (first.Failure != null)
            {
                diagnostics.Add(first.Failure);
                return new InMemoryPassTestResult { Diagnostics = diagnostics };
            }

            var second = await RunOnceAsync(input, createPasses, options, cancellationToken);
            var nondeterministic = new List<string>();
            if (second.Failure != null)
            {
                diagnostics.Add(second.Failure);
                diagnostics.Add(PassDiagnostic.Error(
                    PassDiagnosticIds.Nondeterministic,
                    PassDiagnosticStages.Deterministic,
                    "The first run succeeded and the second, with the same seed, failed."));
            }
            else
            {
                var firstTexts = await GetTextsAsync(first.Solution!, cancellationToken);
                var secondTexts = await GetTextsAsync(second.Solution!, cancellationToken);
                foreach (var key in firstTexts.Keys.Union(secondTexts.Keys).OrderBy(key => key, StringComparer.Ordinal))
                {
                    if (!firstTexts.TryGetValue(key, out var a) || !secondTexts.TryGetValue(key, out var b) || a != b)
                    {
                        nondeterministic.Add(key);
                        diagnostics.Add(PassDiagnostic.Error(
                            PassDiagnosticIds.Nondeterministic,
                            PassDiagnosticStages.Deterministic,
                            $"Two runs with seed {options.Seed} produced different text for {key}."));
                    }
                }
            }

            var inputTexts = await GetTextsAsync(input, cancellationToken);
            var outputTexts = await GetTextsAsync(first.Solution!, cancellationToken);
            var changed = outputTexts
                .Where(entry => !inputTexts.TryGetValue(entry.Key, out var original) || original != entry.Value)
                .Select(entry => entry.Key)
                .Concat(inputTexts.Keys.Where(key => !outputTexts.ContainsKey(key)))
                .OrderBy(key => key, StringComparer.Ordinal)
                .ToList();
            if (changed.Count == 0)
            {
                diagnostics.Add(PassDiagnostic.Error(
                    PassDiagnosticIds.NoChange,
                    PassDiagnosticStages.Run,
                    "The passes changed no document, so nothing was tested."));
            }

            var outputErrors = await GetCompileErrorsAsync(first.Solution!, PassDiagnosticStages.OutputBuild, cancellationToken);
            diagnostics.AddRange(outputErrors);

            return new InMemoryPassTestResult
            {
                Output = first.Solution,
                ChangedDocuments = changed,
                NondeterministicDocuments = nondeterministic,
                CompileErrors = outputErrors,
                Diagnostics = diagnostics,
            };
        }

        private sealed record RunResult(Solution? Solution, PassDiagnostic? Failure);

        private static async Task<RunResult> RunOnceAsync(
            Solution input,
            Func<IReadOnlyList<IObfuscationPass>> createPasses,
            PassTestKitOptions options,
            CancellationToken cancellationToken)
        {
            var passes = createPasses()
                .Select((pass, index) => (pass, index))
                .OrderBy(entry => entry.pass.Phase)
                .ThenBy(entry => entry.index)
                .Select(entry => entry.pass)
                .ToList();
            var pipeline = ObfuscationPipeline.Build(passes, passes.Select(pass => pass.CliName).ToList());
            var context = new PassContext
            {
                Solution = input,
                CancellationToken = cancellationToken,
                AttributeMode = options.AttributeMode,
                Targets = options.Targets,
                SymbolFilter = options.SymbolFilter,
            };
            options.Configure?.Invoke(context);

            RNG.Seed(options.Seed);
            try
            {
                await pipeline.ExecuteAsync(context);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new RunResult(null, RunReport.DescribeRunFailure(ex, context.FailedPass, customPasses: null));
            }
            finally
            {
                RNG.Reset();
            }

            var skipped = context.PassResults.FirstOrDefault(result => !result.Ran);
            if (skipped != null)
            {
                return new RunResult(null, PassDiagnostic.Error(
                    PassDiagnosticIds.PassSkipped,
                    PassDiagnosticStages.Run,
                    $"Pass '{skipped.CliName}' did not run: {skipped.SkipReason}.") with { Pass = skipped.CliName });
            }

            return new RunResult(context.Solution, null);
        }

        private static async Task<Dictionary<string, string>> GetTextsAsync(Solution solution, CancellationToken cancellationToken)
        {
            // Both runs start from the same input, so the project order is the same; the index
            // keeps the projects of a multi-target load apart, and the counter documents
            // that share a name.
            var texts = new Dictionary<string, string>(StringComparer.Ordinal);
            var projectIndex = 0;
            foreach (var projectId in solution.ProjectIds)
            {
                var project = solution.GetProject(projectId)!;
                projectIndex++;
                foreach (var document in project.Documents)
                {
                    var baseKey = $"{project.Name}#{projectIndex}/{document.FilePath ?? document.Name}";
                    var key = baseKey;
                    for (var occurrence = 2; texts.ContainsKey(key); occurrence++)
                        key = baseKey + "#" + occurrence;
                    texts[key] = (await document.GetTextAsync(cancellationToken)).ToString();
                }
            }

            return texts;
        }

        private static async Task<List<PassDiagnostic>> GetCompileErrorsAsync(
            Solution solution,
            string stage,
            CancellationToken cancellationToken)
        {
            var errors = new List<PassDiagnostic>();
            foreach (var project in solution.Projects.OrderBy(project => project.Name, StringComparer.Ordinal))
            {
                var compilation = await project.GetCompilationAsync(cancellationToken);
                if (compilation == null)
                    continue;

                errors.AddRange(compilation.GetDiagnostics(cancellationToken)
                    .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                    .Select(diagnostic => PassDiagnostic.FromRoslyn(diagnostic, stage)));
            }

            return errors;
        }
    }
}
