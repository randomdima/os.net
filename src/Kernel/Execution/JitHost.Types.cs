using System;
using Internal.IL;
using Internal.JitInterface;
using Internal.TypeSystem;
using OsNet.Kernel.Execution.Caching;
using OsNet.Kernel.Runtime.Jit;

namespace OsNet.Kernel.Execution
{
    /// <summary>Types and classes.</summary>
    internal static unsafe partial class JitHost
    {
        private static void RegisterTypeCallbacks()
        {
            Set(JitCallback.getClassAttribs, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, uint>)&GetClassAttribs);
            Set(JitCallback.asCorInfoType, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, CorInfoType>)&AsCorInfoTypeCallback);
            Set(JitCallback.getTypeForPrimitiveValueClass, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, CorInfoType>)&GetTypeForPrimitiveValueClass);
            Set(JitCallback.getRuntimeTypePointer, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, CORINFO_OBJECT_STRUCT_*>)&GetRuntimeTypePointer);
            Set(JitCallback.getBuiltinClass, (delegate*<IntPtr, IntPtr*, CorInfoClassId, CORINFO_CLASS_STRUCT_*>)&GetBuiltinClass);
            Set(JitCallback.isIntrinsicType, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, byte>)&IsIntrinsicType);
            Set(JitCallback.getTypeForPrimitiveNumericClass, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, CorInfoType>)&GetTypeForPrimitiveNumericClass);
            Set(JitCallback.getTypeDefinition, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, CORINFO_CLASS_STRUCT_*>)&GetTypeDefinition);
            Set(JitCallback.isValueClass, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, byte>)&IsValueClass);
            Set(JitCallback.getClassNameFromMetadata, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, byte**, byte*>)&GetClassNameFromMetadata);
            Set(JitCallback.printClassName, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, byte*, nuint, nuint*, nuint>)&PrintClassName);
            Set(JitCallback.initClass, (delegate*<IntPtr, IntPtr*, CORINFO_FIELD_STRUCT_*, CORINFO_METHOD_STRUCT_*, CORINFO_CONTEXT_STRUCT*, CorInfoInitClassResult>)&InitClass);
            Set(JitCallback.getTypeInstantiationArgument, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, uint, CORINFO_CLASS_STRUCT_*>)&GetTypeInstantiationArgument);
            Set(JitCallback.classMustBeLoadedBeforeCodeIsRun, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, void>)&ClassMustBeLoadedBeforeCodeIsRun);
            Set(JitCallback.canAccessClass, (delegate*<IntPtr, IntPtr*, CORINFO_RESOLVED_TOKEN*, CORINFO_METHOD_STRUCT_*, CORINFO_HELPER_DESC*, CorInfoIsAccessAllowedResult>)&CanAccessClass);
        }

        /// <summary>The open generic definition of a type (<c>typeof(List&lt;int&gt;).GetGenericTypeDefinition()</c> folding).</summary>
        private static CORINFO_CLASS_STRUCT_* GetTypeDefinition(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* type)
            => ObjectToHandle(HandleToObject(type).GetTypeDefinition());

        private static CorInfoType AsCorInfoType(TypeDesc type, CORINFO_CLASS_STRUCT_** structType)
        {
            CorInfoType result = AsCorInfoType(type, out TypeDesc typeIfNotPrimitive);
            *structType = typeIfNotPrimitive != null ? ObjectToHandle(typeIfNotPrimitive) : null;
            return result;
        }

        /// <remarks><c>TypeFlags</c> primitive categories share CorInfoType's numbering (as upstream asserts).</remarks>
        private static CorInfoType AsCorInfoType(TypeDesc type, out TypeDesc typeIfNotPrimitive)
        {
            if (type.IsEnum)
                type = type.UnderlyingType;
            if (type.IsPrimitive)
            {
                typeIfNotPrimitive = null;
                return (CorInfoType)type.Category;
            }
            if (type.IsPointer || type.IsFunctionPointer)
            {
                typeIfNotPrimitive = null;
                return CorInfoType.CORINFO_TYPE_PTR;
            }
            typeIfNotPrimitive = type;
            if (type.IsByRef)
                return CorInfoType.CORINFO_TYPE_BYREF;
            return type.IsValueType ? CorInfoType.CORINFO_TYPE_VALUECLASS : CorInfoType.CORINFO_TYPE_CLASS;
        }

        private static CorInfoType AsCorInfoTypeCallback(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* type)
            => AsCorInfoType(HandleToObject(type), out _);

        private static CorInfoType GetTypeForPrimitiveValueClass(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* handle)
        {
            TypeDesc type = HandleToObject(handle);
            return type.IsPrimitive || type.IsEnum ? AsCorInfoType(type, out _) : CorInfoType.CORINFO_TYPE_UNDEF;
        }

        /// <remarks>No frozen RuntimeType objects: <c>typeof</c> goes through the runtime-type helpers.</remarks>
        private static CORINFO_OBJECT_STRUCT_* GetRuntimeTypePointer(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* type) => null;

        private static CORINFO_CLASS_STRUCT_* GetBuiltinClass(IntPtr self, IntPtr* exception, CorInfoClassId id)
        {
            if (id == CorInfoClassId.CLASSID_RUNTIME_TYPE)
                return ObjectToHandle(Compiling.CoreLibType("System", "RuntimeType"));
            WellKnownType type = id switch
            {
                CorInfoClassId.CLASSID_SYSTEM_OBJECT => WellKnownType.Object,
                CorInfoClassId.CLASSID_TYPED_BYREF => WellKnownType.TypedReference,
                CorInfoClassId.CLASSID_TYPE_HANDLE => WellKnownType.RuntimeTypeHandle,
                CorInfoClassId.CLASSID_FIELD_HANDLE => WellKnownType.RuntimeFieldHandle,
                CorInfoClassId.CLASSID_METHOD_HANDLE => WellKnownType.RuntimeMethodHandle,
                CorInfoClassId.CLASSID_STRING => WellKnownType.String,
                _ => throw new NotSupportedException("builtin class not supported: " + id.ToString()),
            };
            return ObjectToHandle(Compiling.GetWellKnownType(type));
        }

        private static byte IsIntrinsicType(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* type)
            => HandleToObject(type).IsIntrinsic ? (byte)1 : (byte)0;

        /// <summary>The numeric primitive (for vector and hardware intrinsics), or UNDEF.</summary>
        private static CorInfoType GetTypeForPrimitiveNumericClass(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* handle)
        {
            TypeDesc type = HandleToObject(handle);
            return type.IsPrimitiveNumeric ? AsCorInfoType(type, out _) : CorInfoType.CORINFO_TYPE_UNDEF;
        }

        private static byte IsValueClass(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* type)
            => HandleToObject(type).IsValueType ? (byte)1 : (byte)0;

        private static uint GetClassAttribs(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* handle)
        {
            TypeDesc type = HandleToObject(handle);
            var metadataType = type as MetadataType;
            CorInfoFlag result = 0;
            if (type.IsArray)
                result |= CorInfoFlag.CORINFO_FLG_ARRAY;
            if (type.IsInterface)
                result |= CorInfoFlag.CORINFO_FLG_INTERFACE;
            if (type.IsArray || type.IsString)
                result |= CorInfoFlag.CORINFO_FLG_VAROBJSIZE;
            if (type.IsValueType)
            {
                result |= CorInfoFlag.CORINFO_FLG_VALUECLASS;
                if (metadataType.IsByRefLike)
                    result |= CorInfoFlag.CORINFO_FLG_BYREF_LIKE;
                if (metadataType.IsInlineArray)
                    result |= CorInfoFlag.CORINFO_FLG_INDEXABLE_FIELDS;
            }
            if (type.IsDelegate)
                result |= CorInfoFlag.CORINFO_FLG_DELEGATE;
            if (metadataType is { IsSealed: true } || type.IsValueType || type.IsArray)
                result |= CorInfoFlag.CORINFO_FLG_FINAL;
            if (type.IsIntrinsic)
                result |= CorInfoFlag.CORINFO_FLG_INTRINSIC_TYPE;
            if (metadataType != null)
            {
                if (metadataType.ContainsGCPointers)
                    result |= CorInfoFlag.CORINFO_FLG_CONTAINS_GC_PTR;
                if (metadataType.IsBeforeFieldInit)
                    result |= CorInfoFlag.CORINFO_FLG_BEFOREFIELDINIT;
                if (metadataType.IsExplicitLayout)
                    result |= CorInfoFlag.CORINFO_FLG_OVERLAPPING_FIELDS;
                if (metadataType.IsAbstract)
                    result |= CorInfoFlag.CORINFO_FLG_ABSTRACT;
            }
            return (uint)result;
        }

        private static byte* GetClassNameFromMetadata(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* handle, byte** namespaceName)
        {
            if (HandleToObject(handle) is MetadataType type)
            {
                if (namespaceName != null)
                    *namespaceName = PinUtf8(type.GetNamespace());
                return PinUtf8(type.GetName());
            }
            if (namespaceName != null)
                *namespaceName = null;
            return null;
        }

        private static nuint PrintClassName(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* type, byte* buffer, nuint bufferSize, nuint* requiredSize)
            => PrintString(HandleToObject(type).ToString(), buffer, bufferSize, requiredSize);

        private static CORINFO_CLASS_STRUCT_* GetTypeInstantiationArgument(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* handle, uint index)
        {
            Instantiation instantiation = HandleToObject(handle).Instantiation;
            return index < (uint)instantiation.Length ? ObjectToHandle(instantiation[(int)index]) : null;
        }

        /// <remarks>Types are built when code first needs them, so there is nothing to load ahead of time.</remarks>
        private static void ClassMustBeLoadedBeforeCodeIsRun(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* type) { }

        /// <remarks>Apps are trusted (OS-Plan.md D5): no access checks.</remarks>
        private static CorInfoIsAccessAllowedResult CanAccessClass(IntPtr self, IntPtr* exception, CORINFO_RESOLVED_TOKEN* token, CORINFO_METHOD_STRUCT_* caller, CORINFO_HELPER_DESC* helper)
            => CorInfoIsAccessAllowedResult.CORINFO_ACCESS_ALLOWED;

        /// <summary>
        /// Whether code must make sure a class constructor ran before it proceeds. At method entry (no field)
        /// only precise-init types need it, and only for static methods and constructors; a field access of a type
        /// with a class constructor needs it. A type's own class constructor never waits for itself.
        /// </summary>
        /// <remarks>
        /// Whether the constructor already ran is not asked: the code may be cached and run in another boot. Only
        /// <see cref="UseRunTimeState"/> asks, for code that is not cached.
        /// </remarks>
        private static CorInfoInitClassResult InitClass(IntPtr self, IntPtr* exception, CORINFO_FIELD_STRUCT_* field, CORINFO_METHOD_STRUCT_* method, CORINFO_CONTEXT_STRUCT* context)
        {
            MethodDesc accessor = method != null ? HandleToObject(method) : s_methodBeingCompiled;
            TypeDesc type = field != null ? HandleToObject(field).OwningType
                : EntityFromContext(context) is MethodDesc contextMethod ? contextMethod.OwningType
                : (TypeDesc)EntityFromContext(context);
            if (!type.HasStaticConstructor)
                return CorInfoInitClassResult.CORINFO_INITCLASS_INITIALIZED;
            if (accessor != null && accessor.IsStaticConstructor && accessor.OwningType == type)
                return CorInfoInitClassResult.CORINFO_INITCLASS_INITIALIZED;
            if (field == null)
            {
                bool precise = type is MetadataType { IsBeforeFieldInit: false };
                bool triggers = accessor == null || accessor.Signature.IsStatic || accessor.IsConstructor;
                if (!precise || !triggers)
                    return CorInfoInitClassResult.CORINFO_INITCLASS_INITIALIZED;
            }
            if (UseRunTimeState && Statics.HasCompleted(type))
                return CorInfoInitClassResult.CORINFO_INITCLASS_INITIALIZED;
            return CorInfoInitClassResult.CORINFO_INITCLASS_USE_HELPER;
        }
    }
}
