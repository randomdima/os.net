using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Memory;

namespace OsNet.Kernel.Runtime
{
    /// <summary>
    /// Startup of the ILC-compiled module linked into the kernel image, done as NativeAOT's bootstrapper does:
    /// CoreLib's <c>InitializeModules</c> (static bases, frozen objects, eager class constructors) is called with
    /// the module headers and the class library callback table, then the library's <c>__managed__Startup</c>
    /// runs module initializers. The kernel provides the type managers and section lookups it calls back into.
    /// </summary>
    internal static unsafe class Modules
    {
        private const uint ReadyToRunSignature = 0x0052_5452;   // "RTR"
        private const int MaxModules = 4;
        private const int SectionGcStaticRegion = 201;
        private const int ReadonlyBlobRegionStart = 300;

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

        /// <summary>The value behind CoreLib's <c>TypeManagerHandle</c>; the first two fields are read by CoreLib.</summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct TypeManager
        {
            public nint OsHandle;
            public ReadyToRunHeader* Header;
            public nint* ClasslibFunctions;
            public int ClasslibFunctionCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ModuleTable
        {
            public fixed ulong TypeManagers[MaxModules];
        }

        [RuntimeImport("osnet_module_headers"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void ModuleHeaderList(ReadyToRunHeader*** start, ReadyToRunHeader*** end);

        [RuntimeImport("InitializeModules"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void InitializeModules(nint osModule, ReadyToRunHeader** headers, int count, nint* classlibFunctions, int classlibFunctionCount);

        [RuntimeImport("__managed__Startup"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void ManagedStartup();

#pragma warning disable CS0169 // accessed through `fixed`
        private static ModuleTable s_modules;
#pragma warning restore CS0169
        private static int s_moduleCount;

        public static int Count => s_moduleCount;

        /// <summary>OS module handle the runtime reports for kernel code: the image's load address.</summary>
        public static nint OsModule => (nint)KernelImage.Current.Start;

        /// <summary>Requires the GC heap, handles and thread-local storage; before it, no code may touch reference-type statics.</summary>
        public static void Initialize()
        {
            ReadyToRunHeader** start;
            ReadyToRunHeader** end;
            ModuleHeaderList(&start, &end);
            int count = (int)(end - start);
            InitializeModules(OsModule, start, count, ClasslibFunctions.Table, ClasslibFunctions.Count);
            ManagedStartup();
        }

        [RuntimeExport("RhpCreateTypeManager")]
        private static TypeManager* CreateTypeManager(nint osModule, ReadyToRunHeader* header, nint* classlibFunctions, int classlibFunctionCount)
        {
            if (header->Signature != ReadyToRunSignature || header->EntrySize != sizeof(ModuleInfoRow))
                Panic.Halt("unrecognised ILC module header");
            if (s_moduleCount == MaxModules)
                Panic.Halt("too many ILC modules");

            var typeManager = (TypeManager*)KernelAddressSpace.AllocateZeroed((ulong)sizeof(TypeManager));
            typeManager->OsHandle = osModule;
            typeManager->Header = header;
            typeManager->ClasslibFunctions = classlibFunctions;
            typeManager->ClasslibFunctionCount = classlibFunctionCount;
            fixed (ulong* typeManagers = s_modules.TypeManagers)
                typeManagers[s_moduleCount++] = (ulong)typeManager;
            return typeManager;
        }

        [RuntimeExport("RhpRegisterOsModule")]
        private static nint RegisterOsModule(nint osModule) => osModule;

        [RuntimeExport("RhGetOSModuleFromPointer")]
        private static nint OsModuleFromPointer(nint pointer) => OsModule;

        [RuntimeExport("RhpGetModuleSection")]
        private static byte* GetModuleSection(TypeManager** module, int sectionId, int* length) =>
            Section((*module)->Header, sectionId, out *length);

        /// <summary>
        /// Blobs of a type manager created by <see cref="CreateDynamic"/>, by blob id (ReflectionMapBlob); null if
        /// there is no such blob.
        /// </summary>
        public static delegate*<TypeManager*, uint, uint*, byte*> DynamicBlobs;

        /// <summary>
        /// A type manager for types built at run time: no ILC module header; its reflection blobs come from
        /// <see cref="DynamicBlobs"/>.
        /// </summary>
        public static TypeManager* CreateDynamic()
        {
            var typeManager = (TypeManager*)NativeHeap.AllocateZeroed((ulong)sizeof(TypeManager));
            typeManager->OsHandle = OsModule;
            return typeManager;
        }

        /// <remarks>Returns int, not bool: correct for both managed (byte) and marshalled (4-byte BOOL) callers.</remarks>
        [RuntimeExport("RhFindBlob")]
        private static int FindBlob(TypeManager** module, uint blobId, byte** blob, uint* length)
        {
            if ((*module)->Header == null)
            {
                uint dynamicLength = 0;
                *blob = DynamicBlobs != null ? DynamicBlobs(*module, blobId, &dynamicLength) : null;
                *length = dynamicLength;
                return *blob != null ? 1 : 0;
            }
            *blob = Section((*module)->Header, ReadonlyBlobRegionStart + (int)blobId, out int size);
            *length = (uint)size;
            return *blob != null ? 1 : 0;
        }

        private static byte s_noFileName;

        /// <remarks>Modules have no file: an empty name, not null (CoreLib decodes it as a UTF-8 string).</remarks>
        [RuntimeExport("RhGetModuleFileName")]
        private static int ModuleFileName(nint module, byte** name)
        {
            fixed (byte* empty = &s_noFileName)
                *name = empty;
            return 0;
        }

        /// <summary>Visits every GC static base slot (roots for the collector).</summary>
        public static void ForEachStaticBaseSlot(delegate*<void**, void> visit)
        {
            fixed (ulong* typeManagers = s_modules.TypeManagers)
            {
                for (int m = 0; m < s_moduleCount; m++)
                {
                    byte* region = Section(((TypeManager*)typeManagers[m])->Header, SectionGcStaticRegion, out int length);
                    for (byte* entry = region; entry < region + length; entry += sizeof(int))
                        visit((void**)(entry + *(int*)entry));
                }
            }
        }

        private static byte* Section(ReadyToRunHeader* header, int sectionId, out int length)
        {
            length = 0;
            if (header == null)
                return null;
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
    }
}
