using System.Runtime.CompilerServices;
using Internal.Runtime;
using Internal.Runtime.CompilerHelpers;

namespace System.Runtime
{
    /// <summary>Boxing helpers ILC binds by name. Allocation itself is the kernel runtime's (<see cref="RuntimeImports"/>).</summary>
    internal static unsafe class RuntimeExports
    {
        public static object RhBox(MethodTable* type, ref byte data)
        {
            if (type->IsNullable)
                ThrowHelpers.ThrowPlatformNotSupportedException();   // Nullable<T> boxing needs the underlying type lookup (M2 type system work)

            object box = RuntimeImports.RhpNewFast(type);
            fixed (byte* source = &data)
            {
                byte* destination = (byte*)RuntimeHelpers.GetRawData(box);
                uint size = type->ValueTypeSize;
                for (uint i = 0; i < size; i++)
                    destination[i] = source[i];
            }
            return box;
        }

        public static ref byte RhUnbox2(MethodTable* expectedType, object obj)
        {
            if (obj == null)
                ThrowHelpers.ThrowNullReferenceException();
            if (obj.GetMethodTable() != expectedType)
                ThrowHelpers.ThrowTypeLoadException();   // InvalidCastException once exceptions exist
            return ref *(byte*)RuntimeHelpers.GetRawData(obj);
        }

        public static void RhUnboxNullable(ref byte data, MethodTable* type, object obj) =>
            ThrowHelpers.ThrowPlatformNotSupportedException();

        public static void RhUnboxTypeTest(MethodTable* type, MethodTable* boxType)
        {
            if (type != boxType)
                ThrowHelpers.ThrowTypeLoadException();
        }
    }

    /// <summary>Entry points the kernel runtime (<c>OsNet.Kernel.Runtime</c>) exports to the corelib.</summary>
    internal static unsafe class RuntimeImports
    {
        [RuntimeImport("RhpNewFast"), MethodImpl(MethodImplOptions.InternalCall)]
        internal static extern object RhpNewFast(MethodTable* type);
    }
}
