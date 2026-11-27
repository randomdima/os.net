using System;
using System.Reflection.Metadata;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;
using MethodTable = OsNet.Kernel.Runtime.MethodTable;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// The os.net ABI over load contexts: the host's app manager creates a context per app, provides its assemblies, runs
    /// its entry point and unloads it (<c>OsNetHost_*</c>, privileged); apps ask which context an object or code belongs
    /// to (<c>OsNetApps_*</c>), for the shared-type rule and fault attribution (OS-Plan.md §3.11).
    /// </summary>
    /// <remarks>Kernel exceptions are caught here: they must not unwind into the calling app's frames.</remarks>
    internal static unsafe class LoadContextExports
    {
        /// <summary><see cref="RunContext"/>'s result when the main assembly has no entry point (a host-aware app).</summary>
        private const int NoEntryPoint = -3;

        /// <summary>OsNetHost_CreateContext: a new collectible context; its id.</summary>
        public static int Create(char* name, int length) => LoadContext.Create(new string(name, 0, length)).Id;

        /// <summary>OsNetHost_ProvideImage: makes an assembly loadable in context <paramref name="id"/> (0: shared by all apps).</summary>
        /// <returns>1 if taken, 0 if not (the name is there already, or the context is gone).</returns>
        public static int Provide(int id, char* name, int nameLength, byte* image, int length)
        {
            try
            {
                LoadContext context = LoadContext.Find(id);
                return context != null && context.Provide(new string(name, 0, nameLength), image, length) ? 1 : 0;
            }
            catch (Exception e)
            {
                Diagnostics.Log.WriteLine("os.net: cannot take an image: " + e.Message);
                return 0;
            }
        }

        /// <summary>
        /// OsNetHost_RunContext: runs the entry point of the context's assembly named by the command line's first word, with the
        /// rest as arguments, on the calling thread.
        /// </summary>
        /// <returns>The exit code (255 if the app failed); -1 if there is no such assembly; -3 if it has no entry point.</returns>
        public static int Run(int id, char* commandLine, int length)
        {
            string[] words = new string(commandLine, 0, length).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            LoadContext context = LoadContext.Find(id);
            if (words.Length == 0 || context == null)
                return -1;
            EcmaModule module;
            try
            {
                module = context.Load(words[0], throwIfNotFound: false);
            }
            catch (Exception e)
            {
                Diagnostics.Log.WriteLine("os.net: cannot load " + words[0] + ": " + e.Message);
                return -2;
            }
            if (module == null)
                return -1;
            if (module.EntryPoint == null)
                return NoEntryPoint;
            return ExecutionEngine.RunModuleSafely(module, words[0], words.AsSpan(1).ToArray(), context);
        }

        /// <summary>OsNetHost_RunContextImage: loads an assembly from memory into context <paramref name="id"/> and runs it.</summary>
        public static int RunImage(int id, byte* image, int length, char* arguments, int argumentsLength)
        {
            LoadContext context = LoadContext.Find(id);
            return context == null ? -2 : ExecutionEngine.RunImageIn(context, image, length, arguments, argumentsLength);
        }

        /// <summary>
        /// OsNetHost_StartupType: the type named by the assembly's <c>[assembly: OsNet.Apps.AppStartup(typeof(T))]</c>, the
        /// entry of a host-aware app; null if it has none.
        /// </summary>
        public static MethodTable* StartupType(int id, char* name, int length)
        {
            try
            {
                if (LoadContext.Find(id)?.Load(new string(name, 0, length), throwIfNotFound: false) is not EcmaAssembly assembly)
                    return null;
                foreach (CustomAttributeValue<TypeDesc> attribute in assembly.GetDecodedCustomAttributes("OsNet.Apps", "AppStartupAttribute"))
                {
                    if (attribute.FixedArguments.Length == 1 && attribute.FixedArguments[0].Value is TypeDesc type)
                        return RuntimeTypes.Get(type);
                }
                return null;
            }
            catch (Exception e)
            {
                Diagnostics.Log.WriteLine("os.net: no startup type: " + e.Message);
                return null;
            }
        }

        /// <summary>OsNetHost_UnloadContext: the context is to be unloaded once nothing outside it references it.</summary>
        public static void Unload(int id) => LoadContext.Find(id)?.RequestUnload();

        /// <summary>OsNetHost_ContextState: 0 live, 1 unloading, 2 collected (or no such context).</summary>
        public static int State(int id) => LoadContext.Find(id) is LoadContext context ? (int)context.State : (int)LoadContextState.Collected;

        /// <summary>OsNetHost_CodeContext and OsNetApps_CodeContext: the collectible context whose compiled code holds <paramref name="address"/>; 0 if none.</summary>
        public static int CodeContext(nint address) => LoadContext.OfCode((ulong)address)?.Id ?? 0;

        /// <summary>OsNetApps_TypeContext: the context that owns the type <paramref name="methodTable"/> describes; 0 for a shared type.</summary>
        public static int TypeContext(MethodTable* methodTable)
        {
            try
            {
                return LoadContext.Of(RuntimeTypes.TypeOf(methodTable)).Id;
            }
            catch (InvalidOperationException)
            {
                return 0;           // a MethodTable the engine did not build: the kernel image's
            }
        }

        /// <summary>OsNetApps_ObjectContext: the context that owns <paramref name="obj"/>'s type; 0 for a shared type or null.</summary>
        public static int ObjectContext(void* obj) => obj == null ? 0 : TypeContext(*(MethodTable**)obj);

        /// <summary>
        /// OsNetApps_ExceptionContext: the collectible context of the innermost frame the exception's stack trace recorded so
        /// far (during dispatch, the frames it has passed); else of the calling code; 0 if neither is an app's.
        /// </summary>
        public static int ExceptionContext(void* exception)
        {
            try
            {
                MetadataType type = (MetadataType)(Universes.OfMethodTable(*(MethodTable**)exception) ?? ExecutionEngine.Context).GetWellKnownType(WellKnownType.Exception);
                FieldDesc trace = type.GetField("_corDbgStackTrace"u8);
                FieldDesc count = type.GetField("_idxFirstFreeStackTraceEntry"u8);
                void* ips = trace == null ? null : *(void**)((byte*)exception + trace.Offset.AsInt);
                int entries = count == null ? 0 : *(int*)((byte*)exception + count.Offset.AsInt);
                if (ips != null)
                {
                    int length = *(int*)((byte*)ips + sizeof(void*));
                    var elements = (nint*)((byte*)ips + 2 * sizeof(void*));
                    for (int i = 0; i < entries && i < length; i++)
                    {
                        // Recorded IPs are return addresses, except the throwing frame's.
                        LoadContext owner = LoadContext.OfCode((ulong)elements[i]) ?? LoadContext.OfCode((ulong)elements[i] - 1);
                        if (owner != null)
                            return owner.Id;
                    }
                }
                return LoadContext.OfCallingCode()?.Id ?? 0;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        /// <summary>OsNetApps_CallerContext: the collectible context of the innermost app frame on the calling thread; 0 if none.</summary>
        public static int CallerContext()
        {
            try
            {
                return LoadContext.OfCallingCode()?.Id ?? 0;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        /// <summary>OsNetApps_MarkCrashed: an exception nothing handled ended a thread of context <paramref name="id"/>.</summary>
        public static void MarkCrashed(int id)
        {
            if (LoadContext.Find(id) is LoadContext context && context.IsCollectible)
                context.Crashed = true;
        }
    }
}
