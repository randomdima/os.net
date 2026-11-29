using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.Intrinsics;
using System.Threading;

namespace OsNet.Apps.RuntimeBench
{
    /// <summary>
    /// <c>runtimebench [--runs=N] [--scale=F] [--list] [PREFIX...]</c>: every benchmark (or those whose names start with a
    /// prefix) is warmed up, then timed <c>--runs</c> times over a fixed iteration count; one line each with the median,
    /// the range and the checksum of its result.
    /// </summary>
    /// <remarks>
    /// <para>Exit code 1 if a benchmark's checksum differs between its runs: each run must do the same work. The checksums
    /// are also equal on every runtime, so a comparison of logs shows both did it.</para>
    /// <para>Warm-up calls each benchmark until tiering has had its chance on both runtimes (CoreCLR's call-counting
    /// delay and threshold, os.net's threshold), with pauses for the background compilations.</para>
    /// </remarks>
    public static class Program
    {
        private const int WarmupRounds = 3;
        private const int WarmupCalls = 40;
        private const int WarmupPauseMilliseconds = 120;

        public static int Main(string[] args)
        {
            int runs = 5;
            double scale = 1;
            bool list = false;
            var prefixes = new List<string>();
            foreach (string arg in args)
            {
                if (arg.StartsWith("--runs=", StringComparison.Ordinal))
                    runs = Math.Max(1, int.Parse(arg.AsSpan(7), CultureInfo.InvariantCulture));
                else if (arg.StartsWith("--scale=", StringComparison.Ordinal))
                    scale = double.Parse(arg.AsSpan(8), CultureInfo.InvariantCulture);
                else if (arg == "--list")
                    list = true;
                else
                    prefixes.Add(arg);
            }

            var selected = new List<Benchmark>();
            foreach (Benchmark benchmark in Benchmarks.All)
            {
                if (prefixes.Count == 0 || prefixes.Exists(p => benchmark.Name.StartsWith(p, StringComparison.Ordinal)))
                    selected.Add(benchmark);
            }
            if (list)
            {
                foreach (Benchmark benchmark in selected)
                    Console.WriteLine(benchmark.Name);
                return 0;
            }

            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"runtimebench: .NET {Environment.Version}, {Environment.ProcessorCount} CPUs, Vector128 {Vector128.IsHardwareAccelerated}, Vector256 {Vector256.IsHardwareAccelerated}, Vector512 {Vector512.IsHardwareAccelerated}; {selected.Count} benchmarks, {runs} runs, scale {scale}"));
            int unstable = 0;
            var total = Stopwatch.StartNew();
            foreach (Benchmark benchmark in selected)
            {
                if (!Measure(benchmark, runs, scale))
                    unstable++;
            }
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"runtimebench: done in {total.Elapsed.TotalSeconds:F1} s; {unstable} unstable"));
            return unstable == 0 ? 0 : 1;
        }

        /// <returns>Whether every run produced the same checksum.</returns>
        private static bool Measure(Benchmark benchmark, int runs, double scale)
        {
            benchmark.Prepare?.Invoke();
            int iterations = Math.Max(1, (int)(benchmark.Iterations * scale));
            int warmupIterations = Math.Max(1, iterations / 200);
            for (int round = 0; round < WarmupRounds; round++)
            {
                for (int call = 0; call < WarmupCalls; call++)
                    benchmark.Run(warmupIterations);
                Thread.Sleep(WarmupPauseMilliseconds);
            }

            var nanoseconds = new double[runs];
            long checksum = 0;
            bool stable = true;
            for (int run = 0; run < runs; run++)
            {
                long started = Stopwatch.GetTimestamp();
                long result = benchmark.Run(iterations);
                long elapsed = Stopwatch.GetTimestamp() - started;
                nanoseconds[run] = elapsed * 1e9 / Stopwatch.Frequency / iterations;
                if (run == 0)
                    checksum = result;
                else if (result != checksum)
                    stable = false;
            }
            Array.Sort(nanoseconds);
            double median = nanoseconds[runs / 2];
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"runtimebench: {benchmark.Name,-30} {median,10:F2} ns/op  [{nanoseconds[0]:F2} - {nanoseconds[runs - 1]:F2}] x{runs} n={iterations} checksum {checksum:x}{(stable ? "" : " UNSTABLE")}"));
            return stable;
        }
    }

    /// <param name="Run">Does <c>iterations</c> operations and returns a checksum of their results.</param>
    /// <param name="Iterations">Operations per timed run: about 20-40 ms on stock .NET on a current desktop CPU.</param>
    /// <param name="Prepare">Runs once before warm-up: builds inputs and runs the class constructors the benchmark touches.</param>
    public sealed record Benchmark(string Name, Func<int, long> Run, int Iterations, Action? Prepare = null);
}
