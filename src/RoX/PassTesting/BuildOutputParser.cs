using RoX.CustomPasses;
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace RoX.PassTesting
{
    /// <summary>Reads the error lines of <c>dotnet build</c> console output.</summary>
    internal static class BuildOutputParser
    {
        // path(line,col): error CS0103: message [project]
        // path(line,col,endLine,endCol): error CS0103: message [project]
        private static readonly Regex Located = new(
            @"^\s*(?<file>[^\s].*?)\((?<line>\d+),(?<column>\d+)(?:,\d+,\d+)?\)\s*:\s*error\s+(?<id>[A-Za-z]+\d+)\s*:\s*(?<message>.*?)(?:\s+\[[^\]]+\])?\s*$",
            RegexOptions.CultureInvariant);

        // path : error NU1101: message [project]   or   MSBUILD : error MSB1009: message
        private static readonly Regex Unlocated = new(
            @"^\s*(?<file>[^\s].*?)\s*:\s*error\s+(?<id>[A-Za-z]+\d+)\s*:\s*(?<message>.*?)(?:\s+\[[^\]]+\])?\s*$",
            RegexOptions.CultureInvariant);

        /// <param name="mapPath">Rewrites a reported path, e.g. from a scratch copy to the kept output.</param>
        public static IReadOnlyList<PassDiagnostic> ParseErrors(string output, string stage, Func<string, string>? mapPath = null)
        {
            var diagnostics = new List<PassDiagnostic>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var rawLine in output.Split('\n'))
            {
                var line = rawLine.TrimEnd('\r');
                PassDiagnostic? diagnostic = null;

                var located = Located.Match(line);
                if (located.Success)
                {
                    diagnostic = PassDiagnostic.Error(located.Groups["id"].Value, stage, located.Groups["message"].Value) with
                    {
                        File = Map(located.Groups["file"].Value, mapPath),
                        Line = int.Parse(located.Groups["line"].Value, System.Globalization.CultureInfo.InvariantCulture),
                        Column = int.Parse(located.Groups["column"].Value, System.Globalization.CultureInfo.InvariantCulture),
                    };
                }
                else
                {
                    var unlocated = Unlocated.Match(line);
                    if (unlocated.Success)
                    {
                        var file = unlocated.Groups["file"].Value;
                        diagnostic = PassDiagnostic.Error(unlocated.Groups["id"].Value, stage, unlocated.Groups["message"].Value) with
                        {
                            File = string.Equals(file, "MSBUILD", StringComparison.OrdinalIgnoreCase) ? null : Map(file, mapPath),
                        };
                    }
                }

                if (diagnostic != null && seen.Add(diagnostic.ToDisplayString()))
                    diagnostics.Add(diagnostic);
            }

            return diagnostics;
        }

        private static string Map(string path, Func<string, string>? mapPath)
            => mapPath == null ? path.Trim() : mapPath(path.Trim());
    }
}
