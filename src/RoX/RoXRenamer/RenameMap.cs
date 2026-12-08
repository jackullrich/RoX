using Microsoft.CodeAnalysis.CSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RoX.RoXRenamer
{
    public sealed class RenameMapDocument
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        public int Version { get; set; } = 1;
        public string Tool { get; set; } = "RoX";
        public string Mode { get; set; } = "random";
        public string? SeedHash { get; set; }
        public List<RenameMapEntry> Entries { get; set; } = new();

        public static RenameMapDocument Load(string path)
        {
            var map = JsonSerializer.Deserialize<RenameMapDocument>(
                File.ReadAllText(path), JsonOptions)
                ?? throw new InvalidOperationException($"Rename map '{path}' was empty or invalid.");

            map.Validate();
            return map;
        }

        public void Save(string path)
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
        }

        public Dictionary<string, RenameMapEntry> ToEntryLookup()
        {
            return Entries.ToDictionary(entry => entry.SymbolKey, StringComparer.Ordinal);
        }

        public void Validate()
        {
            if (Version != 1)
                throw new InvalidOperationException($"Unsupported rename map version '{Version}'.");

            if (!string.Equals(Tool, "RoX", StringComparison.Ordinal))
                throw new InvalidOperationException($"Unsupported rename map tool '{Tool}'.");

            var duplicateKeys = Entries.GroupBy(e => e.SymbolKey, StringComparer.Ordinal)
                .FirstOrDefault(g => g.Count() > 1);
            if (duplicateKeys != null)
                throw new InvalidOperationException($"Duplicate rename map symbol key '{duplicateKeys.Key}'.");

            var duplicateNames = Entries.GroupBy(e => e.NewName, StringComparer.Ordinal)
                .FirstOrDefault(g => g.Count() > 1);
            if (duplicateNames != null)
                throw new InvalidOperationException($"Duplicate rename map new name '{duplicateNames.Key}'.");

            foreach (var entry in Entries)
            {
                if (string.IsNullOrWhiteSpace(entry.SymbolKey))
                    throw new InvalidOperationException("Rename map contains an entry without a symbolKey.");

                if (!SyntaxFacts.IsValidIdentifier(entry.NewName))
                    throw new InvalidOperationException($"Rename map contains invalid identifier '{entry.NewName}'.");
            }
        }

        public static string? ComputeSeedHash(string? seed)
        {
            if (string.IsNullOrWhiteSpace(seed))
                return null;

            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
            return "sha256:" + Convert.ToHexString(bytes).ToLowerInvariant();
        }
    }

    public sealed class RenameMapEntry
    {
        public string SymbolKey { get; set; } = "";
        public string Kind { get; set; } = "";
        public string Category { get; set; } = "";
        public string OriginalName { get; set; } = "";
        public string OriginalDisplay { get; set; } = "";
        public string NewName { get; set; } = "";
    }
}
