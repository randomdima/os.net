using System;
using System.Collections.Generic;
using System.Reflection.Metadata;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// Binds app methods that have no IL body to code: CoreLib's <c>[RuntimeImport]</c> internal calls, and
    /// P/Invokes into the os.net ABI (OS-Plan.md D6).
    /// </summary>
    /// <remarks>
    /// A RuntimeImport binds first to the app domain's own CoreLib method exported under that name
    /// (<c>[RuntimeExport]</c>, as ILC links NativeAOT's Runtime.Base into CoreLib), so each domain keeps its own
    /// managed runtime layer. Otherwise it binds to a kernel export. A P/Invoke binds to the kernel export
    /// named by its entry point, whatever library it names: there are no native libraries in os.net apps.
    /// </remarks>
    internal static unsafe class NativeBinding
    {
        private static Dictionary<string, MethodDesc> s_runtimeExports;
        private static readonly HashSet<string> s_reportedMissing = new HashSet<string>();

        /// <summary>
        /// Entry points the app world gets from the engine instead of the kernel's exports: per-domain state that
        /// must not be shared with, or overwrite, the kernel's own.
        /// </summary>
        private static void* AppDomainImplementation(string name) => name switch
        {
            // NativeAOT's EventPipe sinks: all return void, so one no-op serves every signature (SysV callee
            // ignores its arguments). os.net has no event tracing.
            _ when name.StartsWith("NativeRuntimeEventSource_", StringComparison.Ordinal) => (delegate*<void>)&Ignore,
            "RhSetCurrentThreadName" => (delegate*<void>)&Ignore,     // thread names live in the Thread object only
            // Reflection's argument buffers on the stack: the conservative stack scan already finds what they hold.
            // Precise roots (Tech-Debt R11) must report them.
            "RhRegisterForGCReporting" or "RhUnregisterForGCReporting" => (delegate*<void>)&Ignore,
            "OsNetApps_Run" => (delegate*<char*, int, int>)&ExecutionEngine.RunFromApp,
            "OsNetApps_List" => (delegate*<char*, int, int>)&ExecutionEngine.ListApps,
            "OsNetApps_RunImage" => (delegate*<byte*, int, char*, int, int>)&ExecutionEngine.RunImage,
            "OsNetApps_MakeType" => (delegate*<Runtime.MethodTable*, int, int, Runtime.MethodTable*>)&AppTypeLoader.MakeType,
            "OsNetApps_TypeForMetadata" => (delegate*<int, Runtime.MethodTable*>)&AppTypeLoader.TypeForMetadata,
            "OsNetApps_MethodForAddress" => (delegate*<void*, int, Runtime.MethodTable**, int*, Runtime.MethodTable**, int, int>)&AppTypeLoader.MethodForAddress,
            "OsNetApps_FieldAccess" => (delegate*<Runtime.MethodTable*, int, void**, int*, int*, int>)&AppTypeLoader.FieldAccess,
            "OsNetApps_StaticsView" => (delegate*<Runtime.MethodTable*, int, void*>)&AppTypeLoader.StaticsView,
            "OsNetApps_MetadataForType" => (delegate*<Runtime.MethodTable*, int>)&AppTypeLoader.MetadataForType,
            "OsNetApps_DefaultConstructor" => (delegate*<Runtime.MethodTable*, void*>)&AppTypeLoader.DefaultConstructor,
            "OsNetApps_MethodInvoke" => (delegate*<Runtime.MethodTable*, int, Runtime.MethodTable**, int, void**, uint*, int*, int>)&AppTypeLoader.MethodInvoke,
            "OsNetApps_MakeGenericType" => (delegate*<Runtime.MethodTable*, Runtime.MethodTable**, int, Runtime.MethodTable*>)&AppTypeLoader.MakeGenericType,
            "OsNetApps_TypeName" => (delegate*<void*, char*, int, int>)&ExecutionEngine.TypeName,
            "OsNetApps_DescribeMethod" => (delegate*<nint, char*, int, int>)&StackTraceNames.Describe,
            "OsNetHost_CommandLine" => (delegate*<char*, int, int>)&SystemHost.CommandLine,
            "OsNetHost_Log" => (delegate*<char*, int, void>)&SystemHost.WriteLog,
            "OsNetHost_PowerOff" => (delegate*<void>)&SystemHost.PowerOff,
            "OsNetHost_Reboot" => (delegate*<void>)&SystemHost.Reboot,
            "OsNetHost_ReturnConsole" => (delegate*<void>)&SystemHost.ReturnConsole,
            "SystemNative_CreateThread" => (delegate*<nint, delegate* unmanaged<nint, nint>, nint, bool>)&AppThreads.Create,
            "RhGetThreadEntryPointAddress" => (delegate*<void*>)&AppThreads.EntryPointAddress,
            "RhGetDefaultStackSize" => (delegate*<nint>)&AppThreads.DefaultStackSize,
            "RhSetThreadExitCallback" => (delegate*<delegate* unmanaged<void>, void>)&AppThreads.SetExitCallback,
            _ => null,
        };

        /// <summary>Whether calls to <paramref name="method"/> go to a bound address instead of compiled IL.</summary>
        public static bool IsNative(MethodDesc method)
            => method.IsPInvoke || (method.IsInternalCall && RuntimeImportName(method) != null);

        /// <summary>The address calls to <paramref name="method"/> go to; throws if nothing provides it.</summary>
        public static void* Target(MethodDesc method)
        {
            if (method.IsPInvoke)
            {
                PInvokeMetadata metadata = method.GetPInvokeMethodMetadata();
                string entryPoint = metadata.Name ?? method.GetName();
                void* export = AppDomainImplementation(entryPoint);
                if (export == null)
                    export = KernelExports.Find(entryPoint);
                if (export == null)
                {
                    // Bound now, failing only if called: compiled code often holds P/Invokes on paths os.net never
                    // takes (ICU loading under invariant globalization, for one).
                    bool first;
                    lock (s_reportedMissing)
                        first = s_reportedMissing.Add(entryPoint);
                    if (first)
                    {
                        Diagnostics.Log.Write("os.net: no export for P/Invoke ");
                        Diagnostics.Log.Write(metadata.Module);
                        Diagnostics.Log.Write("!");
                        Diagnostics.Log.Write(entryPoint);
                        Diagnostics.Log.WriteLine("; calling it throws EntryPointNotFoundException");
                    }
                    export = (delegate*<void>)&ThrowEntryPointNotFound;
                }
                return export;
            }

            string name = RuntimeImportName(method)
                ?? throw new InvalidOperationException("internal call without a RuntimeImport: " + method.ToString());
            if (RuntimeExports().TryGetValue(name, out MethodDesc managed))
                return MethodEntryPoints.EntryPoint(managed);
            void* kernel = AppDomainImplementation(name);
            if (kernel == null)
                kernel = KernelExports.Find(name);
            if (kernel == null)
                throw new EntryPointNotFoundException("no runtime export " + name + " for " + method.ToString());
            return kernel;
        }

        /// <summary>Stands in for a P/Invoke with no os.net export: throws the app domain's EntryPointNotFoundException.</summary>
        private static void ThrowEntryPointNotFound() => AppClassLibrary.Throw(AppClassLibrary.CreateRuntimeException(11));

        /// <summary>For void entry points whose effect os.net does not need.</summary>
        private static void Ignore() { }

        /// <summary>The app CoreLib's method exported as <paramref name="name"/>, or null.</summary>
        public static MethodDesc FindRuntimeExport(string name) => RuntimeExports().TryGetValue(name, out MethodDesc method) ? method : null;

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

        /// <summary>The app CoreLib's methods marked <c>[RuntimeExport(name)]</c>, read straight from its metadata.</summary>
        private static Dictionary<string, MethodDesc> RuntimeExports()
        {
            if (s_runtimeExports != null)
                return s_runtimeExports;
            var exports = new Dictionary<string, MethodDesc>();
            var coreLib = (EcmaModule)ExecutionEngine.Context.SystemModule;
            MetadataReader reader = coreLib.MetadataReader;
            foreach (CustomAttributeHandle handle in reader.CustomAttributes)
            {
                CustomAttribute attribute = reader.GetCustomAttribute(handle);
                if (attribute.Parent.Kind != HandleKind.MethodDefinition || attribute.Constructor.Kind != HandleKind.MethodDefinition)
                    continue;
                MethodDefinition constructor = reader.GetMethodDefinition((MethodDefinitionHandle)attribute.Constructor);
                TypeDefinition attributeType = reader.GetTypeDefinition(constructor.GetDeclaringType());
                if (!reader.StringComparer.Equals(attributeType.Name, "RuntimeExportAttribute")
                    || !reader.StringComparer.Equals(attributeType.Namespace, "System.Runtime"))
                    continue;
                BlobReader value = reader.GetBlobReader(attribute.Value);
                if (value.ReadUInt16() != 1)
                    continue;
                string name = value.ReadSerializedString();
                exports[name] = coreLib.GetMethod((MethodDefinitionHandle)attribute.Parent);
            }
            return s_runtimeExports = exports;
        }
    }
}
