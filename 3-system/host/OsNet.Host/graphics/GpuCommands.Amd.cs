using System;
using System.Diagnostics;
using System.Linq;
using OsNet.Drivers.Amd;
using OsNet.Drivers.Amd.Display;
using OsNet.Drivers.Amd.Firmware;
using OsNet.Drivers.Amd.Gfx;
using OsNet.Drivers.Amd.Memory;
using OsNet.Drivers.Amd.Registers;
using OsNet.Drivers.Display;
using OsNet.Drivers.Amd.Discovery;

namespace OsNet.Host
{
    internal sealed partial class GpuCommands
    {
        /// <summary>The timing generator the firmware's scanout runs on (R1: pipe 0 follows OTG0).</summary>
        private const int FirmwareTimingGenerator = 0;

        private const string AmdUsage = "usage: gpu amd [status|incidents|start [--engines|--queues] [--after-unload]|stop [--unload|--reset-unload]|irq [MS]|bench|" +
                                        "sdma [check|bench|hang [--from=engine|core]]|compute [check|hang [--from=engine|core]]|gfx [check|hang]|metrics [S]|" +
                                        "dry-run [--engines|--queues] [--fail=WHAT] [--unload]]";

        /// <summary>
        /// <c>gpu amd …</c> (<see cref="AmdUsage"/>): GPU-Device-Plan.md R5's driver, R6's engines, R7's queues and R13a's
        /// recovery; <c>dry-run</c> runs the sequence against the driver's model of the 780M, not the GPU.
        /// </summary>
        private void Amd(string[] words)
        {
            var service = (AmdGpuService)services.GetService(typeof(AmdGpuService));
            string command = words.Length > 0 ? words[0] : "status";
            bool queues = words.Skip(1).Contains("--queues");
            bool engines = queues || words.Skip(1).Contains("--engines");
            switch (command)
            {
                case "status":
                    foreach (string line in service.Status())
                        Out.WriteLine($"  {line}");
                    return;
                case "incidents":
                    Incidents(service.Gpu);
                    return;
                case "start":
                    bool afterUnload = words.Skip(1).Contains("--after-unload");
                    Out.WriteLine(service.Start(Out, engines, queues, afterUnload) ? $"gpu: amd: running{(queues ? " with its engines and queues" : engines ? " with its engines" : "")}" : "gpu: amd: not started");
                    return;
                case "stop":
                    service.Stop(Out, words.Skip(1).Contains("--reset-unload") ? EngineStopMode.ResetThenUnload
                        : words.Skip(1).Contains("--unload") ? EngineStopMode.Unload : EngineStopMode.Destroy);
                    return;
                case "dry-run":
                    string fault = words.Skip(1).FirstOrDefault(w => w.StartsWith("--fail=", StringComparison.Ordinal))?["--fail=".Length..];
                    service.DryRun(Out, engines, queues, fault, words.Skip(1).Contains("--unload"));
                    return;
            }
            AmdGpu gpu = service.Gpu;
            if (gpu == null)
            {
                Out.WriteLine("gpu: amd: not running (gpu amd start)");
                return;
            }
            try
            {
                switch (command)
                {
                    case "irq":
                        LineInterrupt(gpu, words.Length > 1 && int.TryParse(words[1], out int ms) ? ms : 1000);
                        break;
                    case "bench":
                        AmdBench(gpu);
                        break;
                    case "sdma" or "compute" or "gfx":
                        string from = words.Skip(2).FirstOrDefault(w => w.StartsWith("--from=", StringComparison.Ordinal))?["--from=".Length..];
                        Queues(gpu, command switch { "sdma" => HangQueue.Sdma, "compute" => HangQueue.Compute, _ => HangQueue.Graphics },
                            words.Length > 1 ? words[1] : "check", from);
                        break;
                    case "metrics":
                        Metrics(gpu, words.Length > 1 && int.TryParse(words[1], out int seconds) ? seconds : 1);
                        break;
                    default:
                        Out.WriteLine(AmdUsage);
                        break;
                }
            }
            catch (Exception e) when (e is BringUpStoppedException or OutOfMemoryException or InvalidOperationException or TimeoutException)
            {
                Out.WriteLine($"gpu: amd: {e.Message}");
            }
        }

        /// <summary>A queue hung on purpose may take this long before its fence counts as lost.</summary>
        private static readonly TimeSpan HangTimeout = TimeSpan.FromSeconds(1);

        /// <summary>
        /// R7's and R13a's device checks (<see cref="QueueChecks"/>): <c>sdma check</c> (fill and copies, fences, traps),
        /// <c>sdma bench</c> (SDMA's copy bandwidth, pinned block against carve-out), <c>compute check</c> (the hand kernel
        /// against the CPU), <c>gfx check</c> (a write through graphics ring 0), and <c>sdma|compute|gfx hang</c> (a queue
        /// hung on purpose behind another owner's work, found by its fence and recovered; <c>--from=engine</c> skips the
        /// queue's own reset, <c>--from=core</c> goes straight to the mode-2 reset, Tech-Debt S119).
        /// </summary>
        private static void Queues(AmdGpu gpu, HangQueue queue, string what, string from)
        {
            RecoveryStep start = from switch { null or "queue" => RecoveryStep.Queue, "engine" => RecoveryStep.Engine, "core" => RecoveryStep.Core, _ => (RecoveryStep)(-1) };
            QueueChecks.Outcome outcome = (queue, what) switch
            {
                _ when start < 0 => null,
                (HangQueue.Sdma, "check") => QueueChecks.Sdma(gpu, 1 << 20),
                (HangQueue.Sdma, "bench") => QueueChecks.Bandwidth(gpu, 64 << 20),
                (HangQueue.Compute, "check") => QueueChecks.VectorAdd(gpu, 1 << 16),
                (HangQueue.Graphics, "check") => QueueChecks.GraphicsWrite(gpu),
                (_, "hang") => QueueChecks.Hang(gpu, queue, HangTimeout, start),
                _ => null,
            };
            if (outcome == null)
            {
                Out.WriteLine(AmdUsage);
                return;
            }
            foreach (string line in outcome.Lines)
                Out.WriteLine($"gpu: amd {line}");
            Out.WriteLine($"gpu: amd {queue.ToString().ToLowerInvariant()} {what}: {(outcome.Passed ? "passed" : "FAILED")}");
        }

        /// <summary>R13a's record: every hang and fault the driver kept, each with its suspects and what was done.</summary>
        private static void Incidents(AmdGpu gpu)
        {
            if (gpu == null)
            {
                Out.WriteLine("gpu: amd: not running (gpu amd start)");
                return;
            }
            Out.WriteLine($"gpu: amd {gpu.Incidents.Summary()}");
            foreach (GpuIncident incident in gpu.Incidents.Recent())
                Out.WriteLine($"  {Stopwatch.GetElapsedTime(gpu.Started, incident.At).TotalSeconds:F1} s: {incident}");
        }

        /// <summary>
        /// GPU-Device-Plan.md R13b: the PMFW's metrics once a second for <paramref name="seconds"/> (at most an hour), a
        /// line each, then their range. Run beside a load (<c>start vkcompute loop</c>) for the temperatures under it.
        /// </summary>
        private static void Metrics(AmdGpu gpu, int seconds)
        {
            seconds = Math.Clamp(seconds, 1, 3600);
            var range = new SmuMetricsRange();
            long started = Stopwatch.GetTimestamp();
            for (int i = 0; i < seconds; i++)
            {
                if (gpu.Engines?.Metrics(TimeSpan.Zero) is not { } metrics)
                {
                    Out.WriteLine("gpu: amd metrics: none (the engines are not running, or the PMFW's interface is not amdgpu's)");
                    return;
                }
                range.Add(metrics);
                Out.WriteLine($"gpu: amd metrics: {Stopwatch.GetElapsedTime(started).TotalSeconds:F0} s: {metrics}");
                TimeSpan next = TimeSpan.FromSeconds(i + 1) - Stopwatch.GetElapsedTime(started);
                if (i + 1 < seconds && next > TimeSpan.Zero)
                    System.Threading.Thread.Sleep(next);
            }
            Out.WriteLine($"gpu: amd metrics: over {Stopwatch.GetElapsedTime(started).TotalSeconds:F0} s, {range}");
        }

        /// <summary>The IH proven end to end: the display's line interrupt, through the IH's ring in the GART and MSI-X, to a handler.</summary>
        private static void LineInterrupt(AmdGpu gpu, int milliseconds)
        {
            long entries = gpu.Interrupts.Entries;
            LineInterruptResult r = DisplayLineInterrupt.Run(gpu.Exchanges, gpu.Ip.Registers.Dcn, gpu.Interrupts, FirmwareTimingGenerator,
                TimeSpan.FromMilliseconds(Math.Clamp(milliseconds, 50, 10_000)));
            Out.WriteLine($"gpu: amd irq: {r.Interrupts} line interrupts at line {r.Line} in {milliseconds} ms, {r.MsiDelivered} MSI-X deliveries, " +
                          $"{gpu.Interrupts.Entries - entries} IH entries; period median {r.MedianPeriodMicroseconds:F1} µs " +
                          $"({(r.MedianPeriodMicroseconds > 0 ? 1e6 / r.MedianPeriodMicroseconds : 0):F2} Hz); handled {r.MedianLateLines} lines late " +
                          $"(median, {r.MedianLateLines * r.LineMicroseconds:F1} µs), worst {r.WorstLateLines} ({r.WorstLateLines * r.LineMicroseconds:F1} µs)");
        }

        /// <summary>
        /// R5's measurements: a register read in BAR 5 and through NBIO's index pair, a TLB flush, the pinned system-memory
        /// block (its cost, its GART entries against its frames, an allocation's cost), and the CPU's bandwidth to the
        /// carve-out (write-combining) and to system memory (write-back), for GPU-Device-Plan.md §9's heap and caching choice.
        /// </summary>
        private static unsafe void AmdBench(AmdGpu gpu)
        {
            AmdMmio mmio = gpu.Mmio;
            AmdRegisters regs = gpu.Ip.Registers;
            Register indirect = regs.Nbio.BIF_BX1_INTERRUPT_CNTL;
            Out.WriteLine($"gpu: amd bench: register reads in BAR 5: MMHUB {PerCall(2000, () => mmio.Read(regs.Mmhub.MMMC_VM_FB_LOCATION_BASE)) * 1000:F0} ns, " +
                          $"OSSSYS {PerCall(2000, () => mmio.Read(regs.Osssys.IH_RB_RPTR)) * 1000:F0} ns, " +
                          $"NBIO {PerCall(2000, () => mmio.Read(regs.Nbio.RCC_DEV0_EPF0_0_RCC_CONFIG_MEMSIZE)) * 1000:F0} ns, " +
                          $"DCN {PerCall(2000, () => mmio.Read(regs.Dcn.OTG_OTG_STATUS_POSITION(0))) * 1000:F0} ns; " +
                          $"NBIO {PerCall(2000, () => mmio.Read(indirect)) * 1000:F0} ns {(mmio.IsDirect(indirect) ? "(also in BAR 5)" : "through PCIE_INDEX2/DATA2")}");
            double[] flushes = new double[200];
            for (int i = 0; i < flushes.Length; i++)
            {
                long started = Stopwatch.GetTimestamp();
                gpu.MemoryHub.FlushTlb();
                flushes[i] = Stopwatch.GetElapsedTime(started).TotalMicroseconds;
            }
            Array.Sort(flushes);
            Out.WriteLine($"gpu: amd bench: TLB flush median {flushes[100]:F1} µs, p90 {flushes[180]:F1} µs");
            SystemMemoryHeap heap = gpu.SystemMemory;
            Gart gart = heap.Gart;
            ulong agreeing = 0, window = 0;
            for (ulong offset = 0; offset < heap.Size; offset += 4096)
            {
                if (PageTableEntry.AddressOf(gart.Entry(heap.GpuBase + offset)) == heap.PhysicalAt(offset))
                    agreeing++;
                if (PageTableEntry.AddressOf(gart.Entry(AmdGpu.Address32Window + offset)) == heap.PhysicalAt(offset))
                    window++;
            }
            Out.WriteLine($"gpu: amd bench: system memory: {heap.Size >> 20} MiB pinned in {heap.CreateMilliseconds:F1} ms ({heap.Runs} physical runs), " +
                          $"mapped in {heap.MapMilliseconds:F1} ms with one TLB flush; {agreeing} of {heap.Size / 4096} GART entries name the block's frames, " +
                          $"and {window} in the 32-bit window");
            foreach (ulong bytes in (ulong[])[4096, 2UL << 20])
            {
                long allocated = GC.GetAllocatedBytesForCurrentThread();
                double each = PerCall(bytes == 4096 ? 200 : 20, () => heap.Allocate(bytes, "bench").Dispose());
                allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
                Out.WriteLine($"gpu: amd bench: system memory of {bytes >> 10} KiB allocated, zeroed and freed: {each:F1} µs; {allocated} B allocated in all");
            }
            const int size = 16 << 20;
            using (GpuMemory carveOut = gpu.CarveOut.Allocate(size, 4096, "bench"))
                Bandwidth("carve-out (write-combining)", carveOut, size);
            using (GpuMemory system = heap.Allocate(size, "bench"))
                Bandwidth("system memory (write-back)", system, size);
        }

        private static unsafe void Bandwidth(string what, GpuMemory memory, int bytes)
        {
            uint* words = (uint*)memory.At(0, (ulong)bytes);
            int count = bytes / 4;
            uint[] chunk = new uint[16 << 10];
            double write = Rate(bytes, () => new Span<uint>(words, count).Fill(0x5A5A5A5A));
            uint sink = 0;
            // Four loads per 64-byte line, so the loop's own cost stays small beside the memory's.
            double read = Rate(bytes, () =>
            {
                for (int i = 0; i < count; i += 16)
                    sink += words[i] + words[i + 4] + words[i + 8] + words[i + 12];
            });
            double streaming = Rate(bytes, () =>
            {
                for (int i = 0; i < count; i += chunk.Length)
                    ScanoutRead.CopyStreaming(words + i, chunk);
            });
            Out.WriteLine($"gpu: amd bench: {what}, {bytes >> 20} MiB: write {write:F0} MiB/s, read {read:F0} MiB/s, streaming read {streaming:F0} MiB/s");
            GC.KeepAlive(sink);
        }

        /// <summary>The best of three runs, in MiB/s.</summary>
        private static double Rate(int bytes, Action run)
        {
            double best = double.MaxValue;
            for (int pass = 0; pass < 3; pass++)
            {
                long started = Stopwatch.GetTimestamp();
                run();
                best = Math.Min(best, Stopwatch.GetElapsedTime(started).TotalSeconds);
            }
            return bytes / 1048576.0 / best;
        }

        /// <summary>The mean time of a call, in µs, over <paramref name="calls"/> after one warm-up call.</summary>
        private static double PerCall(int calls, Action call)
        {
            call();
            long started = Stopwatch.GetTimestamp();
            for (int i = 0; i < calls; i++)
                call();
            return Stopwatch.GetElapsedTime(started).TotalMicroseconds / calls;
        }
    }
}
