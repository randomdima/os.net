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

        /// <summary>
        /// The MethodTables of reflection's own types (<see cref="HoldsTypeHandles"/>), an open-addressed set of
        /// <see cref="HandleHolderSlots"/>: their objects keep the contexts of the types they name by raw handle.
        /// </summary>
        private const int HandleHolderSlots = 4096;
        private static nint* s_handleHolders;
        private static int s_handleHolderCount;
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
            s_holders = (ulong*)NativeHeap.AllocateZeroed((ulong)(2 * MaxStrays * sizeof(ulong)));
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
            if (IsHandleHolder(type))
                return KeeperOfHandles(obj, (MethodTable*)type);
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
            if ((s_check || s_referent != 0) && condemned == GcEnvironment.MaxGenerationNumber)
            {
                s_referrerCount = 0;
                s_walked = 0;
                GcEnvironment.WalkHeap();
            }
        }

        /// <summary>
        /// <c>unload-trace</c>: the object that kept a context at the last full collection, whose referrers the next one's heap
        /// walk looks for, one link of the chain per collection (word by word, as conservatively as the stacks are scanned).
        /// </summary>
        private static ulong s_referent;
        private const int MaxReferrers = 256;
        /// <summary>Native, so that the walk does not find the referent in the trace's own arrays.</summary>
        private static ulong* s_referrers;
        private static nint* s_referrerTypes;
        private static int s_referrerCount;
        private static ulong s_walked;

        private static void FindReferrer(void* obj)
        {
            var type = (Runtime.MethodTable*)(*(nint*)obj & ~(nint)7);
            if (type == GcHeap.FreeType)
                return;
            ulong size = type->BaseSize;
            if (type->HasComponentSize)
                size += (ulong)type->ComponentSize * *(uint*)((byte*)obj + 8);
            s_walked++;
            for (ulong offset = 8; offset + 8 <= size; offset += 8)
            {
                ulong word = *(ulong*)((byte*)obj + offset);
                for (int f = 0; f < s_frontierCount; f++)
                {
                    if (s_frontier[f] != word || word == (ulong)obj)
                        continue;
                    if (s_referrerCount < MaxReferrers)
                    {
                        s_referrers[s_referrerCount] = (ulong)obj;
                        s_referrerTypes[s_referrerCount] = (nint)type;
                        s_referredTo[s_referrerCount++] = word;
                    }
                    s_frontierHit[f] = 1;
                    return;
                }
            }
        }

        /// <summary>An object of the heap walk <c>unload-check</c> asked for: noted when its type is a just-collected context's.</summary>
        public static void HeapObject(void* obj)
        {
            if (s_referent != 0)
                FindReferrer(obj);
            if (!s_check)
                return;
            nint type = *(nint*)obj & ~(nint)7;
            int owner = TypeHeap.OwnerOf(type);
            if (owner == 0)
            {
                HoldsCollectedTypeMemory(obj);
                return;
            }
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

        /// <summary>A shared object holding an address in a just-collected context's type memory as a word (a raw type handle, as reflection's objects keep).</summary>
        private static void HoldsCollectedTypeMemory(void* obj)
        {
            if (s_collectedIdCount == 0)
                return;
            var type = (MethodTable*)(*(nint*)obj & ~(nint)7);
            if (type == GcHeap.FreeType || RuntimeTypes.TryTypeOf(type) == null)
                return;                                                 // free space's stale words; the nucleus's own objects
            ulong size = type->BaseSize;
            if (type->HasComponentSize)
                size += (ulong)type->ComponentSize * *(uint*)((byte*)obj + 8);
            for (ulong offset = 8; offset + 8 <= size; offset += 8)
            {
                int held = TypeHeap.OwnerOf(*(nint*)((byte*)obj + offset));
                if (held == 0)
                    continue;
                for (int i = 0; i < s_collectedIdCount; i++)
                {
                    if (s_collectedIds[i] != held)
                        continue;
                    if (s_holderCount < MaxStrays)
                    {
                        s_holders[2 * s_holderCount] = (ulong)obj;
                        s_holders[2 * s_holderCount + 1] = *(ulong*)((byte*)obj + offset);
                        s_holderCount++;
                    }
                    return;
                }
            }
        }

        private static ulong* s_holders;
        private static int s_holderCount;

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

        /// <summary>
        /// Whether objects of <paramref name="type"/> may name types by raw handle (a MethodTable pointer, which the GC does
        /// not follow): <c>System.RuntimeType</c>, and reflection's own types and arrays of them
        /// (<c>System.Reflection.*</c>, <c>Internal.Reflection.*</c>, <c>Internal.Runtime.TypeLoader.*</c>: type infos,
        /// method invokers, argument infos). In CoreCLR a Type keeps its collectible type's loader alive; here each such
        /// object is asked about while a context unloads (<see cref="KeeperOfHandles"/>).
        /// </summary>
        public static bool HoldsTypeHandles(Internal.TypeSystem.TypeDesc type)
        {
            while (type is Internal.TypeSystem.ArrayType array)
                type = array.ElementType;
            if (type is not Internal.TypeSystem.MetadataType { Namespace: var ns, Name: var name } metadata || LoadContext.Of(type).IsCollectible)
                return false;
            if (metadata.Module == metadata.Context.SystemModule && ns.StringEquals("System") && name.StringEquals("RuntimeType"))
                return true;
            string space = ns.ToString();
            return space.StartsWith("System.Reflection", System.StringComparison.Ordinal) || space.StartsWith("Internal.Reflection", System.StringComparison.Ordinal)
                || space.StartsWith("Internal.Runtime.TypeLoader", System.StringComparison.Ordinal);
        }

        /// <summary>Notes a MethodTable <see cref="HoldsTypeHandles"/> chose, once built.</summary>
        public static void RegisterHandleHolder(MethodTable* type)
        {
            lock (s_lock)
            {
                if (s_handleHolders == null)
                    s_handleHolders = (nint*)NativeHeap.AllocateZeroed((ulong)(HandleHolderSlots * sizeof(nint)));
                if (s_handleHolderCount >= HandleHolderSlots / 2)
                    return;                                             // full: unloads of contexts named only so are not held
                int slot = Slot((nint)type);
                while (s_handleHolders[slot] != 0 && s_handleHolders[slot] != (nint)type)
                    slot = (slot + 1) & (HandleHolderSlots - 1);
                if (s_handleHolders[slot] == 0)
                {
                    System.Threading.Volatile.Write(ref s_handleHolders[slot], (nint)type);
                    s_handleHolderCount++;
                }
            }
        }

        private static int Slot(nint type) => (int)(((ulong)type >> 4) * 0x9E3779B97F4A7C15UL >> 52) & (HandleHolderSlots - 1);

        private static bool IsHandleHolder(nint type)
        {
            nint* set = s_handleHolders;
            if (set == null)
                return false;
            for (int slot = Slot(type); set[slot] != 0; slot = (slot + 1) & (HandleHolderSlots - 1))
            {
                if (set[slot] == type)
                    return true;
            }
            return false;
        }

        /// <summary>The keeper of the first candidate whose type memory a word of <paramref name="obj"/> points into; null if none.</summary>
        private static void* KeeperOfHandles(void* obj, MethodTable* type)
        {
            ulong size = type->BaseSize;
            if (type->HasComponentSize)
                size += (ulong)type->ComponentSize * *(uint*)((byte*)obj + 8);
            for (ulong offset = 8; offset + 8 <= size; offset += 8)
            {
                int owner = TypeHeap.OwnerOf(*(nint*)((byte*)obj + offset));
                for (int i = 0; owner != 0 && i < s_candidateCount; i++)
                {
                    Candidate* candidate = &s_candidates[i];
                    if (candidate->Id == owner)
                    {
                        if (!candidate->Referenced)
                        {
                            Keep(candidate, ReasonObject, (ulong)obj);
                            candidate->Type = (nint)type;
                        }
                        return candidate->Keeper;
                    }
                }
            }
            return null;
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
            for (int i = 0; i < s_holderCount; i++)
                Diagnostics.Log.WriteLine("os.net: unload-check: 0x" + s_holders[2 * i].ToString("x") + " (" + Name(*(nint*)s_holders[2 * i] & ~(nint)7)
                    + ", MethodTable 0x" + (*(nint*)s_holders[2 * i] & ~(nint)7).ToString("x") + ", base size " + ((MethodTable*)(*(nint*)s_holders[2 * i] & ~(nint)7))->BaseSize.ToString() + ") holds 0x" + s_holders[2 * i + 1].ToString("x") + ", in a collected context's type memory");
            s_holderCount = 0;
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

        /// <summary>The referrers the last heap walk found, then the next link to look for: the first referrer, or the kept object.</summary>
        private static void TraceReferrers()
        {
            if (s_referent != 0 && s_walked != 0)
            {
                for (int f = 0; f < s_frontierCount; f++)
                {
                    if (s_frontierHit[f] == 0)
                        Diagnostics.Log.WriteLine("os.net: unload-trace: no object on the heap references 0x" + s_frontier[f].ToString("x") + ": a root holds it"
                            + (GcEnvironment.TraceHitWord != 0 && f == 0 ? ", the word at 0x" + GcEnvironment.TraceHitWord.ToString("x") + " of thread " + GcEnvironment.TraceHitThread.ToString()
                                + " (" + Diagnostics.ThreadDump.Name(GcEnvironment.TraceHitRole) + ")" : ""));
                }
                int next = 0;
                for (int i = 0; i < s_referrerCount; i++)
                {
                    string name = RuntimeTypes.TryTypeOf((Runtime.MethodTable*)s_referrerTypes[i])?.ToString();
                    if (name == null)
                        continue;                                   // the nucleus's own objects
                    if (!Visited(s_referrers[i]))
                    {
                        Diagnostics.Log.WriteLine("os.net: unload-trace: 0x" + s_referredTo[i].ToString("x") + " is referenced from 0x" + s_referrers[i].ToString("x") + " (" + name + ")");
                        if (next < MaxFrontier)
                            s_frontier[next++] = s_referrers[i];
                    }
                }
                s_frontierCount = next;
                for (int f = 0; f < MaxFrontier; f++)
                    s_frontierHit[f] = 0;
                s_referent = next != 0 ? s_frontier[0] : 0;
                s_referrerCount = 0;
                GcEnvironment.TraceReferent = s_referent;
                GcEnvironment.TraceHitWord = 0;
                return;
            }
            if (s_referent == 0 && s_keptCount != 0 && s_kept[0].Reason == ReasonObject && s_visitedCount == 0)
            {
                if (s_referrers == null)
                {
                    s_referrerTypes = (nint*)NativeHeap.AllocateZeroed((ulong)(MaxReferrers * sizeof(nint)));
                    s_referrers = (ulong*)NativeHeap.AllocateZeroed((ulong)(MaxReferrers * sizeof(ulong)));
                    s_referredTo = (ulong*)NativeHeap.AllocateZeroed((ulong)(MaxReferrers * sizeof(ulong)));
                    s_frontier = (ulong*)NativeHeap.AllocateZeroed((ulong)(MaxFrontier * sizeof(ulong)));
                    s_frontierHit = (byte*)NativeHeap.AllocateZeroed(MaxFrontier);
                    s_visited = (ulong*)NativeHeap.AllocateZeroed(MaxVisited * sizeof(ulong));
                }
                GcEnvironment.TraceReferent = s_referent = s_kept[0].Detail;
                s_frontier[0] = s_referent;
                s_frontierCount = 1;
                Visited(s_referent);
            }
        }

        private const int MaxFrontier = 64;
        private const int MaxVisited = 4096;
        private static ulong* s_frontier;
        private static byte* s_frontierHit;
        private static int s_frontierCount;
        private static ulong* s_referredTo;
        private static ulong* s_visited;
        private static int s_visitedCount;

        /// <summary>Whether the referrer search has been through <paramref name="address"/> already (a cycle); notes it if not.</summary>
        private static bool Visited(ulong address)
        {
            for (int i = 0; i < s_visitedCount; i++)
            {
                if (s_visited[i] == address)
                    return true;
            }
            if (s_visitedCount < MaxVisited)
                s_visited[s_visitedCount++] = address;
            return false;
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
                if (s_trace)
                    TraceReferrers();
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
