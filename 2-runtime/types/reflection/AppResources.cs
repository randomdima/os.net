using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Internal.Runtime;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Runtime;
using MethodTable = OsNet.Kernel.Runtime.MethodTable;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// Apps' manifest resources, served as NativeAOT's reflection reads them (ExecutionEnvironmentImplementation.ManifestResources.cs):
    /// per module, through ILC's two blobs (<see cref="ResourceIndex"/>). Each loaded assembly with resources gets a module
    /// of its own in its universe's module list, whatever it was loaded from: the ramdisk, the disk, swapped in or compiled
    /// on the machine.
    /// </summary>
    /// <remarks>
    /// <para>A resource module's index covers its assembly's resources only, and its data blob is the assembly's resources
    /// directory where the image lies (the ramdisk, the native heap), so the index's offsets are within that directory;
    /// nothing is copied or mapped. Both are made once, when the assembly is loaded, and dropped when its context is
    /// reclaimed, before its image is freed.</para>
    /// <para>The module's other blob is an empty metadata blob (<see cref="ResourceIndex.EmptyMetadata"/>): upstream's
    /// ModuleList enumerates only modules with metadata, and one with no scope adds no assembly, type or method. Every
    /// other lookup over the module list (type and invoke maps, templates, interop stubs) finds none of its blobs and
    /// passes it by. It owns no code (<c>OsHandle</c> 0), so nothing matches a code address to it.</para>
    /// <para>Upstream builds its module list once, from the modules its startup registered; it has no registration after
    /// that. <c>ModuleList.EnumerateModules()</c> is compiled to call <see cref="Sync"/> first (AppTypeLoader), which swaps
    /// in a new ModuleMap when the universe's resource modules changed, as upstream's ModuleMap is meant to be swapped:
    /// the ModuleInfo objects already listed are kept, so metadata readers keep their identity. Resource modules are listed
    /// newest first, and an assembly hides an earlier-loaded one of the same full name (which can remain until its
    /// context is reclaimed): a lookup by assembly name finds the later-loaded one's resources, and the names list holds
    /// each once.</para>
    /// </remarks>
    internal static unsafe class AppResources
    {
        private static readonly System.Threading.Lock s_lock = new System.Threading.Lock();

        /// <summary>Every resource module made, live or free.</summary>
        private static readonly HashSet<nint> s_modules = new HashSet<nint>();

        /// <summary>
        /// Resource modules of reclaimed assemblies, with no blobs, for reuse: never freed, since a ModuleMap the app world
        /// is still enumerating may list one.
        /// </summary>
        private static readonly Stack<nint> s_free = new Stack<nint>();

        /// <summary>The run-time type manager behind a resource module's <c>TypeManagerHandle</c>, with its blobs.</summary>
        [StructLayout(LayoutKind.Sequential)]
        internal struct ResourceModule
        {
            /// <summary>First: the handle is this struct's address.</summary>
            public Modules.TypeManager Manager;
            public byte* Index;
            public uint IndexLength;
            public byte* Data;
            public uint DataLength;
        }

        internal sealed class Loaded(EcmaModule module, string assemblyFullName, ResourceModule* native, byte[] index)
        {
            public EcmaModule Module { get; } = module;
            public string AssemblyFullName { get; } = assemblyFullName;
            public ResourceModule* Native { get; } = native;
            /// <summary>The pinned array <see cref="ResourceModule.Index"/> points into, kept alive by this.</summary>
            public byte[] Index { get; } = index;
        }

        /// <summary>A universe's resource modules, and what its module list was last brought up to.</summary>
        internal sealed class UniverseModules
        {
            /// <summary>In load order; guarded by <see cref="s_lock"/>.</summary>
            internal readonly List<Loaded> Loaded = new List<Loaded>();
            /// <summary>Counts changes to <see cref="Loaded"/>; guarded by <see cref="s_lock"/>.</summary>
            internal int Version;
            /// <summary>The <see cref="Version"/> the app world's module list shows.</summary>
            internal volatile int Synced;
            internal readonly System.Threading.Lock SyncLock = new System.Threading.Lock();
            /// <summary>Upstream's module list in this universe, once found; guarded by <see cref="SyncLock"/>.</summary>
            internal AppModuleList List;
        }

        /// <summary>Gives a newly loaded module with resources a resource module in <paramref name="universe"/>.</summary>
        public static void Register(EcmaModule module, AppTypeSystemContext universe)
        {
            if (module.MetadataReader.ManifestResources.Count == 0)
                return;
            ResourceIndex.ResourceDirectory directory = ResourceIndex.Resources(module.PEReader, () => HasStringsAccessor(module));
            if (directory.Resources.Count == 0)
                return;
            string assemblyFullName = ResourceIndex.AssemblyFullName(module.MetadataReader);
            byte[] built = ResourceIndex.Build(assemblyFullName, directory);
            byte[] index = GC.AllocateUninitializedArray<byte>(built.Length, pinned: true);
            built.CopyTo(index, 0);
            lock (s_lock)
            {
                ResourceModule* native = Take();
                native->Index = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(index));
                native->IndexLength = (uint)index.Length;
                native->Data = directory.Start;
                native->DataLength = directory.Size;
                UniverseModules modules = universe.ResourceModules;
                modules.Loaded.Add(new Loaded(module, assemblyFullName, native, index));
                modules.Version++;
            }
        }

        /// <summary>ILC's test for an assembly's strings resource (InlineableStringsResourceNode.IsInlineableStringsResource).</summary>
        private static bool HasStringsAccessor(EcmaModule module)
            => module.GetType("System"u8, "SR"u8, throwIfNotFound: false) is MetadataType sr && sr.GetMethod("GetResourceString"u8, null) != null;

        private static ResourceModule* Take()
        {
            if (s_free.Count != 0)
                return (ResourceModule*)s_free.Pop();
            var native = (ResourceModule*)NativeHeap.AllocateZeroed((ulong)sizeof(ResourceModule));
            s_modules.Add((nint)native);
            return native;
        }

        /// <summary>Drops the resource modules of a reclaimed context's modules, before their images are freed.</summary>
        public static void Forget(AppTypeSystemContext universe, List<EcmaModule> modules)
        {
            UniverseModules loaded = universe.ResourceModules;
            lock (s_lock)
            {
                int removed = loaded.Loaded.RemoveAll(entry =>
                {
                    if (!modules.Contains(entry.Module))
                        return false;
                    *entry.Native = default;
                    s_free.Push((nint)entry.Native);
                    return true;
                });
                if (removed != 0)
                    loaded.Version++;
            }
        }

        /// <summary>A resource module's blob (<see cref="AppReflection"/> passes on what is not its own module's); null if it has none.</summary>
        public static byte* FindBlob(Modules.TypeManager* typeManager, uint blobId, uint* length)
        {
            var module = (ResourceModule*)typeManager;
            switch ((ReflectionMapBlob)blobId)
            {
                case ReflectionMapBlob.EmbeddedMetadata:
                    *length = (uint)ResourceIndex.EmptyMetadata.Length;
                    return (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(ResourceIndex.EmptyMetadata));
                case ReflectionMapBlob.BlobIdResourceIndex:
                    lock (s_lock)
                    {
                        *length = module->IndexLength;
                        return module->Index;
                    }
                case ReflectionMapBlob.BlobIdResourceData:
                    lock (s_lock)
                    {
                        *length = module->DataLength;
                        return module->Data;
                    }
                default:
                    *length = 0;
                    return null;
            }
        }

        /// <summary>OsNetApps_SyncModules: <see cref="Sync"/> for the trusted universe.</summary>
        public static void SyncModules() => Sync(ExecutionEngine.Context);

        /// <summary>OsNetApps_SyncModules as an isolated universe's code binds it.</summary>
        public static void SyncModulesIsolated() => Sync(Universes.OfCurrentThread());

        /// <summary>
        /// Brings <paramref name="universe"/>'s module list (upstream's <c>ModuleList.Instance</c>, which must exist) up to
        /// its resource modules. Runs on an app thread, outside the loader's locks: it calls the app world's constructors.
        /// </summary>
        public static void Sync(AppTypeSystemContext universe)
        {
            UniverseModules modules = universe.ResourceModules;
            if (modules.Synced == System.Threading.Volatile.Read(ref modules.Version))
                return;
            lock (modules.SyncLock)
            {
                int version;
                var wanted = new List<nint>();
                lock (s_lock)
                {
                    version = modules.Version;
                    var names = new HashSet<string>();
                    for (int i = modules.Loaded.Count - 1; i >= 0; i--)
                    {
                        if (names.Add(modules.Loaded[i].AssemblyFullName))
                            wanted.Add((nint)modules.Loaded[i].Native);
                    }
                }
                if (version == modules.Synced)
                    return;
                modules.List ??= AppModuleList.Find(universe);
                if (modules.List == null || modules.List.Replace(wanted))
                    modules.Synced = version;
            }
        }

        private static bool IsResourceModule(nint handle)
        {
            lock (s_lock)
                return s_modules.Contains(handle);
        }

        /// <summary>Whether an assembly named <paramref name="simpleName"/> has a resource module in <paramref name="universe"/> (for tests).</summary>
        public static bool HasModule(AppTypeSystemContext universe, string simpleName)
        {
            lock (s_lock)
                return universe.ResourceModules.Loaded.Exists(entry => entry.AssemblyFullName.StartsWith(simpleName + ",", StringComparison.Ordinal));
        }

        /// <summary>The live resource modules of <paramref name="universe"/>, and the bytes of their indexes.</summary>
        public static void Statistics(AppTypeSystemContext universe, out int modules, out long indexBytes)
        {
            lock (s_lock)
            {
                modules = universe.ResourceModules.Loaded.Count;
                indexBytes = 0;
                foreach (Loaded entry in universe.ResourceModules.Loaded)
                    indexBytes += entry.Index.Length;
            }
        }

        /// <summary>
        /// Upstream's <c>Internal.Runtime.TypeLoader.ModuleList</c> of one universe, as the engine edits it: the singleton, its
        /// ModuleMap (an array of ModuleInfo and a handle-to-index dictionary its constructor builds), and the constructors of
        /// NativeFormatModuleInfo and ModuleMap.
        /// </summary>
        internal sealed class AppModuleList
        {
            private FieldDesc _instance;
            private int _mapOffset;
            private int _modulesOffset;
            private int _handleOffset;
            private MethodTable* _moduleInfoArray;
            private MethodTable* _nativeFormatModuleInfo;
            private MethodTable* _moduleMap;
            private delegate*<void*, nint, byte*, int, void> _newModuleInfo;
            private delegate*<void*, void*, void> _newModuleMap;

            /// <summary>The universe's ModuleList; null (logged) if its layout is not upstream's v11 one.</summary>
            public static AppModuleList Find(AppTypeSystemContext universe)
            {
                EcmaModule typeLoader = universe.LoadModule("System.Private.TypeLoader", throwIfNotFound: false);
                var list = typeLoader?.GetType("Internal.Runtime.TypeLoader"u8, "ModuleList"u8, throwIfNotFound: false) as MetadataType;
                var map = typeLoader?.GetType("Internal.Runtime.TypeLoader"u8, "ModuleMap"u8, throwIfNotFound: false) as MetadataType;
                var info = typeLoader?.GetType("Internal.Runtime.TypeLoader"u8, "ModuleInfo"u8, throwIfNotFound: false) as MetadataType;
                var nativeInfo = typeLoader?.GetType("Internal.Runtime.TypeLoader"u8, "NativeFormatModuleInfo"u8, throwIfNotFound: false) as MetadataType;
                FieldDesc instance = list?.GetField("<Instance>k__BackingField"u8);
                FieldDesc loadedMap = list?.GetField("_loadedModuleMap"u8);
                FieldDesc modules = map?.GetField("Modules"u8);
                FieldDesc handle = info?.GetField("<Handle>k__BackingField"u8);
                MethodDesc newInfo = nativeInfo?.GetMethod(".ctor"u8, null);
                MethodDesc newMap = map?.GetMethod(".ctor"u8, null);
                if (instance == null || loadedMap == null || modules == null || handle == null || newInfo == null || newMap == null
                    || newInfo.Signature.Length != 3 || newMap.Signature.Length != 1)
                {
                    Log.WriteLine("reflection: System.Private.TypeLoader's ModuleList is not as expected; apps' resources are not served");
                    return null;
                }
                return new AppModuleList
                {
                    _instance = instance,
                    _mapOffset = loadedMap.Offset.AsInt,
                    _modulesOffset = modules.Offset.AsInt,
                    _handleOffset = handle.Offset.AsInt,
                    _moduleInfoArray = RuntimeTypes.Get(info.MakeArrayType()),
                    _nativeFormatModuleInfo = RuntimeTypes.Get(nativeInfo),
                    _moduleMap = RuntimeTypes.Get(map),
                    _newModuleInfo = (delegate*<void*, nint, byte*, int, void>)MethodEntryPoints.Code(newInfo),
                    _newModuleMap = (delegate*<void*, void*, void>)MethodEntryPoints.Code(newMap),
                };
            }

            /// <summary>
            /// Swaps in a ModuleMap listing the modules that are not resource modules, as they are, then
            /// <paramref name="wanted"/>; false if the singleton does not exist yet.
            /// </summary>
            /// <remarks>
            /// Object pointers live in locals until stored: the GC scans this stack conservatively. The new array holds each
            /// new ModuleInfo as soon as it is made; the ones kept are held by the map still in place.
            /// </remarks>
            public bool Replace(List<nint> wanted)
            {
                void* list = *(void**)Statics.FieldAddress(_instance);
                if (list == null)
                    return false;
                void** mapSlot = (void**)((byte*)list + _mapOffset);
                byte* current = *(byte**)((byte*)*mapSlot + _modulesOffset);
                int count = *(int*)(current + sizeof(void*));
                var listed = (void**)(current + 2 * sizeof(void*));

                var resourceInfos = new Dictionary<nint, nint>();
                int kept = 0;
                for (int i = 0; i < count; i++)
                {
                    nint handle = *(nint*)((byte*)listed[i] + _handleOffset);
                    if (IsResourceModule(handle))
                        resourceInfos[handle] = (nint)listed[i];
                    else
                        kept++;
                }

                byte* array = (byte*)GcHeap.NewArrayUnchecked(_moduleInfoArray, kept + wanted.Count);
                var elements = (void**)(array + 2 * sizeof(void*));
                int next = 0;
                for (int i = 0; i < count; i++)
                {
                    if (!IsResourceModule(*(nint*)((byte*)listed[i] + _handleOffset)))
                        RuntimeServices.StoreReference(&elements[next++], listed[i]);
                }
                foreach (nint handle in wanted)
                {
                    if (resourceInfos.TryGetValue(handle, out nint existing))
                    {
                        RuntimeServices.StoreReference(&elements[next++], (void*)existing);
                        continue;
                    }
                    void* info = GcHeap.AllocatePinned(_nativeFormatModuleInfo);
                    _newModuleInfo(info, handle, (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(ResourceIndex.EmptyMetadata)),
                        ResourceIndex.EmptyMetadata.Length);
                    RuntimeServices.StoreReference(&elements[next++], info);
                }
                void* map = GcHeap.AllocatePinned(_moduleMap);
                _newModuleMap(map, array);
                RuntimeServices.StoreReference(mapSlot, map);
                return true;
            }
        }
    }
}
