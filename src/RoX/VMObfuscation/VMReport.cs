using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace RoX.VMObfuscation;

public sealed record VMMethodReport(
    string Project, string Method, string File, int Line,
    string Status, string Reason, string? Frontend = null, int BytecodeBytes = 0);

/// <summary>Method-declaration coverage, not a proof of runtime equivalence.</summary>
public sealed class VMReport
{
    public int SchemaVersion => 1;
    public List<VMMethodReport> Methods { get; } = new();
    public int Considered => Methods.Count;
    public int Virtualized => Methods.Count(m => m.Status == "virtualized");
    public IReadOnlyDictionary<string, int> Counts => Methods
        .GroupBy(m => m.Status).OrderBy(g => g.Key)
        .ToDictionary(g => g.Key, g => g.Count());

    public void Save(string path)
    {
        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, JsonSerializer.Serialize(this, new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        }));
    }
}
