// A small fixture for `RoX test-pass`. It prints the same lines on every run, so
// its output can be compared before and after a pass. Keep it deterministic:
// no clocks, no randomness, no machine-specific paths.

using System;
using System.Collections.Generic;
using System.Text;

namespace Demo
{
    public static class Program
    {
        private const int Limit = 40;

        public static int Main(string[] args)
        {
            Console.WriteLine("checksum " + Checksum(Limit));
            Console.WriteLine("classify " + string.Join(",", ClassifyAll(new[] { -3, 0, 7, 12, 99 })));
            Console.WriteLine("flags " + Describe(true, false));
            Console.WriteLine("words " + Reverse("pass test kit"));

            var exitCode = args.Length > 0 && args[0] == "fail" ? 3 : 0;
            return exitCode;
        }

        private static int Checksum(int limit)
        {
            var total = 0;
            for (var i = 0; i < limit; i++)
            {
                if (i % 3 == 0) { total += i * 2; } else { total -= 1; }
                if (i is > 5 and < 9) { total += 100; } else { total += 1; }
            }
            return total;
        }

        private static IEnumerable<string> ClassifyAll(int[] values)
        {
            foreach (var value in values)
            {
                if (value < 0) { yield return "negative"; }
                else if (value == 0) { yield return "zero"; }
                else if (value > 10) { yield return "large"; } else { yield return "small"; }
            }
        }

        private static string Describe(bool first, bool second)
        {
            var enabled = true;
            if (first && !second) { enabled = false; } else { enabled = true; }
            return enabled ? "on" : "off";
        }

        private static string Reverse(string text)
        {
            var builder = new StringBuilder();
            var words = text.Split(' ');
            for (var i = words.Length - 1; i >= 0; i--)
            {
                if (builder.Length > 0) { builder.Append(' '); }
                builder.Append(words[i]);
            }
            return builder.ToString();
        }
    }
}
