using System.Runtime;
using System.Runtime.CompilerServices;
using System.Threading;
using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Runtime
{
    /// <summary>
    /// The kernel's side of upstream's standalone GC (OS-Plan.md §3.9, D37): its entry points into the GC (allocation,
    /// collection), and what the GC asks of the kernel through <c>IGCToCLR</c> and <c>GCToOSInterface</c>
    /// (1-boot/memory/gc-native, forwarding to the <c>osnet_gcee_*</c>/<c>osnet_gcos_*</c> exports below).
    /// </summary>
    /// <remarks>
    /// <para>Cooperative mode is "interrupts off": the stop IPI cannot reach such a CPU, so a thread in the GC's allocator
    /// is never stopped half-way. <see cref="Allocate"/> and <see cref="Collect"/> enter it and set the CPU's
    /// <see cref="PerCpu.GcCooperative"/>, which lets the GC open a preemptive window (interrupts on) while it waits.</para>
    /// <para>Suspension stops every other CPU, as the old collector did; threads stop wherever they are. Stacks, saved
    /// registers and TLS are scanned conservatively: what they point at is pinned. Precise roots (statics, handles) may move.</para>
    /// <para>Everything called back with the world stopped allocates nothing, takes no lock a parked thread may hold, and
    /// throws nothing.</para>
    /// </remarks>
    internal static unsafe class GcEnvironment
    {
        private const ulong InterruptFlag = 0x200;
        private const uint CallInterior = 1;
        private const uint CallPinned = 2;

        [RuntimeImport("osnet_save_flags_and_disable_interrupts"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern ulong SaveFlagsAndDisable();

        [RuntimeImport("osnet_restore_flags"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void RestoreFlags(ulong flags);

        [RuntimeImport("osnet_spill_registers_and_call"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void SpillRegistersAndCall(delegate*<ulong, void> continuation);

        [RuntimeImport("osnet_gc_initialize"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern int GcInitialize();

        [RuntimeImport("osnet_gc_alloc"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void* GcAlloc(GcAllocContext* context, nuint size, uint flags);

        [RuntimeImport("osnet_gc_publish"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void GcPublish(void* obj);

        [RuntimeImport("osnet_gc_collect"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern int GcCollect(int generation, int mode);

        [RuntimeImport("osnet_gc_walk_heap"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void GcWalkHeap();

        /// <summary>Visits every object on the heap (<see cref="UnloadingHooks.HeapObject"/>); with the world stopped.</summary>
        internal static void WalkHeap() => GcWalkHeap();

        [RuntimeImport("osnet_gc_collection_count"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern int GcCollectionCount(int generation);

        [RuntimeImport("osnet_gc_max_generation"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern int GcMaxGeneration();

        [RuntimeImport("osnet_gc_generation"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern uint GcGeneration(void* obj);

        [RuntimeImport("osnet_gc_bytes_in_use"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern nuint GcBytesInUse();

        [RuntimeImport("osnet_gc_allocated_bytes"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern ulong GcAllocatedBytes();

        [RuntimeImport("osnet_gc_last_info"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void GcLastInfo(ulong* heapBytes, ulong* fragmentedBytes, uint* generation, int* compacted);

        [RuntimeImport("osnet_gc_fix_alloc_context"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void GcFixAllocContext(GcAllocContext* context);

        [RuntimeImport("osnet_gc_promote"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void GcPromote(void* callback, void** slot, void* scanContext, uint flags);

        [RuntimeImport("osnet_gc_scan_is_promotion"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern int GcScanIsPromotion(void* scanContext);

        [RuntimeImport("osnet_gc_reason"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern int GcReason();

        [RuntimeImport("osnet_gc_compact_reason"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern int GcCompactReason();

        [RuntimeImport("osnet_gc_survival"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void GcSurvival(ulong* pinned, ulong* other);

        [RuntimeImport("osnet_gc_gen0_budget"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void GcGen0Budget(nuint* initial, nuint* most);

        [RuntimeImport("osnet_gc_report_oom"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void GcReportOutOfMemory();

        private static int s_cpuCount = 1;
        private static ulong s_pauseNanoseconds;
        private static int s_condemned;

        /// <summary>Boundaries of a collection's pause, in the order it passes them (1-boot/memory/gc-native reports 2, 6 and 8).</summary>
        private enum GcPhase
        {
            Suspend, Stopped, MarkBegin, RootsBegin, StacksEnd, RootsEnd, MarkEnd, Relocate, Aged, Done, Restart, Count,
        }

        private struct PhaseTicks
        {
            public fixed ulong At[(int)GcPhase.Count];
        }

        /// <summary>The collection in progress: TSC at each boundary passed, 0 for one not passed.</summary>
        private static PhaseTicks s_phases;
        private static uint s_scannedThreads;
        private static ulong s_scannedWords;
        private static ulong s_heapWords;
        private static ulong s_promoteTicks;
        /// <summary><c>gc-roots-timed</c>: time each conservative root's promotion (the GC's find_object and marking from it).</summary>
        private static bool s_timePromotes;

        // The scan in progress (one at a time: the world is stopped).
        private static void* s_promote;
        private static void* s_scanContext;
        private static bool s_promotion;

        [RuntimeImport("osnet_alloc_stress_state"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern int* AllocStressState();

        /// <summary>GC stress (<c>gcstress=N</c>): a collection every N allocations, of generation 0, 1 and 2 in turn.</summary>
        private static int s_stressInterval;
        /// <summary>1-boot/machine/boot/entry.S's: whether stress is on, and allocations left until its next collection.</summary>
        private static int* s_stress;
        private static int s_stressCollections;

        /// <summary>Hands the whole-RAM heap to the GC; before the first managed allocation.</summary>
        public static void Initialize(Boot.BootRequests* boot)
        {
            var mp = (Boot.MpResponse*)boot->Mp.Response;
            if (mp != null && mp->CpuCount > 1)
                s_cpuCount = (int)mp->CpuCount;
            s_stressInterval = (int)Boot.CommandLine.Number("gcstress", 0);
            s_timePromotes = Boot.CommandLine.HasFlag("gc-roots-timed");
            s_allocTrace = Boot.CommandLine.HasFlag("alloc-trace");
            s_stress = AllocStressState();
            s_stress[1] = s_stressInterval;
            s_stress[0] = s_stressInterval != 0 ? 1 : 0;
            NativeConstructors.Run();
            if (GcInitialize() == 0)
                Panic.Halt("the GC failed to initialize");
            // alloc-trace=TYPE sends every allocation down the C# path (the stress countdown, never collecting), which names
            // its type; the name is kept on first use, since storing a reference needs the write barrier boot sets up later.
            if (Boot.CommandLine.HasOption("alloc-trace"))
            {
                s_allocTrace = s_allocTraceTyped = true;
                s_stress[0] = 1;
            }
        }

        // ---- the kernel's entry points into the GC ----

        /// <summary>Allocates through the GC: refills the thread's context, or a large or pinned object of its own.</summary>
        public static void* Allocate(MethodTable* type, ulong size, int length, uint flags)
        {
            ulong saved = EnterCooperative();
            if (s_stressInterval != 0 && Volatile.Read(ref s_stress[1]) <= 0)
                CollectForStress();
            else if (s_allocTraceTyped)
                Volatile.Write(ref s_stress[1], 0);
            void* obj = GcAlloc(&PerCpu.ReadCurrentThread()->AllocContext, (nuint)size, flags);
            int round = 0;
            for (; obj == null && round < UnloadRounds && MayWaitForUnloads(saved); round++)
            {
                LeaveCooperative(saved);
                Finalization.WaitForPending(1000);
                Collect();
                saved = EnterCooperative();
                obj = GcAlloc(&PerCpu.ReadCurrentThread()->AllocContext, (nuint)size, flags);
            }
            if (round != 0)
            {
                Log.Write("os.net: an allocation of ");
                Log.WriteDecimal(size);
                Log.Write(" bytes waited for unloading contexts through ");
                Log.WriteDecimal((ulong)round);
                Log.WriteLine(obj != null ? " full collections" : " full collections in vain");
            }
            if (obj == null)
            {
                LeaveCooperative(saved);
                // The engine throws an isolated app's own OutOfMemoryException, where the thread holds no kernel lock to unwind through.
                if (OutOfMemory != null && PerCpu.This->KernelLockDepth == 0 && PerCpu.This->SpinLockDepth == 0)
                    OutOfMemory(type);
                GcReportOutOfMemory();
                Panic.Halt("managed heap exhausted");
            }
            *(MethodTable**)obj = type;
            if (type->HasComponentSize)
                *(int*)((byte*)obj + sizeof(nint)) = length;
            if ((flags & 96) != 0)
                GcPublish(obj);
            LeaveCooperative(saved);
            if (s_allocTraceTyped)
                TraceTypedAllocation(type, size);
            else if (s_allocTrace && ((flags & 96) != 0 || size >= LargeObjectBytes))
                TraceLargeAllocation(type, size, flags);
            return obj;
        }

        /// <summary>The GC's large-object threshold: such an object, and a pinned one, bypasses the thread's context.</summary>
        private const ulong LargeObjectBytes = 85_000;

        /// <summary><c>alloc-trace=TYPE</c>: app types whose name contains it, their allocations logged with their frames.</summary>
        private static bool s_allocTraceTyped;
        private static string s_allocTraceType;
        private const int TracedTypeSlots = 4096;
        /// <summary>Open addressing by MethodTable: the type, then 1 if its name matches, 2 if not.</summary>
        private static nint* s_tracedTypes;
        private static int s_tracingThread;

        /// <summary><c>alloc-trace=TYPE</c>: an object of a matching type, with the frames that allocated it.</summary>
        /// <summary><c>alloc-trace=TYPE</c> is on: allocations bumped by the C# path report too.</summary>
        public static bool TracingTypes => s_allocTraceTyped;

        public static void TraceTypedAllocation(MethodTable* type, ulong size)
        {
            int self = (int)Scheduler.Current->Id;
            if (DescribeType == null || Volatile.Read(ref s_tracingThread) == self)
                return;                                             // naming a type allocates: not traced
            if (s_allocTraceType == null)
            {
                if (Interlocked.CompareExchange(ref s_tracingThread, self, 0) != 0)
                    return;
                s_allocTraceType = Boot.CommandLine.Option("alloc-trace");
                Volatile.Write(ref s_tracingThread, 0);
            }
            if (s_tracedTypes == null)
                s_tracedTypes = (nint*)NativeHeap.AllocateZeroed(2 * TracedTypeSlots * (ulong)sizeof(nint));
            int slot = (int)(((ulong)type >> 3) % TracedTypeSlots);
            while (s_tracedTypes[2 * slot] != 0 && s_tracedTypes[2 * slot] != (nint)type)
                slot = (slot + 1) % TracedTypeSlots;
            if (s_tracedTypes[2 * slot] == 0)
            {
                if (Interlocked.CompareExchange(ref s_tracingThread, self, 0) != 0)
                    return;
                string name = DescribeType(type);
                s_tracedTypes[2 * slot + 1] = name != null && name.Contains(s_allocTraceType) ? 1 : 2;
                s_tracedTypes[2 * slot] = (nint)type;
                Volatile.Write(ref s_tracingThread, 0);
            }
            if (s_tracedTypes[2 * slot + 1] == 1 && Interlocked.CompareExchange(ref s_tracingThread, self, 0) == 0)
            {
                TraceLargeAllocation(type, size, 0);
                Volatile.Write(ref s_tracingThread, 0);
            }
        }

        /// <summary><c>alloc-trace</c>: a large or pinned object (or a traced type's), with the frames that allocated it (T21).</summary>
        private static void TraceLargeAllocation(MethodTable* type, ulong size, uint flags)
        {
            Log.BeginDirect();
            Log.Write("alloc-trace: thread ");
            Log.WriteDecimal(Scheduler.Current->Id);
            Log.Write((flags & 64) != 0 ? " allocated a pinned " : (flags & 32) != 0 || size >= LargeObjectBytes ? " allocated a large " : " allocated ");
            Log.WriteDecimal(size);
            Log.Write(" B ");
            Log.WriteLine(DescribeType != null && DescribeType(type) is { } name ? name : "kernel type " + ((ulong)type).ToString("x"));
            ulong* frames = stackalloc ulong[12];
            ThreadControlBlock* thread = Scheduler.Current;
            int count = FrameChain.Walk(Cpu.ReadFramePointer(), thread->StackBottom, thread->StackTop, frames, 12);
            for (int i = 0; i < count; i++)
            {
                Log.Write("    at ");
                Log.WriteHex(frames[i]);
                if (FrameChain.DescribeCode != null && FrameChain.DescribeCode(frames[i]) is { } method)
                {
                    Log.Write("  ");
                    Log.Write(method);
                }
                Log.WriteChar('\n');
            }
            Log.EndDirect();
        }

        /// <summary>Full collections an allocation the heap refused may wait for, each after the finalizers they queued ran.</summary>
        private const int UnloadRounds = 3;

        /// <summary>
        /// Whether a refused allocation may wait for unloading contexts to go first: the GC collected before refusing, but
        /// a context whose last references are finalizable objects of its types (weak references, conditional weak
        /// tables) goes only once their finalizers ran, one collection later. Not where the thread cannot wait.
        /// </summary>
        private static bool MayWaitForUnloads(ulong saved)
            => (saved & InterruptFlag) != 0 && PerCpu.This->KernelLockDepth == 0 && PerCpu.This->SpinLockDepth == 0
               && Scheduler.IsRunning && UnloadingHooks.HasUnloading;

        /// <summary>
        /// The engine's, given an allocation of <c>type</c> the heap cannot satisfy even after a collection: throws the app
        /// world's exception when it may, else returns and the machine halts.
        /// </summary>
        public static delegate*<MethodTable*, void> OutOfMemory;

        /// <summary>A blocking collection of <paramref name="generation"/> (-1: the GC chooses; 2: everything).</summary>
        public static void Collect(int generation = 2)
        {
            ulong saved = EnterCooperative();
            GcCollect(generation, 0);
            LeaveCooperative(saved);
        }

        /// <summary>Whether GC stress (<c>gcstress=N</c>) is on.</summary>
        public static bool Stressed => s_stressInterval != 0;

        /// <summary>The fast path's countdown: false when a stress collection is due, which sends it to <see cref="Allocate"/>.</summary>
        public static bool StressCountdown() => s_stressInterval == 0 || Interlocked.Decrement(ref s_stress[1]) > 0;

        private static void CollectForStress()
        {
            Volatile.Write(ref s_stress[1], s_stressInterval);
            int collection = Interlocked.Increment(ref s_stressCollections);
            GcCollect(collection % 8 == 0 ? 2 : collection % 2, 0);
        }

        private static ulong EnterCooperative()
        {
            if (Interrupts.InHandler)
                Panic.Halt("managed allocation inside an interrupt handler");
            ulong saved = SaveFlagsAndDisable();
            PerCpu* cpu = PerCpu.This;
            if ((cpu->KernelLockDepth != 0 || cpu->SpinLockDepth != 0) && Smp.OnlineCount > 1)
            {
                Log.Write("os.net: kernel lock depth ");
                Log.WriteDecimal((ulong)cpu->KernelLockDepth);
                Log.Write(", spinlock depth ");
                Log.WriteDecimal((ulong)cpu->SpinLockDepth);
                Log.WriteLine("");
                Panic.Halt("the GC entered under a kernel lock or spinlock");
            }
            cpu->GcCooperative = (saved & InterruptFlag) != 0;
            return saved;
        }

        /// <remarks>The GC may have let the thread wait, and move: the flag cleared is the current CPU's.</remarks>
        private static void LeaveCooperative(ulong saved)
        {
            PerCpu.This->GcCooperative = false;
            RestoreFlags(saved);
        }

        /// <summary>An exiting thread's context: what is left of it becomes a free object. Interrupts are off.</summary>
        public static void RetireAllocContext(ThreadControlBlock* thread)
        {
            GcFixAllocContext(&thread->AllocContext);
            GcFixAllocContext(&thread->EngineAllocContext);
        }

        public static int CollectionCount(int generation) => GcCollectionCount(generation);

        public static ulong TotalPauseNanoseconds => Volatile.Read(ref s_pauseNanoseconds);

        /// <summary>Bytes in use by objects now (live at the last collection plus allocated since).</summary>
        public static ulong BytesInUse => GcBytesInUse();

        public static int MaxGenerationNumber => GcMaxGeneration();

        public static int GenerationOf(void* obj) => GcHeap.Contains(obj) ? (int)GcGeneration(obj) : GcMaxGeneration();

        /// <summary>gen0's budget as the GC set it up (1-boot/memory/gc-native's GCgen0size) and the most its tuning may grow it to.</summary>
        public static void Gen0Budget(out ulong initialBytes, out ulong mostBytes)
        {
            nuint initial, most;
            GcGen0Budget(&initial, &most);
            initialBytes = initial;
            mostBytes = most;
        }

        // ---- the runtime contract (CoreLib's GC class) ----

        [RuntimeExport("RhCollect")]
        private static void CollectExport(int generation, int mode, int lowMemory)
        {
            ulong saved = EnterCooperative();
            GcCollect(generation, mode);
            LeaveCooperative(saved);
        }

        [RuntimeExport("RhGetGcTotalMemory")]
        private static long TotalMemory() => (long)GcBytesInUse();

        /// <summary>GC.GetTotalPauseDuration: time spent with the world stopped, in 100 ns ticks.</summary>
        [RuntimeExport("RhGetTotalPauseDuration")]
        private static long TotalPauseDuration() => (long)(Volatile.Read(ref s_pauseNanoseconds) / 100);

        [RuntimeExport("RhGetGcCollectionCount")]
        private static int CollectionCountExport(int generation, int getSpecialGcCount) => GcCollectionCount(generation);

        [RuntimeExport("RhGetMaxGcGeneration")]
        private static int MaxGeneration() => GcMaxGeneration();

        [RuntimeExport("RhGetGeneration")]
        private static int Generation(void* obj) => GenerationOf(obj);

        [RuntimeExport("RhGetTotalAllocatedBytes")]
        private static long TotalAllocatedBytes() => (long)GcAllocatedBytes();

        /// <summary>GC.GetAllocatedBytesForCurrentThread: what the GC handed the thread's context, less what is left of its range (upstream's formula).</summary>
        [RuntimeExport("RhGetAllocatedBytesForCurrentThread")]
        private static long AllocatedBytesForCurrentThread()
        {
            GcAllocContext* context = CurrentAllocContext();
            if (s_allocTrace)
                TraceAllocations(context);
            return context->Bytes + context->BytesUoh - (long)(context->Limit - context->Pointer);
        }

        /// <summary>
        /// <c>alloc-trace</c> (Tech-Debt T21): each call of <see cref="AllocatedBytesForCurrentThread"/> logs the objects the
        /// thread allocated since its previous call, when they lie in one range of its context (at most 4 KiB, the size of
        /// what an allocation-free measurement finds), as a measured pass's two calls bracket it.
        /// </summary>
        private static bool s_allocTrace;
        private const int AllocTraceSlots = 1024;
        private static ulong* s_allocTraceIds, s_allocTracePointers, s_allocTraceLimits;

        /// <summary>Names an app MethodTable for <c>alloc-trace</c>; set by the execution engine.</summary>
        public static delegate*<MethodTable*, string> DescribeType;

        private static void TraceAllocations(GcAllocContext* context)
        {
            if (s_allocTraceIds == null)
            {
                s_allocTraceIds = (ulong*)NativeHeap.AllocateZeroed(AllocTraceSlots * sizeof(ulong));
                s_allocTracePointers = (ulong*)NativeHeap.AllocateZeroed(AllocTraceSlots * sizeof(ulong));
                s_allocTraceLimits = (ulong*)NativeHeap.AllocateZeroed(AllocTraceSlots * sizeof(ulong));
            }
            ThreadControlBlock* thread = Scheduler.Current;
            int slot = (int)(thread->Id % AllocTraceSlots);
            ulong from = s_allocTracePointers[slot], to = context->Pointer;
            if (s_allocTraceIds[slot] == thread->Id && s_allocTraceLimits[slot] == context->Limit && to > from && to - from <= 4096)
            {
                Log.Write("alloc-trace: thread ");
                Log.WriteDecimal(thread->Id);
                Log.Write(" allocated ");
                Log.WriteDecimal(to - from);
                Log.WriteLine(" B since its previous count:");
                for (ulong obj = from; obj < to;)
                {
                    var type = *(MethodTable**)obj;
                    if (type == null)
                        break;
                    ulong size = type->BaseSize + (type->HasComponentSize ? (ulong)type->ComponentSize * *(uint*)(obj + 8) : 0);
                    Log.Write("    ");
                    Log.WriteDecimal(size);
                    Log.Write(" B ");
                    Log.WriteLine(DescribeType != null && DescribeType(type) is { } name ? name : "kernel type " + ((ulong)type).ToString("x"));
                    obj += (size + 7) & ~7UL;
                    if (size == 0)
                        break;
                }
            }
            s_allocTraceIds[slot] = thread->Id;
            s_allocTracePointers[slot] = context->Pointer;
            s_allocTraceLimits[slot] = context->Limit;
        }

        // ---- IGCToCLR (1-boot/memory/gc-native/osnet_gc_ee.cpp) ----

        [RuntimeExport("osnet_gcee_cooperative")]
        private static int Cooperative(int set)
        {
            PerCpu* cpu = PerCpu.This;
            if (set < 0)
                return cpu->GcCooperative ? 1 : 0;
            cpu->GcCooperative = set != 0;
            return set;
        }

        /// <summary>
        /// Stops every other CPU. The GC suspends from a preemptive window and goes back to cooperative mode right after,
        /// so interrupts stay off from here: they are its business again once it returns to <see cref="Allocate"/> or
        /// <see cref="Collect"/>, not at <see cref="RestartEE"/>, where turning them on would let a stop land between
        /// an allocation and its MethodTable.
        /// </summary>
        [RuntimeExport("osnet_gcee_suspend")]
        private static void SuspendEE()
        {
            SaveFlagsAndDisable();
            for (int i = 0; i < (int)GcPhase.Count; i++)
                s_phases.At[i] = 0;
            s_phases.At[(int)GcPhase.Suspend] = Time.Tsc.Now;
            s_scannedThreads = 0;
            s_scannedWords = s_heapWords = s_promoteTicks = 0;
            Smp.StopOthers();
            s_phases.At[(int)GcPhase.Stopped] = Time.Tsc.Now;
        }

        [RuntimeExport("osnet_gcee_restart")]
        private static void RestartEE()
        {
            ulong restart = Time.Tsc.Now;
            s_phases.At[(int)GcPhase.Restart] = restart;
            ulong pause = Time.Tsc.TicksToNanoseconds(restart - s_phases.At[(int)GcPhase.Suspend]);
            s_pauseNanoseconds += pause;
            ulong heapBytes, fragmentedBytes;
            uint generation;
            int compacted;
            GcLastInfo(&heapBytes, &fragmentedBytes, &generation, &compacted);
            GcStatistics.Collection collection = SplitPause(pause, compacted != 0);
            GcStatistics.Record(&collection, heapBytes, heapBytes - fragmentedBytes);
            Smp.ResumeOthers();
            UnloadingHooks.AfterCollection();
        }

        /// <summary>The pause of the collection ending, split at the boundaries it passed (a phase not passed is 0).</summary>
        private static GcStatistics.Collection SplitPause(ulong pauseNanoseconds, bool compacted)
        {
            ulong pinned, other;
            GcSurvival(&pinned, &other);
            ulong marked = At(GcPhase.MarkEnd);
            ulong relocated = At(GcPhase.Relocate);
            ulong aged = At(GcPhase.Aged) != 0 ? At(GcPhase.Aged) : At(GcPhase.Done);
            return new GcStatistics.Collection
            {
                Generation = s_condemned,
                Reason = (byte)GcReason(),
                Compacted = compacted,
                CompactReason = compacted ? (sbyte)GcCompactReason() : (sbyte)-2,
                Threads = s_scannedThreads,
                Words = Clamp(s_scannedWords),
                HeapWords = Clamp(s_heapWords),
                PinnedKiB = Clamp(pinned / 1024),
                SurvivedKiB = Clamp((pinned + other) / 1024),
                Pause = Clamp(pauseNanoseconds),
                Stop = Between(At(GcPhase.Suspend), At(GcPhase.Stopped)),
                Start = Between(At(GcPhase.Stopped), At(GcPhase.MarkBegin)),
                Mark = Between(At(GcPhase.MarkBegin), marked),
                Roots = Between(At(GcPhase.RootsBegin), At(GcPhase.RootsEnd)),
                Stacks = Between(At(GcPhase.RootsBegin), At(GcPhase.StacksEnd)),
                Promotes = s_timePromotes ? Clamp(Time.Tsc.TicksToNanoseconds(s_promoteTicks)) : 0,
                Plan = Between(marked, relocated != 0 ? relocated : aged),
                Compact = relocated != 0 ? Between(relocated, aged) : 0,
                Finish = Between(aged, At(GcPhase.Restart)),
            };
        }

        private static ulong At(GcPhase phase) => s_phases.At[(int)phase];

        private static uint Between(ulong from, ulong to) => from != 0 && to > from ? Clamp(Time.Tsc.TicksToNanoseconds(to - from)) : 0;

        private static uint Clamp(ulong value) => value > uint.MaxValue ? uint.MaxValue : (uint)value;

        [RuntimeExport("osnet_gcee_phase")]
        private static void Phase(int phase)
        {
            if (s_phases.At[phase] == 0)
                s_phases.At[phase] = Time.Tsc.Now;
        }

        [RuntimeExport("osnet_gcee_start_work")]
        private static void StartWork(int condemned, int maxGeneration)
        {
            s_condemned = condemned;
            UnloadingHooks.BeginCollection(condemned, maxGeneration);
        }

        [RuntimeExport("osnet_gcee_done")]
        private static void Done(int condemned)
        {
            s_phases.At[(int)GcPhase.Done] = Time.Tsc.Now;
            UnloadingHooks.Decide(condemned);
        }

        [RuntimeExport("osnet_gcee_heap_object")]
        private static void HeapObject(void* obj) => UnloadingHooks.HeapObject(obj);

        [RuntimeExport("osnet_gcee_enable_finalization")]
        private static void EnableFinalization() => Finalization.SignalReady();

        [RuntimeExport("osnet_gcee_loader_allocator")]
        private static void* LoaderAllocator(void* obj) => UnloadingHooks.KeeperOf(obj);

        [RuntimeExport("osnet_gcee_thread")]
        private static ThreadControlBlock* CurrentThread() => PerCpu.ReadCurrentThread();

        [RuntimeExport("osnet_gcee_alloc_context")]
        private static GcAllocContext* CurrentAllocContext() => &PerCpu.ReadCurrentThread()->AllocContext;

        [RuntimeExport("osnet_gcee_free_type")]
        private static MethodTable* FreeObjectType() => GcHeap.FreeType;

        private static delegate* unmanaged<GcAllocContext*, void*, void> s_enumerate;
        private static void* s_enumerateParameter;

        [RuntimeExport("osnet_gcee_enum_alloc_contexts")]
        private static void EnumAllocContexts(delegate* unmanaged<GcAllocContext*, void*, void> callback, void* parameter)
        {
            s_enumerate = callback;
            s_enumerateParameter = parameter;
            Scheduler.ForEachThread(&EnumerateContext);
        }

        private static void EnumerateContext(ThreadControlBlock* thread)
        {
            s_enumerate(&thread->AllocContext, s_enumerateParameter);
            s_enumerate(&thread->EngineAllocContext, s_enumerateParameter);
        }

        // ---- roots ----

        /// <summary>Every root but the handles and the finalization queue, which the GC keeps itself.</summary>
        [RuntimeExport("osnet_gcee_scan_roots")]
        private static void ScanRoots(void* promote, void* scanContext, int condemned, int maxGeneration)
        {
            s_promote = promote;
            s_scanContext = scanContext;
            s_promotion = GcScanIsPromotion(scanContext) != 0;
            Phase((int)(s_promotion ? GcPhase.RootsBegin : GcPhase.Relocate));
            SpillRegistersAndCall(&ScanFromHere);
            Scheduler.ForEachThread(&ScanThread);
            if (s_promotion)
                Phase((int)GcPhase.StacksEnd);
            Modules.ForEachStaticBaseSlot(&ReportPrecise);
            UnloadingHooks.ScanRoots(&ReportPrecise);
            if (s_promotion)
                Phase((int)GcPhase.RootsEnd);
        }

        /// <summary>
        /// <c>unload-trace</c>: an object whose conservative roots are looked for; the last stack or thread word found pointing
        /// at it (or up to 64 bytes into it), and the thread whose it is.
        /// </summary>
        internal static ulong TraceReferent;
        internal static ulong TraceHitWord;
        internal static ulong TraceHitThread;
        internal static Threading.ThreadRole TraceHitRole;
        private static ulong s_scanThreadId;
        private static Threading.ThreadRole s_scanThreadRole;

        private static void TraceWord(ulong* word)
        {
            if (*word - TraceReferent < 64)
            {
                TraceHitWord = (ulong)word;
                TraceHitThread = s_scanThreadId;
                TraceHitRole = s_scanThreadRole;
            }
        }

        private static void ScanFromHere(ulong stackPointer)
        {
            s_scanThreadId = Scheduler.Current->Id;
            s_scanThreadRole = Scheduler.Current->Role;
            UnloadingHooks.Scanning(Scheduler.Current);
            ScanRange(stackPointer, Scheduler.Current->StackTop);
        }

        private static void ScanThread(ThreadControlBlock* thread)
        {
            s_scannedThreads++;
            s_scanThreadId = thread->Id;
            s_scanThreadRole = thread->Role;
            ReportConservative((ulong*)&thread->Argument);
            ReportConservative((ulong*)&thread->ThreadStaticStorage);
            if (thread->ThreadPointer != 0)
            {
                ThreadLocalStorage.Range(thread->ThreadPointer, out ulong low, out ulong high);
                ScanRange(low, high);
            }
            if (thread == Scheduler.Current || thread->State == Threading.ThreadState.Exited || thread->StackTop == 0)
                return;
            UnloadingHooks.Scanning(thread);
            // A thread running on a parked CPU: its registers are spilled below SuspendedRsp; SavedRsp is stale.
            ScanRange(thread->SuspendedRsp != 0 ? thread->SuspendedRsp : thread->SavedRsp, thread->StackTop);
        }

        /// <summary>
        /// Every word of [<paramref name="low"/>, <paramref name="high"/>) that points into the heap is a pinned, possibly
        /// interior, root; a word pointing into an unloading context's code keeps that context.
        /// </summary>
        /// <remarks>Only while marking: conservative roots never move, so relocation skips them.</remarks>
        private static void ScanRange(ulong low, ulong high)
        {
            if (!s_promotion)
                return;
            s_scannedWords += (high - low) / sizeof(ulong);
            bool candidates = UnloadingHooks.HasCandidates;
            for (ulong* word = (ulong*)low; word < (ulong*)high; word++)
            {
                if (GcHeap.Contains((void*)*word))
                {
                    if (TraceReferent != 0)
                        TraceWord(word);
                    PromoteConservative(word);
                }
                else if (candidates)
                    UnloadingHooks.NoteCodeWord(*word, &ReportPrecise);
            }
        }

        private static void PromoteConservative(ulong* word)
        {
            s_heapWords++;
            if (!s_timePromotes)
            {
                GcPromote(s_promote, (void**)word, s_scanContext, CallInterior | CallPinned);
                return;
            }
            ulong start = Time.Tsc.Now;
            GcPromote(s_promote, (void**)word, s_scanContext, CallInterior | CallPinned);
            s_promoteTicks += Time.Tsc.Now - start;
        }

        private static void ReportConservative(ulong* word)
        {
            if (s_promotion && GcHeap.Contains((void*)*word))
            {
                if (TraceReferent != 0)
                    TraceWord(word);
                PromoteConservative(word);
            }
        }

        /// <summary>A slot holding an object reference or null; the GC updates it if the object moves.</summary>
        private static void ReportPrecise(void** slot)
        {
            if (*slot != null)
                GcPromote(s_promote, slot, s_scanContext, 0);
        }

        // ---- GCToOSInterface (1-boot/memory/gc-native/osnet_gc_os.cpp) ----

        [RuntimeExport("osnet_gcos_heap")]
        private static void Heap(ulong* start, ulong* bytes)
        {
            *start = GcHeap.Start;
            *bytes = GcHeap.Bytes;
        }

        /// <summary>Address space for the GC's bookkeeping, outside the heap: committed page by page from the reserve.</summary>
        [RuntimeExport("osnet_gcos_reserve")]
        private static void* Reserve(nuint size, nuint alignment)
        {
            return (void*)GcHeap.ReserveLow((ulong)size, (ulong)alignment);
        }

        [RuntimeExport("osnet_gcos_commit")]
        private static int Commit(byte* address, nuint size)
        {
            ulong start = PhysicalMemory.AlignDown((ulong)address, PageTables.Size4K);
            ulong end = PhysicalMemory.AlignUp((ulong)address + (ulong)size, PageTables.Size4K);
            InterruptGuard guard = InterruptGuard.Enter();
            PageTables* tables = KernelAddressSpace.Tables;
            for (ulong page = start; page < end; page += PageTables.Size4K)
            {
                if (tables->Translate(page) == ulong.MaxValue)
                {
                    tables->Map4K(page, PhysicalMemory.AllocateZeroedFrame(), PageFlags.Writable);
                    System.Threading.Interlocked.Add(ref s_bookkeepingBytes, PageTables.Size4K);
                }
            }
            guard.Exit();
            return 1;
        }

        private static ulong s_bookkeepingBytes;

        /// <summary>Frames the GC's bookkeeping holds outside its heap (mark arrays, card tables, region maps); never given back.</summary>
        public static ulong BookkeepingBytes => System.Threading.Volatile.Read(ref s_bookkeepingBytes);

        /// <summary>The GC's memory is its heap: it goes by its hard limit (the heap) and its own commit accounting.</summary>
        [RuntimeExport("osnet_gcos_memory")]
        private static void MemoryStatus(ulong* total, ulong* available)
        {
            *total = GcHeap.Bytes;
            *available = GcHeap.Bytes;
        }

        [RuntimeExport("osnet_gcos_cpu_count")]
        private static uint CpuCount() => (uint)s_cpuCount;

        [RuntimeExport("osnet_gcos_cache_size")]
        private static nuint CacheSize() => (nuint)CpuFeatures.LastLevelCacheBytes;

        [RuntimeExport("osnet_gcos_cpu_index")]
        private static uint CpuIndex() => (uint)PerCpu.This->Index;

        [RuntimeExport("osnet_gcos_thread_id")]
        private static ulong ThreadId() => PerCpu.ReadCurrentThread() != null ? PerCpu.ReadCurrentThread()->Id : 0;

        [RuntimeExport("osnet_gcos_sleep")]
        private static void Sleep(uint milliseconds)
        {
            if ((Cpu.ReadRflags() & InterruptFlag) != 0 && Scheduler.IsRunning)
                Scheduler.Sleep(milliseconds);
            else
                Time.Tsc.SpinMicroseconds((ulong)milliseconds * 1000);
        }

        [RuntimeExport("osnet_gcos_yield")]
        private static void YieldThread()
        {
            if ((Cpu.ReadRflags() & InterruptFlag) != 0 && Scheduler.IsRunning)
                Scheduler.Yield();
            else
                Cpu.Pause();
        }

        [RuntimeExport("osnet_gcos_ticks")]
        private static ulong Ticks() => Time.Tsc.Now;

        [RuntimeExport("osnet_gcos_tick_frequency")]
        private static ulong TickFrequency() => Time.Tsc.Frequency;

        /// <summary>The GC's configuration from the kernel command line: <c>gc.&lt;key&gt;=&lt;number&gt;</c>.</summary>
        [RuntimeExport("osnet_gcos_option")]
        private static long Option(byte* key, int* found)
        {
            byte* name = stackalloc byte[64];
            name[0] = (byte)'g';
            name[1] = (byte)'c';
            name[2] = (byte)'.';
            int length = 3;
            for (; key[length - 3] != 0 && length < 63; length++)
                name[length] = key[length - 3];
            name[length] = 0;
            bool present = Boot.CommandLine.TryNumber(name, out ulong value);
            *found = present ? 1 : 0;
            return present ? (long)value : 0;
        }

        [RuntimeExport("osnet_gcos_log")]
        private static void LogLine(byte* text)
        {
            Log.Write("os.net: GC: ");
            Log.WriteAscii(text);
            Log.WriteChar('\n');
        }

        [RuntimeExport("osnet_gcos_fatal")]
        private static void Fatal(byte* reason)
        {
            Log.Write("os.net: GC: ");
            Log.WriteAscii(reason);
            Log.WriteChar('\n');
            Panic.Halt("the GC failed");
        }
    }
}
