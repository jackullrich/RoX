using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace RoX.RoXRenamer
{
    public enum RenameMode
    {
        Random,
        Sequential,
        Unicode,
        Reversible
    }

    /// <summary>
    /// Generates unique C#-valid identifiers for renamed symbols.
    /// </summary>
    public sealed class NameGenerator
    {
        private static readonly int[] UnicodeStartChars =
        {
            0x03b1, 0x03b2, 0x03b3, 0x03b4, 0x03b5, 0x03b6, 0x03b7, 0x03b8,
            0x03b9, 0x03ba, 0x03bb, 0x03bc, 0x03bd, 0x03be, 0x03bf, 0x03c0,
            0x03c1, 0x03c3, 0x03c4, 0x03c5, 0x03c6, 0x03c7, 0x03c8, 0x03c9
        };

        private static readonly int[] UnicodePartChars =
        {
            0x03b1, 0x03b2, 0x03b3, 0x03b4, 0x03b5, 0x03b6, 0x03b7, 0x03b8,
            0x03b9, 0x03ba, 0x03bb, 0x03bc, 0x03bd, 0x03be, 0x03bf, 0x03c0,
            0x03c1, 0x03c3, 0x03c4, 0x03c5, 0x03c6, 0x03c7, 0x03c8, 0x03c9,
            0x0030, 0x0031, 0x0032, 0x0033, 0x0034, 0x0035, 0x0036, 0x0037,
            0x0038, 0x0039
        };

        private readonly HashSet<string> _usedNames = new();
        private readonly RenameMode _mode;
        private readonly Random? _random;
        private int _sequentialCounter;
        private int _unicodeCounter;

        public NameGenerator(RenameMode mode = RenameMode.Random, string? seed = null)
        {
            _mode = mode;
            if (!string.IsNullOrWhiteSpace(seed))
                _random = new Random(CreateSeed(seed));
        }

        public string Generate(SymbolCategory category, int length = 10)
        {
            string name;
            do
            {
                name = _mode switch
                {
                    RenameMode.Sequential => GenerateSequentialIdentifier(category),
                    RenameMode.Unicode => GenerateUnicodeIdentifier(),
                    RenameMode.Reversible => GenerateRandomIdentifier(category, length),
                    _ => GenerateRandomIdentifier(category, length),
                };
            } while (!_usedNames.Add(name));

            return name;
        }

        public bool Reserve(string name) => _usedNames.Add(name);

        public void Reset()
        {
            _usedNames.Clear();
            _sequentialCounter = 0;
            _unicodeCounter = 0;
        }

        private string GenerateRandomIdentifier(SymbolCategory category, int length)
        {
            const string firstChars = "abcdefghijklmnopqrstuvwxyz";
            const string restChars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

            var prefix = category switch
            {
                SymbolCategory.Interface => "I",
                SymbolCategory.TypeParameter => "T",
                _ => ""
            };

            Span<char> buffer = stackalloc char[length];
            buffer[0] = firstChars[Next(firstChars.Length)];
            for (int i = 1; i < length; i++)
                buffer[i] = restChars[Next(restChars.Length)];

            return prefix + new string(buffer);
        }

        private string GenerateSequentialIdentifier(SymbolCategory category)
        {
            var prefix = category switch
            {
                SymbolCategory.Interface => "I",
                SymbolCategory.TypeParameter => "T",
                _ => "n"
            };

            return prefix + _sequentialCounter++;
        }

        private string GenerateUnicodeIdentifier()
        {
            var value = _unicodeCounter++;
            var builder = new StringBuilder();
            builder.Append(char.ConvertFromUtf32(UnicodeStartChars[value % UnicodeStartChars.Length]));
            value /= UnicodeStartChars.Length;

            while (value > 0)
            {
                builder.Append(char.ConvertFromUtf32(UnicodePartChars[value % UnicodePartChars.Length]));
                value /= UnicodePartChars.Length;
            }

            return builder.ToString();
        }

        private int Next(int max)
        {
            // With an explicit --rename-seed, use the dedicated deterministic stream (for
            // rename-map parity). Otherwise go through the global RNG so a global --seed
            // makes name generation reproducible too, instead of bypassing it via
            // Random.Shared.
            return _random?.Next(max) ?? RNG.NextInt32(max);
        }

        private static int CreateSeed(string seed)
        {
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
            return BitConverter.ToInt32(bytes, 0);
        }
    }
}
