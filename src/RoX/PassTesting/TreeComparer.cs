using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace RoX.PassTesting
{
    /// <summary>One file that differs between two directory trees.</summary>
    /// <param name="Path">Relative path with forward slashes.</param>
    /// <param name="Kind"><c>different</c>, <c>onlyInFirst</c> or <c>onlyInSecond</c>.</param>
    /// <param name="Line">First differing line (1-based) for a <c>different</c> file.</param>
    public sealed record TreeDifference(string Path, string Kind, int? Line);

    /// <summary>Byte-for-byte comparison of two directory trees, ignoring build output.</summary>
    internal static class TreeComparer
    {
        private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
        {
            "bin", "obj", ".vs",
        };

        public static IReadOnlyList<TreeDifference> Compare(
            string first,
            string second,
            IReadOnlySet<string>? ignoredFiles = null)
        {
            var left = ListFiles(first);
            var right = ListFiles(second);
            var differences = new List<TreeDifference>();

            foreach (var path in left.Keys.Union(right.Keys, StringComparer.Ordinal).OrderBy(path => path, StringComparer.Ordinal))
            {
                if (ignoredFiles?.Contains(path) == true)
                    continue;

                var inLeft = left.TryGetValue(path, out var leftPath);
                var inRight = right.TryGetValue(path, out var rightPath);
                if (!inLeft)
                {
                    differences.Add(new TreeDifference(path, "onlyInSecond", null));
                    continue;
                }

                if (!inRight)
                {
                    differences.Add(new TreeDifference(path, "onlyInFirst", null));
                    continue;
                }

                var leftBytes = File.ReadAllBytes(leftPath!);
                var rightBytes = File.ReadAllBytes(rightPath!);
                if (!leftBytes.AsSpan().SequenceEqual(rightBytes))
                    differences.Add(new TreeDifference(path, "different", FirstDifferentLine(leftBytes, rightBytes)));
            }

            return differences;
        }

        /// <summary>Copies a tree, leaving out <c>bin</c>, <c>obj</c> and <c>.vs</c> directories.</summary>
        public static void CopyWithoutBuildOutput(string source, string destination)
        {
            Directory.CreateDirectory(destination);
            foreach (var file in Directory.GetFiles(source))
                File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);

            foreach (var directory in Directory.GetDirectories(source))
            {
                var name = Path.GetFileName(directory);
                if (!SkippedDirectories.Contains(name))
                    CopyWithoutBuildOutput(directory, Path.Combine(destination, name));
            }
        }

        private static Dictionary<string, string> ListFiles(string root)
        {
            var files = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!Directory.Exists(root))
                return files;

            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                var directory = pending.Pop();
                foreach (var file in Directory.GetFiles(directory))
                    files[Path.GetRelativePath(root, file).Replace('\\', '/')] = file;

                foreach (var child in Directory.GetDirectories(directory))
                {
                    if (!SkippedDirectories.Contains(Path.GetFileName(child)))
                        pending.Push(child);
                }
            }

            return files;
        }

        private static int FirstDifferentLine(byte[] left, byte[] right)
        {
            var leftLines = Encoding.UTF8.GetString(left).Split('\n');
            var rightLines = Encoding.UTF8.GetString(right).Split('\n');
            var count = Math.Min(leftLines.Length, rightLines.Length);
            for (var i = 0; i < count; i++)
            {
                if (!string.Equals(leftLines[i], rightLines[i], StringComparison.Ordinal))
                    return i + 1;
            }

            return count + 1;
        }
    }
}
