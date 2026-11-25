using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Internal.Runtime;
using OsNet.Kernel.Diagnostics;

namespace OsNet.Kernel.Runtime
{
    /// <summary>
    /// Startup of the ILC-compiled modules linked into the kernel image: GC static bases, frozen objects,
    /// eager class constructors and module initializers.
    /// </summary>
    /// <remarks>
    /// Mirrors NativeAOT's <c>StartupCodeHelpers.InitializeModules</c> and <c>TypeManager::GetModuleSection</c>
    /// (dotnet/runtime v11.0.0). The section IDs and encodings below are ILC's output format and change only
    /// with the pinned ILC version.
    /// </remarks>
    internal static unsafe class Modules
    {
        private const uint ReadyToRunSignature = 0x0052_5452;   // "RTR"
        private const int MaxModules = 4;

        private const int SectionGcStaticRegion = 201;
        private const int SectionThreadStaticRegion = 202;
        private const int SectionTypeManagerIndirection = 204;
        private const int SectionEagerCctor = 205;
        private const int SectionFrozenObjectRegion = 206;
        private const int SectionModuleInitializerList = 213;

        /// <summary>GC static slot still holds a tagged relative pointer to its MethodTable.</summary>
        private const nint StaticUninitialized = 0x1;
        /// <summary>The slot after the MethodTable pointer points at a blob of pre-initialised field values.</summary>
        private const nint StaticHasPreInitializedData = 0x2;
        private const nint StaticFlagMask = 0x3;

        [StructLayout(LayoutKind.Sequential)]
        public struct ReadyToRunHeader
        {
            public uint Signature;
            public ushort MajorVersion;
            public ushort MinorVersion;
            public uint Flags;
            public ushort SectionCount;
            public byte EntrySize;
            public byte EntryType;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ModuleInfoRow
        {
            public int SectionId;
            public int Length;
            public byte* Start;
        }

        /// <summary>
        /// Target of a module's TypeManagerIndirection cell, and the value behind the corelib's <c>TypeManagerHandle</c>.
        /// Layout must match the prefix the corelib reads (upstream TypeManagerHandle.cs: OsHandle, ReadyToRunHeader).
        /// </summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct TypeManager
        {
            public nint OsHandle;
            public ReadyToRunHeader* Header;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TypeManagerSlot
        {
            public TypeManager* TypeManager;
            public int ModuleIndex;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ModuleTable
        {
            public fixed ulong Headers[MaxModules];
            public fixed ulong TypeManagers[MaxModules * 2];   // TypeManager is two pointers
        }

        [RuntimeImport("osnet_module_headers"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void ModuleHeaderList(ReadyToRunHeader*** start, ReadyToRunHeader*** end);

#pragma warning disable CS0169 // only accessed through `fixed`
        private static ModuleTable s_modules;
#pragma warning restore CS0169
        private static int s_moduleCount;
        private static ulong s_staticBaseCount;
        private static ulong s_frozenBytes;
        private static ulong s_threadStaticBytes;

        public static int Count => s_moduleCount;
        public static ulong StaticBaseCount => s_staticBaseCount;
        public static ulong FrozenBytes => s_frozenBytes;

        /// <summary>Requires the GC heap; must run before any code touches a reference-type static.</summary>
        public static void Initialize()
        {
            ReadyToRunHeader** start;
            ReadyToRunHeader** end;
            ModuleHeaderList(&start, &end);

            fixed (ulong* headers = s_modules.Headers)
            fixed (ulong* typeManagers = s_modules.TypeManagers)
            {
                for (ReadyToRunHeader** entry = start; entry < end; entry++)
                {
                    ReadyToRunHeader* header = *entry;
                    if (header == null)
                        continue;
                    if (header->Signature != ReadyToRunSignature || header->EntrySize != sizeof(ModuleInfoRow))
                        Panic.Halt("unrecognised ILC module header");
                    if (s_moduleCount == MaxModules)
                        Panic.Halt("too many ILC modules");

                    var typeManager = (TypeManager*)&typeManagers[s_moduleCount * 2];
                    typeManager->Header = header;
                    headers[s_moduleCount] = (ulong)header;
                    InitializeModule(header, typeManager, s_moduleCount);
                    s_moduleCount++;
                }

                for (int i = 0; i < s_moduleCount; i++)
                    RunInitializers((ReadyToRunHeader*)headers[i], SectionEagerCctor);
                for (int i = 0; i < s_moduleCount; i++)
                    RunInitializers((ReadyToRunHeader*)headers[i], SectionModuleInitializerList);
            }
        }

        /// <summary>Corelib imports used by dispatch resolution (src/CoreLib/OsNet/Dispatch.cs) to enumerate modules.</summary>
        [RuntimeExport("osnet_runtime_module_count")]
        private static int ModuleCountExport() => s_moduleCount;

        [RuntimeExport("osnet_runtime_type_manager")]
        private static TypeManager* TypeManagerExport(int index)
        {
            fixed (ulong* typeManagers = s_modules.TypeManagers)
                return (TypeManager*)&typeManagers[index * 2];
        }

        /// <summary>Corelib import: <c>RuntimeImports.RhGetModuleSection</c>.</summary>
        [RuntimeExport("RhpGetModuleSection")]
        private static byte* GetModuleSection(TypeManager** module, int sectionId, int* length) =>
            Section((*module)->Header, sectionId, out *length);

        /// <summary>
        /// Corelib imports used only by the upstream startup path (<c>StartupCodeHelpers.InitializeModules</c>),
        /// which the kernel replaces with <see cref="Initialize"/>.
        /// </summary>
        [RuntimeExport("RhpCreateTypeManager")]
        private static void* CreateTypeManager(nint osModule, nint header, nint* classlibFunctions, int count)
        {
            Panic.Halt("RhpCreateTypeManager: module startup is owned by the kernel");
            return null;
        }

        [RuntimeExport("RhpRegisterOsModule")]
        private static nint RegisterOsModule(nint osModule)
        {
            Panic.Halt("RhpRegisterOsModule: module startup is owned by the kernel");
            return 0;
        }

        /// <summary>Visits every GC static base object (GC roots for the collector).</summary>
        public static void ForEachStaticBaseSlot(delegate*<void**, void> visit)
        {
            fixed (ulong* headers = s_modules.Headers)
            {
                for (int m = 0; m < s_moduleCount; m++)
                {
                    byte* region = Section((ReadyToRunHeader*)headers[m], SectionGcStaticRegion, out int length);
                    for (byte* entry = region; entry < region + length; entry += sizeof(int))
                        visit((void**)ReadRelative(entry));
                }
            }
        }

        private static void InitializeModule(ReadyToRunHeader* header, TypeManager* typeManager, int index)
        {
            var slot = (TypeManagerSlot*)Section(header, SectionTypeManagerIndirection, out _);
            if (slot != null)
            {
                slot->TypeManager = typeManager;
                slot->ModuleIndex = index;
            }

            byte* statics = Section(header, SectionGcStaticRegion, out int staticsLength);
            for (byte* entry = statics; entry < statics + staticsLength; entry += sizeof(int))
                InitializeStaticBase((nint*)ReadRelative(entry));

            Section(header, SectionFrozenObjectRegion, out int frozenLength);
            s_frozenBytes += (ulong)frozenLength;

            // ILC always emits this region (it also carries its inline-TLS bookkeeping); it is set up per thread
            // by the thread store, which does not exist yet. Kernel code must not declare [ThreadStatic] until then.
            Section(header, SectionThreadStaticRegion, out int threadStaticsLength);
            s_threadStaticBytes += (ulong)threadStaticsLength;
        }

        /// <summary>
        /// Replaces a static-base slot holding a tagged relative pointer to the statics' MethodTable with a
        /// freshly allocated instance of it, optionally filled from the pre-initialised data blob.
        /// </summary>
        private static void InitializeStaticBase(nint* slot)
        {
            nint tagged = (nint)ReadRelative(slot);
            if ((tagged & StaticUninitialized) == 0)
                return;   // already initialised: regions can be shared between modules

            var type = (MethodTable*)(tagged & ~StaticFlagMask);
            void* obj = GcHeap.AllocatePinned(type);

            if ((tagged & StaticHasPreInitializedData) != 0)
            {
                byte* data = ReadRelative((int*)slot + 1);
                byte* fields = (byte*)obj + sizeof(nint);
                uint size = type->BaseSize - (uint)(GcHeap.ObjectHeaderSize + sizeof(nint));
                for (uint i = 0; i < size; i++)
                    fields[i] = data[i];
            }

            *slot = (nint)obj;
            s_staticBaseCount++;
        }

        private static void RunInitializers(ReadyToRunHeader* header, int sectionId)
        {
            byte* list = Section(header, sectionId, out int length);
            for (byte* entry = list; entry < list + length; entry += sizeof(int))
                ((delegate*<void>)ReadRelative(entry))();
        }

        private static byte* Section(ReadyToRunHeader* header, int sectionId, out int length)
        {
            var rows = (ModuleInfoRow*)(header + 1);
            for (int i = 0; i < header->SectionCount; i++)
            {
                if (rows[i].SectionId == sectionId)
                {
                    length = rows[i].Length;
                    return rows[i].Start;
                }
            }
            length = 0;
            return null;
        }

        /// <summary>ILC's relative pointer: a signed 32-bit offset from its own address (x64 uses relative pointers).</summary>
        private static byte* ReadRelative(void* address) => (byte*)address + *(int*)address;
    }
}
