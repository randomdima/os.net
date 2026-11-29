using System.Runtime.InteropServices;

namespace OsNet.Kernel.Runtime
{
    /// <summary>
    /// The kernel's view of the fixed part of an ILC-emitted type descriptor (the vtable follows it). CoreLib's
    /// own definition is internal to it.
    /// </summary>
    /// <remarks>
    /// Layout and flag values mirror dotnet/runtime <c>src/coreclr/nativeaot/Common/src/Internal/Runtime/MethodTable.cs</c>
    /// and <c>src/coreclr/tools/Common/Internal/Runtime/MethodTable.Constants.cs</c> (v11.0.0), which ILC writes.
    /// They change only with the pinned ILC version.
    /// </remarks>
    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct MethodTable
    {
        private const uint HasComponentSizeFlag = 0x8000_0000;
        private const uint HasFinalizerFlag = 0x0010_0000;
        private const uint IsDynamicTypeFlag = 0x0008_0000;
        private const uint HasPointersFlag = 0x0100_0000;
        private const uint KindMask = 0x0003_0000;
        private const uint ParameterizedKind = 0x0002_0000;
        private const uint ElementTypeMask = 0x7C00_0000;
        private const int ElementTypeShift = 26;
        private const uint ValueTypeFieldPaddingMask = 0x00E0;
        private const int ValueTypeFieldPaddingShift = 5;

        /// <summary>Element types at or above this are reference types or special kinds; below are value types.</summary>
        private const uint FirstNonValueElementType = 0x10;   // EETypeElementType.Nullable is 0x0F; Class is 0x10
        private const uint NullableElementType = 0x0F;

        /// <summary>Bytes before the MethodTable pointer in every object: the object header (sync block word).</summary>
        public const int ObjectHeaderSize = 8;

        private uint _flags;
        private uint _baseSize;
        private MethodTable* _relatedType;
        private ushort _vtableSlotCount;
        private ushort _interfaceCount;
        private uint _hashCode;

        /// <summary>Size in bytes of an instance (including the header and MethodTable pointer) before any components.</summary>
        public uint BaseSize => _baseSize;

        public bool HasComponentSize => (_flags & HasComponentSizeFlag) != 0;

        /// <summary>Bytes per array element or string char; 0 for fixed-size types.</summary>
        public ushort ComponentSize => HasComponentSize ? (ushort)_flags : (ushort)0;

        public bool HasFinalizer => (_flags & HasFinalizerFlag) != 0;

        /// <summary>Built at run time (app types), not emitted by ILC.</summary>
        public bool IsDynamicType => (_flags & IsDynamicTypeFlag) != 0;
        public bool ContainsGCPointers => (_flags & HasPointersFlag) != 0;
        public uint ElementType => (_flags & ElementTypeMask) >> ElementTypeShift;
        public bool IsValueType => ElementType < FirstNonValueElementType;
        public bool IsNullable => ElementType == NullableElementType;
        public bool IsParameterizedType => (_flags & KindMask) == ParameterizedKind;

        /// <summary>Base type for classes; element type for arrays and pointers.</summary>
        public MethodTable* RelatedType => _relatedType;

        /// <summary>Size of the boxed payload of a value type (excludes header, MethodTable pointer and padding).</summary>
        public uint ValueTypeSize =>
            _baseSize - (uint)(ObjectHeaderSize + sizeof(nint)) - ((_flags & ValueTypeFieldPaddingMask) >> ValueTypeFieldPaddingShift);

        public ushort VtableSlotCount => _vtableSlotCount;
        public ushort InterfaceCount => _interfaceCount;
    }
}
