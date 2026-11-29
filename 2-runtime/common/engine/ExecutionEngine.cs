using System;
using Internal.TypeSystem;
using Internal.IL;
using Internal.TypeSystem.Ecma;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// Runs IL apps (OS-Plan.md M4): the trusted type universe, created on first use, shared by the host and every trusted
    /// app, each app's own assemblies in a load context of its own (<see cref="LoadContext"/>); and an isolated universe per
    /// untrusted app (<see cref="Isolation"/>).
    /// </summary>
    internal static unsafe class ExecutionEngine
    {
        private static AppTypeSystemContext s_context;
        private static volatile bool s_initialized;
        private static readonly System.Threading.Lock s_initializationLock = new System.Threading.Lock();

        /// <summary>The app world's type universe, set up on first use.</summary>
        /// <remarks>
        /// Setting it up runs framework code that asks for the context again on the same thread: that thread sees it
        /// before it is complete (the lock is recursive), every other thread waits until it is.
        /// </remarks>
        public static AppTypeSystemContext Context
        {
            get
            {
                if (s_initialized)
                    return s_context;
                lock (s_initializationLock)
                {
                    if (s_context == null)
                    {
                        s_context = new AppTypeSystemContext();
                        Caching.CodeCache.AttachBootImage(s_context.Shared);
                        AppClassLibrary.Install();
                        InitializeUniverse(s_context);
                        s_initialized = true;
                    }
                    return s_context;
                }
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
        /// so the pool adds up to eight workers per CPU for blocked ones before it starts spacing new workers out. An idle
        /// worker parks without spinning on its semaphore (upstream spins up to 1,024 times): a wake is a kernel wait, which
        /// an idle CPU's poll makes cheap (OS-Plan D60). <c>OsNet.System</c> tells portable code it runs on os.net, whose
        /// framework is otherwise linux-x64's (OS-Plan.md §3.14: the UI host chooses its platform by it).
        /// </summary>
        private static readonly (string Name, string Value)[] s_data =
        {
            ("System.Threading.ThreadPool.Blocking.ThreadsToAddWithoutDelay_ProcCountFactor", "8"),
            ("System.Threading.ThreadPool.UnfairSemaphoreSpinLimit", "0"),
            ("OsNet.System", "os.net"),
        };

        /// <summary>
        /// Sets up <paramref name="universe"/>'s framework, as NativeAOT's startup does for a process: its AppContext, then
        /// its libraries' initializers, its finalizer thread and its unhandled-exception handler. An isolated universe is set
        /// up on a thread of its own, which its teardown may end.
        /// </summary>
        public static void InitializeUniverse(AppTypeSystemContext universe)
        {
            ConfigureAppContext(universe);
            InitializeLibraries(universe);
            universe.Initialized = true;
        }

        /// <remarks>
        /// Then every <c>app.name=value</c> kernel command-line option becomes <c>AppContext.SetData(name, value)</c>, as a
        /// runtimeconfig.json property: e.g. <c>app.System.Threading.ThreadPool.MinThreads=8</c>.
        /// </remarks>
        private static void ConfigureAppContext(AppTypeSystemContext universe)
        {
            var setSwitch = (delegate*<void*, bool, void>)MethodEntryPoints.Code(universe.CoreLibMethod("System", "AppContext", "SetSwitch"));
            foreach ((string name, bool value) in s_switches)
                setSwitch(AppObjects.NewString(universe, name), value);

            t_setDataUniverse = universe;
            t_setData = (delegate*<void*, void*, void>)MethodEntryPoints.Code(universe.CoreLibMethod("System", "AppContext", "SetData"));
            foreach ((string name, string value) in s_data)
                SetData(name, value);
            Boot.CommandLine.ForEachOption("app", &SetData);
            t_setData = null;
            t_setDataUniverse = null;
        }

        [ThreadStatic] private static delegate*<void*, void*, void> t_setData;
        [ThreadStatic] private static AppTypeSystemContext t_setDataUniverse;

        private static void SetData(string name, string value)
            => t_setData(AppObjects.NewString(t_setDataUniverse, name), AppObjects.NewString(t_setDataUniverse, value));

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
        private static void InitializeLibraries(AppTypeSystemContext universe)
        {
            MetadataType startup = universe.CoreLibType("Internal.Runtime.CompilerHelpers", "StartupCodeHelpers");
            TypeDesc handleArray = universe.CoreLibType("Internal.Runtime", "TypeManagerHandle").MakeArrayType();
            void* modules = Runtime.GcHeap.NewArrayUnchecked(RuntimeTypes.Get(handleArray), 1);
            *(void**)((byte*)modules + 2 * sizeof(void*)) = AppReflection.TypeManager;      // element 0, after MethodTable and length
            Runtime.RuntimeServices.StoreReference((void**)Statics.FieldAddress(startup.GetField("s_modules"u8)), modules);
            *(int*)Statics.FieldAddress(startup.GetField("s_moduleCount"u8)) = 1;

            foreach (string library in s_initializedLibraries)
            {
                MethodDesc initializer = universe.LoadModule(library, throwIfNotFound: true)
                    .GetType("Internal.Runtime.CompilerHelpers"u8, "LibraryInitializer"u8)
                    .GetMethod("InitializeLibrary"u8, null);
                ((delegate*<void>)MethodEntryPoints.Code(initializer))();
                if (library == "System.Private.CoreLib")
                    Statics.UseClassConstructorRunner(universe);
            }

            // NativeAOT's runtime starts the finalizer thread at startup; it runs CoreLib's finalizer loop.
            Runtime.Finalization.EnableRequests(universe.Finalizers, trusted: !universe.IsIsolated);
            void* finalizerLoop = MethodEntryPoints.Code(universe.CoreLibMethod("System.Runtime", "__Finalizer", "ProcessFinalizers"));
            Threading.Scheduler.Create(&RunFinalizerLoop, finalizerLoop, joinable: false, universe: universe.Id, pool: universe.Pool);

            // Contains an exception nothing handles on any app thread to its app (Tech-Debt C28).
            MethodDesc install = universe.OsNetRuntimeType("AppHost")?.GetMethod("InstallUnhandledExceptionHandler"u8, null);
            if (install != null)
                ((delegate*<void>)MethodEntryPoints.Code(install))();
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

        /// <summary>
        /// Runs <paramref name="appName"/>'s entry point with <paramref name="arguments"/> as its <c>string[] args</c>, in a
        /// load context of its own that is unloaded once it is no longer referenced. A <c>/system</c> assembly (the system
        /// host) runs in the shared context.
        /// </summary>
        public static int Run(string appName, string[] arguments)
        {
            Boot.LimineFile* file = Boot.BootModules.Find(appName + ".dll");
            if (file != null && Boot.BootModules.IsUnder(file, "/system/"))
                return RunModule(Context.Shared.Load(appName, throwIfNotFound: true), appName, arguments, context: null);
            LoadContext context = LoadContext.Create(appName);
            try
            {
                return RunIn(context, appName, arguments);
            }
            finally
            {
                context.RequestUnload();
            }
        }

        /// <summary>Runs <paramref name="appName"/>'s entry point in <paramref name="context"/>, which the caller unloads.</summary>
        /// <returns>The exit code; -1 if there is no such app.</returns>
        public static int RunIn(LoadContext context, string appName, string[] arguments)
        {
            EcmaModule module = context.Load(appName, throwIfNotFound: false);
            return module == null ? -1 : RunModule(module, appName, arguments, context);
        }

        /// <summary>
        /// OsNetApps_RunImage: loads an assembly from <paramref name="image"/> (copied) into the calling app's load context,
        /// or a new one when no app calls, and runs its entry point with the arguments in <paramref name="commandLine"/>.
        /// The assembly's simple name must be new. Returns the exit code; -2 if the image is invalid or the name already loaded.
        /// </summary>
        public static int RunImage(byte* image, int length, char* commandLine, int commandLineLength)
        {
            LoadContext caller = LoadContext.OfCallingCode();
            LoadContext context = caller ?? LoadContext.Create("image");
            try
            {
                return RunImageIn(context, image, length, commandLine, commandLineLength);
            }
            finally
            {
                if (caller == null)
                    context.RequestUnload();
            }
        }

        public static int RunImageIn(LoadContext context, byte* image, int length, char* commandLine, int commandLineLength)
        {
            var copy = (byte*)Memory.NativeHeap.Allocate((ulong)length);
            new ReadOnlySpan<byte>(image, length).CopyTo(new Span<byte>(copy, length));
            EcmaModule module;
            try
            {
                module = context.LoadFromImage(copy, length);
                context.Track(copy);
            }
            catch (Exception e) when (e is BadImageFormatException or InvalidOperationException or TypeSystemException)
            {
                Memory.NativeHeap.Free(copy);
                Diagnostics.Log.WriteLine("os.net: cannot load image: " + e.Message);
                return -2;
            }
            string[] arguments = new string(commandLine, 0, commandLineLength).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return RunModuleSafely(module, module.Assembly.GetName().Name, arguments, context);
        }

        /// <summary><see cref="RunModule"/> for callers in app code: a kernel exception becomes exit code -2.</summary>
        public static int RunModuleSafely(EcmaModule module, string appName, string[] arguments, LoadContext context)
        {
            try
            {
                return RunModule(module, appName, arguments, context);
            }
            catch (Exception e) when (e is BadImageFormatException or TypeSystemException or InvalidOperationException)
            {
                Diagnostics.Log.WriteLine("os.net: cannot run " + appName + ": " + e.Message);
                return -2;
            }
        }

        /// <returns>The exit code; 255 if an exception nothing handled ended one of <paramref name="context"/>'s threads.</returns>
        private static int RunModule(EcmaModule module, string appName, string[] arguments, LoadContext context)
        {
            int exitCode = RunEntryPoint(module, appName, arguments);
            return context != null && context.Crashed ? UnhandledExceptionExitCode : exitCode;
        }

        /// <summary>As <c>OsNet.Runtime.AppHost</c>'s.</summary>
        private const int UnhandledExceptionExitCode = 255;

        private static int RunEntryPoint(EcmaModule module, string appName, string[] arguments)
        {
            MethodDesc main = module.EntryPoint ?? throw new BadImageFormatException(appName + " has no entry point");
            var universe = (AppTypeSystemContext)module.Context;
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
            void** argumentHandle = takesArguments ? NewStringArray(universe, arguments) : null;
            if (argumentHandle != null && universe.IsIsolated)
                Isolation.Track(argumentHandle, universe.Id);         // its teardown may end the thread before the finally
            void* argumentArray = argumentHandle == null ? null : *argumentHandle;
            try
            {
                MetadataType host = universe.OsNetRuntimeType("AppHost");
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
            finally
            {
                if (argumentHandle != null)
                    Isolation.FreeHandle(argumentHandle);
            }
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

        /// <summary>OsNetApps_List: the names of the apps in the ramdisk (<c>/apps</c>, assemblies with an entry point), newline-separated, into <paramref name="buffer"/>.</summary>
        /// <returns>The list's full length: when over <paramref name="capacity"/>, only a prefix was written.</returns>
        /// <remarks>Apps on the data disk are the host's to list: the nucleus does not read the disk.</remarks>
        public static int ListApps(char* buffer, int capacity)
        {
            var names = new System.Collections.Generic.List<string>();
            for (int i = 0; i < Boot.BootModules.Count; i++)
            {
                Boot.LimineFile* file = Boot.BootModules.Get(i);
                string name = Boot.BootModules.FileName(file);
                if (Boot.BootModules.IsUnder(file, "/apps/") && name.EndsWith(".dll", StringComparison.Ordinal) && LoadContext.HasEntryPoint(file))
                    names.Add(name.Substring(0, name.Length - ".dll".Length));
            }
            string text = string.Join('\n', names);
            int length = text.Length < capacity ? text.Length : capacity;
            for (int i = 0; i < length; i++)
                buffer[i] = text[i];
            return text.Length;
        }

        /// <summary>A copy of <paramref name="items"/> in <paramref name="universe"/>, held by the returned handle while the entry point runs.</summary>
        private static void** NewStringArray(AppTypeSystemContext universe, string[] items)
        {
            TypeDesc arrayType = universe.GetWellKnownType(WellKnownType.String).MakeArrayType();
            void* array = Runtime.GcHeap.NewArrayUnchecked(RuntimeTypes.Get(arrayType), items.Length);
            void** handle = Runtime.RuntimeServices.AllocateHandle(array);
            var elements = (void**)((byte*)array + 2 * sizeof(void*));         // after the MethodTable pointer and length
            for (int i = 0; i < items.Length; i++)
                elements[i] = AppObjects.NewString(universe, items[i]);    // the array is reachable: its elements are too
            return handle;
        }

        /// <summary>The compiled code of <paramref name="typeName"/>.<paramref name="methodName"/> in a shared assembly; for tests and diagnostics.</summary>
        public static void* Compile(string assemblyName, string typeNamespace, string typeName, string methodName)
        {
            EcmaModule module = Context.LoadModule(assemblyName, throwIfNotFound: true);
            var type = (MetadataType)module.GetType(System.Text.Encoding.UTF8.GetBytes(typeNamespace), System.Text.Encoding.UTF8.GetBytes(typeName));
            MethodDesc method = type.GetMethod(System.Text.Encoding.UTF8.GetBytes(methodName), null)
                ?? throw new MissingMethodException(typeName, methodName);
            return MethodEntryPoints.Code(method);
        }
    }
}
