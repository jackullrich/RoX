using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;

namespace RoX
{
    public static class RNG
    {
        private static readonly object _sync = new();
        private static Random _random = Random.Shared;
        private static bool _seeded;

        /// <summary>
        /// Seeds all randomness so an obfuscation run is fully reproducible — e.g. to
        /// reproduce a failure from CI logs via <c>--seed</c>. Without a seed, RNG keeps
        /// its default non-deterministic behavior (shared generator + cryptographic
        /// bytes). Reproducibility requires passes to consume RNG in a stable order.
        /// The lock protects the generator state even when callers race for the next value.
        /// </summary>
        public static void Seed(int seed)
        {
            lock (_sync)
            {
                _random = new Random(seed);
                _seeded = true;
            }
        }

        /// <summary>Restores the default non-deterministic generator.</summary>
        public static void Reset()
        {
            lock (_sync)
            {
                _random = Random.Shared;
                _seeded = false;
            }
        }

        public static bool IsSeeded
        {
            get { lock (_sync) { return _seeded; } }
        }

        public static string NextGuid()
        {
            if (!IsSeeded)
                return Guid.NewGuid().ToString();

            // Derive the GUID from the seeded stream so it's reproducible too.
            var buffer = new byte[16];
            NextBytes(buffer);
            return new Guid(buffer).ToString();
        }

        public static string NextVersion()
        {
            return $"{NextInt32(0, 9)}.{NextInt32(0, 9)}.{NextInt32(0, 9)}.{NextInt32(0, 9)}";
        }

        public static void NextBytes(byte[] buffer)
        {
            lock (_sync)
            {
                if (_seeded)
                    _random.NextBytes(buffer);
                else
                    RandomNumberGenerator.Fill(buffer);
            }
        }

        public static string NextString(int len)
        {
            const string chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";
            return new string(Enumerable.Repeat(chars, len)
              .Select(s => s[NextInt32(s.Length)]).ToArray());
        }

        public static void PopulateDistinct(int[] arr)
        {
            var hs = new HashSet<int>();
            Array.Clear(arr, 0, arr.Length);

            for (int i = 0; i < arr.Length; i++)
            {
                int x;
                do
                {
                    x = NextInt32(100000);
                } while (!hs.Add(x));

                arr[i] = x;
            }
        }

        public static uint NextUInt32()
        {
            byte[] buffer = new byte[4];
            NextBytes(buffer);
            return BitConverter.ToUInt32(buffer, 0);
        }

        public static uint NextUInt32(uint max)
        {
            return NextUInt32() % max;
        }

        public static uint NextUInt32(uint min, uint max)
        {
            return (NextUInt32() % (max - min)) + min;
        }

        public static int NextInt32()
        {
            lock (_sync) { return _random.Next(); }
        }

        public static int NextInt32(int max)
        {
            lock (_sync) { return _random.Next(max); }
        }

        public static int NextInt32(int min, int max)
        {
            lock (_sync) { return _random.Next(min, max); }
        }

        public static double NextDouble()
        {
            lock (_sync) { return _random.NextDouble(); }
        }

        public static double NextDouble(double min, double max)
        {
            lock (_sync) { return _random.NextDouble() * (max - min) + min; }
        }

        public static bool CoinFlip()
        {
            return NextDouble() >= 0.5;
        }

        public static bool Roll(int Percent)
        {
            return NextInt32(100) < Percent;
        }

        public static void Shuffle<T>(this IList<T> list)
        {
            for (int i = list.Count - 1; i > 0; i--)
            {
                int j = NextInt32(i + 1);
                (list[i], list[j]) = (list[j], list[i]);
            }
        }

        public static T RandomEnumValue<T>()
        {
            var values = Enum.GetValues(typeof(T));
            return (T)values.GetValue(NextInt32(values.Length))!;
        }

        public static string RandomEnumValueName<T>()
        {
            return Enum.GetName(typeof(T), RandomEnumValue<T>()!)!;
        }
    }
}
