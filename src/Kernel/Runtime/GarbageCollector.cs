using System.Runtime;
using System.Runtime.CompilerServices;
using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Runtime
{
    /// <summary>
    /// Stop-the-world, non-moving mark-sweep collector for <see cref="GcHeap"/> (OS-Plan.md §3.9, first stage).
    /// </summary>
    /// <remarks>
    /// <para>Roots: every thread's stack and saved registers, scanned conservatively (any word that points
    /// into a live block keeps it alive, interior pointers included); GC static bases; GC handles; the
    /// argument pointer of every thread. Objects are traced precisely through their type's GCDesc (layout as
    /// dotnet/runtime src/coreclr/gc/gcdesc.h, walk as gc.cpp <c>go_through_object</c>).</para>
    /// <para>Stopping the world: the collecting CPU holds the kernel lock and parks every other CPU
    /// (<see cref="Arch.X64.Smp.StopOthers"/>), so every thread is either switched out or parked with its registers
    /// spilled on its stack. Unreachable finalizable objects are queued for the finalizer thread (<see cref="Finalization"/>).</para>
    /// </remarks>
    internal static unsafe class GarbageCollector
    {
        /// <summary>Mark bit in an object's header word (unused by the runtime layer).</summary>
        public const ulong MarkBit = 1UL << 63;

        private const int MarkStackCapacity = 64 * 1024;

        [RuntimeImport("osnet_spill_registers_and_call"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void SpillRegistersAndCall(delegate*<ulong, void> continuation);

        private static void** s_markStack;
        private static int s_markCount;
        private static bool s_markOverflow;

        private static ulong s_collections;
        private static ulong s_lastFreedBytes;
        private static ulong s_lastLiveBytes;

        public static ulong Collections => s_collections;
        public static ulong LastFreedBytes => s_lastFreedBytes;
        public static ulong LastLiveBytes => s_lastLiveBytes;

        /// <summary>Collection needs every thread's stack bounds, which exist once the boot thread adopted its kernel stack.</summary>
        public static bool CanCollect => s_markStack != null && Scheduler.IsRunning && Scheduler.Current->StackTop != 0 && !Interrupts.InHandler;

        public static void Initialize()
        {
            ulong bytes = (ulong)MarkStackCapacity * (ulong)sizeof(void*);
            s_markStack = (void**)PhysicalMemory.ToVirtual(PhysicalMemory.AllocateContiguous(bytes / PhysicalMemory.FrameSize, PhysicalMemory.FrameSize));
        }

        public static void Collect()
        {
            if (!CanCollect)
                Panic.Halt("garbage collection requested before the runtime can collect");
            Execution.ContextCollector.Prepare();
            InterruptGuard guard = InterruptGuard.Enter();
            ulong started = Time.Tsc.NanosecondsSinceBoot;
            SpillRegistersAndCall(&CollectFromStackPointer);
            ulong pause = Time.Tsc.NanosecondsSinceBoot - started;
            s_pauseNanoseconds += pause;
            GcStatistics.Record(pause, 2, GcHeap.UsedBytes, s_lastLiveBytes);
            guard.Exit();
            Execution.ContextCollector.Finish();
        }

        [RuntimeExport("RhCollect")]
        private static void CollectExport(int generation, int mode, int lowMemory) => Collect();

        /// <summary>GC.GetTotalMemory: live bytes at the last collection plus everything allocated since (an upper bound).</summary>
        [RuntimeExport("RhGetGcTotalMemory")]
        private static long TotalMemory() => (long)(s_lastLiveBytes + GcHeap.AllocatedSinceCollection);

        private static ulong s_pauseNanoseconds;

        /// <summary>GC.GetTotalPauseDuration: time spent in collections, in 100 ns ticks.</summary>
        [RuntimeExport("RhGetTotalPauseDuration")]
        private static long TotalPauseDuration() => (long)(System.Threading.Volatile.Read(ref s_pauseNanoseconds) / 100);

        [RuntimeExport("RhGetGcCollectionCount")]
        private static int CollectionCount(int generation, int getSpecialGcCount) => (int)s_collections;   // DllImport bool marshals as 4-byte BOOL

        private static void CollectFromStackPointer(ulong currentStackPointer)
        {
            Smp.StopOthers();
            GcHeap.RetireContexts();
            s_markCount = 0;
            s_markOverflow = false;

            ScanRange(currentStackPointer, Scheduler.Current->StackTop);
            Scheduler.ForEachThread(&ScanThread);
            Modules.ForEachStaticBaseSlot(&MarkSlot);
            RuntimeServices.ForEachStrongHandleSlot(&MarkSlot);
            Finalization.ForEachReadyObject(&MarkObject);
            Execution.ContextCollector.MarkRoots(&MarkSlot);
            MarkReachable();

            // Unloading app contexts: their statics were left out of the roots. One still referenced from outside keeps
            // them; otherwise its objects and statics are swept now (OS-Plan.md §3.11).
            bool candidates = Execution.ContextCollector.HasCandidates;
            if (candidates && Execution.ContextCollector.FindReferences(currentStackPointer))
                MarkReferencedContexts();

            // As the CLR orders it: short weak handles die with their target; finalizable objects are then
            // resurrected for their finalizer; long weak and dependent handles see the resurrected graph.
            RuntimeServices.ClearDeadWeakHandles(&IsLive, trackResurrection: false);
            if (Finalization.QueueUnreachable(&IsLive, &MarkObject))
                MarkReachable();
            RuntimeServices.ClearDeadWeakHandles(&IsLive, trackResurrection: true);
            if (candidates && Execution.ContextCollector.KeepResurrected())
                MarkReferencedContexts();

            Sweep();
            if (candidates)
                Execution.ContextCollector.Decide();
            Smp.ResumeOthers();
            Finalization.SignalReady();
            s_collections++;
        }

        private static void MarkReferencedContexts()
        {
            Execution.ContextCollector.MarkReferencedRoots(&MarkSlot);
            Scheduler.ForEachThread(&ScanThreadStaticsOfReferenced);
            MarkReachable();
        }

        private static void ScanThreadStaticsOfReferenced(ThreadControlBlock* thread)
            => Execution.Statics.ScanThreadStatics(thread, &MarkObject, &Execution.ContextCollector.IsReferencedCandidate);

        /// <summary>Traces from everything marked so far, dependent handles included, to a fixed point.</summary>
        private static void MarkReachable()
        {
            DrainAll();
            while (RuntimeServices.MarkDependentSecondaries(&IsLive, &MarkObject))
                DrainAll();
        }

        private static void DrainAll()
        {
            Drain();
            while (s_markOverflow)
            {
                s_markOverflow = false;
                RescanMarkedObjects();
                Drain();
            }
        }

        /// <summary>During a collection, after marking: whether <paramref name="obj"/> survives. Objects outside the GC heap always do.</summary>
        private static bool IsLive(void* obj)
        {
            void* found = GcHeap.FindObject((ulong)obj);
            return found == null || (*GcHeap.Header(found) & MarkBit) != 0;
        }

        private static void MarkObject(void* obj) => MarkCandidate((ulong)obj);

        private static void ScanThread(ThreadControlBlock* thread)
        {
            MarkCandidate((ulong)thread->Argument);
            MarkCandidate((ulong)thread->ThreadStaticStorage);
            Execution.Statics.ScanThreadStatics(thread, &MarkObject, &Execution.ContextCollector.IsRooted);
            if (thread->ThreadPointer != 0)
            {
                ThreadLocalStorage.Range(thread->ThreadPointer, out ulong low, out ulong high);
                ScanRange(low, high);
            }
            if (thread == Scheduler.Current || thread->State == ThreadState.Exited || thread->StackTop == 0)
                return;
            // A thread running on a parked CPU: its registers are spilled below SuspendedRsp; SavedRsp is stale.
            ScanRange(thread->SuspendedRsp != 0 ? thread->SuspendedRsp : thread->SavedRsp, thread->StackTop);
        }

        private static void ScanRange(ulong low, ulong high)
        {
            for (ulong* word = (ulong*)low; word < (ulong*)high; word++)
                MarkCandidate(*word);
        }

        private static void MarkSlot(void** slot) => MarkCandidate((ulong)*slot);

        /// <summary>Conservative: any address inside a live block marks that block's object.</summary>
        private static void MarkCandidate(ulong value)
        {
            void* obj = GcHeap.FindObject(value);
            if (obj != null)
                MarkAndPush(obj);
        }

        private static void MarkAndPush(void* obj)
        {
            ulong* header = GcHeap.Header(obj);
            if ((*header & MarkBit) != 0)
                return;
            *header |= MarkBit;
            if (!(*(MethodTable**)obj)->ContainsGCPointers)
                return;
            if (s_markCount == MarkStackCapacity)
            {
                s_markOverflow = true;      // marked but not traced: found again by RescanMarkedObjects
                return;
            }
            s_markStack[s_markCount++] = obj;
        }

        private static void Drain()
        {
            while (s_markCount > 0)
                TraceReferences(s_markStack[--s_markCount]);
        }

        /// <summary>After a mark-stack overflow: traces every marked object again so none is missed (re-marking is a no-op).</summary>
        private static void RescanMarkedObjects()
        {
            for (ulong block = GcHeap.Start; block < GcHeap.End;)
            {
                void* obj = (void*)(block + GcHeap.ObjectHeaderSize);
                ulong size = GcHeap.BlockSize(obj);
                if (!GcHeap.IsFree(obj) && (*GcHeap.Header(obj) & MarkBit) != 0 && (*(MethodTable**)obj)->ContainsGCPointers)
                {
                    TraceReferences(obj);
                    if (s_markOverflow)
                        Drain();
                }
                block += size;
            }
        }

        /// <summary>Marks every object referenced from <paramref name="obj"/>'s reference fields, per its GCDesc.</summary>
        private static void TraceReferences(void* obj)
        {
            MethodTable* type = *(MethodTable**)obj;
            byte* o = (byte*)obj;
            ulong size = GcHeap.BlockSize(obj);
            long seriesCount = *((long*)type - 1);
            nuint* series = (nuint*)((long*)type - 1) - 2;      // highest series: { seriessize, startoffset }

            if (seriesCount >= 0)
            {
                for (long i = 0; i < seriesCount; i++, series -= 2)
                {
                    void** field = (void**)(o + series[1]);
                    void** stop = (void**)((byte*)field + (long)series[0] + (long)size);
                    for (; field < stop; field++)
                        MarkField(*field);
                }
                return;
            }

            // Array of structs: repeating { uint nptrs; uint skip } items, from the highest series down.
            void** element = (void**)(o + series[1]);
            byte* end = o + size - GcHeap.ObjectHeaderSize;
            uint* items = (uint*)series;
            while ((byte*)element < end)
            {
                for (long i = 0; i > seriesCount; i--)
                {
                    uint count = items[2 * i];
                    uint skip = items[2 * i + 1];
                    void** stop = element + count;
                    do
                    {
                        MarkField(*element);
                        element++;
                    } while (element < stop);
                    element = (void**)((byte*)stop + skip);
                }
            }
        }

        /// <summary>Precise: a reference field holds null, a frozen (image) object, or an object start in the heap.</summary>
        private static void MarkField(void* reference)
        {
            ulong address = (ulong)reference;
            if (address < GcHeap.Start || address >= GcHeap.End)
                return;
            MarkAndPush(reference);
        }

        /// <summary>Frees every unmarked block, coalescing runs into free blocks, and clears the marks of survivors.</summary>
        private static void Sweep()
        {
            GcHeap.ResetFreeList();
            ulong freeStart = 0;
            ulong freedBytes = 0;
            ulong liveBytes = 0;
            ulong liveObjects = 0;

            ulong block = GcHeap.Start;
            ulong end = GcHeap.End;
            while (block < end)
            {
                void* obj = (void*)(block + GcHeap.ObjectHeaderSize);
                ulong size = GcHeap.BlockSize(obj);
                bool free = GcHeap.IsFree(obj);
                bool live = !free && (*GcHeap.Header(obj) & MarkBit) != 0;

                if (live)
                {
                    *GcHeap.Header(obj) &= ~MarkBit;
                    liveBytes += size;
                    liveObjects++;
                    if (freeStart != 0)
                    {
                        GcHeap.AddFreeBlock(freeStart, block - freeStart);
                        freeStart = 0;
                    }
                }
                else
                {
                    if (!free)
                        freedBytes += size;
                    if (freeStart == 0)
                        freeStart = block;
                    else
                        GcHeap.ClearBlockStart(block);
                }
                block += size;
            }

            if (freeStart != 0)
            {
                GcHeap.ClearBlockStart(freeStart);
                GcHeap.TrimEnd(freeStart);
            }

            s_lastFreedBytes = freedBytes;
            s_lastLiveBytes = liveBytes;
            GcHeap.OnCollectionFinished(liveBytes, liveObjects);
        }
    }
}
