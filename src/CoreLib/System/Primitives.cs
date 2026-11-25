#pragma warning disable CS0169, CS0649 // value fields exist for the runtime's type layout, not for C# access

using System.Runtime.InteropServices;

namespace System
{
    public struct Void { }

    public struct Boolean { private bool _value; }

    [StructLayout(LayoutKind.Sequential)]
    public struct Char { private char _value; }

    [StructLayout(LayoutKind.Sequential)]
    public struct SByte
    {
        private sbyte _value;
        public const sbyte MaxValue = 0x7F;
        public const sbyte MinValue = unchecked((sbyte)0x80);
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Byte
    {
        private byte _value;
        public const byte MaxValue = 0xFF;
        public const byte MinValue = 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Int16
    {
        private short _value;
        public const short MaxValue = 0x7FFF;
        public const short MinValue = unchecked((short)0x8000);
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct UInt16
    {
        private ushort _value;
        public const ushort MaxValue = 0xFFFF;
        public const ushort MinValue = 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Int32
    {
        private int _value;
        public const int MaxValue = 0x7FFFFFFF;
        public const int MinValue = unchecked((int)0x80000000);
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct UInt32
    {
        private uint _value;
        public const uint MaxValue = 0xFFFFFFFF;
        public const uint MinValue = 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Int64
    {
        private long _value;
        public const long MaxValue = 0x7FFFFFFFFFFFFFFF;
        public const long MinValue = unchecked((long)0x8000000000000000);
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct UInt64
    {
        private ulong _value;
        public const ulong MaxValue = 0xFFFFFFFFFFFFFFFF;
        public const ulong MinValue = 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Single { private float _value; }

    [StructLayout(LayoutKind.Sequential)]
    public struct Double { private double _value; }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct IntPtr { private void* _value; }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct UIntPtr { private void* _value; }

    public struct Nullable<T> where T : struct
    {
        private readonly bool _hasValue;
        private T _value;
    }

    public struct RuntimeTypeHandle { private IntPtr _value; }
    public struct RuntimeMethodHandle { private IntPtr _value; }
    public struct RuntimeFieldHandle { private IntPtr _value; }
}
