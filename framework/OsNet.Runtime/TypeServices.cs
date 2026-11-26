using System;
using System.Runtime.InteropServices;

namespace OsNet.Runtime
{
    /// <summary>
    /// Types made at run time (<c>MakeArrayType</c>, <c>MakeGenericType</c>, pointers, byrefs), built by the engine so
    /// that reflection and JIT-compiled code share one MethodTable per type. The engine compiles NativeAOT's type
    /// loader entry points (<c>TypeLoaderEnvironment.TryGet...Type...</c>) as calls to these.
    /// </summary>
    public static unsafe class TypeServices
    {
        private const int KindSzArray = 1;
        private const int KindMdArray = 2;
        private const int KindPointer = 3;
        private const int KindByRef = 4;

        [DllImport("osnet", EntryPoint = "OsNetApps_MakeType")]
        private static extern IntPtr MakeType(IntPtr component, int kind, int rank);

        [DllImport("osnet", EntryPoint = "OsNetApps_MakeGenericType")]
        private static extern IntPtr MakeGenericType(IntPtr definition, IntPtr* arguments, int count);

        [DllImport("osnet", EntryPoint = "OsNetApps_TypeForMetadata")]
        private static extern IntPtr TypeForMetadata(int handle);

        /// <summary>The type with this reflection metadata handle, built if no code has needed it yet.</summary>
        public static bool TryGetNamedTypeForMetadata(int handle, out RuntimeTypeHandle type)
            => Result(TypeForMetadata(handle), out type);

        public static bool TryGetArrayTypeForElementType(RuntimeTypeHandle elementType, bool isMdArray, int rank, out RuntimeTypeHandle arrayType)
            => Result(MakeType(elementType.Value, isMdArray ? KindMdArray : KindSzArray, rank), out arrayType);

        public static bool TryGetPointerTypeForTargetType(RuntimeTypeHandle targetType, out RuntimeTypeHandle pointerType)
            => Result(MakeType(targetType.Value, KindPointer, 0), out pointerType);

        public static bool TryGetByRefTypeForTargetType(RuntimeTypeHandle targetType, out RuntimeTypeHandle byRefType)
            => Result(MakeType(targetType.Value, KindByRef, 0), out byRefType);

        public static bool TryGetConstructedGenericTypeForComponents(RuntimeTypeHandle definition, RuntimeTypeHandle[] arguments, out RuntimeTypeHandle type)
        {
            IntPtr* handles = stackalloc IntPtr[arguments.Length];
            for (int i = 0; i < arguments.Length; i++)
                handles[i] = arguments[i].Value;
            return Result(MakeGenericType(definition.Value, handles, arguments.Length), out type);
        }

        private static bool Result(IntPtr methodTable, out RuntimeTypeHandle type)
        {
            type = methodTable == IntPtr.Zero ? default : RuntimeTypeHandle.FromIntPtr(methodTable);
            return methodTable != IntPtr.Zero;
        }
    }
}
