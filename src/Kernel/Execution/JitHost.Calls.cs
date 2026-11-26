using System;
using Internal.IL;
using Internal.JitInterface;
using Internal.TypeSystem;
using OsNet.Kernel.Runtime.Jit;

namespace OsNet.Kernel.Execution
{
    /// <summary>Tokens and calls.</summary>
    internal static unsafe partial class JitHost
    {
        private static void RegisterCallCallbacks()
        {
            Set(JitCallback.resolveToken, (delegate*<IntPtr, IntPtr*, CORINFO_RESOLVED_TOKEN*, void>)&ResolveToken);
            Set(JitCallback.getFunctionEntryPoint, (delegate*<IntPtr, IntPtr*, CORINFO_METHOD_STRUCT_*, CORINFO_CONST_LOOKUP*, CORINFO_ACCESS_FLAGS, void>)&GetFunctionEntryPoint);
            Set(JitCallback.getCallInfo, (delegate*<IntPtr, IntPtr*, CORINFO_RESOLVED_TOKEN*, CORINFO_RESOLVED_TOKEN*, CORINFO_METHOD_STRUCT_*, CORINFO_CALLINFO_FLAGS, CORINFO_CALL_INFO*, void>)&GetCallInfo);
        }

        private static void ResolveToken(IntPtr self, IntPtr* exception, CORINFO_RESOLVED_TOKEN* token)
        {
            MethodIL il = HandleToObject(token->tokenScope);
            object result = il.GetObject((int)token->token);
            token->hClass = null;
            token->hMethod = null;
            token->hField = null;
            switch (result)
            {
                case MethodDesc method:
                    token->hMethod = ObjectToHandle(method);
                    token->hClass = ObjectToHandle(method.OwningType);
                    break;
                case FieldDesc field:
                    if (field.IsLiteral)
                        ThrowHelper.ThrowMissingFieldException(field.OwningType, field.GetName());
                    token->hField = ObjectToHandle(field);
                    token->hClass = ObjectToHandle(field.OwningType);
                    break;
                default:
                    var type = (TypeDesc)result;
                    if (token->tokenType == CorInfoTokenKind.CORINFO_TOKENKIND_Newarr)
                        type = type.MakeArrayType();
                    token->hClass = ObjectToHandle(type);
                    break;
            }
            token->pTypeSpec = null;
            token->cbTypeSpec = 0;
            token->pMethodSpec = null;
            token->cbMethodSpec = 0;
        }

        /// <summary>
        /// A DynamicInterfaceDispatchCell (Internal.Runtime.DispatchCell): { cached MethodTable, cached target,
        /// interface MethodTable, slot }. One per call site; never freed.
        /// </summary>
        private static void* NewInterfaceDispatchCell(MethodDesc interfaceMethod)
        {
            var cell = (nint*)OsNet.Kernel.Memory.NativeHeap.AllocateZeroed((ulong)(4 * sizeof(nint)));
            cell[2] = (nint)RuntimeTypes.Get(interfaceMethod.OwningType);
            cell[3] = RuntimeTypes.InterfaceSlot(interfaceMethod);
            return cell;
        }

        private static void GetFunctionEntryPoint(IntPtr self, IntPtr* exception, CORINFO_METHOD_STRUCT_* method, CORINFO_CONST_LOOKUP* result, CORINFO_ACCESS_FLAGS flags)
        {
            result->accessType = InfoAccessType.IAT_PVALUE;
            result->addr = MethodEntryPoints.Cell(HandleToObject(method));
        }

        /// <remarks>
        /// Direct calls only so far: every target is called through its entry cell (<see cref="MethodEntryPoints"/>),
        /// which starts at the method's precode and is patched to the compiled code on first call.
        /// </remarks>
        private static void GetCallInfo(IntPtr self, IntPtr* exception, CORINFO_RESOLVED_TOKEN* token, CORINFO_RESOLVED_TOKEN* constrainedToken,
            CORINFO_METHOD_STRUCT_* caller, CORINFO_CALLINFO_FLAGS flags, CORINFO_CALL_INFO* result)
        {
            MethodDesc method = HandleToObject(token->hMethod);
            if (constrainedToken != null)
                throw new NotSupportedException("constrained calls are not supported yet: " + method.ToString());
            bool virtualCall = (flags & CORINFO_CALLINFO_FLAGS.CORINFO_CALLINFO_CALLVIRT) != 0;
            bool sealedTarget = method.IsFinal || method.OwningType is MetadataType { IsSealed: true };
            bool vtableCall = virtualCall && method.IsVirtual && !sealedTarget;
            if ((flags & CORINFO_CALLINFO_FLAGS.CORINFO_CALLINFO_LDFTN) != 0)
                throw new NotSupportedException("ldftn is not supported yet: " + method.ToString());

            *result = default;
            result->hMethod = token->hMethod;
            result->methodFlags = GetMethodAttribs(self, exception, token->hMethod);
            result->classFlags = GetClassAttribs(self, exception, token->hClass);
            FillSignature(method, &result->sig);
            result->accessAllowed = CorInfoIsAccessAllowedResult.CORINFO_ACCESS_ALLOWED;
            result->thisTransform = CORINFO_THIS_TRANSFORM.CORINFO_NO_THIS_TRANSFORM;
            result->contextHandle = ContextFromType(method.OwningType);
            if (vtableCall && method.OwningType.IsInterface)
            {
                // RhpInterfaceDispatch (CORINFO_HELP_INTERFACEDISPATCH_FOR_SLOT) with the cell in r11; the
                // kernel's resolver reads a dynamic cell's interface and slot and caches the target in it.
                result->kind = CORINFO_CALL_KIND.CORINFO_VIRTUALCALL_STUB;
                result->codePointerOrStubLookup.lookupKind.needsRuntimeLookup = false;
                result->codePointerOrStubLookup.constLookup.accessType = InfoAccessType.IAT_PVALUE;
                result->codePointerOrStubLookup.constLookup.addr = NewInterfaceDispatchCell(method);
                return;
            }
            if (vtableCall)
            {
                // The JIT loads the target from the object's MethodTable (getMethodVTableOffset).
                result->kind = CORINFO_CALL_KIND.CORINFO_VIRTUALCALL_VTABLE;
                return;
            }
            result->kind = CORINFO_CALL_KIND.CORINFO_CALL;
            result->nullInstanceCheck = virtualCall && !method.Signature.IsStatic;
            result->codePointerOrStubLookup.lookupKind.needsRuntimeLookup = false;
            result->codePointerOrStubLookup.constLookup.accessType = InfoAccessType.IAT_PVALUE;
            result->codePointerOrStubLookup.constLookup.addr = MethodEntryPoints.Cell(method);
        }
    }
}
