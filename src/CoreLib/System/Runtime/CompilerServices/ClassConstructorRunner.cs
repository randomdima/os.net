using System.Runtime.InteropServices;

namespace System.Runtime.CompilerServices
{
    /// <summary>Per-type lazy class-constructor state that ILC emits next to the type's non-GC statics.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct StaticClassConstructionContext
    {
        /// <summary>Address of the class constructor while it has not run; <see cref="ClassConstructorRunner.Running"/> while it runs; 0 once done.</summary>
        public nint CctorMethodAddress;
    }

    /// <summary>Runs class constructors on first access to a type's statics. ILC binds these methods by name.</summary>
    /// <remarks>
    /// Single-threaded semantics until the scheduler exists: a constructor that re-enters its own type sees
    /// the partially initialised statics, as the CLR allows on the initialising thread.
    /// </remarks>
    internal static unsafe class ClassConstructorRunner
    {
        internal const nint Running = 1;

        private static object CheckStaticClassConstructionReturnGCStaticBase(ref StaticClassConstructionContext context, object gcStaticBase)
        {
            CheckStaticClassConstruction(ref context);
            return gcStaticBase;
        }

        private static nint CheckStaticClassConstructionReturnNonGCStaticBase(ref StaticClassConstructionContext context, nint nonGcStaticBase)
        {
            CheckStaticClassConstruction(ref context);
            return nonGcStaticBase;
        }

        private static void CheckStaticClassConstruction(ref StaticClassConstructionContext context)
        {
            nint cctor = context.CctorMethodAddress;
            if (cctor == 0 || cctor == Running)
                return;
            context.CctorMethodAddress = Running;
            ((delegate*<void>)cctor)();
            context.CctorMethodAddress = 0;
        }
    }
}
