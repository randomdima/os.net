using System;
using System.Runtime;
using System.Runtime.CompilerServices;
using Internal.NativeFormat;

namespace Internal.Runtime
{
    /// <summary>
    /// Resolves interface dispatch cells: the class library's <c>ResolveDispatch</c> callback, reached from
    /// <c>RhpCidResolve_Worker</c> on a dispatch-cell cache miss.
    /// </summary>
    /// <remarks>
    /// Replaces Test.CoreLib's stub (see third_party/dotnet-runtime/README.md). Follows the full CoreLib's
    /// static-cell path (nativeaot/System.Private.CoreLib/src/Internal/Runtime/Dispatch.cs, v11.0.0): the cell's
    /// index in the module's InterfaceDispatchCellRegion selects a NativeFormat entry in
    /// InterfaceDispatchCellInfoRegion holding (interface type index, slot); the type index resolves through the
    /// module's NativeReferences blob. Generic virtual method cells need the type loader and are not supported yet.
    /// </remarks>
    internal static unsafe class Dispatch
    {
        private const int ReadonlyBlobRegionStart = 300;
        private const int NativeReferencesBlob = 31;

        [RuntimeImport("osnet_runtime_module_count"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern int ModuleCount();

        [RuntimeImport("osnet_runtime_type_manager"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern IntPtr TypeManagerAt(int index);

        [RuntimeExport("ResolveDispatch")]
        internal static IntPtr ResolveDispatch(object pObject, DispatchCell* pCell)
        {
            int count = ModuleCount();
            for (int i = 0; i < count; i++)
            {
                var typeManager = new TypeManagerHandle(TypeManagerAt(i));
                var region = (DispatchCell*)RuntimeImports.RhGetModuleSection(typeManager, ReadyToRunSectionType.InterfaceDispatchCellRegion, out int length);
                if ((byte*)pCell >= (byte*)region && (byte*)pCell < (byte*)region + length)
                    return ResolveStaticInterfaceDispatch(typeManager, pObject, (uint)(pCell - region));
            }
            return IntPtr.Zero;
        }

        private static IntPtr ResolveStaticInterfaceDispatch(TypeManagerHandle typeManager, object pObject, uint cellIndex)
        {
            byte* info = (byte*)RuntimeImports.RhGetModuleSection(typeManager, ReadyToRunSectionType.InterfaceDispatchCellInfoRegion, out int length);
            var reader = new NativeReader(info, (uint)length);
            var entries = new NativeArray(new NativeParser(reader, 0));

            // Consecutive cells sharing one entry are stored once, at the first cell's index.
            NativeParser parser;
            while (!entries.TryGetAt(cellIndex, out parser))
                cellIndex--;

            uint interfaceTypeIndex = parser.GetUnsigned();
            uint slot = parser.GetUnsigned();
            var interfaceType = (MethodTable*)NativeReference(typeManager, interfaceTypeIndex);
            return CachedInterfaceDispatch.RhResolveDispatchWorker(pObject, interfaceType, (ushort)slot);
        }

        /// <summary>Entry of the module's NativeReferences blob: 32-bit relative pointers (x64 uses relative pointers).</summary>
        private static IntPtr NativeReference(TypeManagerHandle typeManager, uint index)
        {
            var table = (int*)RuntimeImports.RhGetModuleSection(typeManager, (ReadyToRunSectionType)(ReadonlyBlobRegionStart + NativeReferencesBlob), out int length);
            if (table == null || index >= (uint)length / sizeof(int))
                throw new BadImageFormatException();
            int* entry = &table[index];
            return (IntPtr)((byte*)entry + *entry);
        }
    }
}
