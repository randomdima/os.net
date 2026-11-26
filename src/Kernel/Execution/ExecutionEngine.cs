using System;
using Internal.TypeSystem;
using Internal.IL;
using Internal.TypeSystem.Ecma;

namespace OsNet.Kernel.Execution
{
    /// <summary>Runs IL apps from the ramdisk (OS-Plan.md M4). One app domain, created on first use, for now.</summary>
    internal static unsafe class ExecutionEngine
    {
        private static AppTypeSystemContext s_context;

        public static AppTypeSystemContext Context
        {
            get
            {
                if (s_context == null)
                {
                    s_context = new AppTypeSystemContext();
                    AppClassLibrary.Install();
                    ConfigureAppContext();
                }
                return s_context;
            }
        }

        /// <summary>
        /// The app domain's runtime configuration, set through its CoreLib's AppContext as a runtimeconfig.json would
        /// be: features os.net does not provide are switched off before any CoreLib code reads them.
        /// </summary>
        private static readonly (string Name, bool Value)[] s_switches =
        {
            ("System.Resources.UseSystemResourceKeys", true),
            ("System.Globalization.Invariant", true),
            ("System.Diagnostics.Tracing.EventSource.IsSupported", false),
            ("System.Diagnostics.Debugger.IsSupported", false),
        };

        private static void ConfigureAppContext()
        {
            MethodDesc setSwitch = CoreLib.Method("System", "AppContext", "SetSwitch");
            var call = (delegate*<void*, bool, void>)MethodEntryPoints.Code(setSwitch);
            foreach ((string name, bool value) in s_switches)
                call(AppObjects.NewString(name), value);
        }

        /// <summary>
        /// Runs the entry point of <paramref name="appName"/><c>.dll</c>: <c>Main()</c> or <c>Main(string[])</c>
        /// (given no arguments), returning <c>int</c> or <c>void</c>.
        /// </summary>
        /// <returns>The exit code: Main's result, or 0 for a void Main.</returns>
        public static int Run(string appName)
        {
            EcmaModule module = Context.LoadModule(appName, throwIfNotFound: true);
            MethodDesc main = module.EntryPoint ?? throw new BadImageFormatException(appName + " has no entry point");
            MethodSignature signature = main.Signature;
            if (signature.Length > 1)
                throw new BadImageFormatException(appName + ": unsupported entry point signature");
            void* code = MethodEntryPoints.Code(main);
            bool returnsInt = !signature.ReturnType.IsVoid;
            if (signature.Length == 1)
            {
                void* arguments = NewStringArray(0);
                return returnsInt ? ((delegate*<void*, int>)code)(arguments) : CallVoid((delegate*<void*, void>)code, arguments);
            }
            return returnsInt ? ((delegate*<int>)code)() : CallVoid((delegate*<void>)code);
        }

        private static int CallVoid(delegate*<void> main)
        {
            main();
            return 0;
        }

        private static int CallVoid(delegate*<void*, void> main, void* arguments)
        {
            main(arguments);
            return 0;
        }

        /// <summary>An app-world <c>string[]</c>, kept alive by a handle while app code may hold it only in registers.</summary>
        private static void* NewStringArray(int length)
        {
            TypeDesc arrayType = Context.GetWellKnownType(WellKnownType.String).MakeArrayType();
            void* array = Runtime.GcHeap.NewArrayUnchecked(RuntimeTypes.Get(arrayType), length);
            Runtime.RuntimeServices.AllocateHandle(array);
            return array;
        }

        /// <summary>The compiled code of <paramref name="typeName"/>.<paramref name="methodName"/> in an app; for tests and diagnostics.</summary>
        public static void* Compile(string appName, string typeNamespace, string typeName, string methodName)
        {
            EcmaModule module = Context.LoadModule(appName, throwIfNotFound: true);
            var type = (MetadataType)module.GetType(System.Text.Encoding.UTF8.GetBytes(typeNamespace), System.Text.Encoding.UTF8.GetBytes(typeName));
            MethodDesc method = type.GetMethod(System.Text.Encoding.UTF8.GetBytes(methodName), null)
                ?? throw new MissingMethodException(typeName, methodName);
            return MethodEntryPoints.Code(method);
        }
    }
}
