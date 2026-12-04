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
        private static extern IntPtr TypeForMetadata(int handle, int preferredContext);

        /// <summary>
        /// The type with this reflection metadata handle, built if no code has needed it yet; of several loaded copies of its
        /// assembly, the flow's contextual reflection context's (<see cref="LoadContexts"/>).
        /// </summary>
        public static bool TryGetNamedTypeForMetadata(int handle, out RuntimeTypeHandle type)
            => Result(TypeForMetadata(handle, LoadContexts.ContextualId), out type);

        /// <summary>
        /// Lists the resource modules of assemblies loaded or unloaded since in NativeAOT's module list; its
        /// <c>ModuleList.EnumerateModules()</c> calls this first.
        /// </summary>
        [DllImport("osnet", EntryPoint = "OsNetApps_CollectibleTypeObject")]
        private static extern IntPtr CollectibleTypeObjectOf(IntPtr methodTable);

        /// <summary>
        /// The <c>Type</c> of a collectible context's MethodTable, on the GC heap (the engine's; CoreLib's
        /// <c>Type.GetTypeFromMethodTableSlow</c> asks first); null for any other, which CoreLib makes on its frozen heap.
        /// </summary>
        public static object CollectibleTypeObject(IntPtr methodTable)
        {
            IntPtr made = CollectibleTypeObjectOf(methodTable);
            return made == IntPtr.Zero ? null : System.Runtime.CompilerServices.Unsafe.As<IntPtr, object>(ref made);
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, object> s_typeInfos = new System.Runtime.CompilerServices.ConditionalWeakTable<object, object>();

        /// <summary>
        /// What CoreLib's <c>RuntimeType(RuntimeTypeInfo)</c> calls (the engine's IL): the Type keeps its type info alive for
        /// as long as it lives, without the strong handle that kept every such info, and the app types it names, for good.
        /// </summary>
        public static void KeepTypeInfo(object type, object typeInfo) => s_typeInfos.AddOrUpdate(type, typeInfo);

        [DllImport("osnet", EntryPoint = "OsNetApps_TypeContext")]
        private static extern int TypeContext(IntPtr methodTable);

        /// <summary><c>Type.IsCollectible</c>: whether the MethodTable is an app's or a context's an app made, which unload (null: not).</summary>
        public static bool IsCollectible(IntPtr methodTable) => methodTable != IntPtr.Zero && TypeContext(methodTable) != 0;

        [DllImport("osnet", EntryPoint = "OsNetApps_SyncModules")]
        public static extern void SyncModules();

        [DllImport("osnet", EntryPoint = "OsNetApps_MetadataForType")]
        private static extern int MetadataForType(IntPtr type);

        [DllImport("osnet", EntryPoint = "OsNetApps_DefaultConstructor")]
        private static extern IntPtr DefaultConstructorOf(IntPtr type);

        [DllImport("osnet", EntryPoint = "OsNetApps_MethodForAddress")]
        private static extern int MethodForAddress(IntPtr address, int typeDefinition, IntPtr* declaringType, int* methodHandle, IntPtr* instantiation, int capacity);

        /// <summary>
        /// The method a delegate's function pointer (an <c>ldftn</c> result) or a code start address belongs to: its
        /// declaring type, metadata handle and method instantiation (null if not generic).
        /// </summary>
        public static bool TryGetMethodForAddress(IntPtr address, ref RuntimeTypeHandle declaringType, out int methodHandle, out RuntimeTypeHandle[] instantiation)
        {
            const int StackArguments = 8;
            IntPtr type = 0;
            int handle = 0;
            IntPtr* arguments = stackalloc IntPtr[StackArguments];
            int count = MethodForAddress(address, 0, &type, &handle, arguments, StackArguments);
            methodHandle = handle;
            instantiation = null;
            if (count < 0)
                return false;
            if (count > StackArguments)
            {
                var all = new IntPtr[count];
                fixed (IntPtr* allArguments = all)
                    MethodForAddress(address, 0, &type, &handle, allArguments, count);
                instantiation = new RuntimeTypeHandle[count];
                for (int i = 0; i < count; i++)
                    instantiation[i] = RuntimeTypeHandle.FromIntPtr(all[i]);
            }
            else if (count != 0)
            {
                instantiation = new RuntimeTypeHandle[count];
                for (int i = 0; i < count; i++)
                    instantiation[i] = RuntimeTypeHandle.FromIntPtr(arguments[i]);
            }
            declaringType = RuntimeTypeHandle.FromIntPtr(type);
            return true;
        }

        /// <summary>The method whose compiled code starts at <paramref name="address"/>: its declaring type (a generic one's definition) and metadata handle.</summary>
        public static bool TryGetMethodForStartAddress(IntPtr address, ref RuntimeTypeHandle declaringType, out int methodHandle)
        {
            IntPtr type = 0;
            int handle = 0;
            int count = MethodForAddress(address, 1, &type, &handle, null, 0);
            methodHandle = handle;
            if (count < 0)
                return false;
            declaringType = RuntimeTypeHandle.FromIntPtr(type);
            return true;
        }

        [DllImport("osnet", EntryPoint = "OsNetApps_MethodInvoke")]
        private static extern int MethodInvoke(IntPtr declaringType, int methodHandle, IntPtr* instantiation, int count, IntPtr* entryPoint, uint* invokeThunk, int* flags);

        /// <summary>
        /// How reflection invokes a method: its entry point, its dynamic-invoke thunk (an index into the fixups
        /// table) and its InvokeTableFlags. A generic method instantiation is compiled on first call.
        /// </summary>
        public static bool TryGetMethodInvoke(RuntimeTypeHandle declaringType, int methodHandle, RuntimeTypeHandle[] instantiation,
            out IntPtr entryPoint, out uint invokeThunk, out int flags)
        {
            int count = instantiation == null ? 0 : instantiation.Length;
            IntPtr* handles = stackalloc IntPtr[count];
            for (int i = 0; i < count; i++)
                handles[i] = instantiation[i].Value;
            IntPtr entry = 0;
            uint thunk = 0;
            int invokeFlags = 0;
            bool found = MethodInvoke(declaringType.Value, methodHandle, handles, count, &entry, &thunk, &invokeFlags) != 0;
            entryPoint = entry;
            invokeThunk = thunk;
            flags = invokeFlags;
            return found;
        }

        [DllImport("osnet", EntryPoint = "OsNetApps_FieldAccess")]
        private static extern int FieldAccess(IntPtr declaringType, int fieldHandle, IntPtr* cookie, int* flags, int* offset);

        [DllImport("osnet", EntryPoint = "OsNetApps_StaticsView")]
        private static extern IntPtr StaticsView(IntPtr type, int kind);

        /// <summary>How reflection reaches a field: its FieldTableFlags, offset and, for statics, the address to start from.</summary>
        public static bool TryGetFieldAccess(RuntimeTypeHandle declaringType, int fieldHandle, out IntPtr cookie, out int flags, out int offset)
        {
            IntPtr address = 0;
            int fieldFlags = 0;
            int fieldOffset = 0;
            bool found = FieldAccess(declaringType.Value, fieldHandle, &address, &fieldFlags, &fieldOffset) != 0;
            cookie = address;
            flags = fieldFlags;
            offset = fieldOffset;
            return found;
        }

        /// <summary>The type's StaticClassConstructionContext, zero without a class constructor.</summary>
        public static IntPtr StaticClassConstructionContext(RuntimeTypeHandle type) => StaticsView(type.Value, 0);

        public static IntPtr NonGCStaticBase(RuntimeTypeHandle type) => StaticsView(type.Value, 1);

        /// <summary>The address of the slot that holds the type's GC statics object.</summary>
        public static IntPtr GCStaticSlot(RuntimeTypeHandle type) => StaticsView(type.Value, 2);

        /// <summary>The reflection metadata handle of a type definition, or 0.</summary>
        public static int MetadataHandleForType(RuntimeTypeHandle type) => MetadataForType(type.Value);

        /// <summary>The code Activator calls to construct <paramref name="type"/>, or zero if it has no default constructor.</summary>
        public static IntPtr DefaultConstructor(RuntimeTypeHandle type) => DefaultConstructorOf(type.Value);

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

        /// <summary>Instantiations share code only when identical: every instantiation is compiled on its own.</summary>
        public static bool CanInstantiationsShareCode(RuntimeTypeHandle[] first, RuntimeTypeHandle[] second)
        {
            if (first.Length != second.Length)
                return false;
            for (int i = 0; i < first.Length; i++)
            {
                if (!first[i].Equals(second[i]))
                    return false;
            }
            return true;
        }

        private static bool Result(IntPtr methodTable, out RuntimeTypeHandle type)
        {
            type = methodTable == IntPtr.Zero ? default : RuntimeTypeHandle.FromIntPtr(methodTable);
            return methodTable != IntPtr.Zero;
        }
    }
}
