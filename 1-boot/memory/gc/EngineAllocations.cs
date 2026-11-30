using System.Runtime;
using System.Runtime.CompilerServices;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Runtime
{
    /// <summary>
    /// The execution engine's work on an app's thread (compiling a method at its first call, building a type, allocating
    /// statics) allocates from a context of the thread's own beside the app's, so the app's
    /// <c>GC.GetAllocatedBytesForCurrentThread</c> counts only the app's objects: CoreCLR's JIT and type loader allocate
    /// outside the GC heap. A rare path compiled inside an allocation-free measurement counted the compiler's objects
    /// (Tech-Debt T21).
    /// </summary>
    /// <remarks>
    /// The two contexts swap with interrupts off, so a collection never stops the thread between them; the GC fixes
    /// both (<see cref="GcEnvironment"/>). Nested scopes swap once. App code the engine runs inside one (a class
    /// constructor) allocates from the engine's context too.
    /// </remarks>
    internal readonly unsafe struct EngineAllocations
    {
        [RuntimeImport("osnet_save_flags_and_disable_interrupts"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern ulong SaveFlagsAndDisable();

        [RuntimeImport("osnet_restore_flags"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void RestoreFlags(ulong flags);

        private readonly ThreadControlBlock* _thread;

        private EngineAllocations(ThreadControlBlock* thread) => _thread = thread;

        public static EngineAllocations Enter()
        {
            ThreadControlBlock* thread = Scheduler.Current;
            if (thread->EngineAllocationDepth++ == 0)
                Swap(thread);
            return new EngineAllocations(thread);
        }

        public void Exit()
        {
            if (--_thread->EngineAllocationDepth == 0)
                Swap(_thread);
        }

        private static void Swap(ThreadControlBlock* thread)
        {
            ulong flags = SaveFlagsAndDisable();
            (thread->AllocContext, thread->EngineAllocContext) = (thread->EngineAllocContext, thread->AllocContext);
            RestoreFlags(flags);
        }
    }
}
