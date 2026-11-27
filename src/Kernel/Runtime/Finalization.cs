using System.Runtime;
using System.Runtime.CompilerServices;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Runtime
{
    /// <summary>
    /// Finalization for the app world, with NativeAOT's protocol over the GC's finalization queue: a collection moves
    /// unreachable finalizable objects to its ready queue (keeping them and what they reference alive), and the app
    /// CoreLib's finalizer loop (<c>__Finalizer.ProcessFinalizers</c>, on its own thread) drains it through the exports below.
    /// </summary>
    /// <remarks>Only app objects (dynamic MethodTables) are registered (<see cref="GcHeap"/>): the kernel world runs no finalizer loop.</remarks>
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

        private static KernelEvent s_request;
        private static bool s_draining;

        /// <summary>After a collection that queued objects: wakes the finalizer loop. Called with interrupts disabled.</summary>
        public static void SignalReady()
        {
            if (s_request != null)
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
        private static void* GetNextFinalizableObject() => GcNextFinalizable();

        [RuntimeExport("RhpSignalFinalizationComplete")]
        private static void SignalFinalizationComplete(uint count, int observedFullGcCount)
        {
            s_draining = false;
            if (GcFinalizableCount() != 0)
                s_request.Set();        // queued by a collection during the round
        }

        /// <summary>GC.SuppressFinalize: the GC's "finalizer run" header bit, which keeps it off the ready queue.</summary>
        [RuntimeExport("RhSuppressFinalize")]
        private static void SuppressFinalize(void* obj) => GcSetFinalizationRun(obj);

        /// <summary>GC.ReRegisterForFinalize: clears the bit, or registers again an object whose finalizer ran.</summary>
        [RuntimeExport("RhReRegisterForFinalize")]
        private static int ReRegisterForFinalize(void* obj) => GcRegisterForFinalization(obj);

        /// <summary>For kernel code: returns once the queue is empty and no finalizer is running.</summary>
        public static void WaitForPending() => WaitForPendingFinalizers(0);

        /// <summary>GC.WaitForPendingFinalizers: returns once the queue is empty and no finalizer is running.</summary>
        [RuntimeExport("RhWaitForPendingFinalizers")]
        private static void WaitForPendingFinalizers(int allowReentrantWait)
        {
            if (s_request == null)
                return;
            while (GcFinalizableCount() != 0 || s_draining)
                Scheduler.Sleep(1);
        }
    }
}
