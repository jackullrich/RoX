using System.Linq;
using RoX;
using Xunit;

namespace RoX.Tests;

// RNG is a global static; isolate these tests so a seed set here can't bleed into
// (or be perturbed by) the pass-based tests running in parallel.
[CollectionDefinition("Global RNG", DisableParallelization = true)]
public class GlobalRngCollection { }

[Collection("Global RNG")]
public class RngSeedTests
{
    private static int[] CaptureInts(int count) =>
        Enumerable.Range(0, count).Select(_ => RNG.NextInt32(int.MaxValue)).ToArray();

    [Fact]
    public void Seed_ProducesReproducibleSequence()
    {
        try
        {
            RNG.Seed(20260612);
            var first = CaptureInts(32);

            RNG.Seed(20260612);
            var second = CaptureInts(32);

            Assert.Equal(first, second);

            RNG.Seed(7);
            Assert.NotEqual(first, CaptureInts(32));
        }
        finally
        {
            RNG.Reset();
        }
    }

    [Fact]
    public void NextBytesAndGuid_AreReproducibleUnderSeed()
    {
        try
        {
            RNG.Seed(99);
            var bytesA = new byte[16];
            RNG.NextBytes(bytesA);
            var guidA = RNG.NextGuid();

            RNG.Seed(99);
            var bytesB = new byte[16];
            RNG.NextBytes(bytesB);
            var guidB = RNG.NextGuid();

            Assert.Equal(bytesA, bytesB);
            Assert.Equal(guidA, guidB);
        }
        finally
        {
            RNG.Reset();
        }
    }

    [Fact]
    public void Reset_RestoresNonDeterministicGenerator()
    {
        try
        {
            RNG.Seed(123);
            Assert.True(RNG.IsSeeded);

            RNG.Reset();
            Assert.False(RNG.IsSeeded);
        }
        finally
        {
            RNG.Reset();
        }
    }
}
