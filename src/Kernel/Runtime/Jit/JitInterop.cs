using System.Runtime.InteropServices;

namespace OsNet.Kernel.Runtime.Jit
{
    // Mirrors of the JIT-EE interface structures (dotnet/runtime src/coreclr/inc/corinfo.h, corjit.h; pinned version).
    // Offsets and sizes are checked by tools/jit-layout/probe.sh, which prints the C++ layout.

    [StructLayout(LayoutKind.Explicit, Size = 32)]
    internal unsafe struct CorInfoSigInst
    {
        [FieldOffset(0)] public uint ClassInstCount;
        [FieldOffset(8)] public void** ClassInst;
        [FieldOffset(16)] public uint MethodInstCount;
        [FieldOffset(24)] public void** MethodInst;
    }

    [StructLayout(LayoutKind.Explicit, Size = 112)]
    internal unsafe struct CorInfoSigInfo
    {
        [FieldOffset(0)] public int CallConv;
        [FieldOffset(8)] public void* ReturnTypeClass;
        [FieldOffset(16)] public void* ReturnTypeSigClass;
        /// <summary>Bitfields: retType (bits 0-7), flags (8-15), numArgs (16-31).</summary>
        [FieldOffset(24)] public uint PackedTypeFlagsCount;
        [FieldOffset(32)] public CorInfoSigInst SigInst;
        [FieldOffset(64)] public void* Args;
        [FieldOffset(72)] public byte* Signature;
        [FieldOffset(80)] public uint SignatureLength;
        [FieldOffset(88)] public void* MethodSignature;
        [FieldOffset(96)] public void* Scope;
        [FieldOffset(104)] public uint Token;

        public CorInfoType ReturnType
        {
            get => (CorInfoType)(PackedTypeFlagsCount & 0xFF);
            set => PackedTypeFlagsCount = (PackedTypeFlagsCount & ~0xFFu) | (uint)value;
        }

        public ushort ArgumentCount
        {
            get => (ushort)(PackedTypeFlagsCount >> 16);
            set => PackedTypeFlagsCount = (PackedTypeFlagsCount & 0xFFFFu) | ((uint)value << 16);
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 272)]
    internal unsafe struct CorInfoMethodInfo
    {
        [FieldOffset(0)] public void* Method;
        [FieldOffset(8)] public void* Scope;
        [FieldOffset(16)] public byte* ILCode;
        [FieldOffset(24)] public uint ILCodeSize;
        [FieldOffset(28)] public uint MaxStack;
        [FieldOffset(32)] public uint EHCount;
        [FieldOffset(36)] public int Options;
        [FieldOffset(40)] public int RegionKind;
        [FieldOffset(48)] public CorInfoSigInfo Args;
        [FieldOffset(160)] public CorInfoSigInfo Locals;
    }

    [StructLayout(LayoutKind.Explicit, Size = 80)]
    internal struct CorInfoEEInfo
    {
        // InlinedCallFrameInfo (36 bytes) at 0, offsetOfThreadFrame at 36, ...
        [FieldOffset(52)] public uint SizeOfReversePInvokeFrame;
        [FieldOffset(56)] public ulong OsPageSize;
        [FieldOffset(64)] public ulong MaxUncheckedOffsetForNullObject;
        [FieldOffset(72)] public int TargetAbi;
        [FieldOffset(76)] public int OsType;
    }

    [StructLayout(LayoutKind.Explicit, Size = 32)]
    internal unsafe struct AllocMemChunk
    {
        [FieldOffset(0)] public uint Alignment;
        [FieldOffset(4)] public uint Size;
        [FieldOffset(8)] public int Flags;
        [FieldOffset(16)] public byte* Block;
        [FieldOffset(24)] public byte* BlockRW;
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    internal unsafe struct AllocMemArgs
    {
        [FieldOffset(0)] public AllocMemChunk* Chunks;
        [FieldOffset(8)] public uint ChunkCount;
        [FieldOffset(12)] public uint ExceptionCount;
    }

    /// <summary>CorInfoType (corinfo.h).</summary>
    internal enum CorInfoType : byte
    {
        Undefined = 0,
        Void = 1,
        Bool = 2,
        Char = 3,
        Byte = 4,
        UByte = 5,
        Short = 6,
        UShort = 7,
        Int = 8,
        UInt = 9,
        Long = 10,
        ULong = 11,
        NativeInt = 12,
        NativeUInt = 13,
        Float = 14,
        Double = 15,
    }

    internal static class JitConstants
    {
        public const int CallConvDefault = 0;
        public const uint MethodFlagStatic = 8;
        public const int NativeAotAbi = 768;
        public const int TargetOsUnix = 1;
        /// <summary>CORINFO_ARCH_X64 (corinfo.h enum CORINFO_ARCH, not the PE machine type).</summary>
        public const uint ArchitectureX64 = 1;
        public const int Ok = 0;
        public const int AllocHotCode = 1;
        public const int RelocDirect = 1;
        public const int RelocRelative32 = 2;
        public const uint JitFlagsSize = 24;
    }
}
