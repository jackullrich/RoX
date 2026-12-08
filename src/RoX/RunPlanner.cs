using Microsoft.CodeAnalysis;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace RoX
{
    /// <summary>
    /// <c>--plan</c>: loads every solution, resolves the <c>--target</c> selectors and
    /// reports which passes would run, as JSON, without producing output. Loading
    /// happens in a temporary copy because MSBuild's design-time evaluation can write
    /// under <c>obj/</c>, so the source tree is never touched.
    /// </summary>
    internal static class RunPlanner
    {
        // Enough for an agent to verify a glob without flooding its context.
        internal const int MaxListedMatches = 200;

        internal sealed record ProjectPlan(string Name, string? Path, int Documents);

        internal sealed record SolutionPlan(string Path, IReadOnlyList<ProjectPlan> Projects);

        internal sealed record PassPlan(string Name, bool Runs, string? SkipReason, IReadOnlyList<string> Targets);

        internal sealed record TargetPlan(
            string Selector,
            string? Pass,
            TargetSelectorKind Kind,
            bool Matched,
            int MatchCount,
            IReadOnlyList<string> Matches,
            IReadOnlyList<string> Suggestions);

        internal sealed record RunPlan(
            int Version,
            bool Ok,
            IReadOnlyList<SolutionPlan> Solutions,
            IReadOnlyList<PassPlan> Passes,
            IReadOnlyList<TargetPlan> Targets);

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        };

        public static async Task<RunPlan> CreateAsync(
            string sourceDirectory,
            ObfuscationPipeline pipeline,
            ObfuscationAttributeMode attributeMode,
            TargetSelectorSet targets,
            CancellationToken cancellationToken)
        {
            var copy = Path.Combine(Path.GetTempPath(), "rox-plan-" + Guid.NewGuid().ToString("N"));
            try
            {
                Program.CopyDirectory(sourceDirectory, copy);
                var solutions = new List<SolutionPlan>();
                foreach (var solutionPath in Program.FindSolutions(copy))
                {
                    await RoXEngine.OpenSolutionAsync(
                        solutionPath,
                        async (_, solution) =>
                        {
                            await targets.ResolveAsync(solution, copy, cancellationToken);
                            solutions.Add(new SolutionPlan(
                                Relative(copy, solutionPath),
                                solution.Projects
                                    .Where(project => project.Language == LanguageNames.CSharp)
                                    .OrderBy(project => project.Name, StringComparer.OrdinalIgnoreCase)
                                    .Select(project => new ProjectPlan(
                                        project.Name,
                                        project.FilePath == null ? null : Relative(copy, project.FilePath),
                                        project.DocumentIds.Count))
                                    .ToList()));
                        },
                        cancellationToken);
                }

                var unmatched = targets.Unmatched.ToHashSet();
                return new RunPlan(
                    Version: 1,
                    Ok: solutions.Count > 0 && unmatched.Count == 0,
                    solutions,
                    pipeline.Passes
                        .Select(pass => ObfuscationPipeline.GetSkipReason(pass, attributeMode, targets) is { } reason
                            ? new PassPlan(pass.CliName, false, reason, Array.Empty<string>())
                            : new PassPlan(pass.CliName, true, null, targets.For(pass.CliName).Select(selector => selector.Text).ToList()))
                        .ToList(),
                    targets.Selectors
                        .Select(selector =>
                        {
                            var matches = targets.GetMatches(selector);
                            return new TargetPlan(
                                selector.Text,
                                selector.Pass,
                                selector.Kind,
                                !unmatched.Contains(selector),
                                matches.Count,
                                matches.Take(MaxListedMatches).ToList(),
                                targets.GetSuggestions(selector).Take(10).ToList());
                        })
                        .ToList());
            }
            finally
            {
                try
                {
                    if (Directory.Exists(copy))
                        Directory.Delete(copy, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Console.Error.WriteLine($"[!] Could not delete plan copy {copy}: {ex.Message}");
                }
            }
        }

        public static string ToJson(RunPlan plan) => JsonSerializer.Serialize(plan, JsonOptions);

        private static string Relative(string root, string path)
            => Path.GetRelativePath(root, path).Replace('\\', '/');
    }
}
