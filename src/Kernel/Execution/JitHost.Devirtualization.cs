using System;
using ILCompiler;
using Internal.JitInterface;
using Internal.TypeSystem;

namespace OsNet.Kernel.Execution
{
    /// <summary>Devirtualization: the method a virtual or interface call reaches on a known type.</summary>
    /// <remarks>
    /// <para>Ported from upstream's open-world <c>DevirtualizationManager.ResolveVirtualMethod</c> and
    /// <c>CorInfoImpl.resolveVirtualMethod</c>; ILC's whole-program refinements do not apply, since apps load later. The
    /// JIT uses an answer only when the object's class is exact or sealed, or the resolved method is final, so every
    /// answer follows from metadata alone and holds in every boot: a resolved call is as cacheable as the vtable call
    /// it replaces (OS-Plan.md D40).</para>
    /// <para>Stricter than upstream wherever the engine's dispatch could disagree with the type system: no variant
    /// interface match, no generic default interface method, no value-type override (it needs an unboxing thunk the
    /// engine does not model as a method), no arrays, no async variants, nothing canonical.</para>
    /// </remarks>
    internal static unsafe partial class JitHost
    {
        [ThreadStatic] private static int t_devirtualized;

        /// <summary>Virtual calls resolved for compilations on this thread (for tests).</summary>
        public static int DevirtualizedOnThisThread => t_devirtualized;

        private static byte ResolveVirtualMethod(IntPtr self, IntPtr* exception, CORINFO_DEVIRTUALIZATION_INFO* info)
        {
            info->devirtualizedMethod = null;
            info->tokenLookupContext = null;
            info->instParamLookup = default;
            info->resolvedTokenDevirtualizedMethod = default;
            info->resolvedTokenDevirtualizedUnboxedMethod = default;

            TypeDesc objectType = HandleToObject(info->objClass);
            MethodDesc declaration = HandleToObject(info->virtualMethod);
            if (info->context != null && declaration.OwningType.IsInterface && !declaration.HasInstantiation
                && TypeFromContext(info->context) is InstantiatedType owner && owner != declaration.OwningType
                && owner.HasSameTypeDefinition(declaration.OwningType))
                declaration = Compiling.GetMethodForInstantiatedType(declaration.GetTypicalMethodDefinition(), owner);

            MethodDesc implementation = ResolveVirtual(declaration, objectType, out info->detail);
            if (implementation == null)
                return 0;

            info->detail = CORINFO_DEVIRTUALIZATION_DETAIL.CORINFO_DEVIRTUALIZATION_SUCCESS;
            info->devirtualizedMethod = ObjectToHandle(implementation);
            info->tokenLookupContext = declaration.HasInstantiation ? ContextFromMethod(implementation) : ContextFromType(implementation.OwningType);
            CORINFO_RESOLVED_TOKEN* token = &info->resolvedTokenDevirtualizedMethod;
            token->tokenContext = ContextFromMethod(implementation);
            token->tokenScope = GetMethodIL(implementation) is { } il ? ObjectToHandle(il) : null;
            token->tokenType = CorInfoTokenKind.CORINFO_TOKENKIND_DevirtualizedMethod;
            token->hClass = ObjectToHandle(implementation.OwningType);
            token->hMethod = info->devirtualizedMethod;
            t_devirtualized++;
            return 1;
        }

        /// <summary>The method a call to <paramref name="declaration"/> reaches on an object of exactly <paramref name="objectType"/>; null when unsure.</summary>
        private static MethodDesc ResolveVirtual(MethodDesc declaration, TypeDesc objectType, out CORINFO_DEVIRTUALIZATION_DETAIL detail)
        {
            detail = CORINFO_DEVIRTUALIZATION_DETAIL.CORINFO_DEVIRTUALIZATION_UNKNOWN;
            if (objectType.IsCanonicalSubtype(CanonicalFormKind.Any) || declaration.IsCanonicalMethod(CanonicalFormKind.Any)
                || objectType.IsRuntimeDeterminedSubtype || declaration.IsRuntimeDeterminedExactMethod)
            {
                detail = CORINFO_DEVIRTUALIZATION_DETAIL.CORINFO_DEVIRTUALIZATION_FAILED_CANON;
                return null;
            }
            if (objectType is not MetadataType { IsInterface: false } type || objectType.Context != Compiling
                || !declaration.IsVirtual || declaration.IsAsyncVariant())
                return null;

            DependOnHierarchy(type);
            MethodDesc implementation = declaration.OwningType.IsInterface
                ? ResolveInterfaceCall(declaration, type, out detail)
                : ResolveClassCall(declaration, type, out detail);
            if (implementation == null)
                return null;
            if (implementation.IsAbstract || implementation.OwningType.IsValueType
                || implementation.IsCanonicalMethod(CanonicalFormKind.Any) || implementation.IsSharedByGenericInstantiations)
            {
                detail = CORINFO_DEVIRTUALIZATION_DETAIL.CORINFO_DEVIRTUALIZATION_UNKNOWN;
                return null;
            }

            // D33: code may call into its own context or its universe's shared one, never into another app's.
            LoadContext target = LoadContext.Of(implementation);
            if (target.IsCollectible && target != t_owner && target != Compiling.Shared)
            {
                detail = CORINFO_DEVIRTUALIZATION_DETAIL.CORINFO_DEVIRTUALIZATION_FAILED_BUBBLE_IMPL_NOT_REFERENCEABLE;
                return null;
            }
            return implementation;
        }

        /// <remarks>Only through the very interface the type implements: dispatch tries it first, so variance cannot change the target.</remarks>
        private static MethodDesc ResolveInterfaceCall(MethodDesc declaration, MetadataType type, out CORINFO_DEVIRTUALIZATION_DETAIL detail)
        {
            detail = CORINFO_DEVIRTUALIZATION_DETAIL.CORINFO_DEVIRTUALIZATION_UNKNOWN;
            if (Array.IndexOf(type.RuntimeInterfaces, (DefType)declaration.OwningType) < 0)
            {
                detail = CORINFO_DEVIRTUALIZATION_DETAIL.CORINFO_DEVIRTUALIZATION_FAILED_CAST;
                return null;
            }

            MethodDesc slot = type.ResolveInterfaceMethodTarget(declaration.GetMethodDefinition());
            if (slot != null)
            {
                MethodDesc implementation = type.FindVirtualFunctionTargetMethodOnObjectType(slot);
                return implementation != null && declaration.HasInstantiation
                    ? implementation.GetMethodDefinition().MakeInstantiatedMethod(declaration.Instantiation)
                    : implementation;
            }

            if (declaration.HasInstantiation)
                return null;
            switch (type.ResolveInterfaceMethodToDefaultImplementationOnType(declaration, out MethodDesc defaultImplementation))
            {
                case DefaultInterfaceMethodResolution.DefaultImplementation:
                    return defaultImplementation;
                case DefaultInterfaceMethodResolution.Diamond:
                case DefaultInterfaceMethodResolution.Reabstraction:
                    detail = CORINFO_DEVIRTUALIZATION_DETAIL.CORINFO_DEVIRTUALIZATION_FAILED_DIM;
                    return null;
                default:
                    return null;
            }
        }

        /// <remarks>
        /// As upstream, a method placed in the declaration's slot by an explicit override (a MethodImpl) is refused even
        /// when final: the JIT may use the answer for an inexact class on the strength of finality, which only holds for
        /// the method's own slot.
        /// </remarks>
        private static MethodDesc ResolveClassCall(MethodDesc declaration, MetadataType type, out CORINFO_DEVIRTUALIZATION_DETAIL detail)
        {
            detail = CORINFO_DEVIRTUALIZATION_DETAIL.CORINFO_DEVIRTUALIZATION_UNKNOWN;
            TypeDesc declaringType = type;
            while (declaringType != null && declaringType != declaration.OwningType)
                declaringType = declaringType.BaseType;
            if (declaringType == null)
            {
                detail = CORINFO_DEVIRTUALIZATION_DETAIL.CORINFO_DEVIRTUALIZATION_FAILED_SUBCLASS;
                return null;
            }

            MethodDesc implementation = type.FindVirtualFunctionTargetMethodOnObjectType(declaration);
            if (implementation == null)
                return null;
            if (declaration.HasInstantiation)
                implementation = implementation.GetMethodDefinition().MakeInstantiatedMethod(declaration.Instantiation);
            if (implementation != declaration
                && MetadataVirtualMethodAlgorithm.FindSlotDefiningMethodForVirtualMethod(implementation.GetMethodDefinition())
                   != MetadataVirtualMethodAlgorithm.FindSlotDefiningMethodForVirtualMethod(declaration.GetMethodDefinition()))
            {
                detail = CORINFO_DEVIRTUALIZATION_DETAIL.CORINFO_DEVIRTUALIZATION_FAILED_SLOT;
                return null;
            }
            return implementation;
        }

        /// <summary>
        /// Notes the modules of <paramref name="type"/>, its base types and its interfaces as the compilation's
        /// dependencies: an answer derived from the hierarchy goes stale if any of them changes.
        /// </summary>
        private static void DependOnHierarchy(TypeDesc type)
        {
            if (!t_recording)
                return;
            for (TypeDesc current = type; current != null; current = current.BaseType)
                Recorder.Depend(current);
            foreach (DefType implemented in type.RuntimeInterfaces)
                Recorder.Depend(implemented);
        }

        private static TypeDesc TypeFromContext(CORINFO_CONTEXT_STRUCT* context)
            => EntityFromContext(context) switch
            {
                MethodDesc method => method.OwningType,
                TypeDesc type => type,
                _ => null,
            };
    }
}
