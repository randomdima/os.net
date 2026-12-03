using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace OsNet.Drivers.Amd.Gfx
{
    /// <summary>How a fence wait learns the engine got there.</summary>
    public enum FenceWaitMode
    {
        /// <summary>Re-reads the fence's memory, spinning then yielding: the fastest answer, a CPU kept busy.</summary>
        Poll,
        /// <summary>Blocks until the queue's interrupt (an SDMA trap, a CP end-of-pipe) arrives through the IH.</summary>
        Interrupt,
    }

    public enum FenceResult
    {
        Signaled,
        /// <summary>Completed by the queue's reset, not by the engine: the work may not have run.</summary>
        Faulted,
        TimedOut,
    }

    /// <summary>
    /// A queue's fences: a 32-bit sequence number the engine writes to one dword of GPU memory when a submission's work is
    /// done (an SDMA <c>FENCE</c>, a CP <c>RELEASE_MEM</c> at end of pipe), as amdgpu's fence driver keeps one per ring
    /// (<c>amdgpu_fence.c</c>). Numbers compare modulo 2^32, so the sequence may wrap.
    /// </summary>
    /// <remarks>
    /// <para>A wait polls the dword, or blocks until <see cref="Signal"/>, which the queue's interrupt handler calls. The
    /// engine raises the interrupt only after the write is confirmed (SDMA's trap follows its fence; <c>RELEASE_MEM</c>'s
    /// <c>INT_SEL</c> 2), and the check and the block are under the same lock as the signal, so a wake-up is never lost;
    /// a lost interrupt costs at most the IH dispatcher's own poll interval.</para>
    /// <para>Nothing is allocated per submission or per wait (GPU-Plan.md §4.5a).</para>
    /// </remarks>
    public sealed unsafe class FenceTimeline
    {
        private readonly uint* _value;
        // A monitor, not a Lock: waiters block on it with Monitor.Wait.
        private readonly object _gate = new object();
        private uint _emitted;
        private uint _faultedFrom, _faultedThrough;
        private bool _faulted;
        private HashSet<uint> _faultedOnly;
        private long _signals;

        /// <param name="value">The fence's dword, in GPU memory the CPU reads cached (system memory).</param>
        /// <param name="gpuAddress">Its address in VMID 0, where the engine writes.</param>
        public FenceTimeline(uint* value, ulong gpuAddress)
        {
            _value = value;
            GpuAddress = gpuAddress;
            *_value = 0;
        }

        public ulong GpuAddress { get; }

        /// <summary>The last sequence number handed to a submission.</summary>
        public uint Emitted => Volatile.Read(ref _emitted);

        /// <summary>The last sequence number the engine wrote.</summary>
        public uint Completed => Volatile.Read(ref *_value);

        /// <summary>Interrupts that reached this queue.</summary>
        public long Signals => Interlocked.Read(ref _signals);

        public bool IsCompleted(uint sequence) => (int)(Completed - sequence) >= 0;

        /// <summary>The next sequence number; under the queue's submission lock.</summary>
        internal uint Next() => ++_emitted;

        /// <summary>The queue's interrupt: wakes every waiter to look again.</summary>
        public void Signal()
        {
            Interlocked.Increment(ref _signals);
            lock (_gate)
                Monitor.PulseAll(_gate);
        }

        /// <summary>
        /// After the queue's reset, every emitted submission counts as done but faulted, as amdgpu's
        /// <c>amdgpu_fence_driver_force_completion()</c> writes the last emitted number itself; waiters wake.
        /// </summary>
        internal void ForceCompletion()
        {
            lock (_gate)
            {
                _faultedFrom = Completed + 1;
                _faultedThrough = _emitted;
                _faulted = true;
                Volatile.Write(ref *_value, _emitted);
                Monitor.PulseAll(_gate);
            }
        }

        /// <summary>
        /// After a queue's reset that runs the innocent submissions again (<see cref="KernelRing.Reemit"/>): the guilty
        /// ones complete as faulted when the engine passes them, the others as signalled. Allocates; recoveries are rare.
        /// </summary>
        internal void MarkFaulted(IEnumerable<uint> sequences)
        {
            lock (_gate)
            {
                _faultedOnly ??= [];
                // A sequence passed long ago is nobody's wait any more.
                _faultedOnly.RemoveWhere(s => (int)(Completed - s) > 0x10000);
                foreach (uint sequence in sequences)
                    _faultedOnly.Add(sequence);
            }
        }

        /// <summary>Waits until the engine passed <paramref name="sequence"/>, or <paramref name="timeout"/> elapsed.</summary>
        public FenceResult Wait(uint sequence, TimeSpan timeout, FenceWaitMode mode)
        {
            long started = Stopwatch.GetTimestamp();
            if (mode == FenceWaitMode.Poll)
            {
                var spin = new SpinWait();
                while (!IsCompleted(sequence))
                {
                    if (Stopwatch.GetElapsedTime(started) > timeout)
                        return FenceResult.TimedOut;
                    spin.SpinOnce();
                }
                return Outcome(sequence);
            }
            lock (_gate)
            {
                while (!IsCompleted(sequence))
                {
                    TimeSpan left = timeout - Stopwatch.GetElapsedTime(started);
                    if (left <= TimeSpan.Zero)
                        return FenceResult.TimedOut;
                    Monitor.Wait(_gate, left);
                }
                return Outcome(sequence);
            }
        }

        /// <summary>Whether a completed <paramref name="sequence"/> was completed by a reset rather than by the engine.</summary>
        public bool IsFaulted(uint sequence)
        {
            lock (_gate)
                return Outcome(sequence) == FenceResult.Faulted;
        }

        private FenceResult Outcome(uint sequence)
        {
            lock (_gate)
            {
                bool inRange = _faulted && (int)(_faultedThrough - sequence) >= 0 && (int)(sequence - _faultedFrom) >= 0;
                return inRange || _faultedOnly?.Contains(sequence) == true ? FenceResult.Faulted : FenceResult.Signaled;
            }
        }
    }
}
