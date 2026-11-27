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

        /// <summary>
        /// Runtime properties os.net sets differently from upstream. Blocked threads are cheap here (Scheduling-Plan.md S6),
        /// so the pool adds up to eight workers per CPU for blocked ones before it starts spacing new workers out.
        /// </summary>
        private static readonly (string Name, string Value)[] s_data =
        {
            ("System.Threading.ThreadPool.Blocking.ThreadsToAddWithoutDelay_ProcCountFactor", "8"),
        };

        /// <remarks>
        /// Then every <c>app.name=value</c> kernel command-line option becomes <c>AppContext.SetData(name, value)</c>, as a
        /// runtimeconfig.json property: e.g. <c>app.System.Threading.ThreadPool.MinThreads=8</c>.
        /// </remarks>
        private static void ConfigureAppContext()
        {
            var setSwitch = (delegate*<void*, bool, void>)MethodEntryPoints.Code(CoreLib.Method("System", "AppContext", "SetSwitch"));
            foreach ((string name, bool value) in s_switches)
                setSwitch(AppObjects.NewString(name), value);

            s_setData = (delegate*<void*, void*, void>)MethodEntryPoints.Code(CoreLib.Method("System", "AppContext", "SetData"));
            foreach ((string name, string value) in s_data)
                SetData(name, value);
            Boot.CommandLine.ForEachOption("app", &SetData);
        }

        private static delegate*<void*, void*, void> s_setData;

        private static void SetData(string name, string value) => s_setData(AppObjects.NewString(name), AppObjects.NewString(value));

        /// <summary>
        /// Framework libraries whose initializers ILC's startup code runs, in this order. CoreLib's sets up its
        /// <c>ClassConstructorRunner</c>, which class constructors go through from then on.
        /// </summary>
        private static readonly string[] s_initializedLibraries =
            { "System.Private.CoreLib", "System.Private.TypeLoader", "System.Private.Reflection.Execution", "System.Private.StackTraceMetadata" };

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
                if (library == "System.Private.CoreLib")
                    Statics.UseClassConstructorRunner();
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
        public static int Run(string appName) => Run(appName, Array.Empty<string>());

        /// <summary>Runs "APP ARG ARG...": the app's name, then arguments separated by spaces (no quoting).</summary>
        public static int RunCommandLine(string commandLine)
        {
            string[] words = commandLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return words.Length == 0 ? -1 : Run(words[0], words.AsSpan(1).ToArray());
        }

        /// <summary>Runs <paramref name="appName"/>'s entry point with <paramref name="arguments"/> as its <c>string[] args</c>.</summary>
        public static int Run(string appName, string[] arguments)
        {
            EcmaModule module = Context.LoadModule(appName, throwIfNotFound: false);
            return module == null ? -1 : RunModule(module, appName, arguments);
        }

        /// <summary>
        /// OsNetApps_RunImage: loads an assembly from <paramref name="image"/> (copied; kept for good, like every
        /// module) and runs its entry point with the arguments in <paramref name="commandLine"/>. The assembly's
        /// simple name must be new. Returns the exit code; -2 if the image is invalid or the name already loaded.
        /// </summary>
        public static int RunImage(byte* image, int length, char* commandLine, int commandLineLength)
        {
            var copy = (byte*)Memory.NativeHeap.Allocate((ulong)length);
            new ReadOnlySpan<byte>(image, length).CopyTo(new Span<byte>(copy, length));
            EcmaModule module;
            try
            {
                module = Context.LoadModuleFromImage(copy, length);
            }
            catch (Exception e) when (e is BadImageFormatException or InvalidOperationException or TypeSystemException)
            {
                Diagnostics.Log.WriteLine("os.net: cannot load image: " + e.Message);
                return -2;
            }
            string[] arguments = new string(commandLine, 0, commandLineLength).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            try
            {
                return RunModule(module, module.Assembly.GetName().Name, arguments);
            }
            catch (BadImageFormatException e)
            {
                Diagnostics.Log.WriteLine("os.net: cannot run image: " + e.Message);
                return -2;
            }
        }

        private static int RunModule(EcmaModule module, string appName, string[] arguments)
        {
            MethodDesc main = module.EntryPoint ?? throw new BadImageFormatException(appName + " has no entry point");
            MethodSignature signature = main.Signature;
            if (signature.Length > 1)
                throw new BadImageFormatException(appName + ": unsupported entry point signature");
            void* code;
            try
            {
                code = MethodEntryPoints.Code(main);
            }
            catch (JitFailure failure)
            {
                Diagnostics.Log.WriteLine(appName + ": cannot start: " + failure.Message);
                return 255;
            }
            bool returnsInt = !signature.ReturnType.IsVoid;
            bool takesArguments = signature.Length == 1;
            void* argumentArray = takesArguments ? NewStringArray(arguments) : null;

            MetadataType host = Context.LoadModule("OsNet.Runtime", throwIfNotFound: false)?.GetType("OsNet.Runtime"u8, "AppHost"u8, throwIfNotFound: false) as MetadataType;
            if (host != null)
            {
                string hostMethod = (returnsInt ? "Run" : "RunVoid") + (takesArguments ? "WithArguments" : "");
                void* hostCode = MethodEntryPoints.Code(host.GetMethod(System.Text.Encoding.UTF8.GetBytes(hostMethod), null));
                return takesArguments
                    ? ((delegate*<void*, void*, int>)hostCode)(code, argumentArray)
                    : ((delegate*<void*, int>)hostCode)(code);
            }

            if (takesArguments)
                return returnsInt ? ((delegate*<void*, int>)code)(argumentArray) : CallVoid((delegate*<void*, void>)code, argumentArray);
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
        /// <returns>The exit code; -1 if there is no such app, -2 if it cannot run (no entry point, say).</returns>
        public static int RunFromApp(char* name, int length)
        {
            string commandLine = new string(name, 0, length);
            try
            {
                return RunCommandLine(commandLine);
            }
            catch (Exception e)         // a kernel exception: it must not unwind into the calling app's frames
            {
                Diagnostics.Log.WriteLine("os.net: cannot run " + commandLine + ": " + e.Message);
                return -2;
            }
        }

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

        /// <summary>OsNetApps_List: the names of the apps in the ramdisk (<c>/apps</c>), newline-separated, into <paramref name="buffer"/>.</summary>
        /// <returns>The list's full length: when over <paramref name="capacity"/>, only a prefix was written.</returns>
        /// <remarks>Apps on the data disk are the host's to list: the nucleus does not read the disk.</remarks>
        public static int ListApps(char* buffer, int capacity)
        {
            var names = new System.Collections.Generic.List<string>();
            for (int i = 0; i < Boot.BootModules.Count; i++)
            {
                Boot.LimineFile* file = Boot.BootModules.Get(i);
                string name = Boot.BootModules.FileName(file);
                if (Boot.BootModules.IsUnder(file, "/apps/") && name.EndsWith(".dll", StringComparison.Ordinal))
                    names.Add(name.Substring(0, name.Length - ".dll".Length));
            }
            string text = string.Join('\n', names);
            int length = text.Length < capacity ? text.Length : capacity;
            for (int i = 0; i < length; i++)
                buffer[i] = text[i];
            return text.Length;
        }

        /// <summary>
        /// OsNetApps_ProvideImage: makes the assembly <paramref name="name"/> loadable from <paramref name="image"/>
        /// (copied), unless the ramdisk has it or it is provided or loaded already. Provided assemblies never bind
        /// privileged entry points (<see cref="NativeBinding"/>).
        /// </summary>
        /// <returns>1 if taken, 0 if not.</returns>
        public static int ProvideImage(char* name, int nameLength, byte* image, int length)
        {
            try
            {
                return Context.Provide(new string(name, 0, nameLength), image, length) ? 1 : 0;
            }
            catch (Exception e)         // a kernel exception: it must not unwind into the calling app's frames
            {
                Diagnostics.Log.WriteLine("os.net: cannot take an image: " + e.Message);
                return 0;
            }
        }

        /// <summary>An app-world copy of <paramref name="items"/>, kept alive by a handle while app code may hold it only in registers.</summary>
        private static void* NewStringArray(string[] items)
        {
            TypeDesc arrayType = Context.GetWellKnownType(WellKnownType.String).MakeArrayType();
            void* array = Runtime.GcHeap.NewArrayUnchecked(RuntimeTypes.Get(arrayType), items.Length);
            Runtime.RuntimeServices.AllocateHandle(array);
            var elements = (void**)((byte*)array + 2 * sizeof(void*));         // after the MethodTable pointer and length
            for (int i = 0; i < items.Length; i++)
                elements[i] = AppObjects.NewString(items[i]);              // the array is reachable: its elements are too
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
