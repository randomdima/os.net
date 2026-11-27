using OsNet.Kernel.Runtime;
using OsNet.Kernel.Runtime.Jit;
using Internal.IL;
using Internal.TypeSystem;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// The app domain's class-library callbacks (exception objects for hardware faults, stack-trace recording,
    /// first-chance and unhandled notifications, fail-fast): its own CoreLib's runtime exports, used by the
    /// kernel's runtime whenever the exception type or faulting code belongs to the app world.
    /// </summary>
    /// <remarks>
    /// <para>Exception objects for runtime-detected errors come from the kernel (<see cref="CreateRuntimeException"/>):
    /// the CoreLib export refuses to make them until reflection is initialized, which needs ILC metadata.</para>
    /// Interface dispatch stays with the kernel's resolver, which handles the app's dynamic dispatch cells; the
    /// app CoreLib's resolver expects module tables that only ILC images have.
    /// </remarks>
    internal static unsafe class AppClassLibrary
    {
        /// <summary>IsDynamicTypeFlag: set on every app MethodTable (<see cref="RuntimeTypes"/>), never by ILC.</summary>
        private const uint DynamicTypeFlag = 0x0008_0000;

        public static void Install()
        {
            ClasslibFunctions.AppDomain.ForType = &ForType;
            ClasslibFunctions.AppDomain.ForCode = &ForCode;
            ClasslibFunctions.AppDomain.ExceptionInKernelFrame = &ReportEscape;
            ClasslibFunctions.AppDomain.UnhandledException = &AppThreads.EndOnUnhandledException;
            Diagnostics.ThreadDump.DescribeCode = &JitFrames.Describe;
            Diagnostics.Profiler.DescribeCode = &JitFrames.Describe;
        }

        /// <summary>Per thread: another thread's report must not silence this one's, nor a reused address.</summary>
        [System.ThreadStatic] private static nint t_lastReported;

        /// <summary>Marks an app exception the kernel throws on purpose from its own frame, so it is not reported as escaping.</summary>
        public static void ThrowingFromKernel(void* exception) => t_lastReported = (nint)exception;

        [System.Runtime.RuntimeImport("RhpThrowEx"), System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.InternalCall)]
        private static extern void ThrowEx(void* exception);

        /// <summary>
        /// Throws an app-world exception from a kernel frame that app code called (a runtime helper or export); it
        /// unwinds into the app, which can catch it.
        /// </summary>
        [System.Diagnostics.CodeAnalysis.DoesNotReturn]
        public static void Throw(void* exception)
        {
            ThrowingFromKernel(exception);
            ThrowEx(exception);
        }

        /// <summary>Throws a new app <c>typeNamespace.typeName</c> built with its (string message) constructor.</summary>
        [System.Diagnostics.CodeAnalysis.DoesNotReturn]
        public static void Throw(string typeNamespace, string typeName, string message) =>
            Throw(AppObjects.NewException(typeNamespace, typeName, message));

        /// <summary>Logs, once per exception, an app exception that app code did not handle and that is now unwinding kernel frames.</summary>
        private static void ReportEscape(void* exception)
        {
            if ((nint)exception == t_lastReported)
                return;
            t_lastReported = (nint)exception;
            TypeDesc type = RuntimeTypes.TypeOf(*(Runtime.MethodTable**)exception);
            Diagnostics.Log.Write("os.net: app exception left app code: ");
            Diagnostics.Log.Write(type.ToString());
            FieldDesc messageField = ((MetadataType)ExecutionEngine.Context.GetWellKnownType(WellKnownType.Exception)).GetField("_message"u8);
            void* message = messageField == null ? null : *(void**)((byte*)exception + messageField.Offset.AsInt);
            if (message != null)
            {
                Diagnostics.Log.Write(": ");
                int length = *(int*)((byte*)message + sizeof(void*));
                char* chars = (char*)((byte*)message + sizeof(void*) + sizeof(int));
                for (int i = 0; i < length; i++)
                    Diagnostics.Log.WriteChar(chars[i]);
            }
            Diagnostics.Log.WriteChar('\n');
        }

        private static void* ForType(void* type, ClassLibFunctionId id)
            => (*(uint*)type & DynamicTypeFlag) != 0 ? Function(id) : null;

        private static void* ForCode(nint address, ClassLibFunctionId id)
            => CodeHeap.Contains((void*)address) ? Function(id) : null;

        private static void* Function(ClassLibFunctionId id)
        {
            if (id == ClassLibFunctionId.GetRuntimeException)
                return (delegate*<int, void*>)&CreateRuntimeException;
            string name = id switch
            {
                ClassLibFunctionId.FailFast => "RuntimeFailFast",
                ClassLibFunctionId.AppendExceptionStackFrame => "AppendExceptionStackFrame",
                ClassLibFunctionId.GetSystemArrayEEType => "GetSystemArrayEEType",
                ClassLibFunctionId.OnFirstChance => "OnFirstChanceException",
                ClassLibFunctionId.OnUnhandledException => "OnUnhandledException",
                _ => null,
            };
            MethodDesc method = name == null ? null : NativeBinding.FindRuntimeExport(name);
            return method == null ? null : MethodEntryPoints.EntryPoint(method);
        }

        /// <summary>The exception for an ExceptionIDs value (Runtime.Base ExceptionIDs), as CoreLib's GetRuntimeException maps them.</summary>
        public static void* CreateRuntimeException(int id)
        {
            string name = id switch
            {
                1 => "OutOfMemoryException",
                2 => "ArithmeticException",
                3 => "ArrayTypeMismatchException",
                4 => "DivideByZeroException",
                5 => "IndexOutOfRangeException",
                6 => "InvalidCastException",
                7 => "OverflowException",
                8 => "NullReferenceException",
                10 => "DataMisalignedException",
                11 => "EntryPointNotFoundException",
                _ => null,                           // the dispatcher then fails fast, as upstream does
            };
            if (name == null)
                return null;
            return AppObjects.New(CoreLib.Type("System", name));
        }
    }
}
