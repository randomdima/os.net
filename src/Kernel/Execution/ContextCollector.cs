using System.Collections.Generic;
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
    /// too. A stack word into its code (<see cref="NoteCodeWord"/>) and an engine operation for it (<see cref="ScanRoots"/>)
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
        private const int MaxCandidates = 16;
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

        /// <summary>Every collectible context not yet reclaimed; replaced whole when it changes.</summary>
        private static volatile LoadContext[] s_contexts = System.Array.Empty<LoadContext>();
        private static Candidate* s_candidates;
        /// <summary>The candidates' contexts, read only before marking and after the collection, when no object moves.</summary>
        private static readonly LoadContext[] s_candidateContexts = new LoadContext[MaxCandidates];
        private static int s_candidateCount;
        private static bool s_collectedAny;
        private static nint s_delegateType;
        private static ThreadControlBlock* s_scanningThread;
        private static readonly KernelEvent s_reclaim = new KernelEvent(autoReset: true);
        private static bool s_reclaimerStarted;
        private static readonly System.Threading.Lock s_lock = new System.Threading.Lock();
        /// <summary>What kept candidates in the last full collection, for the reclaimer to log (<c>unload-trace</c>).</summary>
        private static readonly LoadContext[] s_keptContexts = new LoadContext[MaxCandidates];
        private static Candidate* s_kept;
        private static int s_keptCount;

        /// <summary>Runs the class constructor at boot: the GC calls in with the world stopped, where it could not allocate.</summary>
        public static void Initialize()
        {
            s_candidates = (Candidate*)NativeHeap.AllocateZeroed((ulong)(MaxCandidates * sizeof(Candidate)));
            s_kept = (Candidate*)NativeHeap.AllocateZeroed((ulong)(MaxCandidates * sizeof(Candidate)));
            RetiredCode.Initialize();
        }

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
            void** strong = context.KeeperHandle;
            context.KeeperHandle = RuntimeServices.AllocateHandle(context.Keeper, WeakTrackResurrection);
            RuntimeServices.FreeHandle(strong);
            EnsureReclaimer();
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

        /// <summary>Before marking: the unloading contexts this collection tries (full collections only).</summary>
        public static void BeginCollection(int condemned, int maxGeneration)
        {
            s_candidateCount = 0;
            s_collectedAny = false;
            RetiredCode.BeginCollection();
            if (condemned != maxGeneration)
                return;
            foreach (LoadContext context in s_contexts)
            {
                if (context.State != LoadContextState.Unloading || context.Unreclaimable || s_candidateCount == MaxCandidates)
                    continue;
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
                    if (s_trace)
                    {
                        s_keptContexts[s_keptCount] = context;
                        s_kept[s_keptCount++] = s_candidates[i];
                    }
                    continue;
                }
                context.MarkCollected();
                Statics.ClearThreadStatics(context.Id);
                s_collectedAny = true;
            }
            s_candidateCount = 0;
        }

        /// <summary>The world runs again: wakes the reclaimer if a context went, or the trace has something to say.</summary>
        public static void AfterCollection()
        {
            if (s_collectedAny || s_keptCount != 0 || RetiredCode.HasFreeable)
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

        /// <summary>Frees what collected contexts owned, outside the collection: that takes the engine's locks.</summary>
        private static void Reclaimer(void* argument)
        {
            while (true)
            {
                s_reclaim.Wait();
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
                foreach (LoadContext context in s_contexts)
                {
                    if (context.State != LoadContextState.Collected)
                        continue;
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
            }
        }
    }
}
