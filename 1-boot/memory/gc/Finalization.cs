using System.Collections.Generic;
using System.Runtime;
using System.Runtime.CompilerServices;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Runtime
{
    /// <summary>
    /// One type universe's finalizer loop as the kernel sees it: its wake-up event, and the objects of its types other
    /// universes' loops took off the GC's queue for it (held by strong handles until its loop takes them).
    /// </summary>
    internal sealed unsafe class FinalizerQueue
    {
        public readonly KernelEvent Request = new KernelEvent(autoReset: true);
        public volatile bool Enabled;
        public volatile bool Draining;
        /// <summary>The universe is gone: what is routed to it is dropped unfinalized.</summary>
        public volatile bool Closed;
        private readonly List<nint> _routed = new List<nint>();

        public void Route(void* obj)
        {
            void** handle = RuntimeServices.AllocateHandle(obj);
            lock (_routed)
            {
                if (!Closed)
                {
                    _routed.Add((nint)handle);
                    handle = null;
                }
            }
            if (handle != null)
                RuntimeServices.FreeHandle(handle);
            else
                Request.Set();
        }

        /// <summary>The oldest routed object; null if none.</summary>
        public void* Take()
        {
            void** handle;
            lock (_routed)
            {
                if (_routed.Count == 0)
                    return null;
                handle = (void**)_routed[0];
                _routed.RemoveAt(0);
            }
            void* obj = *handle;
            RuntimeServices.FreeHandle(handle);
            return obj;
        }

        public bool HasRouted
        {
            get
            {
                lock (_routed)
                    return _routed.Count != 0;
            }
        }

        /// <summary>The universe was torn down: drops what was routed to it, so nothing keeps its objects.</summary>
        public void Close()
        {
            Closed = true;
            List<nint> dropped;
            lock (_routed)
            {
                dropped = new List<nint>(_routed);
                _routed.Clear();
            }
            foreach (nint handle in dropped)
                RuntimeServices.FreeHandle((void**)handle);
        }
    }

    /// <summary>
    /// Finalization for the app world, with NativeAOT's protocol over the GC's finalization queue: a collection moves
    /// unreachable finalizable objects to its ready queue (keeping them and what they reference alive), and each universe's
    /// CoreLib finalizer loop (<c>__Finalizer.ProcessFinalizers</c>, on its own thread) drains it through the exports below.
    /// </summary>
    /// <remarks>
    /// <para>Only app objects (dynamic MethodTables) are registered (<see cref="GcHeap"/>): the kernel world runs no finalizer loop.</para>
    /// <para>The GC has one queue. A loop that takes an object of another universe's type hands it to that universe's
    /// <see cref="FinalizerQueue"/> instead of running it, so no universe runs another's finalizers (OS-Plan.md §3.11); an
    /// object of a universe torn down is dropped. Collections wake the trusted universe's loop, which routes the rest.</para>
    /// </remarks>
    internal static unsafe class Finalization
    {
        [RuntimeImport("osnet_gc_next_finalizable"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void* GcNextFinalizable();

        [RuntimeImport("osnet_gc_finalizable_count"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern nuint GcFinalizableCount();

        [RuntimeImport("osnet_gc_register_for_finalization"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern int GcRegisterForFinalization(void* obj);

        [RuntimeImport("osnet_gc_set_finalization_run"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void GcSetFinalizationRun(void* obj);

        private static FinalizerQueue s_trusted;

        /// <summary>Advanced at the end of every universe's finalization round: what waiting for pending finalizers waits on.</summary>
        private static readonly KernelSequence s_roundsEnded = new KernelSequence();

        /// <summary>
        /// The longest a waiter sleeps between looks: a safety net for a change no round end announces (the caller's
        /// universe doomed, its loop gone mid-round).
        /// </summary>
        private const ulong LookMilliseconds = 10;

        /// <summary>The engine's: the queue of the universe with this id (0: trusted), null if it is gone; and the universe an object's type belongs to.</summary>
        public static delegate*<int, FinalizerQueue> QueueOf;
        public static delegate*<void*, int> UniverseOf;

        /// <summary>After a collection that queued objects: wakes the trusted finalizer loop. Called with interrupts disabled.</summary>
        public static void SignalReady()
        {
            if (s_trusted != null)
                s_trusted.Request.Set();
        }

        /// <summary>A universe's finalizer thread is about to start: from now on requests are delivered to it.</summary>
        /// <param name="trusted">The trusted universe's, which collections wake.</param>
        public static void EnableRequests(FinalizerQueue queue, bool trusted)
        {
            queue.Enabled = true;
            if (trusted)
                s_trusted = queue;
        }

        /// <summary>The calling thread's universe's queue.</summary>
        private static FinalizerQueue Mine
        {
            get
            {
                int universe = Scheduler.Current->UniverseId;
                return universe == 0 ? s_trusted : QueueOf(universe) ?? s_trusted;
            }
        }

        [RuntimeExport("RhpWaitForFinalizerRequest")]
        private static uint WaitForFinalizerRequest()
        {
            FinalizerQueue mine = Mine;
            mine.Request.Wait();
            mine.Draining = true;
            return 1;
        }

        /// <summary>
        /// A doom-aware <see cref="WaitForFinalizerRequest"/> for an isolated universe's loop: polls, so a teardown that
        /// finds the loop waiting ends it at its next look. False once the calling thread's universe is torn down.
        /// </summary>
        public static bool WaitForFinalizerRequestOrDoom()
        {
            FinalizerQueue mine = Mine;
            while (!mine.Request.Wait(100))
            {
                if (Scheduler.Current->Doomed != 0)
                    return false;
            }
            mine.Draining = true;
            return Scheduler.Current->Doomed == 0;
        }

        [RuntimeExport("RhpGetNextFinalizableObject")]
        private static void* GetNextFinalizableObject()
        {
            FinalizerQueue mine = Mine;
            int self = Scheduler.Current->UniverseId;
            while (true)
            {
                void* obj = mine.Take();
                if (obj != null)
                    return obj;
                obj = GcNextFinalizable();
                if (obj == null || UniverseOf == null)
                    return obj;
                int owner = UniverseOf(obj);
                if (owner == self)
                    return obj;
                FinalizerQueue target = QueueOf(owner);
                if (target != null && !target.Closed)
                    target.Route(obj);
            }
        }

        [RuntimeExport("RhpSignalFinalizationComplete")]
        private static void SignalFinalizationComplete(uint count, int observedFullGcCount)
        {
            FinalizerQueue mine = Mine;
            mine.Draining = false;
            if (GcFinalizableCount() != 0)
                s_trusted.Request.Set();        // queued by a collection during the round
            if (mine.HasRouted)
                mine.Request.Set();
            s_roundsEnded.Advance();
        }

        /// <summary>GC.SuppressFinalize: the GC's "finalizer run" header bit, which keeps it off the ready queue.</summary>
        [RuntimeExport("RhSuppressFinalize")]
        private static void SuppressFinalize(void* obj) => GcSetFinalizationRun(obj);

        /// <summary>GC.ReRegisterForFinalize: clears the bit, or registers again an object whose finalizer ran.</summary>
        [RuntimeExport("RhReRegisterForFinalize")]
        private static int ReRegisterForFinalize(void* obj) => GcRegisterForFinalization(obj);

        /// <summary>For kernel code: returns once the queue is empty and no finalizer is running.</summary>
        public static void WaitForPending() => WaitForPendingFinalizers(0);

        /// <summary>As <see cref="WaitForPending()"/>, for at most about <paramref name="milliseconds"/>; false if that ran out.</summary>
        /// <remarks>Bounded for callers that may be what a finalizer waits for (the finalizer thread itself, or a lock's holder).</remarks>
        public static bool WaitForPending(int milliseconds) => s_trusted == null || WaitIdle(Mine, (ulong)milliseconds);

        /// <summary>
        /// GC.WaitForPendingFinalizers: returns once the GC's queue is empty, the trusted loop (which routes the other
        /// universes' objects) is not running, and neither the caller's universe's loop nor what was routed to it.
        /// </summary>
        [RuntimeExport("RhWaitForPendingFinalizers")]
        private static void WaitForPendingFinalizers(int allowReentrantWait)
        {
            if (s_trusted != null)
                WaitIdle(Mine, ulong.MaxValue);
        }

        /// <summary>Waits, at most <paramref name="milliseconds"/>, until no finalization is pending for <paramref name="mine"/>; false if that ran out.</summary>
        private static bool WaitIdle(FinalizerQueue mine, ulong milliseconds)
        {
            ulong deadline = milliseconds == ulong.MaxValue ? ulong.MaxValue : Time.Tsc.NanosecondsSinceBoot + milliseconds * 1_000_000;
            while (true)
            {
                ulong seen = s_roundsEnded.Value;
                if (!Pending(mine) || Scheduler.Current->Doomed != 0)
                    return true;
                ulong now = Time.Tsc.NanosecondsSinceBoot;
                if (now >= deadline)
                    return false;
                s_roundsEnded.WaitPast(seen, System.Math.Min(LookMilliseconds, (deadline - now + 999_999) / 1_000_000));
            }
        }

        private static bool Pending(FinalizerQueue mine)
            => GcFinalizableCount() != 0 || s_trusted.Draining || mine.Draining || mine.HasRouted;
    }
}
