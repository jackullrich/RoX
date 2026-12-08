using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using RoX.VMObfuscation;

internal static class VMBenchmarks
{
    private const int Iterations = 2000;
    private const int Warmup = 1000;
    private const int Trials = 7;

    internal static void Run(Assembly baseline, Assembly output, VMReport coverage,
        int baselineBytes, int outputBytes, string path)
    {
        var results = new List<object>();
        var beforeLoop = Bind<Func<int, int>>(baseline, "IntegerLoop");
        var afterLoop = Bind<Func<int, int>>(output, "IntegerLoop");
        Measure("IntegerLoop", () => beforeLoop(32), () => afterLoop(32));
        var data = Enumerable.Range(0, 128).Select(i => (byte)i).ToArray();
        var beforeBytes = Bind<Func<byte[], int>>(baseline, "ByteChecksum");
        var afterBytes = Bind<Func<byte[], int>>(output, "ByteChecksum");
        Measure("ByteChecksum", () => beforeBytes(data), () => afterBytes(data));
        var beforeMix = Bind<Func<uint, uint>>(baseline, "UnsignedMix");
        var afterMix = Bind<Func<uint, uint>>(output, "UnsignedMix");
        Measure("UnsignedMix", () => beforeMix(uint.MaxValue), () => afterMix(uint.MaxValue));
        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, JsonSerializer.Serialize(new
        {
            schemaVersion = 1, seed = 1337, iterations = Iterations, warmup = Warmup, trials = Trials,
            runtime = RuntimeInformation.FrameworkDescription,
            os = RuntimeInformation.OSDescription, architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            processorCount = Environment.ProcessorCount, stopwatchFrequency = Stopwatch.Frequency,
            tieredCompilation = Environment.GetEnvironmentVariable("DOTNET_TieredCompilation") ?? "runtime-default",
            readyToRun = Environment.GetEnvironmentVariable("DOTNET_ReadyToRun") ?? "runtime-default",
            baselineAssemblyBytes = baselineBytes, transformedAssemblyBytes = outputBytes,
            results,
        }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"Benchmark results: {path}");

        void Measure<T>(string name, Func<T> before, Func<T> after)
        {
            if (!coverage.Methods.Any(m => m.Status == "virtualized" && m.Method.Contains("." + name + "(")))
            {
                results.Add(new { method = name, status = "not-virtualized" });
                return;
            }
            if (!EqualityComparer<T>.Default.Equals(before(), after()))
                throw new InvalidOperationException($"Benchmark behavior mismatch for {name}.");
            for (int i = 0; i < Warmup; i++) { before(); after(); }
            var original = new List<Measurement>();
            var transformed = new List<Measurement>();
            for (int trial = 0; trial < Trials; trial++)
            {
                // Alternate order to reduce systematic first/second measurement bias.
                if (trial % 2 == 0) { original.Add(Time(before)); transformed.Add(Time(after)); }
                else { transformed.Add(Time(after)); original.Add(Time(before)); }
            }
            var b = Summarize(original);
            var a = Summarize(transformed);
            results.Add(new { method = name, status = "measured", baseline = b, virtualized = a,
                medianTimeRatio = a.MedianNanosecondsPerCall / b.MedianNanosecondsPerCall });
            Console.WriteLine($"{name}: baseline {b.MedianNanosecondsPerCall:F1} ns/{b.MedianBytesPerCall:F1} B; VM {a.MedianNanosecondsPerCall:F1} ns/{a.MedianBytesPerCall:F1} B per call");
        }
    }

    private static T Bind<T>(Assembly assembly, string name) where T : Delegate =>
        assembly.GetType("Samples")!.GetMethod(name, BindingFlags.Static | BindingFlags.Public)!
            .CreateDelegate<T>();

    private static Measurement Time<T>(Func<T> action)
    {
        T result = default!;
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < Iterations; i++) result = action();
        long elapsed = Stopwatch.GetTimestamp() - start;
        long bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
        GC.KeepAlive(result);
        return new Measurement(elapsed * (1e9 / Stopwatch.Frequency) / Iterations, (double)bytes / Iterations);
    }

    private static Summary Summarize(List<Measurement> values)
    {
        var time = values.Select(v => v.Nanoseconds).Order().ToArray();
        var bytes = values.Select(v => v.Bytes).Order().ToArray();
        return new Summary(time[Trials / 2], time[0], time[^1], bytes[Trials / 2]);
    }
    private sealed record Measurement(double Nanoseconds, double Bytes);
    private sealed record Summary(double MedianNanosecondsPerCall, double MinNanosecondsPerCall,
        double MaxNanosecondsPerCall, double MedianBytesPerCall);
}
