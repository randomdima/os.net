using Internal.TypeSystem;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// Threads of the app world: the runtime hooks behind each universe's CoreLib <c>System.Threading.Thread</c>
    /// (NativeAOT's Thread.NativeAot.Unix.cs), backed by kernel scheduler threads.
    /// </summary>
    /// <remarks>
    /// These bind by name for app code only (<see cref="NativeBinding"/>), so no universe's thread-exit callback replaces
    /// the kernel's own. A thread belongs to the universe whose CoreLib started it (<see cref="ThreadControlBlock.UniverseId"/>):
    /// its exit callback is that universe's, and an isolated universe's teardown ends it (<see cref="Isolation"/>). Which
    /// universe calls is told by the binding: the trusted one's code binds these, an isolated one's the variants that take
    /// the calling thread's universe, as only its own threads run its code.
    /// </remarks>
    internal static unsafe class AppThreads
    {
        private struct Start
        {
            public delegate* unmanaged<nint, nint> Entry;
            public nint Parameter;
        }

        /// <summary>SystemNative_CreateThread: runs <paramref name="entry"/>(<paramref name="parameter"/>) on a new kernel thread.</summary>
        /// <param name="stackSize">0 for the default. Smaller requests get the default: RyuJIT compiles on the calling thread's stack.</param>
        /// <remarks>Detached, as upstream's pthread: <c>Thread.Join</c> waits on a managed event.</remarks>
        public static bool Create(nint stackSize, delegate* unmanaged<nint, nint> entry, nint parameter)
            => Create(ExecutionEngine.Context, stackSize, entry, parameter);

        /// <summary>SystemNative_CreateThread as an isolated universe's code binds it.</summary>
        public static bool CreateIsolated(nint stackSize, delegate* unmanaged<nint, nint> entry, nint parameter)
            => Create(Universes.OfCurrentThread(), stackSize, entry, parameter);

        private static bool Create(AppTypeSystemContext universe, nint stackSize, delegate* unmanaged<nint, nint> entry, nint parameter)
        {
            if (universe.Doomed)
                return false;
            var start = (Start*)NativeHeap.Allocate((ulong)sizeof(Start));
            start->Entry = entry;
            start->Parameter = parameter;
            ulong stackBytes = (ulong)stackSize > Scheduler.DefaultStackBytes ? (ulong)stackSize : Scheduler.DefaultStackBytes;
            if (stackBytes > KernelAddressSpace.MaxStackBytes)
                stackBytes = KernelAddressSpace.MaxStackBytes;      // committed on demand anyway: the size only bounds growth
            // An isolated universe's threads all run for its one app; a trusted thread works for whoever created it until told otherwise.
            int owner = universe.IsIsolated ? universe.Id : Scheduler.Current->Owner;
            Scheduler.Create(&Run, start, joinable: false, stackBytes, ThreadRole.App, universe.Id, universe.Pool, owner);
            return true;
        }

        private static void Run(void* argument)
        {
            Start start = *(Start*)argument;
            NativeHeap.Free(argument);
            start.Entry(start.Parameter);
            Detach();
        }

        /// <summary>The thread runs no more app code: its universe's CoreLib forgets it, its thread statics go.</summary>
        private static void Detach()
        {
            ThreadControlBlock* self = Scheduler.Current;
            if (self->Doomed == 0 && Universes.Find(self->UniverseId) is { ThreadExitCallback: not null } universe)
                universe.ThreadExitCallback();
            Statics.ReleaseThreadStatics();
        }

        /// <summary>
        /// An app exception nothing on this thread handles (dispatch is still in its first pass): reported through the
        /// exception's universe's <c>OsNet.Runtime.AppHost</c>, then only this thread ends, not the machine (Tech-Debt C28).
        /// Returns, so the caller fails fast, on the boot thread, which nothing would replace.
        /// </summary>
        /// <remarks>No <c>finally</c> of the abandoned frames runs: locks they hold stay held.</remarks>
        public static void EndOnUnhandledException(void* exception)
        {
            if (Scheduler.Current->BorrowedStack)
                return;
            AppTypeSystemContext universe = Universes.OfMethodTable(*(Runtime.MethodTable**)exception) ?? ExecutionEngine.Context;
            MethodDesc report = universe.OsNetRuntimeType("AppHost")?.GetMethod("ReportUnhandledOnThread"u8, null);
            try
            {
                if (report != null && !universe.Doomed)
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

        /// <summary>
        /// Ends the calling thread of a universe being torn down, from a wait its universe's code called directly: it holds
        /// nothing of another universe's, and its own universe runs no more code, so neither its <c>finally</c> blocks
        /// nor its CoreLib's exit callback run.
        /// </summary>
        public static void ExitDoomed()
        {
            Statics.ReleaseThreadStatics();
            Scheduler.Exit();
        }

        /// <summary>OsNetApps_FailFast: <c>Environment.FailFast</c> outside any app (the host's own code) stops the machine, as upstream stops the process.</summary>
        public static void FailFast(char* message, int length) => Diagnostics.Panic.Halt("FailFast: " + new string(message, 0, length));

        /// <summary>RhGetThreadEntryPointAddress: the trusted CoreLib's [UnmanagedCallersOnly] Thread.ThreadEntryPoint.</summary>
        public static void* EntryPointAddress() => EntryPointAddress(ExecutionEngine.Context);

        /// <summary>RhGetThreadEntryPointAddress as an isolated universe's code binds it.</summary>
        public static void* EntryPointAddressIsolated() => EntryPointAddress(Universes.OfCurrentThread());

        private static void* EntryPointAddress(AppTypeSystemContext universe)
            => MethodEntryPoints.Code(universe.CoreLibMethod("System.Threading", "Thread", "ThreadEntryPoint"));

        /// <summary>RhGetDefaultStackSize: every kernel thread gets the scheduler's stack size.</summary>
        public static nint DefaultStackSize() => (nint)Scheduler.DefaultStackBytes;

        /// <summary>RhSetThreadExitCallback: called when one of the trusted universe's threads ends.</summary>
        public static void SetExitCallback(delegate* unmanaged<void> callback) => ExecutionEngine.Context.ThreadExitCallback = callback;

        /// <summary>RhSetThreadExitCallback as an isolated universe's code binds it.</summary>
        public static void SetExitCallbackIsolated(delegate* unmanaged<void> callback) => Universes.OfCurrentThread().ThreadExitCallback = callback;
    }
}
