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
                    InitializeLibraries();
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

        /// <summary>Framework libraries whose initializers ILC's startup code runs, after CoreLib's, in this order.</summary>
        private static readonly string[] s_initializedLibraries =
            { "System.Private.TypeLoader", "System.Private.Reflection.Execution", "System.Private.StackTraceMetadata" };

        /// <summary>
        /// What NativeAOT's startup does for an app, given that its types come from the kernel: CoreLib's module list
        /// (StartupCodeHelpers, filled from ILC's module headers there) holds the domain's run-time type manager, the
        /// framework libraries' initializers run, and the finalizer thread starts. Reflection data is produced only
        /// when first read.
        /// </summary>
        private static void InitializeLibraries()
        {
            MetadataType startup = CoreLib.Type("Internal.Runtime.CompilerHelpers", "StartupCodeHelpers");
            TypeDesc handleArray = CoreLib.Type("Internal.Runtime", "TypeManagerHandle").MakeArrayType();
            void* modules = Runtime.GcHeap.NewArrayUnchecked(RuntimeTypes.Get(handleArray), 1);
            *(void**)((byte*)modules + 2 * sizeof(void*)) = AppReflection.TypeManager;      // element 0, after MethodTable and length
            *(void**)Statics.FieldAddress(startup.GetField("s_modules"u8)) = modules;
            *(int*)Statics.FieldAddress(startup.GetField("s_moduleCount"u8)) = 1;

            foreach (string library in s_initializedLibraries)
            {
                MethodDesc initializer = Context.LoadModule(library, throwIfNotFound: true)
                    .GetType("Internal.Runtime.CompilerHelpers"u8, "LibraryInitializer"u8)
                    .GetMethod("InitializeLibrary"u8, null);
                ((delegate*<void>)MethodEntryPoints.Code(initializer))();
            }

            // NativeAOT's runtime starts the finalizer thread at startup; it runs CoreLib's finalizer loop.
            Runtime.Finalization.EnableRequests();
            void* finalizerLoop = MethodEntryPoints.Code(CoreLib.Method("System.Runtime", "__Finalizer", "ProcessFinalizers"));
            Threading.Scheduler.Create(&RunFinalizerLoop, finalizerLoop, joinable: false);
        }

        private static void RunFinalizerLoop(void* loop) => ((delegate* unmanaged<void>)loop)();

        /// <summary>
        /// Runs the entry point of <paramref name="appName"/><c>.dll</c>: <c>Main()</c> or <c>Main(string[])</c>
        /// (given no arguments), returning <c>int</c> or <c>void</c>. The entry point runs inside os.net's
        /// <c>OsNet.Runtime.AppHost</c> when the ramdisk has it, so an exception the app does not handle ends the
        /// app (exit code 255) rather than the kernel.
        /// </summary>
        /// <returns>The exit code (0 for a void Main); -1 if there is no such app.</returns>
        public static int Run(string appName)
        {
            EcmaModule module = Context.LoadModule(appName, throwIfNotFound: false);
            if (module == null)
                return -1;
            MethodDesc main = module.EntryPoint ?? throw new BadImageFormatException(appName + " has no entry point");
            MethodSignature signature = main.Signature;
            if (signature.Length > 1)
                throw new BadImageFormatException(appName + ": unsupported entry point signature");
            void* code = MethodEntryPoints.Code(main);
            bool returnsInt = !signature.ReturnType.IsVoid;
            bool takesArguments = signature.Length == 1;
            void* arguments = takesArguments ? NewStringArray(0) : null;

            MetadataType host = Context.LoadModule("OsNet.Runtime", throwIfNotFound: false)?.GetType("OsNet.Runtime"u8, "AppHost"u8, throwIfNotFound: false) as MetadataType;
            if (host != null)
            {
                string hostMethod = (returnsInt ? "Run" : "RunVoid") + (takesArguments ? "WithArguments" : "");
                void* hostCode = MethodEntryPoints.Code(host.GetMethod(System.Text.Encoding.UTF8.GetBytes(hostMethod), null));
                return takesArguments
                    ? ((delegate*<void*, void*, int>)hostCode)(code, arguments)
                    : ((delegate*<void*, int>)hostCode)(code);
            }

            if (takesArguments)
                return returnsInt ? ((delegate*<void*, int>)code)(arguments) : CallVoid((delegate*<void*, void>)code, arguments);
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

        /// <summary>OsNetApps_Run: runs another app from app code (same domain, same thread).</summary>
        public static int RunFromApp(char* name, int length) => Run(new string(name, 0, length));

        /// <summary>OsNetApps_TypeName: the full name of an app object's type, into <paramref name="buffer"/>.</summary>
        public static int TypeName(void* obj, char* buffer, int capacity)
        {
            TypeDesc type = RuntimeTypes.TypeOf(*(Runtime.MethodTable**)obj);
            string name = type is MetadataType metadataType
                ? (metadataType.Namespace.IsEmpty ? "" : metadataType.GetNamespace() + ".") + metadataType.GetName()
                : type.ToString();
            int length = name.Length < capacity ? name.Length : capacity;
            for (int i = 0; i < length; i++)
                buffer[i] = name[i];
            return length;
        }

        /// <summary>OsNetApps_List: the ramdisk's app names, newline-separated, into <paramref name="buffer"/>.</summary>
        public static int ListApps(char* buffer, int capacity)
        {
            int written = 0;
            for (int i = 0; i < Boot.BootModules.Count; i++)
            {
                Boot.LimineFile* file = Boot.BootModules.Get(i);
                if (!IsApp(file->Path))
                    continue;
                string name = Boot.BootModules.FileName(file);
                int nameLength = name.Length - ".dll".Length;
                if (written + nameLength + 1 > capacity)
                    break;
                if (written != 0)
                    buffer[written++] = '\n';
                for (int c = 0; c < nameLength; c++)
                    buffer[written++] = name[c];
            }
            return written;
        }

        /// <summary>Apps live under /apps/ in the ramdisk; framework assemblies under /system/.</summary>
        private static bool IsApp(byte* path)
        {
            byte* apps = stackalloc byte[] { (byte)'/', (byte)'a', (byte)'p', (byte)'p', (byte)'s', (byte)'/' };
            for (int start = 0; path[start] != 0; start++)
            {
                int i = 0;
                while (i < 6 && path[start + i] == apps[i])
                    i++;
                if (i == 6)
                    return true;
            }
            return false;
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
