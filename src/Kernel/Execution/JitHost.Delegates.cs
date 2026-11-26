using System;
using System.Collections.Generic;
using Internal.IL;
using Internal.JitInterface;
using Internal.TypeSystem;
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

        /// <summary>
        /// CORINFO_HELP_VIRTUAL_FUNC_PTR, for <c>ldvirtftn</c>: the code the virtual or interface method
        /// <paramref name="method"/> (a JIT-EE handle embedded in the caller) dispatches to on <paramref name="obj"/>.
        /// </summary>
        public static void* VirtualFunctionPointer(void* obj, MethodTable* declaringType, CORINFO_METHOD_STRUCT_* method)
        {
            MethodDesc target;
            lock (s_lock)
                target = HandleToObject(method);
            TypeDesc objectType = RuntimeTypes.TypeOf(*(MethodTable**)obj);
            MethodDesc declaration = target.GetMethodDefinition();
            MethodDesc implementation = target.OwningType.IsInterface
                ? objectType.ResolveInterfaceMethodToVirtualMethodOnType(declaration)
                : objectType.FindVirtualFunctionTargetMethodOnObjectType(declaration);
            if (implementation == null)
                throw new EntryPointNotFoundException(objectType.ToString() + " does not implement " + target.ToString());
            if (target.HasInstantiation)
                implementation = implementation.MakeInstantiatedMethod(target.Instantiation);
            return implementation.OwningType.IsValueType
                ? MethodEntryPoints.UnboxingStub(implementation)
                : MethodEntryPoints.EntryPoint(implementation);
        }
    }
}
