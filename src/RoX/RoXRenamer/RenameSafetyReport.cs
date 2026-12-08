using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RoX.RoXRenamer
{
    /// <summary>
    /// Stable, machine-readable output for auditing names kept by rename-safety
    /// analysis and contracts that could not be resolved statically.
    /// </summary>
    public sealed class RenameSafetyReportDocument
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new JsonStringEnumConverter() }
        };

        public int Version { get; set; } = 1;
        public string Tool { get; set; } = "RoX";
        public string Mode { get; set; } = "balanced";
        public List<RenameSafetyReportEntry> PreservedSymbols { get; set; } = new();
        public List<RenameSafetyDiagnostic> Diagnostics { get; set; } = new();

        public static RenameSafetyReportDocument FromAnalysis(
            RenameSafetyAnalysisResult analysis)
        {
            ArgumentNullException.ThrowIfNull(analysis);

            return new RenameSafetyReportDocument
            {
                Mode = analysis.Mode.ToString().ToLowerInvariant(),
                PreservedSymbols = analysis.ReasonsBySymbolKey
                    .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => new RenameSafetyReportEntry
                    {
                        SymbolKey = pair.Key,
                        Reasons = pair.Value.ToList()
                    })
                    .ToList(),
                Diagnostics = analysis.Diagnostics.ToList()
            };
        }

        public void Save(string path)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
        }
    }

    public sealed class RenameSafetyReportEntry
    {
        public string SymbolKey { get; set; } = string.Empty;
        public List<RenameSafetyReason> Reasons { get; set; } = new();
    }
}
