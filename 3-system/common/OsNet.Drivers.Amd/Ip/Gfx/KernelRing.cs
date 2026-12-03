using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using OsNet.Drivers.Amd.Memory;
using OsNet.Drivers.Amd.Registers;

namespace OsNet.Drivers.Amd.Gfx
{
    /// <summary>
    /// A kernel queue's ring as amdgpu writes one (<c>amdgpu_ring.c</c>): packets written at a 64-bit write pointer in
    /// dwords, masked into a power-of-two ring; the engine's read pointer written back to memory; a commit pads to the
    /// engine's fetch size with its NOP and hands the engine the new write pointer. One writer at a time
    /// (<see cref="Take"/> to <see cref="Release"/>).
    /// </summary>
    /// <remarks>
    /// <para>Ring, pointers and fence live in the driver's pinned system memory, as amdgpu allocates rings and their
    /// writeback slots in GTT (<c>amdgpu_ring_init()</c>, <c>amdgpu_wb_get()</c>). Nothing is allocated per submission
    /// (GPU-Plan.md §4.5a): packets go straight into the ring.</para>
    /// <para><b>Each submission is recorded</b> with its place in the ring and its owner (whoever <c>Begin</c> was given:
    /// the Vulkan backend's app session), in a table as long as the ring holds submissions, since every commit pads to the
    /// fetch size: the running submission names the app a hang or a fault is charged to (<see cref="Running"/>), and a
    /// queue reset runs the innocent ones again from their copied dwords (<see cref="Backup"/>, <see cref="Reemit"/>), as
    /// amdgpu's <c>amdgpu_ring_backup_unprocessed_commands()</c> does.</para>
    /// </remarks>
    public abstract unsafe class KernelRing : IDisposable
    {
        /// <summary>How long a writer waits for the engine to free room before it gives up.</summary>
        public static readonly TimeSpan RoomTimeout = TimeSpan.FromSeconds(2);

        private readonly Lock _writer = new Lock();
        private readonly uint _alignMask;
        private readonly uint _ringMask;
        private readonly SubmissionRecord[] _records;
        private uint* _dwords;
        private ulong _wptr;
        private ulong _openedAt;
        private object _openedBy;

        /// <param name="ring">The ring, a power of two bytes.</param>
        /// <param name="pointers">A page for the read pointer, the polled write pointer and the fence.</param>
        /// <param name="alignMask">The ring's <c>align_mask</c>: a commit leaves the write pointer a multiple of it plus one.</param>
        protected KernelRing(GpuMemory ring, GpuMemory pointers, uint alignMask)
        {
            if (!System.Numerics.BitOperations.IsPow2(ring.Length))
                throw new ArgumentException("a ring is a power of two bytes", nameof(ring));
            Ring = ring;
            Pointers = pointers;
            _alignMask = alignMask;
            _ringMask = (uint)(ring.Length / 4) - 1;
            _dwords = (uint*)ring.At(0, ring.Length);
            _records = new SubmissionRecord[RingDwords / (alignMask + 1)];
            Timeline = new FenceTimeline((uint*)pointers.At(FenceOffset, 4), pointers.GpuAddress + FenceOffset);
        }

        /// <summary>The queue's name in logs and incidents: <c>sdma0</c>, <c>compute</c>, <c>graphics</c>.</summary>
        public abstract string Name { get; }

        /// <summary>Byte offsets in <see cref="Pointers"/>: the read pointer (64-bit), the polled write pointer (64-bit), the fence, a scratch dword for the ring test.</summary>
        protected const ulong ReadPointerOffset = 0, WritePointerOffset = 8, FenceOffset = 16, ScratchOffset = 20;

        public GpuMemory Ring { get; }
        public GpuMemory Pointers { get; }
        public FenceTimeline Timeline { get; }
        public ulong ReadPointerGpu => Pointers.GpuAddress + ReadPointerOffset;
        public ulong WritePointerGpu => Pointers.GpuAddress + WritePointerOffset;
        public ulong ScratchGpu => Pointers.GpuAddress + ScratchOffset;

        /// <summary>The CPU's view of the ring test's scratch dword.</summary>
        public ref uint Scratch => ref *(uint*)Pointers.At(ScratchOffset, 4);

        /// <summary>The write pointer in dwords, as the engine was last given it.</summary>
        public ulong WritePointer => Volatile.Read(ref _wptr);

        /// <summary>Submissions committed.</summary>
        public long Submissions { get; private set; }

        public uint RingDwords => _ringMask + 1;

        /// <summary>The engine's read pointer in dwords, from its writeback.</summary>
        protected abstract ulong ReadPointerDwords();

        /// <summary>The engine's NOP for <paramref name="count"/> dwords of padding, written by <see cref="EmitRaw"/>.</summary>
        protected abstract void Pad(uint count);

        /// <summary>Hands the engine <see cref="WritePointer"/>: its polled copy, then its doorbell.</summary>
        protected abstract void Kick();

        /// <summary>Takes the ring for one writer (recursively: a recovery holds it across the ring test).</summary>
        internal void Take() => _writer.Enter();

        internal void Release() => _writer.Exit();

        internal bool IsWriting => _writer.IsHeldByCurrentThread;

        /// <summary>Takes the ring for one submission by <paramref name="owner"/> (null: the driver's own work).</summary>
        protected void Open(object owner)
        {
            _writer.Enter();
            _openedAt = _wptr;
            _openedBy = owner;
        }

        /// <summary>After a commit: submission <paramref name="sequence"/> lies from where it was opened to the write pointer.</summary>
        internal void Record(uint sequence)
        {
            _records[sequence & (uint)(_records.Length - 1)] = new SubmissionRecord(sequence, _openedAt, _wptr, _openedBy);
            _openedAt = _wptr;
        }

        /// <summary>
        /// The oldest submission the engine has not passed (the one a hang or a fault is charged to), or null when the queue
        /// is idle.
        /// </summary>
        /// <remarks>Read without the writer's lock (an interrupt handler asks): a record being written may be missed.</remarks>
        public SubmissionInfo? Running
        {
            get
            {
                uint next = Timeline.Completed + 1;
                return (int)(Timeline.Emitted - next) < 0 ? null : Find(next, completed: false);
            }
        }

        /// <summary>The last submission the engine passed, if it is still in the table.</summary>
        public SubmissionInfo? LastCompleted => Timeline.Completed == 0 ? null : Find(Timeline.Completed, completed: true);

        /// <summary>Every submission the engine has not passed, oldest first.</summary>
        public IReadOnlyList<SubmissionInfo> InFlight()
        {
            var list = new List<SubmissionInfo>();
            for (uint s = Timeline.Completed + 1; (int)(Timeline.Emitted - s) >= 0; s++)
                list.Add(Find(s, completed: false) ?? new SubmissionInfo(s, null, false));
            return list;
        }

        private SubmissionInfo? Find(uint sequence, bool completed)
        {
            SubmissionRecord record = _records[sequence & (uint)(_records.Length - 1)];
            return record.Sequence == sequence && record.End != record.Start ? new SubmissionInfo(sequence, record.Owner, completed) : null;
        }

        /// <summary>
        /// Before the engine's reset, under the writer's lock: every submission the engine has not passed, in order; the
        /// dwords of those <paramref name="guilty"/> does not own copied, to run again. A submission whose record was lost
        /// counts as guilty.
        /// </summary>
        internal RingBackup Backup(object guilty)
        {
            var items = new List<RingBackup.Item>();
            for (uint s = Timeline.Completed + 1; (int)(Timeline.Emitted - s) >= 0; s++)
            {
                SubmissionRecord r = _records[s & (uint)(_records.Length - 1)];
                bool known = r.Sequence == s && r.End > r.Start && r.End - r.Start < RingDwords;
                uint[] dwords = null;
                if (known && !ReferenceEquals(r.Owner, guilty))
                {
                    dwords = new uint[r.End - r.Start];
                    for (ulong i = 0; i < (ulong)dwords.Length; i++)
                        dwords[i] = _dwords[(r.Start + i) & _ringMask];
                }
                items.Add(new RingBackup.Item(s, known ? r.Owner : null, dwords));
            }
            return new RingBackup(items);
        }

        /// <summary>
        /// After the engine's reset and its ring test, under the writer's lock: the backup in its order, an innocent
        /// submission's dwords as they were (their fences carry their own numbers), a guilty one as its fence alone, so the
        /// fence stays in order; those complete as faulted. One doorbell at the end. A submission's dwords start and end at
        /// the fetch size's boundary, as every commit does, so their padding stays right wherever they land.
        /// </summary>
        /// <returns>How many ran again, and how many were faulted.</returns>
        internal (int Again, int Faulted) Reemit(RingBackup backup)
        {
            var faulted = new List<uint>();
            int again = 0;
            foreach (RingBackup.Item item in backup.Items)
            {
                _openedAt = _wptr;
                _openedBy = item.Owner;
                if (item.Dwords == null)
                {
                    EmitFence(item.Sequence);
                    faulted.Add(item.Sequence);
                }
                else
                {
                    Reserve((uint)item.Dwords.Length);
                    foreach (uint dword in item.Dwords)
                        EmitRaw(dword);
                    again++;
                }
                AlignWritePointer();
                Record(item.Sequence);
            }
            Timeline.MarkFaulted(faulted);
            if (backup.Items.Count > 0)
            {
                Interlocked.MemoryBarrier();
                Kick();
            }
            return (again, faulted.Count);
        }

        /// <summary>The fence for <paramref name="sequence"/>, with its interrupt, as a commit ends a submission; no padding, no doorbell.</summary>
        protected abstract void EmitFence(uint sequence);

        /// <summary>
        /// A hung queue brought back as far as its own engine can (GPU-Device-Plan.md R7, R13a): the reset that
        /// <paramref name="from"/> allows (<see cref="ResetEngine"/>), the ring set up again empty, its ring test, and the
        /// innocent submissions run again (<see cref="Reemit"/>); the guilty owner is <paramref name="guilty"/>, else the
        /// running submission's. When no reset of its own brings it back, every pending submission completes as faulted
        /// and only a reset of the graphics core is left.
        /// </summary>
        internal QueueRecovery Recover(TimeSpan timeout, RecoveryStep from, object guilty, Action<string> log)
        {
            Take();
            try
            {
                SubmissionInfo? hung = Running;
                guilty ??= hung?.Owner;
                RingBackup backup = Backup(guilty);
                string how = from == RecoveryStep.Core ? null : ResetEngine(timeout, from);
                if (how == null)
                {
                    Timeline.ForceCompletion();
                    return new QueueRecovery(false, "no reset of its own brought it back", hung, guilty, 0, backup.Items.Count);
                }
                Rewind();
                Restart();
                try
                {
                    Test();
                }
                catch (BringUpStoppedException e)
                {
                    log($"{Name}: after the {how}: {e.Message}");
                    Timeline.ForceCompletion();
                    return new QueueRecovery(false, $"{how}, then its ring test failed", hung, guilty, 0, backup.Items.Count);
                }
                (int again, int faulted) = Reemit(backup);
                return new QueueRecovery(true, how, hung, guilty, again, faulted);
            }
            finally
            {
                Release();
            }
        }

        /// <summary>
        /// The engine's own resets, from <paramref name="from"/> on (<see cref="RecoveryStep.Queue"/>: the queue first, then
        /// the engine or pipe); what reset it, or null when none did or the engine has none.
        /// </summary>
        protected abstract string ResetEngine(TimeSpan timeout, RecoveryStep from);

        /// <summary>The emptied ring given to the engine again (after <see cref="Rewind"/>).</summary>
        protected abstract void Restart();

        /// <summary>The ring test: one dword written through the ring.</summary>
        /// <exception cref="BringUpStoppedException">The engine did not write it.</exception>
        internal abstract void Test();

        /// <summary>Makes room for <paramref name="dwords"/>, waiting for the engine's read pointer if the ring is full.</summary>
        /// <exception cref="TimeoutException">The engine freed no room within <see cref="RoomTimeout"/>: it is hung.</exception>
        internal void Reserve(uint dwords)
        {
            if (dwords + _alignMask + 1 >= RingDwords)
                throw new ArgumentOutOfRangeException(nameof(dwords), $"{dwords} dwords do not fit a {RingDwords}-dword ring");
            long started = Stopwatch.GetTimestamp();
            // The difference is taken in the ring: the CP's read pointer is the ring's offset, SDMA's runs on.
            while (((_wptr - ReadPointerDwords()) & _ringMask) + dwords + _alignMask + 1 >= RingDwords)
            {
                if (Stopwatch.GetElapsedTime(started) > RoomTimeout)
                    throw new TimeoutException($"the ring stayed full for {RoomTimeout.TotalSeconds} s: read pointer {ReadPointerDwords()}, write pointer {_wptr}");
                Thread.Yield();
            }
        }

        internal void EmitRaw(uint dword)
        {
            Volatile.Write(ref _dwords[_wptr & _ringMask], dword);
            _wptr++;
        }

        /// <summary><c>amdgpu_ring_commit()</c>: pads to the fetch size, then hands the engine the write pointer.</summary>
        internal void CommitRaw()
        {
            AlignWritePointer();
            Interlocked.MemoryBarrier();
            Kick();
            Submissions++;
        }

        private void AlignWritePointer()
        {
            uint count = (_alignMask + 1 - (uint)(_wptr & _alignMask)) & _alignMask;
            if (count != 0)
                Pad(count);
        }

        /// <summary>Back to an empty ring at 0, for an engine that was reset: the ring zeroed, both pointers' memory too.</summary>
        protected void Rewind()
        {
            Ring.Span(0, (int)Ring.Length).Clear();
            *(ulong*)Pointers.At(ReadPointerOffset, 8) = 0;
            *(ulong*)Pointers.At(WritePointerOffset, 8) = 0;
            Volatile.Write(ref _wptr, 0);
        }

        protected ref ulong WritePointerShadow => ref *(ulong*)Pointers.At(WritePointerOffset, 8);
        protected ref ulong ReadPointerShadow => ref *(ulong*)Pointers.At(ReadPointerOffset, 8);

        public virtual void Dispose()
        {
            _dwords = null;
            Ring.Dispose();
            Pointers.Dispose();
        }
    }

    /// <summary>A submission's place in the ring, in 64-bit dword pointers, and whom it is for.</summary>
    internal readonly record struct SubmissionRecord(uint Sequence, ulong Start, ulong End, object Owner);

    /// <summary>A submission as a hang or a fault names it: its sequence number on its queue, its owner (null: the driver's own work).</summary>
    public readonly record struct SubmissionInfo(uint Sequence, object Owner, bool Completed)
    {
        public override string ToString() => $"submission {Sequence}{(Completed ? " (completed)" : "")} of {Owner?.ToString() ?? "the driver"}";
    }

    /// <summary>What a queue's reset runs again: its pending submissions in order, the innocent ones' dwords, the guilty ones' none.</summary>
    internal sealed class RingBackup(List<RingBackup.Item> items)
    {
        public readonly record struct Item(uint Sequence, object Owner, uint[] Dwords);

        public List<Item> Items => items;
    }

    /// <summary>Where a hung queue's recovery starts: its own reset, its engine's or pipe's, or the graphics core's alone (a test's choice).</summary>
    public enum RecoveryStep
    {
        Queue,
        Engine,
        Core,
    }

    /// <summary>A hung queue's recovery by its own engine: whether it came back, by what, the submission that hung and whose it was, how many ran again or were faulted.</summary>
    public sealed record QueueRecovery(bool Back, string How, SubmissionInfo? Hung, object Guilty, int Again, int Faulted);
}
