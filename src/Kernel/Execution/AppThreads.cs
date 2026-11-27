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
        /// <param name="stackSize">0 for the default. Smaller requests get the default: RyuJIT compiles on the calling thread's stack.</param>
        /// <remarks>Detached, as upstream's pthread: <c>Thread.Join</c> waits on a managed event.</remarks>
        public static bool Create(nint stackSize, delegate* unmanaged<nint, nint> entry, nint parameter)
        {
            var start = (Start*)NativeHeap.Allocate((ulong)sizeof(Start));
            start->Entry = entry;
            start->Parameter = parameter;
            ulong stackBytes = (ulong)stackSize > Scheduler.DefaultStackBytes ? (ulong)stackSize : Scheduler.DefaultStackBytes;
            if (stackBytes > KernelAddressSpace.MaxStackBytes)
                stackBytes = KernelAddressSpace.MaxStackBytes;      // committed on demand anyway: the size only bounds growth
            Scheduler.Create(&Run, start, joinable: false, stackBytes, ThreadRole.App);
            return true;
        }

        private static void Run(void* argument)
        {
            Start start = *(Start*)argument;
            NativeHeap.Free(argument);
            start.Entry(start.Parameter);
            Detach();
        }

        private static void Detach()
        {
            if (s_exitCallback != null)
                s_exitCallback();
            Statics.ReleaseThreadStatics();
        }

        /// <summary>
        /// An app exception nothing on this thread handles (dispatch is still in its first pass): reported through
        /// <c>OsNet.Runtime.AppHost</c>, then only this thread ends, not the machine (Tech-Debt C28). Returns, so the
        /// caller fails fast, on the boot thread, which nothing would replace.
        /// </summary>
        /// <remarks>No <c>finally</c> of the abandoned frames runs: locks they hold stay held.</remarks>
        public static void EndOnUnhandledException(void* exception)
        {
            if (Scheduler.Current->BorrowedStack)
                return;
            MetadataType host = ExecutionEngine.Context.LoadModule("OsNet.Runtime", throwIfNotFound: false)?
                .GetType("OsNet.Runtime"u8, "AppHost"u8, throwIfNotFound: false) as MetadataType;
            MethodDesc report = host?.GetMethod("ReportUnhandledOnThread"u8, null);
            try
            {
                if (report != null)
                    ((delegate*<void*, void>)MethodEntryPoints.Code(report))(exception);
            }
            catch (JitFailure)
            {
            }
            Diagnostics.Log.Write("os.net: app thread ");
            Diagnostics.Log.WriteDecimal(Scheduler.Current->Id);
            Diagnostics.Log.WriteLine(" ended by an unhandled exception");
            Detach();
            Scheduler.Exit();
        }

        /// <summary>
        /// OsNetApps_ExitThread: ends the calling thread now, as <c>Environment.FailFast</c> ends an app: no <c>finally</c> of
        /// its frames runs. A boot-stack thread is not ended.
        /// </summary>
        public static void ExitCurrent()
        {
            if (Scheduler.Current->BorrowedStack)
                return;
            Diagnostics.Log.Write("os.net: app thread ");
            Diagnostics.Log.WriteDecimal(Scheduler.Current->Id);
            Diagnostics.Log.WriteLine(" ended by FailFast");
            Detach();
            Scheduler.Exit();
        }

        /// <summary>OsNetApps_FailFast: <c>Environment.FailFast</c> outside any app (the host's own code) stops the machine, as upstream stops the process.</summary>
        public static void FailFast(char* message, int length) => Diagnostics.Panic.Halt("FailFast: " + new string(message, 0, length));

        /// <summary>RhGetThreadEntryPointAddress: the app CoreLib's [UnmanagedCallersOnly] Thread.ThreadEntryPoint.</summary>
        public static void* EntryPointAddress()
            => MethodEntryPoints.Code(CoreLib.Method("System.Threading", "Thread", "ThreadEntryPoint"));

        /// <summary>RhGetDefaultStackSize: every kernel thread gets the scheduler's stack size.</summary>
        public static nint DefaultStackSize() => (nint)Scheduler.DefaultStackBytes;

        /// <summary>RhSetThreadExitCallback: called when an app thread's entry returns.</summary>
        public static void SetExitCallback(delegate* unmanaged<void> callback) => s_exitCallback = callback;
    }
}
