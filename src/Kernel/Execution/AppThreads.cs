using Internal.TypeSystem;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// Threads of the app world: the runtime hooks behind the app CoreLib's <c>System.Threading.Thread</c>
    /// (NativeAOT's Thread.NativeAot.Unix.cs), backed by kernel scheduler threads.
    /// </summary>
    /// <remarks>
    /// These bind by name for app code only (<see cref="NativeBinding"/>), so the app domain's thread-exit callback
    /// never replaces the kernel's own.
    /// </remarks>
    internal static unsafe class AppThreads
    {
        private struct Start
        {
            public delegate* unmanaged<nint, nint> Entry;
            public nint Parameter;
        }

        private static delegate* unmanaged<void> s_exitCallback;

        /// <summary>SystemNative_CreateThread: runs <paramref name="entry"/>(<paramref name="parameter"/>) on a new kernel thread.</summary>
        public static bool Create(nint stackSize, delegate* unmanaged<nint, nint> entry, nint parameter)
        {
            var start = (Start*)NativeHeap.Allocate((ulong)sizeof(Start));
            start->Entry = entry;
            start->Parameter = parameter;
            Scheduler.Create(&Run, start, joinable: false);
            return true;
        }

        private static void Run(void* argument)
        {
            Start start = *(Start*)argument;
            NativeHeap.Free(argument);
            start.Entry(start.Parameter);
            if (s_exitCallback != null)
                s_exitCallback();
        }

        /// <summary>RhGetThreadEntryPointAddress: the app CoreLib's [UnmanagedCallersOnly] Thread.ThreadEntryPoint.</summary>
        public static void* EntryPointAddress()
            => MethodEntryPoints.Code(CoreLib.Method("System.Threading", "Thread", "ThreadEntryPoint"));

        /// <summary>RhGetDefaultStackSize: every kernel thread gets the scheduler's stack size.</summary>
        public static nint DefaultStackSize() => (nint)Scheduler.DefaultStackBytes;

        /// <summary>RhSetThreadExitCallback: called when an app thread's entry returns.</summary>
        public static void SetExitCallback(delegate* unmanaged<void> callback) => s_exitCallback = callback;
    }
}
