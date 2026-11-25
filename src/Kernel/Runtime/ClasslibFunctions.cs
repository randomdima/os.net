using System.Runtime;
using System.Runtime.CompilerServices;

namespace OsNet.Kernel.Runtime
{
    /// <summary>
    /// The class library's callback table (exception objects, fail-fast, interface resolution...), which
    /// NativeAOT's C++ bootstrapper normally registers as <c>c_classlibFunctions</c>.
    /// </summary>
    /// <remarks>
    /// Indexed by <c>System.Runtime.ClassLibFunctionId</c>. The kernel world has exactly one class library, so the
    /// type or code address passed in does not select between tables.
    /// </remarks>
    internal static unsafe class ClasslibFunctions
    {
        // Managed runtime exports of the system module; only their addresses are taken.
        [RuntimeImport("GetRuntimeException"), MethodImpl(MethodImplOptions.InternalCall)] private static extern void GetRuntimeException();
        [RuntimeImport("RuntimeFailFast"), MethodImpl(MethodImplOptions.InternalCall)] private static extern void RuntimeFailFast();
        [RuntimeImport("AppendExceptionStackFrame"), MethodImpl(MethodImplOptions.InternalCall)] private static extern void AppendExceptionStackFrame();
        [RuntimeImport("ResolveDispatch"), MethodImpl(MethodImplOptions.InternalCall)] private static extern void ResolveDispatch();
        [RuntimeImport("GetSystemArrayEEType"), MethodImpl(MethodImplOptions.InternalCall)] private static extern void GetSystemArrayEEType();
        [RuntimeImport("OnFirstChanceException"), MethodImpl(MethodImplOptions.InternalCall)] private static extern void OnFirstChanceException();
        [RuntimeImport("OnUnhandledException"), MethodImpl(MethodImplOptions.InternalCall)] private static extern void OnUnhandledException();

        private static void* Lookup(ClassLibFunctionId id)
        {
            switch (id)
            {
                case ClassLibFunctionId.GetRuntimeException: return (delegate*<void>)&GetRuntimeException;
                case ClassLibFunctionId.FailFast: return (delegate*<void>)&RuntimeFailFast;
                case ClassLibFunctionId.AppendExceptionStackFrame: return (delegate*<void>)&AppendExceptionStackFrame;
                case ClassLibFunctionId.ResolveDispatch: return (delegate*<void>)&ResolveDispatch;
                case ClassLibFunctionId.GetSystemArrayEEType: return (delegate*<void>)&GetSystemArrayEEType;
                case ClassLibFunctionId.OnFirstChance: return (delegate*<void>)&OnFirstChanceException;
                case ClassLibFunctionId.OnUnhandledException: return (delegate*<void>)&OnUnhandledException;
                default: return null;   // ThreadEntryPoint (no threads yet), Objective-C interop (never)
            }
        }

        [RuntimeExport("RhpGetClasslibFunctionFromEEType")]
        private static void* FromType(void* type, ClassLibFunctionId id) => Lookup(id);

        [RuntimeExport("RhpGetClasslibFunctionFromCodeAddress")]
        private static void* FromCodeAddress(nint address, ClassLibFunctionId id) => Lookup(id);
    }
}
