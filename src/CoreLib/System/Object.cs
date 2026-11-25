#pragma warning disable CS0169, CS0649 // fields exist for the runtime's object layout

using System.Runtime.InteropServices;

namespace System
{
    public unsafe class Object
    {
        /// <remarks>First field of every object: the NativeAOT MethodTable pointer.</remarks>
        private void* _methodTable;

        public Object() { }

        internal Internal.Runtime.MethodTable* GetMethodTable() => (Internal.Runtime.MethodTable*)_methodTable;

        /// <remarks>The heap never moves objects (non-moving mark-sweep), so the address may outlive `fixed`.</remarks>
        internal void* GetRawDataPointer()
        {
            fixed (void** methodTableSlot = &_methodTable)
                return methodTableSlot + 1;
        }

        public virtual bool Equals(object obj) => this == obj;
        public virtual int GetHashCode() => 0;
        public virtual string ToString() => null;
    }

    public abstract class ValueType { }

    public abstract class Enum : ValueType { }

    /// <summary>Immutable UTF-16 string; layout (length then inline chars) is fixed by ILC's frozen-string emission.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public sealed unsafe class String
    {
        private int _stringLength;
        private char _firstChar;

        public int Length => _stringLength;

        [Runtime.CompilerServices.IndexerName("Chars")]
        public char this[int index]
        {
            get
            {
                if ((uint)index >= (uint)_stringLength)
                    Internal.Runtime.CompilerHelpers.ThrowHelpers.ThrowIndexOutOfRangeException();
                fixed (char* p = &_firstChar)
                    return p[index];
            }
        }

        /// <summary>Enables <c>fixed (char* p = str)</c>.</summary>
        public ref readonly char GetPinnableReference() => ref _firstChar;
    }

    public abstract class Array
    {
        private int _numComponents;

        public int Length => _numComponents;
    }

    /// <remarks>Required by ILC: generic interfaces on T[] are implemented through this type.</remarks>
    internal class Array<T> : Array { }

    public abstract class Delegate
    {
        private object _firstParameter;
        private object _helperObject;
        private nint _extraFunctionPointerOrData;
        private nint _functionPointer;
    }

    public abstract class MulticastDelegate : Delegate { }

    public abstract class Type
    {
        public abstract RuntimeTypeHandle TypeHandle { get; }
    }

    /// <remarks>RyuJIT asks for this class (CLASSID_RUNTIME_TYPE) while optimising type checks; no instances exist yet.</remarks>
    internal sealed class RuntimeType : Type
    {
        private RuntimeTypeHandle _handle;
        public override RuntimeTypeHandle TypeHandle => _handle;
    }

    public class Exception { }
}
