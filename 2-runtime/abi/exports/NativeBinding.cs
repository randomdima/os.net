using System;
using System.Collections.Generic;
using System.Reflection.Metadata;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;
using OsNet.Kernel.Platform;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// Binds app methods that have no IL body to code: CoreLib's <c>[RuntimeImport]</c> internal calls, and
    /// P/Invokes into the os.net ABI (OS-Plan.md D6, §3.3).
    /// </summary>
    /// <remarks>
    /// <para>A RuntimeImport binds first to its own universe's CoreLib method exported under that name
    /// (<c>[RuntimeExport]</c>, as ILC links NativeAOT's Runtime.Base into CoreLib), so each universe keeps its own
    /// managed runtime layer. Otherwise it binds to a kernel export.</para>
    /// <para>The BCL's P/Invokes bind to the trusted universe's host methods in every universe: the host's descriptor
    /// table, file systems and network serve all apps, over a blittable ABI that no object crosses. An isolated universe's
    /// own waits bind to variants that end the thread when its universe is torn down (<see cref="Isolation"/>).</para>
    /// <para>A P/Invoke binds by entry point, whatever library it names (there are no native libraries in os.net apps),
    /// to the first of: a host method that implements it (<see cref="HostAbiAssembly"/>), the engine's per-domain
    /// implementation, a privileged nucleus entry point, a kernel export.</para>
    /// <para>What a method may bind depends on its assembly (Tech-Debt E19): the runtime layer (<c>System.Private.*</c>
    /// from the ramdisk's <c>/system</c>) binds anything; the system assemblies (<see cref="s_systemAssemblies"/>, from
    /// <c>/system</c>) also bind the privileged entry points; everything else, apps and the rest of the framework,
    /// binds the app ABI only: <c>SystemNative_*</c>, <c>CryptoNative_*</c>, <c>CompressionNative_*</c>, <c>OsNetApps_*</c>.</para>
    /// </remarks>
    internal static unsafe class NativeBinding
    {
        /// <summary>The assembly whose methods implement BCL entry points in the host world, marked <c>[AbiExport(name)]</c>.</summary>
        public const string HostAbiAssembly = "OsNet.Platform";

        private static readonly string[] s_systemAssemblies = { "OsNet.Host", "OsNet.Platform", "OsNet.Drivers", "OsNet.Storage" };

        private enum Trust
        {
            App,
            System,
            Runtime,
        }

        private static Dictionary<string, MethodDesc> s_hostAbi;
        private static readonly HashSet<string> s_reportedMissing = new HashSet<string>();

        /// <summary>
        /// Entry points the app world gets from the engine instead of the kernel's exports: per-domain state that
        /// must not be shared with, or overwrite, the kernel's own.
        /// </summary>
        private static void* AppDomainImplementation(string name, AppTypeSystemContext universe)
        {
            void* isolated = universe.IsIsolated ? Isolation.Implementation(name) : null;
            return isolated != null ? isolated : AppDomainImplementation(name);
        }

        private static void* AppDomainImplementation(string name) => name switch
        {
            // NativeAOT's EventPipe sinks: all return void, so one no-op serves every signature (SysV callee
            // ignores its arguments). os.net has no event tracing.
            _ when name.StartsWith("NativeRuntimeEventSource_", StringComparison.Ordinal) => (delegate*<void>)&Ignore,
            "RhSetCurrentThreadName" => (delegate*<void>)&Ignore,     // thread names live in the Thread object only
            // Reflection's argument buffers on the stack: the conservative stack scan already finds what they hold.
            // Precise roots (Tech-Debt R11) must report them.
            "RhRegisterForGCReporting" or "RhUnregisterForGCReporting" => (delegate*<void>)&Ignore,
            "OsNetApps_List" => (delegate*<char*, int, int>)&ExecutionEngine.ListApps,
            "OsNetApps_RunImage" => (delegate*<byte*, int, char*, int, int>)&ExecutionEngine.RunImage,
            "OsNetApps_CodeContext" => (delegate*<nint, int>)&LoadContextExports.CodeContext,
            "OsNetApps_TypeContext" => (delegate*<Runtime.MethodTable*, int>)&LoadContextExports.TypeContext,
            "OsNetApps_ObjectContext" => (delegate*<void*, int>)&LoadContextExports.ObjectContext,
            "OsNetApps_ExceptionContext" => (delegate*<void*, int>)&LoadContextExports.ExceptionContext,
            "OsNetApps_CallerContext" => (delegate*<int>)&LoadContextExports.CallerContext,
            "OsNetApps_MarkCrashed" => (delegate*<int, void>)&LoadContextExports.MarkCrashed,
            "OsNetApps_CreateContext" => (delegate*<char*, int, int, int>)&LoadContextExports.CreateAppContext,
            "OsNetApps_ProvideContextImage" => (delegate*<int, char*, int, byte*, int, int>)&LoadContextExports.ProvideAppImage,
            "OsNetApps_ContextHas" => (delegate*<int, char*, int, int>)&LoadContextExports.ContextHas,
            "OsNetApps_LoadContextAssembly" => (delegate*<int, char*, int, int, int>)&LoadContextExports.LoadAppAssembly,
            "OsNetApps_ContextHasAssembly" => (delegate*<int, char*, int, int>)&LoadContextExports.ContextHasAssembly,
            "OsNetApps_UnloadContext" => (delegate*<int, void>)&LoadContextExports.UnloadAppContext,
            "OsNetApps_ContextState" => (delegate*<int, int>)&LoadContextExports.State,
            "OsNetApps_StaticsInUse" => (delegate*<Runtime.MethodTable*, int>)&AppTypeLoader.StaticsInUse,
            "OsNetApps_CollectibleTypeObject" => (delegate*<Runtime.MethodTable*, void*>)&AppTypeLoader.CollectibleTypeObject,
            "OsNetApps_AssemblyContext" => (delegate*<char*, int, int, int>)&LoadContextExports.AssemblyContext,
            "OsNetApps_ExitThread" => (delegate*<void>)&AppThreads.ExitCurrent,
            "OsNetApps_FailFast" => (delegate*<char*, int, void>)&AppThreads.FailFast,
            "OsNetApps_MakeType" => (delegate*<Runtime.MethodTable*, int, int, Runtime.MethodTable*>)&AppTypeLoader.MakeType,
            "OsNetApps_TypeForMetadata" => (delegate*<int, int, Runtime.MethodTable*>)&AppTypeLoader.TypeForMetadata,
            "OsNetApps_MethodForAddress" => (delegate*<void*, int, Runtime.MethodTable**, int*, Runtime.MethodTable**, int, int>)&AppTypeLoader.MethodForAddress,
            "OsNetApps_FieldAccess" => (delegate*<Runtime.MethodTable*, int, void**, int*, int*, int>)&AppTypeLoader.FieldAccess,
            "OsNetApps_StaticsView" => (delegate*<Runtime.MethodTable*, int, void*>)&AppTypeLoader.StaticsView,
            "OsNetApps_MetadataForType" => (delegate*<Runtime.MethodTable*, int>)&AppTypeLoader.MetadataForType,
            "OsNetApps_DefaultConstructor" => (delegate*<Runtime.MethodTable*, void*>)&AppTypeLoader.DefaultConstructor,
            "OsNetApps_MethodInvoke" => (delegate*<Runtime.MethodTable*, int, Runtime.MethodTable**, int, void**, uint*, int*, int>)&AppTypeLoader.MethodInvoke,
            "OsNetApps_MakeGenericType" => (delegate*<Runtime.MethodTable*, Runtime.MethodTable**, int, Runtime.MethodTable*>)&AppTypeLoader.MakeGenericType,
            "OsNetApps_SyncModules" => (delegate*<void>)&AppResources.SyncModules,
            "OsNetApps_TypeName" => (delegate*<void*, char*, int, int>)&ExecutionEngine.TypeName,
            "OsNetApps_DescribeMethod" => (delegate*<nint, char*, int, int>)&StackTraceNames.Describe,
            "OsNetApps_SetThreadRole" => (delegate*<int, void>)&Threading.PoolScheduling.SetRole,
            "OsNetApps_ExpectWait" => (delegate*<int, void>)&Threading.PoolScheduling.ExpectWait,
            "OsNetApps_PoolPark" => (delegate*<int, int>)&Threading.PoolScheduling.Park,
            "OsNetApps_PoolUnpark" => (delegate*<void>)&Threading.PoolScheduling.Unpark,
            "OsNetApps_PoolBlockedWait" => (delegate*<int, int>)&Threading.PoolScheduling.BlockedWait,
            "SystemNative_CreateThread" => (delegate*<nint, delegate* unmanaged<nint, nint>, nint, bool>)&AppThreads.Create,
            "RhGetThreadEntryPointAddress" => (delegate*<void*>)&AppThreads.EntryPointAddress,
            "RhGetDefaultStackSize" => (delegate*<nint>)&AppThreads.DefaultStackSize,
            "RhSetThreadExitCallback" => (delegate*<delegate* unmanaged<void>, void>)&AppThreads.SetExitCallback,
            "OsNetApps_CrossCall" => (delegate*<int, byte*, int, byte**, int*, int>)&CrossCalls.Call,
            "OsNetApps_CrossReceive" => (delegate*<byte**, int*, int*, int, long>)&CrossCalls.RefuseReceive,
            "OsNetApps_CrossReply" => (delegate*<long, byte*, int, void>)&CrossCalls.Reply,
            "OsNetApps_CrossFree" => (delegate*<byte*, void>)&CrossCalls.Free,
            _ => null,
        };

        /// <summary>The nucleus entry points only system assemblies bind: the host's ABI and the hardware capabilities.</summary>
        private static void* PrivilegedImplementation(string name) => name switch
        {
            "OsNetHost_CommandLine" => (delegate*<char*, int, int>)&SystemHost.CommandLine,
            "OsNetHost_Log" => (delegate*<char*, int, void>)&SystemHost.WriteLog,
            "OsNetHost_LogRead" => (delegate*<byte*, int, ulong*, int>)&SystemHost.ReadLog,
            "OsNetHost_LogScreenOnly" => (delegate*<int>)&SystemHost.LogScreenOnly,
            "OsNetHost_PowerOff" => (delegate*<void>)&SystemHost.PowerOff,
            "OsNetHost_Reboot" => (delegate*<void>)&SystemHost.Reboot,
            "OsNetHost_RecoveryReset" => (delegate*<char*, int, void>)&SystemHost.RecoveryReset,
            "OsNetHost_ReloadBegin" => (delegate*<void>)&Reload.Reloader.Begin,
            "OsNetHost_ReloadFile" => (delegate*<int, char*, int, char*, int, ulong, byte*, byte*>)&Reload.Reloader.AddFile,
            "OsNetHost_ReloadPrepare" => (delegate*<char*, int, char*, int, int>)&Reload.Reloader.Prepare,
            "OsNetHost_ReloadCancel" => (delegate*<void>)&Reload.Reloader.Cancel,
            "OsNetHost_Reload" => (delegate*<void>)&Reload.Reloader.Execute,
            "OsNetHost_ReloadConfirm" => (delegate*<int>)&Reload.TrialBoot.Confirm,
            "OsNetHost_ReloadTrial" => (delegate*<int>)&Reload.TrialBoot.SecondsLeft,
            "OsNetHost_WatchdogFeed" => (delegate*<int>)&Diagnostics.Watchdog.Feed,
            "OsNetHost_WatchdogStatus" => (delegate*<char*, int, int>)&Diagnostics.Watchdog.Status,
            "OsNetHost_ReturnConsole" => (delegate*<void>)&SystemHost.ReturnConsole,
            "OsNetHost_ConsoleRead" => (delegate*<int>)&SystemHost.ConsoleRead,
            "OsNetHost_ConsoleType" => (delegate*<char, void>)&SystemHost.ConsoleType,
            "OsNetHost_KeyEventsClaim" => (delegate*<int, void>)&SystemHost.KeyEventsClaim,
            "OsNetHost_KeyEventsRead" => (delegate*<ushort*, int, int>)&SystemHost.KeyEventsRead,
            "OsNetHost_KeyboardLeds" => (delegate*<int, int>)&SystemHost.KeyboardLeds,
            "OsNetHost_Started" => (delegate*<void>)&SystemHost.Started,
            "OsNetHost_WaitForStop" => (delegate*<int, int>)&SystemHost.WaitForStop,
            "OsNetHost_TestResult" => (delegate*<char*, int, int, void>)&SystemHost.TestResult,
            "OsNetHost_TestsDone" => (delegate*<void>)&SystemHost.TestsDone,
            "OsNetHost_GcStatistics" => (delegate*<char*, int, int, int>)&SystemHost.GcStatistics,
            "OsNetHost_Profile" => (delegate*<int, void>)&SystemHost.Profile,
            "OsNetHost_CpuTimes" => (delegate*<ulong*, int, int>)&SystemHost.CpuTimes,
            "OsNetHost_Memory" => (delegate*<ulong*, int, int>)&SystemHost.Memory,
            "OsNetHost_Cpuid" => (delegate*<uint, uint, uint*, void>)&SystemHost.Cpuid,
            "OsNetHost_ThreadUsage" => (delegate*<int, ulong*, int, int>)&SystemHost.ThreadUsage,
            "OsNetHost_SetThreadOwner" => (delegate*<int, void>)&SystemHost.SetThreadOwner,
            "OsNetHost_ForgetThreadOwner" => (delegate*<int, void>)&SystemHost.ForgetThreadOwner,
            "OsNetHost_RamdiskCount" => (delegate*<int>)&SystemHost.RamdiskCount,
            "OsNetHost_RamdiskFile" => (delegate*<int, byte**, byte**, ulong*, int>)&SystemHost.RamdiskFile,
            "OsNetHost_CreateContext" => (delegate*<char*, int, int>)&LoadContextExports.Create,
            "OsNetHost_ProvideImage" => (delegate*<int, char*, int, byte*, int, int>)&LoadContextExports.Provide,
            "OsNetHost_RunContext" => (delegate*<int, char*, int, int>)&LoadContextExports.Run,
            "OsNetHost_RunContextImage" => (delegate*<int, byte*, int, char*, int, int>)&LoadContextExports.RunImage,
            "OsNetHost_StartupType" => (delegate*<int, char*, int, Runtime.MethodTable*>)&LoadContextExports.StartupType,
            "OsNetHost_UnloadContext" => (delegate*<int, void>)&LoadContextExports.Unload,
            "OsNetHost_CreateIsolated" => (delegate*<char*, int, int>)&Isolation.Create,
            "OsNetHost_RunIsolated" => (delegate*<int, char*, int, char*, int, int>)&Isolation.Run,
            "OsNetHost_TeardownIsolated" => (delegate*<int, int>)&Isolation.Teardown,
            "OsNetHost_CrossReceive" => (delegate*<byte**, int*, int*, int, long>)&CrossCalls.ReceiveForHost,
            "OsNetHost_ContextState" => (delegate*<int, int>)&LoadContextExports.State,
            "OsNetHost_WaitAssemblyRequest" => (delegate*<int*, char*, int, int, int>)&AssemblyRequests.Wait,
            "OsNetHost_AnswerAssemblyRequest" => (delegate*<int, void>)&AssemblyRequests.Answer,
            "OsNetHost_StopAssemblyRequests" => (delegate*<void>)&AssemblyRequests.Stop,
            "OsNetHost_CodeCacheImport" => (delegate*<int, char*, int, byte*, int, int>)&Caching.CodeCache.Import,
            "OsNetHost_CodeCacheExport" => (delegate*<int, int, int, byte**, int>)&Caching.CodeCache.Export,
            "OsNetHost_CodeCacheFree" => (delegate*<byte*, void>)&Caching.CodeCache.FreeExport,
            "OsNetHost_CodeCacheStatistics" => (delegate*<char*, int, int>)&Caching.CodeCache.Statistics,
            "OsNetHost_CodeCacheActivity" => (delegate*<long>)&Caching.CodeCache.Activity,
            "OsNetCap_PciRange" => (delegate*<int*, int*, int>)&Capabilities.PciRange,
            "OsNetCap_PciRead" => (delegate*<uint, int, int, uint*, int>)&Capabilities.PciRead,
            "OsNetCap_PciOpen" => (delegate*<uint, nint>)&Capabilities.PciOpen,
            "OsNetCap_PciConfigRead" => (delegate*<nint, int, int, uint>)&Capabilities.PciConfigRead,
            "OsNetCap_PciConfigWrite" => (delegate*<nint, int, int, uint, int>)&Capabilities.PciConfigWrite,
            "OsNetCap_PciMapBar" => (delegate*<nint, int, ulong, ulong, int, void*>)&Capabilities.PciMapBar,
            "OsNetCap_PciBar" => (delegate*<nint, int, ulong*, ulong*, int>)&Capabilities.PciBar,
            "OsNetCap_PciMapReserved" => (delegate*<nint, ulong, ulong, int, void*>)&Capabilities.PciMapReserved,
            "OsNetCap_PciMsiX" => (delegate*<nint, int, nint>)&Capabilities.PciMsiX,
            "OsNetCap_PciClose" => (delegate*<nint, void>)&Capabilities.PciClose,
            "OsNetCap_PciPanicWrites" => (delegate*<nint, int, uint*, uint*, int, int>)&Capabilities.PciPanicWrites,
            "OsNetCap_InterruptWait" => (delegate*<nint, int, int>)&Capabilities.InterruptWait,
            "OsNetCap_InterruptTake" => (delegate*<nint, int>)&Capabilities.InterruptTake,
            "OsNetCap_InterruptDelivered" => (delegate*<nint, long>)&Capabilities.InterruptDelivered,
            "OsNetCap_InterruptSoftware" => (delegate*<nint>)&Capabilities.InterruptSoftware,
            "OsNetCap_InterruptRaise" => (delegate*<nint, void>)&Capabilities.InterruptRaise,
            "OsNetCap_InterruptClose" => (delegate*<nint, void>)&Capabilities.InterruptClose,
            "OsNetCap_InterruptGroup" => (delegate*<nint>)&Capabilities.InterruptGroup,
            "OsNetCap_InterruptGroupAdd" => (delegate*<nint, nint, int>)&Capabilities.InterruptGroupAdd,
            "OsNetCap_InterruptGroupWait" => (delegate*<nint, int, int>)&Capabilities.InterruptGroupWait,
            "OsNetCap_InterruptGroupWake" => (delegate*<nint, void>)&Capabilities.InterruptGroupWake,
            "OsNetCap_InterruptGroupClose" => (delegate*<nint, void>)&Capabilities.InterruptGroupClose,
            "OsNetCap_DmaAllocate" => (delegate*<ulong, ulong*, void*>)&Capabilities.DmaAllocate,
            "OsNetCap_DmaFree" => (delegate*<void*, void>)&Capabilities.DmaFree,
            "OsNetCap_MemoryMap" => (delegate*<int, ulong*, ulong*, int>)&Capabilities.MemoryMap,
            "OsNetCap_PortOpen" => (delegate*<int, int, nint>)&Capabilities.PortOpen,
            "OsNetCap_PortRead" => (delegate*<nint, int, int, uint>)&Capabilities.PortRead,
            "OsNetCap_PortWrite" => (delegate*<nint, int, int, uint, void>)&Capabilities.PortWrite,
            "OsNetCap_PortClose" => (delegate*<nint, void>)&Capabilities.PortClose,
            "OsNetCap_FramebufferClaim" => (delegate*<Console.FramebufferInfo*, int>)&Capabilities.FramebufferClaim,
            "OsNetCap_FramebufferRelease" => (delegate*<void>)&Capabilities.FramebufferRelease,
            "OsNetCap_FramebufferEdid" => (delegate*<byte*, int, int>)&Capabilities.FramebufferEdid,
            "OsNetCap_RamDisk" => (delegate*<int, byte**, ulong*, int>)&Capabilities.RamDisk,
            "OsNetCap_PhysicalRuns" => (delegate*<void*, ulong, ulong*, int, int>)&Capabilities.PhysicalRuns,
            _ => null,
        };

        /// <summary>Kernel exports every assembly may bind: the BCL's own OS ABI.</summary>
        private static bool IsAppAbi(string name)
            => name.StartsWith("SystemNative_", StringComparison.Ordinal) || name.StartsWith("CryptoNative_", StringComparison.Ordinal)
               || name.StartsWith("CompressionNative_", StringComparison.Ordinal);

        /// <summary>Whether calls to <paramref name="method"/> go to a bound address instead of compiled IL.</summary>
        public static bool IsNative(MethodDesc method)
            => method.IsPInvoke || (method.IsInternalCall && RuntimeImportName(method) != null);

        /// <summary>The address calls to <paramref name="method"/> go to; throws if nothing provides it.</summary>
        public static void* Target(MethodDesc method)
        {
            Trust trust = TrustOf(method);
            if (method.IsPInvoke)
            {
                PInvokeMetadata metadata = method.GetPInvokeMethodMetadata();
                string entryPoint = metadata.Name ?? method.GetName();
                void* target = null;
                // The host's own P/Invokes reach the nucleus: what it implements, it implements over the nucleus.
                if (HostAbi().TryGetValue(entryPoint, out MethodDesc hostMethod) && ModuleOf(method) != ModuleOf(hostMethod))
                    target = MethodEntryPoints.EntryPoint(hostMethod);
                target = target != null ? target : AppDomainImplementation(entryPoint, Universes.Of(method));
                if (target == null && trust >= Trust.System)
                    target = PrivilegedImplementation(entryPoint);
                if (target == null && (trust == Trust.Runtime || IsAppAbi(entryPoint)))
                    target = KernelExports.Find(entryPoint);
                if (target == null)
                {
                    // Bound now, failing only if called: compiled code often holds P/Invokes on paths os.net never
                    // takes (ICU loading under invariant globalization, for one).
                    bool refused = PrivilegedImplementation(entryPoint) != null || KernelExports.Find(entryPoint) != null;
                    bool first;
                    lock (s_reportedMissing)
                        first = s_reportedMissing.Add(entryPoint + "/" + trust.ToString());
                    if (first)
                    {
                        Diagnostics.Log.Write(refused ? "os.net: refused P/Invoke " : "os.net: no export for P/Invoke ");
                        Diagnostics.Log.Write(metadata.Module);
                        Diagnostics.Log.Write("!");
                        Diagnostics.Log.Write(entryPoint);
                        Diagnostics.Log.WriteLine(refused ? " from an app assembly; calling it throws EntryPointNotFoundException"
                            : "; calling it throws EntryPointNotFoundException");
                    }
                    target = Universes.Of(method).IsIsolated ? (delegate*<void>)&ThrowEntryPointNotFoundIsolated : (delegate*<void>)&ThrowEntryPointNotFound;
                }
                return target;
            }

            string name = RuntimeImportName(method)
                ?? throw new InvalidOperationException("internal call without a RuntimeImport: " + method.ToString());
            if (trust != Trust.Runtime)
                throw new EntryPointNotFoundException("RuntimeImport " + name + " outside the runtime layer: " + method.ToString());
            if (RuntimeExports(Universes.Of(method)).TryGetValue(name, out MethodDesc managed))
                return MethodEntryPoints.EntryPoint(managed);
            void* kernel = AppDomainImplementation(name, Universes.Of(method));
            if (kernel == null)
                kernel = KernelExports.Find(name);
            if (kernel == null)
                throw new EntryPointNotFoundException("no runtime export " + name + " for " + method.ToString());
            return kernel;
        }

        private static EcmaModule ModuleOf(MethodDesc method)
            => method.GetTypicalMethodDefinition().OwningType is MetadataType { Module: EcmaModule module } ? module : null;

        private static Trust TrustOf(MethodDesc method)
        {
            EcmaModule module = ModuleOf(method);
            if (module == null || !((AppTypeSystemContext)module.Context).IsSystemModule(module))
                return Trust.App;
            string name = module.Assembly.GetName().Name;
            if (name.StartsWith("System.Private.", StringComparison.Ordinal))
                return Trust.Runtime;
            return Array.IndexOf(s_systemAssemblies, name) >= 0 ? Trust.System : Trust.App;
        }

        /// <summary>Stands in for a P/Invoke with no os.net export: throws the trusted universe's EntryPointNotFoundException.</summary>
        private static void ThrowEntryPointNotFound() => AppClassLibrary.Throw(AppClassLibrary.CreateRuntimeException(ExecutionEngine.Context, 11));

        /// <summary>The same in an isolated universe, whose code runs only on its own threads.</summary>
        private static void ThrowEntryPointNotFoundIsolated() => AppClassLibrary.Throw(AppClassLibrary.CreateRuntimeException(Universes.OfCurrentThread(), 11));

        /// <summary>For void entry points whose effect os.net does not need.</summary>
        private static void Ignore() { }

        /// <summary><paramref name="universe"/>'s CoreLib method exported as <paramref name="name"/>, or null.</summary>
        public static MethodDesc FindRuntimeExport(AppTypeSystemContext universe, string name)
            => RuntimeExports(universe).TryGetValue(name, out MethodDesc method) ? method : null;

        /// <summary>The entry point named by <c>[RuntimeImport(entry)]</c> or <c>[RuntimeImport(library, entry)]</c>.</summary>
        private static string RuntimeImportName(MethodDesc method)
        {
            if (method.GetTypicalMethodDefinition() is not EcmaMethod ecma)
                return null;
            CustomAttributeValue<TypeDesc>? attribute = ecma.GetDecodedCustomAttribute("System.Runtime", "RuntimeImportAttribute");
            if (attribute == null)
                return null;
            var arguments = attribute.Value.FixedArguments;
            return (string)arguments[arguments.Length - 1].Value;
        }

        /// <summary>The universe's CoreLib methods marked <c>[RuntimeExport(name)]</c>, read straight from its metadata.</summary>
        private static Dictionary<string, MethodDesc> RuntimeExports(AppTypeSystemContext universe)
            => universe.RuntimeExports ??= MethodsByAttribute((EcmaModule)universe.SystemModule, "System.Runtime", "RuntimeExportAttribute");

        /// <summary>
        /// The host's implementations of BCL entry points (OS-Plan.md §3.3, option B): static methods of
        /// <see cref="HostAbiAssembly"/> marked <c>[OsNet.Platform.AbiExport(name)]</c>, with the P/Invoke's signature.
        /// The P/Invoke call then is a plain managed call: the os.net ABI is blittable and needs no transition.
        /// </summary>
        private static Dictionary<string, MethodDesc> HostAbi()
        {
            if (s_hostAbi != null)
                return s_hostAbi;
            EcmaModule module = ExecutionEngine.Context.LoadModule(HostAbiAssembly, throwIfNotFound: false);
            return s_hostAbi = module != null && ExecutionEngine.Context.IsSystemModule(module)
                ? MethodsByAttribute(module, "OsNet.Platform", "AbiExportAttribute")
                : new Dictionary<string, MethodDesc>();
        }

        /// <summary>The methods of <paramref name="module"/> marked with a one-string attribute, by that string.</summary>
        private static Dictionary<string, MethodDesc> MethodsByAttribute(EcmaModule module, string attributeNamespace, string attributeName)
        {
            var methods = new Dictionary<string, MethodDesc>();
            MetadataReader reader = module.MetadataReader;
            foreach (CustomAttributeHandle handle in reader.CustomAttributes)
            {
                CustomAttribute attribute = reader.GetCustomAttribute(handle);
                if (attribute.Parent.Kind != HandleKind.MethodDefinition || attribute.Constructor.Kind != HandleKind.MethodDefinition)
                    continue;
                MethodDefinition constructor = reader.GetMethodDefinition((MethodDefinitionHandle)attribute.Constructor);
                TypeDefinition attributeType = reader.GetTypeDefinition(constructor.GetDeclaringType());
                if (!reader.StringComparer.Equals(attributeType.Name, attributeName)
                    || !reader.StringComparer.Equals(attributeType.Namespace, attributeNamespace))
                    continue;
                BlobReader value = reader.GetBlobReader(attribute.Value);
                if (value.ReadUInt16() != 1)
                    continue;
                string name = value.ReadSerializedString();
                methods[name] = module.GetMethod((MethodDefinitionHandle)attribute.Parent);
            }
            return methods;
        }
    }
}
