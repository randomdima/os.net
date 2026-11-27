using System.Collections.Generic;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Runtime;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// Unloading in the collector (OS-Plan.md §3.11): a stopped app's load context goes once a collection finds nothing
    /// outside it that references its types or code. The context's statics are then not roots: if no live object has one
    /// of its MethodTables, no live delegate points into its code, no stack holds a return address into it and no engine
    /// operation is using it, everything it owns is garbage; this collection sweeps its objects and statics, and the
    /// reclaimer thread frees its code, types and engine records afterwards.
    /// </summary>
    /// <remarks>
    /// <para>Objects of its types that wait for finalization are reachable: the context stays until their finalizers
    /// ran (they are its code), and is collected by a later collection.</para>
    /// <para>Stacks are scanned conservatively: a stale return address keeps a context until it is overwritten.</para>
    /// <para>Everything read with the world stopped was prepared before (<see cref="Prepare"/>): no allocation, no lock.</para>
    /// </remarks>
    internal static unsafe class ContextCollector
    {
        private sealed class Candidate
        {
            public LoadContext Context;
            /// <summary>Sorted (start, end) pairs of its code.</summary>
            public nint* Code;
            public int CodeCount;
            public bool Referenced;
            /// <summary>What kept it, for the log: a constant, and an address or thread id.</summary>
            public string Reason;
            public ulong Detail;
        }

        private static ulong s_scanningThread;
        private static bool s_trace = Boot.CommandLine.HasFlag("unload-trace");

        /// <summary>Every collectible context not yet collected, whose statics are roots; replaced whole when it changes.</summary>
        private static volatile LoadContext[] s_contexts = System.Array.Empty<LoadContext>();
        private static readonly Candidate[] s_candidates = new Candidate[16];
        private static int s_candidateCount;
        private static bool s_collectedAny;
        private static nint s_delegateType;
        private static readonly KernelEvent s_reclaim = new KernelEvent(autoReset: true);
        private static bool s_reclaimerStarted;
        private static readonly System.Threading.Lock s_lock = new System.Threading.Lock();

        static ContextCollector()
        {
            for (int i = 0; i < s_candidates.Length; i++)
                s_candidates[i] = new Candidate();
        }

        /// <summary>A new collectible context: its statics are roots from now on.</summary>
        public static void Add(LoadContext context)
        {
            lock (s_lock)
            {
                var grown = new LoadContext[s_contexts.Length + 1];
                s_contexts.CopyTo(grown, 0);
                grown[^1] = context;
                s_contexts = grown;
            }
        }

        /// <summary>A context was asked to unload: the next collections try it.</summary>
        public static void Unloading()
        {
            if (s_delegateType == 0)
                s_delegateType = (nint)RuntimeTypes.Get(CoreLib.Type("System", "Delegate"));
            lock (s_lock)
            {
                if (!s_reclaimerStarted)
                {
                    s_reclaimerStarted = true;
                    Scheduler.Create(&Reclaimer, null, joinable: false);
                }
            }
        }

        // ---- before the world stops ----

        /// <summary>Picks the contexts this collection tries, with their code ranges sorted.</summary>
        public static void Prepare()
        {
            s_candidateCount = 0;
            s_collectedAny = false;
            foreach (LoadContext context in s_contexts)
            {
                if (context.State != LoadContextState.Unloading || context.Unreclaimable || s_candidateCount == s_candidates.Length)
                    continue;
                Candidate candidate = s_candidates[s_candidateCount++];
                candidate.Context = context;
                candidate.Referenced = false;
                candidate.Reason = null;
                int blocks = context.CodeBlockCount;
                candidate.Code = (nint*)NativeHeap.Allocate((ulong)(2 * (blocks + 1)) * (ulong)sizeof(nint));
                candidate.CodeCount = context.CopyCodeRanges(candidate.Code, blocks);
            }
        }

        /// <summary>After the collection: frees what <see cref="Prepare"/> made, and wakes the reclaimer if a context went.</summary>
        public static void Finish()
        {
            for (int i = 0; i < s_candidateCount; i++)
            {
                if (s_trace && s_candidates[i].Referenced)
                    Diagnostics.Log.WriteLine("os.net: " + s_candidates[i].Context.Name + " (" + s_candidates[i].Context.Id.ToString() + ") kept: "
                        + s_candidates[i].Reason + " 0x" + s_candidates[i].Detail.ToString("x") + Describe(s_candidates[i]));
                NativeHeap.Free(s_candidates[i].Code);
                s_candidates[i].Code = null;
                s_candidates[i].Context = null;
            }
            s_candidateCount = 0;
            if (s_collectedAny)
                s_reclaim.Set();
        }

        public static bool HasCandidates => s_candidateCount != 0;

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

        /// <summary>Contexts reclaimed so far.</summary>
        public static ulong Reclaimed { get; private set; }

        /// <summary>Collectible contexts not yet reclaimed: live, unloading, or collected and waiting for the reclaimer.</summary>
        public static int Remaining => s_contexts.Length;

        // ---- with the world stopped ----

        /// <summary>Whether the context with <paramref name="id"/>'s statics are left out of the roots for now.</summary>
        private static bool IsExcluded(int id)
        {
            for (int i = 0; i < s_candidateCount; i++)
            {
                if (s_candidates[i].Context.Id == id)
                    return !s_candidates[i].Referenced;
            }
            return false;
        }

        /// <summary>Whether the statics of the context with <paramref name="id"/> are roots in this collection.</summary>
        public static bool IsRooted(int id) => !IsExcluded(id);

        /// <summary>Whether <paramref name="id"/> is a candidate found referenced: its statics become roots now.</summary>
        public static bool IsReferencedCandidate(int id)
        {
            for (int i = 0; i < s_candidateCount; i++)
            {
                if (s_candidates[i].Context.Id == id)
                    return s_candidates[i].Referenced;
            }
            return false;
        }

        /// <summary>The statics of every collectible context but the candidates.</summary>
        public static void MarkRoots(delegate*<void**, void> mark)
        {
            foreach (LoadContext context in s_contexts)
            {
                if (context.State == LoadContextState.Collected || IsExcluded(context.Id))
                    continue;
                for (int i = 0; i < context.StaticRootCount; i++)
                    mark(context.StaticRoot(i));
            }
        }

        /// <summary>
        /// After marking from the roots: which candidates something outside them still references. Returns whether any is,
        /// so the caller marks from their statics (<see cref="MarkReferencedRoots"/>).
        /// </summary>
        public static bool FindReferences(ulong currentStackPointer)
        {
            for (int i = 0; i < s_candidateCount; i++)
            {
                if (s_candidates[i].Context.InUse)
                    Keep(s_candidates[i], "in use by the engine", 0);
            }
            s_scanningThread = Scheduler.Current->Id;
            ScanStack(currentStackPointer, Scheduler.Current->StackTop);
            Scheduler.ForEachThread(&ScanThreadStack);
            WalkHeap(delegates: true);
            for (int i = 0; i < s_candidateCount; i++)
            {
                if (s_candidates[i].Referenced)
                    return true;
            }
            return false;
        }

        /// <summary>Marks the statics of candidates found referenced: they stay for this collection.</summary>
        public static void MarkReferencedRoots(delegate*<void**, void> mark)
        {
            for (int i = 0; i < s_candidateCount; i++)
            {
                Candidate candidate = s_candidates[i];
                if (!candidate.Referenced)
                    continue;
                for (int r = 0; r < candidate.Context.StaticRootCount; r++)
                    mark(candidate.Context.StaticRoot(r));
            }
        }

        /// <summary>
        /// After finalization queued what died: a candidate with an object waiting for its finalizer stays until it ran.
        /// Returns whether any did, so the caller marks their statics and traces again.
        /// </summary>
        public static bool KeepResurrected()
        {
            bool any = false;
            for (int i = 0; i < s_candidateCount; i++)
                any |= !s_candidates[i].Referenced;
            if (!any)
                return false;
            WalkHeap(delegates: false);
            for (int i = 0; i < s_candidateCount; i++)
            {
                if (s_candidates[i].Referenced)
                    return true;
            }
            return false;
        }

        /// <summary>After the sweep: the candidates nothing referenced are collected; their thread statics go with them.</summary>
        public static void Decide()
        {
            for (int i = 0; i < s_candidateCount; i++)
            {
                Candidate candidate = s_candidates[i];
                if (candidate.Referenced)
                    continue;
                candidate.Context.MarkCollected();
                Statics.ClearThreadStatics(candidate.Context.Id);
                s_collectedAny = true;
            }
        }

        private static void ScanThreadStack(ThreadControlBlock* thread)
        {
            if (thread == Scheduler.Current || thread->State == ThreadState.Exited || thread->StackTop == 0)
                return;
            s_scanningThread = thread->Id | ((ulong)thread->Role << 32);
            ScanStack(thread->SuspendedRsp != 0 ? thread->SuspendedRsp : thread->SavedRsp, thread->StackTop);
        }

        private static void ScanStack(ulong low, ulong high)
        {
            for (ulong* word = (ulong*)low; word < (ulong*)high; word++)
            {
                if (Runtime.Jit.CodeHeap.Contains((void*)*word))
                {
                    MarkCode((nint)(*word));
                    continue;
                }
                void* obj = GcHeap.FindObject(*word);
                if (obj == null)
                    continue;
                for (int i = 0; i < s_candidateCount; i++)
                {
                    Candidate candidate = s_candidates[i];
                    if (!candidate.Referenced && candidate.Context.OwnsTypeMemory(*(nint*)obj))
                        Keep(candidate, "its object on the stack of thread", s_scanningThread);
                }
            }
        }

        private static void MarkCode(nint address)
        {
            for (int i = 0; i < s_candidateCount; i++)
            {
                Candidate candidate = s_candidates[i];
                if (!candidate.Referenced && InRanges(candidate.Code, candidate.CodeCount, address))
                    Keep(candidate, s_scanningThread != 0 ? "its code on the stack of thread" : "a delegate to its code at", s_scanningThread != 0 ? s_scanningThread : (ulong)address);
            }
        }

        private static string Describe(Candidate candidate)
        {
            if (candidate.Reason == null || !candidate.Reason.EndsWith(" at", System.StringComparison.Ordinal) || candidate.Reason.Contains("delegate"))
                return "";
            try
            {
                return " " + RuntimeTypes.TypeOf(*(MethodTable**)candidate.Detail).ToString();
            }
            catch (System.Exception)
            {
                return "";
            }
        }

        private static void Keep(Candidate candidate, string reason, ulong detail)
        {
            candidate.Referenced = true;
            candidate.Reason = reason;
            candidate.Detail = detail;
        }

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
        /// Marked objects whose MethodTable is a candidate's, and (with <paramref name="delegates"/>) delegates whose
        /// function pointers lead into a candidate's code (NativeAOT's Delegate: <c>_extraFunctionPointerOrData</c> at 24,
        /// <c>_functionPointer</c> at 32).
        /// </summary>
        private static void WalkHeap(bool delegates)
        {
            s_scanningThread = 0;
            for (ulong block = GcHeap.Start; block < GcHeap.End;)
            {
                void* obj = (void*)(block + GcHeap.ObjectHeaderSize);
                ulong size = GcHeap.BlockSize(obj);
                if (!GcHeap.IsFree(obj) && (*GcHeap.Header(obj) & GarbageCollector.MarkBit) != 0)
                {
                    nint type = *(nint*)obj;
                    for (int i = 0; i < s_candidateCount; i++)
                    {
                        Candidate candidate = s_candidates[i];
                        if (!candidate.Referenced && candidate.Context.OwnsTypeMemory(type))
                            Keep(candidate, delegates ? "a live object of its type at" : "an object waiting for its finalizer at", (ulong)obj);
                    }
                    if (delegates && IsDelegate((MethodTable*)type))
                    {
                        MarkCode(*(nint*)((byte*)obj + 24));
                        MarkCode(*(nint*)((byte*)obj + 32));
                    }
                }
                block += size;
            }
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
                foreach (LoadContext context in s_contexts)
                {
                    if (context.State != LoadContextState.Collected)
                        continue;
                    context.Reclaim();
                    Diagnostics.Log.WriteLine("os.net: unloaded " + context.Name + " (" + context.Id.ToString() + "): "
                        + (context.FreedCode / 1024).ToString() + " KiB code, " + (context.FreedTypes / 1024).ToString() + " KiB types and statics, "
                        + (context.FreedNative / 1024).ToString() + " KiB native; " + context.ForgottenTypes.ToString() + " types, "
                        + context.ForgottenMethods.ToString() + " methods, " + context.ForgottenHandles.ToString() + " handles");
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
