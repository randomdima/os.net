using System.Collections.Generic;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Runtime;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// Unloading in the collector (OS-Plan.md §3.11, D33): a stopped app's load context goes once a full collection finds
    /// nothing outside it that references its types or code.
    /// </summary>
    /// <remarks>
    /// <para>Upstream's collectible types, as CoreCLR's loader allocators use them: each collectible context has a
    /// <i>keeper</i>, a pinned object that its statics hang off (dependent handles, <see cref="Statics"/>). While the
    /// context lives a strong handle roots the keeper. Once it unloads only a long weak handle does, and its MethodTables
    /// carry the GC's Collectible flag, so the GC asks <see cref="KeeperOf"/> for the keeper of every live object of its
    /// types and marks it. Delegate types carry the flag always: a live delegate into the context's code marks the keeper
    /// too; so do the context's GC statics holders, which are kept only by the keeper's dependent handles but may be held
    /// from outside (a stale stack word). Every context kept weakly is tried in every full collection. A stack word into its code (<see cref="NoteCodeWord"/>) and an engine operation for it (<see cref="ScanRoots"/>)
    /// are roots of the keeper. An object of its types waiting for its finalizer is resurrected before long weak handles
    /// are cleared, so it keeps the keeper.</para>
    /// <para>A full collection that clears the weak handle collected everything the context owned on the heap
    /// (<see cref="Decide"/>); the reclaimer thread frees its code, types and engine records afterwards. Keepers live in the
    /// pinned object heap, which only full collections collect.</para>
    /// <para>Stacks are scanned conservatively: a stale return address keeps a context until it is overwritten (Tech-Debt C31).</para>
    /// <para>Everything read with the world stopped is native memory or frozen state: no allocation, no lock.</para>
    /// </remarks>
    internal static unsafe class ContextCollector
    {
        /// <summary>The GC's MTFlag_Collectible (gc/env/gcenv.object.h), a bit NativeAOT's MethodTable leaves unused.</summary>
        public const uint CollectibleFlag = 0x0020_0000;
        /// <summary>Room for candidates at boot; it grows with the contexts kept weakly (<see cref="Unloading"/>).</summary>
        private const int InitialCandidates = 16;
        /// <summary>Kept and collected contexts the trace and <c>unload-check</c> name, per collection.</summary>
        private const int MaxTraced = 16;
        private const int WeakTrackResurrection = 1;

        /// <summary>
        /// What the GC's callbacks read of a candidate: native memory only, since they also run while the GC moves objects.
        /// </summary>
        private struct Candidate
        {
            /// <summary>The context's code ranges (<see cref="LoadContext.CollectorSnapshot"/>); its types are found by <see cref="TypeHeap.OwnerOf"/>.</summary>
            public nint* Snapshot;
            public int Id;
            public void* Keeper;
            public bool InUse;
            public bool Referenced;
            public int Reason;
            public ulong Detail;
            /// <summary>For a stack word: the scanned thread's role and universe.</summary>
            public ThreadRole Role;
            public int Universe;
            /// <summary>For a live object: its MethodTable.</summary>
            public nint Type;
        }

        private const int ReasonInUse = 1, ReasonStack = 2, ReasonObject = 3, ReasonDelegate = 4;

        private static bool s_trace = Boot.CommandLine.HasFlag("unload-trace");

        /// <summary><c>unload-trace</c>: what keeps a context is logged.</summary>
        public static bool Tracing => s_trace;

        /// <summary>
        /// <c>unload-check</c> (Tech-Debt C34): after a full collection that collected a context, the whole heap is walked for
        /// objects whose MethodTable is still in a collected context's type chunks, which the reclaimer is about to unmap.
        /// The reclaimer logs what it found.
        /// </summary>
        private static readonly bool s_check = Boot.CommandLine.HasFlag("unload-check");
        /// <summary><c>native-keep</c>: the native heap keeps a reclaimed context's frames (as before 2026-12-02), for comparisons.</summary>
        private static readonly bool s_keepNative = Boot.CommandLine.HasFlag("native-keep");
        private const int MaxStrays = 16;
        private struct Stray
        {
            public ulong Object;
            public nint Type;
            public int Owner;
            public int Generation;
            public bool Reclaimed;                                      // of a context reclaimed earlier, not of this collection's
        }
        private static Stray* s_strays;
        private static int s_strayCount, s_strayTotal;
        private static int* s_collectedIds;
        private static int s_collectedIdCount;

        /// <summary><c>unload-check</c>: reclaimed contexts' type chunks stay mapped, so a later object of their types can be found and named.</summary>
        public static bool Checking => s_check;
        private const int MaxContextIds = 65536;
        private static byte* s_reclaimedIds;                            // by context id: 1 once reclaimed
        private static readonly Dictionary<nint, string> s_reclaimedTypes = new Dictionary<nint, string>();

        /// <summary>Before a context's types are forgotten: their MethodTables and names, for <see cref="ReportStrays"/>.</summary>
        public static void RememberTypes(LoadContext context, Internal.TypeSystem.TypeDesc[] types)
        {
            lock (s_reclaimedTypes)
            {
                foreach (Internal.TypeSystem.TypeDesc type in types)
                {
                    nint mt = RuntimeTypes.TryGetExisting(type);
                    if (mt != 0)
                        s_reclaimedTypes[mt] = context.Name + ": " + type.ToString();
                }
            }
            if ((uint)context.Id < MaxContextIds)
                s_reclaimedIds[context.Id] = 1;
        }

        /// <summary>Every collectible context not yet reclaimed; replaced whole when it changes.</summary>
        private static volatile LoadContext[] s_contexts = System.Array.Empty<LoadContext>();
        private static Candidate* s_candidates;
        /// <summary>The candidates' contexts, read only before marking and after the collection, when no object moves.</summary>
        private static LoadContext[] s_candidateContexts = new LoadContext[InitialCandidates];
        private static int s_candidateCount;
        /// <summary>Entries in both candidate arrays, at least the contexts kept weakly: each is tried in every full collection.</summary>
        private static int s_candidateCapacity = InitialCandidates;
        private static bool s_collectedAny;
        private static nint s_delegateType;
        private static ThreadControlBlock* s_scanningThread;
        private static readonly KernelEvent s_reclaim = new KernelEvent(autoReset: true);
        private static bool s_reclaimerStarted;
        private static readonly System.Threading.Lock s_lock = new System.Threading.Lock();
        /// <summary>What kept candidates in the last full collection, for the reclaimer to log (<c>unload-trace</c>).</summary>
        private static readonly LoadContext[] s_keptContexts = new LoadContext[MaxTraced];
        private static Candidate* s_kept;
        private static int s_keptCount;

        /// <summary>Runs the class constructor at boot: the GC calls in with the world stopped, where it could not allocate.</summary>
        public static void Initialize()
        {
            s_candidates = (Candidate*)NativeHeap.AllocateZeroed((ulong)(InitialCandidates * sizeof(Candidate)));
            s_kept = (Candidate*)NativeHeap.AllocateZeroed((ulong)(MaxTraced * sizeof(Candidate)));
            s_strays = (Stray*)NativeHeap.AllocateZeroed((ulong)(MaxStrays * sizeof(Stray)));
            s_collectedIds = (int*)NativeHeap.AllocateZeroed((ulong)(MaxTraced * sizeof(int)));
            if (s_check)
                s_reclaimedIds = (byte*)NativeHeap.AllocateZeroed(MaxContextIds);
            RetiredCode.Initialize();
            UnloadingHooks.Register(new UnloadingHooks.Callbacks
            {
                HasUnloading = &HasUnloadingNow,
                HasCandidates = &HasCandidatesNow,
                BeginCollection = &BeginCollection,
                Decide = &Decide,
                AfterCollection = &AfterCollection,
                HeapObject = &HeapObject,
                KeeperOf = &KeeperOf,
                ScanRoots = &ScanRoots,
                Scanning = &Scanning,
                NoteCodeWord = &NoteCodeWord,
            });
            if (s_check)
                Panic.CheckedCodeName = &JitFrames.NameAtForPanic;
        }

        private static bool HasUnloadingNow() => HasUnloading;
        private static bool HasCandidatesNow() => HasCandidates;

        /// <summary>A new collectible context: its keeper, rooted until the context unloads.</summary>
        public static void Add(LoadContext context)
        {
            context.Keeper = GcHeap.AllocatePinned((MethodTable*)typeof(object).TypeHandle.Value);
            context.KeeperHandle = RuntimeServices.AllocateHandle(context.Keeper);
            lock (s_lock)
            {
                var grown = new LoadContext[s_contexts.Length + 1];
                s_contexts.CopyTo(grown, 0);
                grown[^1] = context;
                s_contexts = grown;
            }
        }

        /// <summary>
        /// <paramref name="context"/> was asked to unload: its types become collectible and only a weak handle roots its
        /// keeper; the next full collections try it.
        /// </summary>
        public static void Unloading(LoadContext context)
        {
            if (s_delegateType == 0)
                s_delegateType = (nint)RuntimeTypes.Get(CoreLib.Type("System", "Delegate"));
            context.PrepareForCollection();
            lock (s_lock)
            {
                int keptWeakly = 1;
                foreach (LoadContext other in s_contexts)
                    keptWeakly += other.KeptWeakly ? 1 : 0;
                EnsureCandidateRoom(keptWeakly);
                // Tried from now on, while the strong handle still holds the keeper: a collection that clears the weak handle
                // has tried the context, so its objects and code words marked the keeper if they live (Tech-Debt C34).
                context.KeptWeakly = true;
                void** strong = context.KeeperHandle;
                context.KeeperHandle = RuntimeServices.AllocateHandle(context.Keeper, WeakTrackResurrection);
                RuntimeServices.FreeHandle(strong);
            }
            EnsureReclaimer();
        }

        /// <summary>
        /// Outside collections, under the lock: room for <paramref name="count"/> candidates. A collection that stops this
        /// thread midway reads either arrays, each at least as long as the capacity it reads.
        /// </summary>
        private static void EnsureCandidateRoom(int count)
        {
            if (count <= s_candidateCapacity)
                return;
            int capacity = System.Math.Max(count, 2 * s_candidateCapacity);
            Candidate* previous = s_candidates;
            s_candidates = (Candidate*)NativeHeap.AllocateZeroed((ulong)(capacity * sizeof(Candidate)));
            s_candidateContexts = new LoadContext[capacity];
            System.Threading.Volatile.Write(ref s_candidateCapacity, capacity);
            NativeHeap.Free(previous);
        }

        /// <summary>Starts the reclaimer thread, which also frees retired tier-0 code (<see cref="RetiredCode"/>).</summary>
        public static void EnsureReclaimer()
        {
            lock (s_lock)
            {
                if (!s_reclaimerStarted)
                {
                    s_reclaimerStarted = true;
                    Scheduler.Create(&Reclaimer, null, joinable: false);
                }
            }
        }

        /// <summary>Whether a stack scan should report words into the code heap (<see cref="NoteCodeWord"/>).</summary>
        public static bool HasCandidates => s_candidateCount != 0 || RetiredCode.Scanning;

        /// <summary>Whether a context named <paramref name="name"/> is not yet reclaimed.</summary>
        public static bool Remains(string name)
        {
            foreach (LoadContext context in s_contexts)
            {
                if (context.Name == name)
                    return true;
            }
            return false;
        }

        /// <summary>Whether a context waits for the collection that frees it: memory a full collection may still give back.</summary>
        public static bool HasUnloading
        {
            get
            {
                foreach (LoadContext context in s_contexts)
                {
                    if (context.State == LoadContextState.Unloading && !context.Unreclaimable)
                        return true;
                }
                return false;
            }
        }

        /// <summary>Contexts reclaimed so far.</summary>
        public static ulong Reclaimed { get; private set; }

        /// <summary>Collectible contexts not yet reclaimed: live, unloading, or collected and waiting for the reclaimer.</summary>
        public static int Remaining => s_contexts.Length;

        // ---- with the world stopped (GcEnvironment) ----

        /// <summary>
        /// Before marking: the unloading contexts this collection tries (full collections only), every one kept weakly. One
        /// left out would lose its keeper with its objects still live, and a later collection would take it (Tech-Debt C34).
        /// </summary>
        public static void BeginCollection(int condemned, int maxGeneration)
        {
            s_candidateCount = 0;
            s_collectedAny = false;
            RetiredCode.BeginCollection();
            if (condemned != maxGeneration)
                return;
            foreach (LoadContext context in s_contexts)
            {
                if (!context.KeptWeakly || context.State != LoadContextState.Unloading || context.Unreclaimable)
                    continue;
                if (s_candidateCount == s_candidateCapacity)
                    Panic.Halt("more contexts kept weakly than the collector has room to try");
                s_candidateContexts[s_candidateCount] = context;
                Candidate* candidate = &s_candidates[s_candidateCount++];
                *candidate = default;
                candidate->Snapshot = context.CollectorSnapshot;
                candidate->Id = context.Id;
                candidate->Keeper = context.Keeper;
                candidate->InUse = context.InUse;
                if (candidate->InUse)
                    Keep(candidate, ReasonInUse, 0);
            }
        }

        /// <summary>Roots of the keepers of contexts the engine is working for.</summary>
        public static void ScanRoots(delegate*<void**, void> report)
        {
            for (int i = 0; i < s_candidateCount; i++)
            {
                void* keeper = s_candidates[i].Keeper;      // pinned: the GC never moves it, so a copy may be reported
                if (s_candidates[i].InUse)
                    report(&keeper);
            }
        }

        /// <summary>The thread whose stack is being scanned, for the trace.</summary>
        public static void Scanning(ThreadControlBlock* thread) => s_scanningThread = thread;

        /// <summary>A stack word outside the heap: if it points into an unloading context's code, that context stays.</summary>
        public static void NoteCodeWord(ulong word, delegate*<void**, void> report)
        {
            if (!Runtime.Jit.CodeHeap.Contains((void*)word))
                return;
            RetiredCode.NoteCodeWord((nint)word);
            for (int i = 0; i < s_candidateCount; i++)
            {
                Candidate* candidate = &s_candidates[i];
                if (InCode(candidate->Snapshot, (nint)word))
                {
                    if (!candidate->Referenced)
                    {
                        Keep(candidate, ReasonStack, s_scanningThread->Id);
                        candidate->Role = s_scanningThread->Role;
                        candidate->Universe = s_scanningThread->UniverseId;
                    }
                    void* keeper = candidate->Keeper;
                    report(&keeper);
                }
            }
        }

        /// <summary>
        /// The GC's GetLoaderAllocatorObjectForGC, for a live object whose MethodTable is collectible: the keeper of the
        /// unloading context that owns its type, or whose code a delegate leads into (NativeAOT's Delegate:
        /// <c>_extraFunctionPointerOrData</c> at 24, <c>_functionPointer</c> at 32). Null otherwise. Called while marking
        /// and while the GC moves objects.
        /// </summary>
        public static void* KeeperOf(void* obj)
        {
            if (s_candidateCount == 0)
                return null;
            nint type = *(nint*)obj & ~(nint)7;     // the GC marks an object in its MethodTable pointer's low bits
            int owner = TypeHeap.OwnerOf(type);
            for (int i = 0; owner != 0 && i < s_candidateCount; i++)
            {
                Candidate* candidate = &s_candidates[i];
                if (candidate->Id == owner)
                {
                    if (!candidate->Referenced)
                    {
                        Keep(candidate, ReasonObject, (ulong)obj);
                        candidate->Type = type;
                    }
                    return candidate->Keeper;
                }
            }
            if (!IsDelegate((MethodTable*)type))
                return null;
            nint target = *(nint*)((byte*)obj + 24), thunk = *(nint*)((byte*)obj + 32);
            for (int i = 0; i < s_candidateCount; i++)
            {
                Candidate* candidate = &s_candidates[i];
                if (InCode(candidate->Snapshot, target) || InCode(candidate->Snapshot, thunk))
                {
                    if (!candidate->Referenced)
                        Keep(candidate, ReasonDelegate, (ulong)obj);
                    return candidate->Keeper;
                }
            }
            return null;
        }

        /// <summary>After a full collection: a candidate whose keeper died is collected; its thread statics go with it.</summary>
        public static void Decide(int condemned)
        {
            RetiredCode.EndCollection();
            s_keptCount = 0;
            for (int i = 0; i < s_candidateCount; i++)
            {
                LoadContext context = s_candidateContexts[i];
                s_candidateContexts[i] = null;
                if (*context.KeeperHandle != null)
                {
                    if (s_trace && s_keptCount < MaxTraced)
                    {
                        s_keptContexts[s_keptCount] = context;
                        s_kept[s_keptCount++] = s_candidates[i];
                    }
                    continue;
                }
                context.MarkCollected();
                Statics.ClearThreadStatics(context.Id);
                s_collectedAny = true;
                if (s_check && s_collectedIdCount < MaxTraced)
                    s_collectedIds[s_collectedIdCount++] = context.Id;
            }
            s_candidateCount = 0;
            if (s_check && condemned == GcEnvironment.MaxGenerationNumber)
                GcEnvironment.WalkHeap();
        }

        /// <summary>An object of the heap walk <c>unload-check</c> asked for: noted when its type is a just-collected context's.</summary>
        public static void HeapObject(void* obj)
        {
            nint type = *(nint*)obj & ~(nint)7;
            int owner = TypeHeap.OwnerOf(type);
            if (owner == 0)
                return;
            if ((uint)owner < MaxContextIds && s_reclaimedIds[owner] != 0)
            {
                if (s_strayCount < MaxStrays)
                    s_strays[s_strayCount++] = new Stray { Object = (ulong)obj, Type = type, Owner = owner, Generation = GcEnvironment.GenerationOf(obj), Reclaimed = true };
                s_strayTotal++;
                return;
            }
            for (int i = 0; i < s_collectedIdCount; i++)
            {
                if (s_collectedIds[i] != owner)
                    continue;
                if (s_strayCount < MaxStrays)
                    s_strays[s_strayCount++] = new Stray { Object = (ulong)obj, Type = type, Owner = owner, Generation = GcEnvironment.GenerationOf(obj) };
                s_strayTotal++;
                return;
            }
        }

        /// <summary>The world runs again: wakes the reclaimer if a context went, or the trace has something to say.</summary>
        public static void AfterCollection()
        {
            if (s_collectedAny || s_keptCount != 0 || RetiredCode.HasFreeable || s_strayTotal != 0)
                s_reclaim.Set();
        }

        private static void Keep(Candidate* candidate, int reason, ulong detail)
        {
            candidate->Referenced = true;
            candidate->Reason = reason;
            candidate->Detail = detail;
        }

        private static string Describe(int reason) => reason switch
        {
            ReasonInUse => "in use by the engine",
            ReasonStack => "its code on the stack of thread",
            ReasonObject => "a live object of its type at",
            ReasonDelegate => "a delegate to its code at",
            _ => "unknown (an object of its type pinned by a stack word?)",
        };

        private static bool InCode(nint* snapshot, nint address) => snapshot != null && InRanges(snapshot + 1, (int)snapshot[0], address);

        /// <summary>Whether <paramref name="address"/> lies in <paramref name="count"/> sorted (start, end) pairs.</summary>
        private static bool InRanges(nint* ranges, int count, nint address)
        {
            int low = 0, high = count - 1;
            while (low <= high)
            {
                int mid = (low + high) / 2;
                if (address < ranges[2 * mid])
                    high = mid - 1;
                else if (address >= ranges[2 * mid + 1])
                    low = mid + 1;
                else
                    return true;
            }
            return false;
        }

        private static bool IsDelegate(MethodTable* type)
        {
            if (type->HasComponentSize || s_delegateType == 0)
                return false;
            for (int depth = 0; type != null && depth < 8; depth++)
            {
                if ((nint)type == s_delegateType)
                    return true;
                type = *(MethodTable**)((byte*)type + 8);
            }
            return false;
        }

        // ---- the reclaimer ----

        /// <summary><c>unload-check</c>'s findings, logged while the types are still known (before <see cref="LoadContext.Reclaim"/>).</summary>
        private static void ReportStrays()
        {
            if (s_collectedIdCount == 0 && s_strayTotal == 0)
                return;
            Diagnostics.Log.WriteLine("os.net: unload-check: " + s_strayTotal.ToString() + " objects of collected or reclaimed contexts' types on the heap");
            for (int i = 0; i < s_strayCount; i++)
            {
                Stray* stray = &s_strays[i];
                MethodTable* type = (MethodTable*)stray->Type;
                Diagnostics.Log.WriteLine("os.net: unload-check: 0x" + stray->Object.ToString("x") + " gen " + stray->Generation.ToString()
                    + " of " + (stray->Reclaimed ? "reclaimed" : "collected") + " context " + stray->Owner.ToString() + ": " + Name(stray->Type) + " (MethodTable 0x"
                    + ((ulong)stray->Type).ToString("x") + ", " + ((*(uint*)type & CollectibleFlag) != 0 ? "collectible" : "NOT collectible") + ")");
            }
            s_strayCount = s_strayTotal = s_collectedIdCount = 0;

            static string Name(nint type)
            {
                lock (s_reclaimedTypes)
                {
                    if (s_reclaimedTypes.TryGetValue(type, out string name))
                        return name;
                }
                return RuntimeTypes.TryTypeOf((MethodTable*)type)?.ToString() ?? "?";
            }
        }

        /// <summary>Frees what collected contexts owned, outside the collection: that takes the engine's locks.</summary>
        private static void Reclaimer(void* argument)
        {
            while (true)
            {
                s_reclaim.Wait();
                if (s_check)
                    ReportStrays();
                Statics.FreeDeadHandles();
                RetiredCode.Reclaim();
                for (int i = 0; i < s_keptCount; i++)
                {
                    LoadContext context = s_keptContexts[i];
                    if (context != null)
                        Diagnostics.Log.WriteLine("os.net: " + context.Name + " (" + context.Id.ToString() + ") kept: "
                            + Describe(s_kept[i].Reason) + " 0x" + s_kept[i].Detail.ToString("x")
                            + (s_kept[i].Reason == ReasonStack ? " (" + Diagnostics.ThreadDump.Name(s_kept[i].Role) + ", universe " + s_kept[i].Universe.ToString() + ")" : "")
                            + (s_kept[i].Reason == ReasonObject ? " (" + (RuntimeTypes.TryTypeOf((MethodTable*)s_kept[i].Type)?.ToString() ?? "?") + ")" : ""));
                    s_keptContexts[i] = null;
                }
                s_keptCount = 0;
                bool reclaimed = false;
                foreach (LoadContext context in s_contexts)
                {
                    if (context.State != LoadContextState.Collected)
                        continue;
                    reclaimed = true;
                    ulong started = Time.Tsc.NanosecondsSinceBoot;
                    context.Reclaim();
                    Diagnostics.Log.WriteLine("os.net: unloaded " + context.Name + " (" + context.Id.ToString() + "): "
                        + (context.FreedCode / 1024).ToString() + " KiB code, " + (context.FreedTypes / 1024).ToString() + " KiB types and statics, "
                        + (context.FreedNative / 1024).ToString() + " KiB native; " + context.ForgottenTypes.ToString() + " types, "
                        + context.ForgottenMethods.ToString() + " methods, " + context.ForgottenHandles.ToString() + " handles; "
                        + ((Time.Tsc.NanosecondsSinceBoot - started) / 1_000_000).ToString() + " ms");
                    lock (s_lock)
                    {
                        var remaining = new List<LoadContext>(s_contexts);
                        remaining.Remove(context);
                        s_contexts = remaining.ToArray();
                        Reclaimed++;
                    }
                }
                if (reclaimed && !s_keepNative)
                {
                    ulong started = Time.Tsc.NanosecondsSinceBoot;
                    ulong given = NativeHeap.Trim();
                    if (given >= 1024 * 1024)
                        Diagnostics.Log.WriteLine("os.net: native heap gave back " + (given / 1024).ToString() + " KiB in "
                            + ((Time.Tsc.NanosecondsSinceBoot - started) / 1000).ToString() + " us");
                }
            }
        }
    }
}
