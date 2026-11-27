using System.Runtime;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Runtime
{
    /// <summary>
    /// Finalization for the app world, with NativeAOT's protocol: the collector moves unreachable finalizable objects
    /// to a ready queue (keeping them and what they reference alive), and the app CoreLib's finalizer loop
    /// (<c>__Finalizer.ProcessFinalizers</c>, on its own thread) drains it through the exports below.
    /// </summary>
    /// <remarks>
    /// <para>Only app objects (dynamic MethodTables) are registered: the kernel world runs no finalizer loop.</para>
    /// <para>State lives in the object header's low bits (the collector uses only bit 63): registered, and
    /// suppressed (<c>GC.SuppressFinalize</c>).</para>
    /// </remarks>
    internal static unsafe class Finalization
    {
        private const ulong RegisteredBit = 1UL << 0;
        private const ulong SuppressedBit = 1UL << 1;
        private const int InitialCapacity = 1024;

        private static void** s_registered;
        private static int s_registeredCount;
        private static int s_registeredCapacity;

        private static void** s_ready;
        /// <summary>The finalizer takes from s_ready[s_readyHead]; both indexes return to 0 once it catches up.</summary>
        private static int s_readyHead;
        private static int s_readyCount;
        private static int s_readyCapacity;

        private static KernelEvent s_request;
        private static bool s_draining;

        public static void Register(void* obj)
        {
            if (!(*(MethodTable**)obj)->IsDynamicType)
                return;
            InterruptGuard guard = InterruptGuard.Enter();
            Append(ref s_registered, ref s_registeredCount, ref s_registeredCapacity, obj);
            *GcHeap.Header(obj) |= RegisteredBit;
            guard.Exit();
        }

        private static void Append(ref void** list, ref int count, ref int capacity, void* obj)
        {
            if (count == capacity)
            {
                int grown = capacity == 0 ? InitialCapacity : capacity * 2;
                var larger = (void**)NativeHeap.Allocate((ulong)grown * (ulong)sizeof(void*));
                if (larger == null)
                    Diagnostics.Panic.Halt("finalization queue: out of memory");
                for (int i = 0; i < count; i++)
                    larger[i] = list[i];
                if (list != null)
                    NativeHeap.Free(list);
                list = larger;
                capacity = grown;
            }
            list[count++] = obj;
        }

        /// <summary>Objects waiting for their finalizer are roots until it has run.</summary>
        public static void ForEachReadyObject(delegate*<void*, void> visit)
        {
            for (int i = s_readyHead; i < s_readyCount; i++)
                visit(s_ready[i]);
        }

        /// <summary>
        /// During a collection, after marking: moves registered objects that are not live to the ready queue and marks
        /// them (the caller then traces from them). Suppressed ones are dropped. Returns whether any were queued.
        /// </summary>
        public static bool QueueUnreachable(delegate*<void*, bool> isLive, delegate*<void*, void> mark)
        {
            int kept = 0;
            bool queued = false;
            for (int i = 0; i < s_registeredCount; i++)
            {
                void* obj = s_registered[i];
                if (isLive(obj))
                {
                    s_registered[kept++] = obj;
                    continue;
                }
                ulong* header = GcHeap.Header(obj);
                *header &= ~RegisteredBit;
                if ((*header & SuppressedBit) != 0)
                {
                    *header &= ~SuppressedBit;
                    continue;
                }
                Append(ref s_ready, ref s_readyCount, ref s_readyCapacity, obj);
                mark(obj);
                queued = true;
            }
            s_registeredCount = kept;
            return queued;
        }

        /// <summary>After a collection that queued objects: wakes the finalizer loop. Called with interrupts disabled.</summary>
        public static void SignalReady()
        {
            if (s_readyCount != 0 && s_request != null)
                s_request.Set();
        }

        /// <summary>The app domain's finalizer thread is about to start: from now on requests are delivered.</summary>
        public static void EnableRequests() => s_request ??= new KernelEvent(autoReset: true);

        [RuntimeExport("RhpWaitForFinalizerRequest")]
        private static uint WaitForFinalizerRequest()
        {
            s_request.Wait();
            s_draining = true;
            return 1;
        }

        [RuntimeExport("RhpGetNextFinalizableObject")]
        private static void* GetNextFinalizableObject()
        {
            InterruptGuard guard = InterruptGuard.Enter();
            void* obj = null;
            if (s_readyCount != 0)
            {
                obj = s_ready[s_readyHead++];
                if (s_readyHead == s_readyCount)
                    s_readyHead = s_readyCount = 0;
            }
            guard.Exit();
            return obj;
        }

        [RuntimeExport("RhpSignalFinalizationComplete")]
        private static void SignalFinalizationComplete(uint count, int observedFullGcCount)
        {
            s_draining = false;
            if (s_readyCount != 0)
                s_request.Set();        // queued by a collection during the round
        }

        [RuntimeExport("RhSuppressFinalize")]
        private static void SuppressFinalize(void* obj)
        {
            InterruptGuard guard = InterruptGuard.Enter();
            *GcHeap.Header(obj) |= SuppressedBit;
            guard.Exit();
        }

        /// <summary>Clears suppression; an object whose finalizer already ran is registered again.</summary>
        [RuntimeExport("RhReRegisterForFinalize")]
        private static int ReRegisterForFinalize(void* obj)
        {
            InterruptGuard guard = InterruptGuard.Enter();
            ulong* header = GcHeap.Header(obj);
            *header &= ~SuppressedBit;
            bool registered = (*header & RegisteredBit) != 0;
            guard.Exit();
            if (!registered)
                Register(obj);
            return 1;
        }

        /// <summary>For kernel code: returns once the queue is empty and no finalizer is running.</summary>
        public static void WaitForPending() => WaitForPendingFinalizers(0);

        /// <summary>GC.WaitForPendingFinalizers: returns once the queue is empty and no finalizer is running.</summary>
        [RuntimeExport("RhWaitForPendingFinalizers")]
        private static void WaitForPendingFinalizers(int allowReentrantWait)
        {
            if (s_request == null)
                return;
            while (s_readyCount != 0 || s_draining)
                Scheduler.Sleep(1);
        }
    }
}
