using System;
using System.Collections.Generic;
using Internal.IL;
using Internal.JitInterface;
using Internal.TypeSystem;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Runtime.Jit;
using MethodTable = OsNet.Kernel.Runtime.MethodTable;

namespace OsNet.Kernel.Execution
{
    /// <summary>Delegates and function pointers.</summary>
    internal static unsafe partial class JitHost
    {
        private static void RegisterDelegateCallbacks()
        {
            Set(JitCallback.getFunctionFixedEntryPoint, (delegate*<IntPtr, IntPtr*, CORINFO_METHOD_STRUCT_*, byte, CORINFO_CONST_LOOKUP*, void>)&GetFunctionFixedEntryPoint);
            Set(JitCallback.convertPInvokeCalliToCall, (delegate*<IntPtr, IntPtr*, CORINFO_RESOLVED_TOKEN*, byte, byte>)&ConvertPInvokeCalliToCall);
            Set(JitCallback.findSig, (delegate*<IntPtr, IntPtr*, CORINFO_MODULE_STRUCT_*, uint, CORINFO_CONTEXT_STRUCT*, CORINFO_SIG_INFO*, void>)&FindSig);
            Set(JitCallback.GetDelegateCtor, (delegate*<IntPtr, IntPtr*, CORINFO_METHOD_STRUCT_*, CORINFO_CLASS_STRUCT_*, CORINFO_METHOD_STRUCT_*, DelegateCtorArgs*, CORINFO_METHOD_STRUCT_*>)&GetDelegateCtor);
        }

        /// <summary>
        /// <c>newobj D::.ctor(object, native int)</c> becomes a call to NativeAOT's Delegate initializer for the
        /// target's shape, as ILC's DelegateCreationInfo chooses it: closed instance, or open/closed static through
        /// the delegate type's invoke thunk (passed as the extra argument).
        /// </summary>
        private static CORINFO_METHOD_STRUCT_* GetDelegateCtor(IntPtr self, IntPtr* exception, CORINFO_METHOD_STRUCT_* constructor,
            CORINFO_CLASS_STRUCT_* delegateClass, CORINFO_METHOD_STRUCT_* targetHandle, DelegateCtorArgs* data)
        {
            TypeDesc delegateType = HandleToObject(delegateClass);
            MethodDesc target = HandleToObject(targetHandle);
            DelegateInfo info = ExecutionEngine.Context.GetDelegateInfo(delegateType.GetTypeDefinition());
            int targetParameters = target.Signature.Length + (target.Signature.IsStatic ? 0 : 1);
            bool closed = info.Signature.Length + 1 == targetParameters;
            MetadataType systemDelegate = (MetadataType)ExecutionEngine.Context.GetWellKnownType(WellKnownType.MulticastDelegate).BaseType;

            if (!target.Signature.IsStatic)
            {
                if (!closed)
                    return constructor;                 // open instance delegates: not supported yet (the ctor throws)
                return ObjectToHandle(systemDelegate.GetMethod("InitializeClosedInstance"u8, null));
            }

            MethodDesc thunk = info.Thunks[closed ? DelegateThunkKind.ClosedStaticThunk : DelegateThunkKind.OpenStaticThunk];
            if (delegateType is InstantiatedType instantiated)
                thunk = ExecutionEngine.Context.GetMethodForInstantiatedType(thunk, instantiated);
            data->pArg3 = MethodEntryPoints.EntryPoint(thunk);
            return ObjectToHandle(systemDelegate.GetMethod(closed ? "InitializeClosedStaticThunk"u8 : "InitializeOpenStaticThunk"u8, null));
        }

        /// <summary>The address <c>ldftn</c> yields: the method's stable entry point.</summary>
        private static void GetFunctionFixedEntryPoint(IntPtr self, IntPtr* exception, CORINFO_METHOD_STRUCT_* method, byte isUnsafeFunctionPointer, CORINFO_CONST_LOOKUP* result)
        {
            result->accessType = InfoAccessType.IAT_VALUE;
            result->addr = MethodEntryPoints.EntryPoint(HandleToObject(method));
        }

        /// <remarks><c>calli</c> stays an indirect call: there are no P/Invoke stubs to call instead.</remarks>
        private static byte ConvertPInvokeCalliToCall(IntPtr self, IntPtr* exception, CORINFO_RESOLVED_TOKEN* token, byte mustConvert) => 0;

        /// <summary>A stand-alone signature token (<c>calli</c>), resolved in its method's IL.</summary>
        private static void FindSig(IntPtr self, IntPtr* exception, CORINFO_MODULE_STRUCT_* scope, uint token, CORINFO_CONTEXT_STRUCT* context, CORINFO_SIG_INFO* sig)
        {
            var signature = (MethodSignature)HandleToObject(scope).GetObject((int)token);
            FillSignature(signature, sig);
            sig->scope = scope;
            sig->token = (mdToken)token;
        }

        [System.Runtime.RuntimeImport("RhpThrowEx"), System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.InternalCall)]
        private static extern void ThrowApp(void* exception);

        [System.Runtime.RuntimeImport("RhResolveDispatch"), System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.InternalCall)]
        private static extern void* ResolveDispatch(void* obj, MethodTable* interfaceType, ushort slot);

        /// <summary>
        /// The implementation of an interface generic virtual method on <paramref name="type"/>: implicit or explicit
        /// (MethodImpl), on the type or a base type, exact or through a variant interface; then its final override.
        /// </summary>
        private static MethodDesc ResolveInterfaceGenericVirtual(TypeDesc type, MethodDesc declaration)
        {
            MethodDesc slot = type.ResolveInterfaceMethodTarget(declaration) ?? type.ResolveInterfaceMethodTargetWithVariance(declaration);
            return slot == null ? null : type.FindVirtualFunctionTargetMethodOnObjectType(slot) ?? slot;
        }

        /// <summary>CORINFO_HELP_GVMLOOKUP_FOR_SLOT: a generic virtual method's target on <paramref name="obj"/>, named by its cell.</summary>
        public static void* GenericVirtualLookup(void* obj, CORINFO_METHOD_STRUCT_** cell) => VirtualFunctionPointer(obj, null, *cell);

        /// <summary>
        /// CORINFO_HELP_VIRTUAL_FUNC_PTR, for <c>ldvirtftn</c>: the code a call of <paramref name="method"/> (a JIT-EE
        /// handle embedded in the caller) reaches on <paramref name="obj"/>. Resolved the way the call itself would
        /// be: interface methods through the kernel's dispatch resolver, class virtuals through the vtable, generic
        /// virtual methods through the type system.
        /// </summary>
        public static void* VirtualFunctionPointer(void* obj, MethodTable* declaringType, CORINFO_METHOD_STRUCT_* method)
        {
            if (obj == null)
                ThrowApp(AppClassLibrary.CreateRuntimeException(8));     // the app domain's NullReferenceException
            MethodDesc target;
            lock (s_lock)
                target = HandleToObject(method);
            if (!target.HasInstantiation)
            {
                if (target.OwningType.IsInterface)
                    return ResolveDispatch(obj, RuntimeTypes.Get(target.OwningType), (ushort)RuntimeTypes.InterfaceSlot(target));
                return *(void**)((byte*)*(MethodTable**)obj + RuntimeTypes.VTableSlotOffset(target));
            }

            TypeDesc objectType = RuntimeTypes.TypeOf(*(MethodTable**)obj);
            MethodDesc declaration = target.GetMethodDefinition();
            MethodDesc implementation = target.OwningType.IsInterface
                ? ResolveInterfaceGenericVirtual(objectType, declaration)
                : objectType.FindVirtualFunctionTargetMethodOnObjectType(declaration);
            if (implementation != null && !target.OwningType.IsInterface)
                implementation = objectType.FindVirtualFunctionTargetMethodOnObjectType(implementation);
            if (implementation == null)
            {
                Log.Write("jit: no implementation of ");
                Log.Write(target.ToString());
                Log.Write(" on ");
                Log.WriteLine(objectType.ToString());
                throw new EntryPointNotFoundException(objectType.ToString() + " does not implement " + target.ToString());
            }
            implementation = implementation.MakeInstantiatedMethod(target.Instantiation);
            return implementation.OwningType.IsValueType
                ? MethodEntryPoints.UnboxingStub(implementation)
                : MethodEntryPoints.EntryPoint(implementation);
        }
    }
}
