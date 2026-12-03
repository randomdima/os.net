using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using OsNet.Drivers.Amd.Memory;
using OsNet.Drivers.Amd.Shaders;

namespace OsNet.Drivers.Amd.Gfx
{
    /// <summary>The queue a hang check hangs.</summary>
    public enum HangQueue
    {
        Sdma,
        Compute,
        Graphics,
    }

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

        /// <summary>The owner a hang check's submissions name, so the incident and the re-run can be told apart.</summary>
        private sealed record CheckOwner(string Name)
        {
            public override string ToString() => Name;
        }

        /// <summary>
        /// A queue hung on purpose (GPU-Device-Plan.md R7, R13a): a wait on a dword nothing writes (SDMA's
        /// <c>POLL_REGMEM</c>, the CP's <c>WAIT_REG_MEM</c>) with its fence, by one owner, and behind it another owner's
        /// submission that writes a mark. The fence's timeout finds the hang; the queue is reset by its own engine
        /// (<see cref="AmdQueues.Recover"/>), starting at <paramref name="from"/>, or, when that does not bring it back,
        /// the graphics core (<see cref="AmdGpu.ResetEngines"/>). After the queue's own reset the hung fence must read
        /// faulted and the other owner's run again, its mark written; after a mode-2 reset both are gone with their queue.
        /// Then the queue must work again (a fill, the vector add, a graphics ring write).
        /// </summary>
        /// <param name="from"><see cref="RecoveryStep.Engine"/> skips the queue's own reset, <see cref="RecoveryStep.Core"/> both engine resets: the later steps exercised on purpose (Tech-Debt S119).</param>
        public static Outcome Hang(AmdGpu gpu, HangQueue which, TimeSpan timeout, RecoveryStep from = RecoveryStep.Queue)
        {
            AmdQueues queues = Queues(gpu);
            KernelRing ring = which switch { HangQueue.Sdma => queues.Sdma, HangQueue.Compute => queues.Compute, _ => queues.Graphics };
            var lines = new List<string>();
            var guilty = new CheckOwner("the hang check's hung work");
            var innocent = new CheckOwner("the hang check's other work");
            using GpuMemory never = gpu.SystemMemory.Allocate(4096, "R13a's hang check: a dword nothing writes");
            using GpuMemory mark = gpu.SystemMemory.Allocate(4096, "R13a's hang check: the other work's mark");
            ref uint markWord = ref MemoryMarshal.Cast<byte, uint>(mark.Span(0, 4))[0];
            const uint Marked = 0x600DF00D;
            uint sequence, other;
            switch (which)
            {
                case HangQueue.Sdma:
                    using (SdmaSubmission s = queues.Sdma.Begin(guilty))
                    {
                        s.WaitMemory(never.GpuAddress, 1, 0xFFFFFFFF);
                        sequence = s.Commit();
                    }
                    using (SdmaSubmission s = queues.Sdma.Begin(innocent))
                    {
                        s.WriteDword(mark.GpuAddress, Marked);
                        other = s.Commit();
                    }
                    break;
                case HangQueue.Compute:
                    using (ComputeSubmission s = queues.Compute.Begin(guilty))
                    {
                        s.WaitMemory(never.GpuAddress, 1, 0xFFFFFFFF);
                        sequence = s.Commit();
                    }
                    using (ComputeSubmission s = queues.Compute.Begin(innocent))
                    {
                        s.WriteData(mark.GpuAddress, Marked);
                        other = s.Commit();
                    }
                    break;
                default:
                    using (GraphicsSubmission s = queues.Graphics.Begin(guilty))
                    {
                        s.WaitMemory(never.GpuAddress, 1, 0xFFFFFFFF);
                        sequence = s.Commit();
                    }
                    using (GraphicsSubmission s = queues.Graphics.Begin(innocent))
                    {
                        s.WriteData(mark.GpuAddress, Marked);
                        other = s.Commit();
                    }
                    break;
            }
            long started = Stopwatch.GetTimestamp();
            FenceResult hung = ring.Timeline.Wait(sequence, timeout, FenceWaitMode.Interrupt);
            lines.Add($"hang: {ring.Name} fence {sequence} {hung} after {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms; the other work's fence {other} behind it");
            if (hung != FenceResult.TimedOut)
                return new Outcome(false, lines);
            started = Stopwatch.GetTimestamp();
            QueueRecovered recovered = queues.Recover(ring, RecoverTimeout, guilty, from);
            bool alone = recovered.Back;
            if (!alone)
            {
                lines.Add($"hang: {recovered.Recovery.How}: the graphics core is reset (mode 2)");
                gpu.ResetEngines(recovered.Incident);
            }
            bool reran = true;
            if (alone)
            {
                // The guilty fence-only stub is in the ring again, ahead of the other work: the engine writes it when it
                // gets there, not by the reset (the 780M's compute queue had not, 1 ms after its reset).
                FenceResult again = ring.Timeline.Wait(other, FenceTimeout, FenceWaitMode.Interrupt);
                FenceResult after = ring.Timeline.Wait(sequence, FenceTimeout, FenceWaitMode.Poll);
                reran = after == FenceResult.Faulted && again == FenceResult.Signaled && Volatile.Read(ref markWord) == Marked;
                lines.Add($"hang: {recovered.Recovery.How} in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} ms; the hung fence {after}, the other work's {again}, " +
                          $"its mark 0x{Volatile.Read(ref markWord):x8}");
            }
            else
                lines.Add($"hang: the mode-2 reset in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} ms; both fences gone with their queue");
            lines.Add($"hang: {recovered.Incident}");
            Outcome check;
            try
            {
                check = which switch
                {
                    HangQueue.Sdma => Sdma(gpu, 64 << 10),
                    HangQueue.Compute => VectorAdd(gpu, 256),
                    _ => GraphicsWrite(gpu),
                };
            }
            catch (InvalidOperationException e)
            {
                check = new Outcome(false, [$"hang: the queue after the reset: {e.Message}"]);
            }
            lines.AddRange(check.Lines);
            return new Outcome(check.Passed && reran, lines);
        }

        /// <summary>Graphics ring 0 writes a dword and its fence comes: the ring works (after a reset).</summary>
        public static Outcome GraphicsWrite(AmdGpu gpu)
        {
            GraphicsQueue ring = Queues(gpu).Graphics;
            using GpuMemory target = gpu.SystemMemory.Allocate(4096, "R13a's graphics ring check");
            ref uint word = ref MemoryMarshal.Cast<byte, uint>(target.Span(0, 4))[0];
            uint sequence;
            long started = Stopwatch.GetTimestamp();
            using (GraphicsSubmission s = ring.Begin())
            {
                s.WriteData(target.GpuAddress, 0x0B5E55ED);
                sequence = s.Commit();
            }
            FenceResult result = ring.Timeline.Wait(sequence, FenceTimeout, FenceWaitMode.Interrupt);
            bool passed = result == FenceResult.Signaled && Volatile.Read(ref word) == 0x0B5E55ED;
            return new Outcome(passed, [$"graphics: a write through ring 0: fence {sequence} {result} in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F2} ms, the dword 0x{Volatile.Read(ref word):x8}"]);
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
