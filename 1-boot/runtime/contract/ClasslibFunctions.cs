using System.Runtime;
using System.Runtime.CompilerServices;

namespace OsNet.Kernel.Runtime
{
    /// <summary>Indices of the class library callback table (Runtime.Base InternalCalls.cs; fixed by the runtime contract).</summary>
    internal enum ClassLibFunctionId
    {
        GetRuntimeException = 0,
        FailFast = 1,
        ThreadEntryPoint = 2,
        AppendExceptionStackFrame = 3,
        ResolveDispatch = 4,
        GetSystemArrayEEType = 5,
        OnFirstChance = 6,
        OnUnhandledException = 7,
        ObjectiveCMarshalTryGetTaggedMemory = 8,
        ObjectiveCMarshalGetIsTrackedReferenceCallback = 9,
        ObjectiveCMarshalGetOnEnteredFinalizerQueueCallback = 10,
        ObjectiveCMarshalGetUnhandledExceptionPropagationHandler = 11,
        Count = 12,
    }

    /// <summary>
    /// The class library's callback table (exception objects, fail-fast, interface resolution...), which
    /// NativeAOT's C++ bootstrapper normally registers as <c>c_classlibFunctions</c>.
    /// </summary>
    /// <remarks>
    /// Indexed by <c>System.Runtime.ClassLibFunctionId</c>. The kernel world has one class library; app domains
    /// have their own (OS-Plan.md D4), which the execution engine supplies through <see cref="AppDomainHooks"/>
    /// for app types and app code.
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

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct TableStorage { public fixed long Entries[(int)ClassLibFunctionId.Count]; }

#pragma warning disable CS0169 // accessed through `fixed`
        private static TableStorage s_table;
#pragma warning restore CS0169

        public static int Count => (int)ClassLibFunctionId.Count;

        /// <summary>The table passed to CoreLib's InitializeModules (upstream bootstrapper's c_classlibFunctions).</summary>
        public static nint* Table
        {
            get
            {
                fixed (long* entries = s_table.Entries)
                {
                    for (int id = 0; id < Count; id++)
                        entries[id] = (long)Lookup((ClassLibFunctionId)id);
                    return (nint*)entries;
                }
            }
        }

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

        /// <summary>The app domain's class library, when the type or code is the domain's; null otherwise.</summary>
        public struct AppDomainHooks
        {
            public delegate*<void*, ClassLibFunctionId, void*> ForType;
            public delegate*<nint, ClassLibFunctionId, void*> ForCode;
            /// <summary>Told when an app exception is being dispatched through kernel frames.</summary>
            public delegate*<void*, void> ExceptionInKernelFrame;
            /// <summary>Given an app exception nothing handles; returns only if the thread cannot be ended.</summary>
            public delegate*<void*, void> UnhandledException;
        }

        public static AppDomainHooks AppDomain;

        /// <summary>
        /// The dispatcher asks for this callback by the frame's code address, but the callback works on the
        /// exception object: the exception's own class library records the frame.
        /// </summary>
        private static void AppendExceptionStackFrameForDomain(void* exception, nint ip, int flags)
        {
            void* function = AppDomain.ForType != null ? AppDomain.ForType(*(void**)exception, ClassLibFunctionId.AppendExceptionStackFrame) : null;
            if (function != null && AppDomain.ForCode != null && AppDomain.ForCode(ip, ClassLibFunctionId.AppendExceptionStackFrame) == null
                && AppDomain.ExceptionInKernelFrame != null)
                AppDomain.ExceptionInKernelFrame(exception);
            if (function == null)
                function = Lookup(ClassLibFunctionId.AppendExceptionStackFrame);
            ((delegate*<void*, nint, int, void>)function)(exception, ip, flags);
        }

        [RuntimeExport("RhpGetClasslibFunctionFromEEType")]
        private static void* FromType(void* type, ClassLibFunctionId id)
        {
            void* app = AppDomain.ForType != null ? AppDomain.ForType(type, id) : null;
            return app != null ? app : Lookup(id);
        }

        private const int UnhandledExceptionReason = 2;         // RhFailFastReason.UnhandledException

        /// <summary>
        /// The dispatcher picks fail-fast by the outermost frame's code address, which on an app thread is a kernel
        /// frame; the exception tells which world failed. An unhandled app exception goes to the app domain first,
        /// which ends the thread when it can (Tech-Debt C28).
        /// </summary>
        private static void FailFastForDomain(int reason, void* exception, nint address, void* context)
        {
            void* function = exception != null ? FromType(*(void**)exception, ClassLibFunctionId.FailFast) : Lookup(ClassLibFunctionId.FailFast);
            if (reason == UnhandledExceptionReason && function != Lookup(ClassLibFunctionId.FailFast) && AppDomain.UnhandledException != null)
                AppDomain.UnhandledException(exception);
            else if (exception != null && function == Lookup(ClassLibFunctionId.FailFast))
                ReportKernelException(exception);
            ((delegate*<int, void*, nint, void*, void>)function)(reason, exception, address, context);
        }

        /// <summary>Names a kernel-world exception that is about to fail the machine fast, which otherwise says only "fail-fast".</summary>
        private static void ReportKernelException(void* exception)
        {
            try
            {
                var e = Unsafe.AsRef<System.Exception>(&exception);
                Diagnostics.Log.WriteLine("os.net: unhandled kernel exception: " + e.GetType().Name + ": " + e.Message);
                if (e.InnerException != null)
                    Diagnostics.Log.WriteLine("  inner: " + e.InnerException.GetType().Name + ": " + e.InnerException.Message);
            }
            catch (System.Exception)
            {
            }
        }

        [RuntimeExport("RhpGetClasslibFunctionFromCodeAddress")]
        private static void* FromCodeAddress(nint address, ClassLibFunctionId id)
        {
            if (id == ClassLibFunctionId.AppendExceptionStackFrame)
                return (delegate*<void*, nint, int, void>)&AppendExceptionStackFrameForDomain;
            if (id == ClassLibFunctionId.FailFast)
                return (delegate*<int, void*, nint, void*, void>)&FailFastForDomain;
            void* app = AppDomain.ForCode != null ? AppDomain.ForCode(address, id) : null;
            return app != null ? app : Lookup(id);
        }
    }
}
