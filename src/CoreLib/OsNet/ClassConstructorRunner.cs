namespace System.Runtime.CompilerServices
{
    /// <summary>Runs class constructors on first access to a type's statics. ILC binds these methods by name.</summary>
    /// <remarks>
    /// Replaces Test.CoreLib's runner (see third_party/dotnet-runtime/README.md). Single-threaded semantics until
    /// the thread store exists: a constructor that re-enters its own type sees the partially initialised
    /// statics, as the CLR allows on the initialising thread. With threads, a per-type lock that records its
    /// owning thread must replace the plain state check.
    /// </remarks>
    internal static unsafe class ClassConstructorRunner
    {
        private const nint Running = 1;

        private static object CheckStaticClassConstructionReturnGCStaticBase(ref StaticClassConstructionContext context, object gcStaticBase)
        {
            CheckStaticClassConstruction(ref context);
            return gcStaticBase;
        }

        private static IntPtr CheckStaticClassConstructionReturnNonGCStaticBase(ref StaticClassConstructionContext context, IntPtr nonGcStaticBase)
        {
            CheckStaticClassConstruction(ref context);
            return nonGcStaticBase;
        }

        private static void CheckStaticClassConstruction(ref StaticClassConstructionContext context)
        {
            nint cctor = context.cctorMethodAddress;
            if (cctor == 0 || cctor == Running)
                return;
            context.cctorMethodAddress = Running;
            ((delegate*<void>)cctor)();
            context.cctorMethodAddress = 0;
        }
    }
}
