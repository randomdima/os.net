#pragma warning disable CS0169, CS0649 // value fields exist for the runtime's type layout, not for C# access

using System.Runtime.InteropServices;

namespace System
{
    public struct Void { }

    public struct Boolean { private bool _value; }

    [StructLayout(LayoutKind.Sequential)]
    public struct Char { private char _value; }

    [StructLayout(LayoutKind.Sequential)]
    public struct SByte { private sbyte _value; }

    [StructLayout(LayoutKind.Sequential)]
    public struct Byte { private byte _value; }

    [StructLayout(LayoutKind.Sequential)]
    public struct Int16 { private short _value; }

    [StructLayout(LayoutKind.Sequential)]
    public struct UInt16 { private ushort _value; }

    [StructLayout(LayoutKind.Sequential)]
    public struct Int32 { private int _value; }

    [StructLayout(LayoutKind.Sequential)]
    public struct UInt32 { private uint _value; }

    [StructLayout(LayoutKind.Sequential)]
    public struct Int64 { private long _value; }

    [StructLayout(LayoutKind.Sequential)]
    public struct UInt64 { private ulong _value; }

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
