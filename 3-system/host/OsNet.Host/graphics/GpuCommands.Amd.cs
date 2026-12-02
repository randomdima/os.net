using System;
using System.Diagnostics;
using System.Linq;
using OsNet.Drivers.Amd;
using OsNet.Drivers.Amd.Display;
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

        private const string AmdUsage = "usage: gpu amd [status|start [--engines]|stop|irq [MS]|bench|dry-run [--engines] [--fail=WHAT]]";

        /// <summary>
        /// <c>gpu amd [status|start [--engines]|stop|irq [MS]|bench|dry-run [--engines] [--fail=WHAT]]</c>: GPU-Device-Plan.md
        /// R5's driver and R6's engines; <c>dry-run</c> runs the sequence against the driver's model of the 780M, not the GPU.
        /// </summary>
        private void Amd(string[] words)
        {
            var service = (AmdGpuService)services.GetService(typeof(AmdGpuService));
            string command = words.Length > 0 ? words[0] : "status";
            bool engines = words.Skip(1).Contains("--engines");
            switch (command)
            {
                case "status":
                    foreach (string line in service.Status())
                        Out.WriteLine($"  {line}");
                    return;
                case "start":
                    Out.WriteLine(service.Start(Out, engines) ? $"gpu: amd: running{(engines ? " with its engines" : "")}" : "gpu: amd: not started");
                    return;
                case "stop":
                    service.Stop(Out);
                    return;
                case "dry-run":
                    string fault = words.Skip(1).FirstOrDefault(w => w.StartsWith("--fail=", StringComparison.Ordinal))?["--fail=".Length..];
                    service.DryRun(Out, engines, fault);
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
                    default:
                        Out.WriteLine(AmdUsage);
                        break;
                }
            }
            catch (Exception e) when (e is BringUpStoppedException or OutOfMemoryException)
            {
                Out.WriteLine($"gpu: amd: {e.Message}");
            }
        }

        /// <summary>
        /// For a reload: the AMD driver stopped, and the word that tells the new boot what it left in the GPU
        /// (GPU-Device-Plan.md §4.3), or null.
        /// </summary>
        public string AmdReloadWord(System.IO.TextWriter output) => ((AmdGpuService)services.GetService(typeof(AmdGpuService))).ReloadWord(output);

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
        /// R5's measurements: a register read in BAR 5 and through NBIO's index pair, a TLB flush, a GART map and unmap, and
        /// the CPU's bandwidth to the carve-out (write-combining) and to system memory (write-back), for GPU-Device-Plan.md
        /// §9's heap and caching choice.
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
            foreach (int bytes in (int[])[4096, 2 << 20])
            {
                double dma = PerCall(bytes == 4096 ? 50 : 10, () => NucleusDma.Instance.Allocate(bytes).Dispose());
                using DmaPages pages = NucleusDma.Instance.Allocate(bytes);
                Gart gart = gpu.SystemMemory.Gart;
                double map = PerCall(bytes == 4096 ? 200 : 20, () => gart.Unmap(gart.Map(pages.Physical, (ulong)bytes, SystemMemoryHeap.Flags, MemoryType.Uncached), (ulong)bytes));
                Out.WriteLine($"gpu: amd bench: {bytes >> 10} KiB: DMA memory allocated and freed {dma:F1} µs; mapped and unmapped in the GART {map:F1} µs (two TLB flushes)");
            }
            foreach (ulong bytes in (ulong[])[4096, 2UL << 20])
            {
                long allocated = GC.GetAllocatedBytesForCurrentThread();
                double each = PerCall(bytes == 4096 ? 200 : 20, () => gpu.SystemMemory.Allocate(bytes, "bench").Dispose());
                allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
                Out.WriteLine($"gpu: amd bench: system memory of {bytes >> 10} KiB allocated, mapped, unmapped and freed: {each:F1} µs; {allocated} B allocated in all");
            }
            const int size = 16 << 20;
            using (GpuMemory carveOut = gpu.CarveOut.Allocate(size, 4096, "bench"))
                Bandwidth("carve-out (write-combining)", carveOut, size);
            GpuMemory system = null;
            try
            {
                system = gpu.SystemMemory.Allocate(size, "bench");
            }
            catch (OutOfMemoryException)
            {
                Out.WriteLine("gpu: amd bench: no 16 MiB of contiguous DMA memory; system memory not measured");
            }
            if (system != null)
            {
                using (system)
                    Bandwidth("system memory (write-back)", system, size);
            }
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
