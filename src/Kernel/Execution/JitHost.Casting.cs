using System;
using ILCompiler;
using Internal.JitInterface;
using Internal.TypeSystem;
using OsNet.Kernel.Runtime.Jit;

namespace OsNet.Kernel.Execution
{
    /// <summary>Type relationships, casting and boxing.</summary>
    internal static unsafe partial class JitHost
    {
        private static void RegisterCastingCallbacks()
        {
            Set(JitCallback.isMoreSpecificType, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, CORINFO_CLASS_STRUCT_*, byte>)&IsMoreSpecificType);
            Set(JitCallback.compareTypesForCast, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, CORINFO_CLASS_STRUCT_*, TypeCompareState>)&CompareTypesForCast);
            Set(JitCallback.compareTypesForEquality, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, CORINFO_CLASS_STRUCT_*, TypeCompareState>)&CompareTypesForEquality);
            Set(JitCallback.isExactType, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, byte>)&IsExactType);
            Set(JitCallback.isEnum, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, CORINFO_CLASS_STRUCT_**, TypeCompareState>)&IsEnum);
            Set(JitCallback.isNullableType, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, TypeCompareState>)&IsNullableType);
            Set(JitCallback.getTypeForBox, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, CORINFO_CLASS_STRUCT_*>)&GetTypeForBox);
            Set(JitCallback.getBoxHelper, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, CorInfoHelpFunc>)&GetBoxHelper);
            Set(JitCallback.getUnBoxHelper, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, CorInfoHelpFunc>)&GetUnBoxHelper);
            Set(JitCallback.getDefaultComparerClass, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, CORINFO_CLASS_STRUCT_*>)&GetDefaultComparerClass);
            Set(JitCallback.getDefaultEqualityComparerClass, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, CORINFO_CLASS_STRUCT_*>)&GetDefaultEqualityComparerClass);
            Set(JitCallback.getCastingHelper, (delegate*<IntPtr, IntPtr*, CORINFO_RESOLVED_TOKEN*, byte, CorInfoHelpFunc>)&GetCastingHelper);
        }

        private static byte IsMoreSpecificType(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* first, CORINFO_CLASS_STRUCT_* second)
        {
            TypeDesc type1 = HandleToObject(first);
            TypeDesc type2 = HandleToObject(second);
            if (type1.HasSameTypeDefinition(type2))
                return type1.IsCanonicalSubtype(CanonicalFormKind.Any) && !type2.IsCanonicalSubtype(CanonicalFormKind.Any) ? (byte)1 : (byte)0;
            return TypeExtensions.MergeTypesToCommonParent(type1, type2) == type1 ? (byte)1 : (byte)0;
        }

        private static TypeCompareState CompareTypesForCast(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* from, CORINFO_CLASS_STRUCT_* to)
        {
            TypeDesc fromType = HandleToObject(from);
            TypeDesc toType = HandleToObject(to);
            if (fromType.IsIDynamicInterfaceCastable || toType.IsNullable
                || fromType.IsCanonicalSubtype(CanonicalFormKind.Any) || toType.IsCanonicalSubtype(CanonicalFormKind.Any))
                return TypeCompareState.May;
            return fromType.CanCastTo(toType) ? TypeCompareState.Must : TypeCompareState.MustNot;
        }

        private static TypeCompareState CompareTypesForEquality(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* first, CORINFO_CLASS_STRUCT_* second)
            => TypeExtensions.CompareTypesForEquality(HandleToObject(first), HandleToObject(second)) switch
            {
                true => TypeCompareState.Must,
                false => TypeCompareState.MustNot,
                _ => TypeCompareState.May,
            };

        /// <summary>Whether every object whose static type is this type has exactly this type (upstream isExactType).</summary>
        private static byte IsExactType(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* handle)
        {
            TypeDesc type = HandleToObject(handle);
            while (type.IsArray)
            {
                var array = (ArrayType)type;
                if (array.IsMdArray && array.Rank == 1)
                    return 0;
                type = array.ElementType;
                if (type.IsPrimitive || type.IsEnum)
                    return 0;
            }
            if (!type.IsDefType || type.HasVariance)
                return 0;
            if (type.IsIntrinsic && type is MetadataType intrinsic
                && intrinsic.Namespace.StringEquals("System")
                && (intrinsic.Name.StringEquals("SZArrayHelper") || intrinsic.Name.StringEquals("Array`1")))
                return 0;
            return type.IsValueType || type is MetadataType { IsSealed: true } ? (byte)1 : (byte)0;
        }

        private static TypeCompareState IsNullableType(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* cls)
            => HandleToObject(cls).IsNullable ? TypeCompareState.Must : TypeCompareState.MustNot;

        private static TypeCompareState IsEnum(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* handle, CORINFO_CLASS_STRUCT_** underlyingType)
        {
            TypeDesc type = HandleToObject(handle);
            if (underlyingType != null)
                *underlyingType = type.IsEnum ? ObjectToHandle(type.UnderlyingType) : null;
            return type.IsEnum ? TypeCompareState.Must : TypeCompareState.MustNot;
        }

        private static CORINFO_CLASS_STRUCT_* GetTypeForBox(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* handle)
        {
            TypeDesc type = HandleToObject(handle);
            return ObjectToHandle(type.IsNullable ? type.Instantiation[0] : type);
        }

        private static CorInfoHelpFunc GetBoxHelper(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* type)
            => HandleToObject(type).IsNullable ? CorInfoHelpFunc.CORINFO_HELP_BOX_NULLABLE : CorInfoHelpFunc.CORINFO_HELP_BOX;

        private static CorInfoHelpFunc GetUnBoxHelper(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* type)
            => HandleToObject(type).IsNullable ? CorInfoHelpFunc.CORINFO_HELP_UNBOX_NULLABLE : CorInfoHelpFunc.CORINFO_HELP_UNBOX;

        /// <summary>The exact class <c>Comparer&lt;T&gt;.Default</c> returns (upstream getDefaultComparerClass).</summary>
        /// <remarks>
        /// The answer is the type ILC's IL for <c>Comparer&lt;T&gt;.Create</c> instantiates (the IL provider's), decided by
        /// T's metadata alone, so it holds in every boot. Null for a canonical T.
        /// </remarks>
        private static CORINFO_CLASS_STRUCT_* GetDefaultComparerClass(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* elementType)
            => DefaultComparer(HandleToObject(elementType), equality: false);

        /// <summary>The exact class <c>EqualityComparer&lt;T&gt;.Default</c> returns (upstream getDefaultEqualityComparerClass).</summary>
        private static CORINFO_CLASS_STRUCT_* GetDefaultEqualityComparerClass(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* elementType)
            => DefaultComparer(HandleToObject(elementType), equality: true);

        private static CORINFO_CLASS_STRUCT_* DefaultComparer(TypeDesc comparand, bool equality)
        {
            DependOnHierarchy(comparand.IsNullable ? comparand.Instantiation[0] : comparand);
            TypeDesc comparer = equality
                ? Internal.IL.Stubs.ComparerIntrinsics.GetEqualityComparerForType(comparand)
                : Internal.IL.Stubs.ComparerIntrinsics.GetComparerForType(comparand);
            return comparer != null ? ObjectToHandle(comparer) : null;
        }

        /// <remarks>The specialized helpers ILC picks (CorInfoImpl.RyuJit getCastingHelper); all are CoreLib's TypeCast.</remarks>
        private static CorInfoHelpFunc GetCastingHelper(IntPtr self, IntPtr* exception, CORINFO_RESOLVED_TOKEN* token, byte throwing)
        {
            TypeDesc type = HandleToObject(token->hClass);
            bool chkCast = throwing != 0;
            if (type.IsInterface && !type.HasVariance)
                return chkCast ? CorInfoHelpFunc.CORINFO_HELP_CHKCASTINTERFACE : CorInfoHelpFunc.CORINFO_HELP_ISINSTANCEOFINTERFACE;
            if (!type.IsInterface && !type.IsArray && !type.IsNullable && !type.HasVariance && type.IsDefType)
                return chkCast ? CorInfoHelpFunc.CORINFO_HELP_CHKCASTCLASS : CorInfoHelpFunc.CORINFO_HELP_ISINSTANCEOFCLASS;
            return chkCast ? CorInfoHelpFunc.CORINFO_HELP_CHKCASTANY : CorInfoHelpFunc.CORINFO_HELP_ISINSTANCEOFANY;
        }
    }
}
