using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using OsNet.Drivers.Amd.Memory;
using OsNet.Drivers.Amd.Shaders;

namespace OsNet.Drivers.Amd.Gfx
{
    /// <summary>
    /// R7's device checks (GPU-Device-Plan.md R7; Tech-Debt S117's list), each one verdict from what the GPU wrote: SDMA's
    /// fill and copy checked byte for byte with their fences and traps; the hand-assembled kernel's output against the
    /// CPU's; a queue hung on purpose, found by its fence's timeout and brought back; SDMA's copy bandwidth between the
    /// pinned block and the carve-out. Used by <c>gpu amd sdma|compute|hang</c>, the dry run and the unit tests.
    /// </summary>
    public static unsafe class QueueChecks
    {
        /// <summary>How long a check waits for one fence: far beyond any of its work, short of a user's patience.</summary>
        public static readonly TimeSpan FenceTimeout = TimeSpan.FromSeconds(2);

        public sealed record Outcome(bool Passed, IReadOnlyList<string> Lines);

        /// <summary>
        /// SDMA0: <paramref name="bytes"/> of system memory filled with a pattern, a source filled by the CPU copied over a
        /// second buffer, a copy into the carve-out and back, each checked by the CPU; one fence per step, waited for by
        /// interrupt, and the traps counted.
        /// </summary>
        public static Outcome Sdma(AmdGpu gpu, uint bytes)
        {
            SdmaRing ring = Queues(gpu).Sdma;
            var lines = new List<string>();
            bool passed = true;
            long traps = ring.Timeline.Signals;
            using GpuMemory a = gpu.SystemMemory.Allocate(bytes, "R7's SDMA check: a");
            using GpuMemory b = gpu.SystemMemory.Allocate(bytes, "R7's SDMA check: b");
            using GpuMemory c = gpu.CarveOut.Allocate(bytes, 4096, "R7's SDMA check: carve-out");

            uint sequence;
            using (SdmaSubmission s = ring.Begin())
            {
                s.Fill(a.GpuAddress, 0xA5A5_5A5A, bytes);
                sequence = s.Commit();
            }
            passed &= Step(lines, "fill", ring, sequence, () => Mismatch(a, bytes, i => 0xA5A5_5A5Au));

            Span<uint> source = MemoryMarshal.Cast<byte, uint>(a.Span(0, (int)bytes));
            for (int i = 0; i < source.Length; i++)
                source[i] = Pattern(i);
            using (SdmaSubmission s = ring.Begin())
            {
                s.Copy(a.GpuAddress, b.GpuAddress, bytes);
                sequence = s.Commit();
            }
            passed &= Step(lines, "copy", ring, sequence, () => Mismatch(b, bytes, Pattern));

            using (SdmaSubmission s = ring.Begin())
            {
                s.Copy(a.GpuAddress, c.GpuAddress, bytes);
                s.Fill(b.GpuAddress, 0, bytes);
                sequence = s.Commit();
            }
            passed &= Step(lines, "copy to the carve-out", ring, sequence, () => Mismatch(b, bytes, _ => 0));
            using (SdmaSubmission s = ring.Begin())
            {
                s.Copy(c.GpuAddress, b.GpuAddress, bytes);
                sequence = s.Commit();
            }
            passed &= Step(lines, "copy back from the carve-out", ring, sequence, () => Mismatch(b, bytes, Pattern));
            long seen = ring.Timeline.Signals - traps;
            lines.Add($"sdma: fence {ring.Timeline.Completed} of {ring.Timeline.Emitted}; {seen} traps through the IH for 4 fences");
            return new Outcome(passed, lines);
        }

        /// <summary>
        /// The hand-assembled vector add (<see cref="VectorAddKernel"/>) over <paramref name="elements"/> (a multiple of
        /// 64) on the compute queue, its output compared with the CPU's; one end-of-pipe fence, waited for by interrupt.
        /// </summary>
        public static Outcome VectorAdd(AmdGpu gpu, uint elements)
        {
            if (elements == 0 || elements % VectorAddKernel.ThreadsPerGroup != 0)
                throw new ArgumentOutOfRangeException(nameof(elements), $"a multiple of {VectorAddKernel.ThreadsPerGroup}");
            ComputeQueue queue = Queues(gpu).Compute;
            Registers.GcRegisters gc = gpu.Ip.Registers.Gc;
            uint bytes = elements * 4;
            byte[] machine = VectorAddKernel.Assemble().ToBytes();
            using GpuMemory code = gpu.SystemMemory.Allocate((ulong)machine.Length, "R7's vector-add kernel");
            using GpuMemory a = gpu.SystemMemory.Allocate(bytes, "R7's vector add: a");
            using GpuMemory b = gpu.SystemMemory.Allocate(bytes, "R7's vector add: b");
            using GpuMemory c = gpu.SystemMemory.Allocate(bytes, "R7's vector add: c");
            machine.CopyTo(code.Span(0, machine.Length));
            Span<uint> av = MemoryMarshal.Cast<byte, uint>(a.Span(0, (int)bytes)), bv = MemoryMarshal.Cast<byte, uint>(b.Span(0, (int)bytes));
            for (int i = 0; i < av.Length; i++)
            {
                av[i] = (uint)i * 3 + 1;
                bv[i] = Pattern(i);
            }
            MemoryMarshal.Cast<byte, uint>(c.Span(0, (int)bytes)).Fill(0xDEADBEEF);

            uint sequence;
            long started = Stopwatch.GetTimestamp();
            using (ComputeSubmission s = queue.Begin())
            {
                s.AcquireMemory();
                s.SetShRegisters(gc.COMPUTE_PGM_LO, [(uint)(code.GpuAddress >> 8), (uint)(code.GpuAddress >> 40)]);
                s.SetShRegisters(gc.COMPUTE_PGM_RSRC1, [VectorAddKernel.Rsrc1, VectorAddKernel.Rsrc2]);
                s.SetShRegister(gc.COMPUTE_PGM_RSRC3, 0);
                s.SetShRegister(gc.COMPUTE_TMPRING_SIZE, 0);
                s.SetShRegister(gc.COMPUTE_RESOURCE_LIMITS, 0);
                s.SetShRegisters(gc.COMPUTE_STATIC_THREAD_MGMT_SE(0), [0xFFFFFFFF, 0xFFFFFFFF]);
                s.SetShRegisters(gc.COMPUTE_STATIC_THREAD_MGMT_SE(2), [0xFFFFFFFF, 0xFFFFFFFF]);
                s.SetShRegisters(gc.COMPUTE_START_X, [0, 0, 0]);
                s.SetShRegisters(gc.COMPUTE_NUM_THREAD_X, [VectorAddKernel.ThreadsPerGroup, 1, 1]);
                s.SetShRegisters(gc.COMPUTE_USER_DATA_(0),
                    [(uint)a.GpuAddress, (uint)(a.GpuAddress >> 32), (uint)b.GpuAddress, (uint)(b.GpuAddress >> 32), (uint)c.GpuAddress, (uint)(c.GpuAddress >> 32)]);
                s.Dispatch(elements / VectorAddKernel.ThreadsPerGroup, 1, 1, VectorAddKernel.DispatchInitiator);
                sequence = s.Commit();
            }
            var lines = new List<string>();
            FenceResult result = queue.Timeline.Wait(sequence, FenceTimeout, FenceWaitMode.Interrupt);
            double ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (result != FenceResult.Signaled)
            {
                lines.Add($"compute: vector add of {elements}: fence {sequence} {result} after {ms:F1} ms (read pointer {queue.Timeline.Completed})");
                return new Outcome(false, lines);
            }
            int bad = Mismatch(c, bytes, i => (uint)i * 3 + 1 + Pattern(i), out string first);
            lines.Add($"compute: vector add of {elements} ({elements / VectorAddKernel.ThreadsPerGroup} workgroups, {machine.Length} bytes of code): " +
                      $"{(bad == 0 ? "equal to the CPU's" : $"{bad} elements differ, first {first}")}; fence {sequence} by interrupt in {ms:F2} ms, " +
                      $"{queue.Timeline.Signals} end-of-pipe interrupts so far");
            return new Outcome(bad == 0, lines);
        }

        /// <summary>
        /// A queue hung on purpose: a wait on a dword nothing writes (SDMA's <c>POLL_REGMEM</c>, the CP's
        /// <c>WAIT_REG_MEM</c>), then a fence behind it. The fence's timeout finds the hang; the queue is reset alone
        /// (<see cref="AmdQueues.Recover"/>), or, if that fails, the graphics core (<see cref="AmdGpu.ResetEngines"/>); then
        /// the queue must work again (a fill, or the vector add).
        /// </summary>
        public static Outcome Hang(AmdGpu gpu, bool compute, TimeSpan timeout)
        {
            AmdQueues queues = Queues(gpu);
            KernelRing ring = compute ? queues.Compute : queues.Sdma;
            var lines = new List<string>();
            using GpuMemory never = gpu.SystemMemory.Allocate(4096, "R7's hang check: a dword nothing writes");
            uint sequence;
            if (compute)
            {
                using ComputeSubmission s = queues.Compute.Begin();
                s.WaitMemory(never.GpuAddress, 1, 0xFFFFFFFF);
                sequence = s.Commit();
            }
            else
            {
                using SdmaSubmission s = queues.Sdma.Begin();
                s.WaitMemory(never.GpuAddress, 1, 0xFFFFFFFF);
                sequence = s.Commit();
            }
            long started = Stopwatch.GetTimestamp();
            FenceResult hung = ring.Timeline.Wait(sequence, timeout, FenceWaitMode.Interrupt);
            lines.Add($"hang: {(compute ? "compute" : "sdma")} fence {sequence} {hung} after {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms");
            if (hung != FenceResult.TimedOut)
                return new Outcome(false, lines);
            started = Stopwatch.GetTimestamp();
            bool alone = queues.Recover(ring, RecoverTimeout);
            if (!alone)
            {
                lines.Add("hang: the queue's reset did not bring it back: the graphics core is reset (mode 2)");
                gpu.ResetEngines();
            }
            // After a mode-2 reset the hung queue and its fence are gone; new ones replaced them.
            FenceResult after = alone ? ring.Timeline.Wait(sequence, TimeSpan.Zero, FenceWaitMode.Poll) : FenceResult.Faulted;
            lines.Add($"hang: {(alone ? "queue reset" : "mode-2 reset")} in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} ms; the hung fence now {(alone ? after.ToString() : "gone with its queue")}");
            Outcome again = compute ? VectorAdd(gpu, 256) : Sdma(gpu, 64 << 10);
            lines.AddRange(again.Lines);
            return new Outcome(again.Passed && (!alone || after == FenceResult.Faulted), lines);
        }

        /// <summary>amdgpu's <c>usec_timeout</c> for a queue to go inactive once asked.</summary>
        private static readonly TimeSpan RecoverTimeout = TimeSpan.FromMilliseconds(100);

        /// <summary>
        /// SDMA copies of <paramref name="bytes"/> between the pinned block (snooped, through the GART) and the carve-out
        /// (unsnooped, through the system aperture), each way, best of three, timed from the doorbell to the fence (polled):
        /// the GPU's half of §9's heaps decision.
        /// </summary>
        public static Outcome Bandwidth(AmdGpu gpu, uint bytes)
        {
            SdmaRing ring = Queues(gpu).Sdma;
            var lines = new List<string>();
            using GpuMemory s1 = gpu.SystemMemory.Allocate(bytes, "R7's bandwidth: system 1");
            using GpuMemory s2 = gpu.SystemMemory.Allocate(bytes, "R7's bandwidth: system 2");
            using GpuMemory c1 = gpu.CarveOut.Allocate(bytes, 4096, "R7's bandwidth: carve-out 1");
            using GpuMemory c2 = gpu.CarveOut.Allocate(bytes, 4096, "R7's bandwidth: carve-out 2");
            bool passed = true;
            foreach ((string name, GpuMemory from, GpuMemory to) in (ReadOnlySpan<(string, GpuMemory, GpuMemory)>)
                     [("system to system", s1, s2), ("carve-out to carve-out", c1, c2), ("system to carve-out", s1, c1), ("carve-out to system", c1, s1)])
            {
                double best = double.MaxValue;
                for (int pass = 0; pass < 3; pass++)
                {
                    uint sequence;
                    long started = Stopwatch.GetTimestamp();
                    using (SdmaSubmission s = ring.Begin())
                    {
                        s.Copy(from.GpuAddress, to.GpuAddress, bytes);
                        sequence = s.Commit(interrupt: false);
                    }
                    if (ring.Timeline.Wait(sequence, FenceTimeout, FenceWaitMode.Poll) != FenceResult.Signaled)
                    {
                        lines.Add($"bandwidth: {name}: fence {sequence} did not arrive");
                        passed = false;
                        break;
                    }
                    best = Math.Min(best, Stopwatch.GetElapsedTime(started).TotalSeconds);
                }
                if (best < double.MaxValue)
                    lines.Add($"bandwidth: SDMA copy {name}, {bytes >> 20} MiB: {bytes / 1048576.0 / best:F0} MiB/s");
            }
            return new Outcome(passed, lines);
        }

        private static AmdQueues Queues(AmdGpu gpu)
            => gpu.Engines?.Queues ?? throw new InvalidOperationException("the queues are not running (gpu amd start --queues)");

        private static bool Step(List<string> lines, string what, SdmaRing ring, uint sequence, Func<string> check)
        {
            long started = Stopwatch.GetTimestamp();
            FenceResult result = ring.Timeline.Wait(sequence, FenceTimeout, FenceWaitMode.Interrupt);
            double ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            string wrong = result == FenceResult.Signaled ? check() : null;
            lines.Add($"sdma: {what}: fence {sequence} {result} in {ms:F2} ms; {(result != FenceResult.Signaled ? "not checked" : wrong ?? "every byte as expected")}");
            return result == FenceResult.Signaled && wrong == null;
        }

        private static string Mismatch(GpuMemory memory, uint bytes, Func<int, uint> expected)
            => Mismatch(memory, bytes, expected, out string first) == 0 ? null : $"{Mismatch(memory, bytes, expected, out _)} dwords differ, first {first}";

        private static int Mismatch(GpuMemory memory, uint bytes, Func<int, uint> expected, out string first)
        {
            ReadOnlySpan<uint> words = MemoryMarshal.Cast<byte, uint>(memory.Span(0, (int)bytes));
            int bad = 0;
            first = null;
            for (int i = 0; i < words.Length; i++)
            {
                if (words[i] != expected(i))
                {
                    first ??= $"[{i}] 0x{words[i]:x8} for 0x{expected(i):x8}";
                    bad++;
                }
            }
            return bad;
        }

        private static uint Pattern(int i) => (uint)i * 0x9E3779B1 ^ 0x5A5A_0000;
    }
}
