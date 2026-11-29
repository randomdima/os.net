using System;
using ILCompiler;
using Internal.IL;
using Internal.JitInterface;
using Internal.TypeSystem;
using OsNet.Kernel.Execution.Caching;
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
            Set(JitCallback.pInvokeMarshalingRequired, (delegate*<IntPtr, IntPtr*, CORINFO_METHOD_STRUCT_*, CORINFO_SIG_INFO*, byte>)&PInvokeMarshalingRequired);
            Set(JitCallback.getUnmanagedCallConv, (delegate*<IntPtr, IntPtr*, CORINFO_METHOD_STRUCT_*, CORINFO_SIG_INFO*, bool*, CorInfoCallConvExtension>)&GetUnmanagedCallConv);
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
                    // An await of a Task-returning call resolves to its async variant (ILC: CORINFO_TOKENKIND_Await);
                    // without one, the JIT falls back to an ordinary call and a blocking wait.
                    if (token->tokenType == CorInfoTokenKind.CORINFO_TOKENKIND_Await)
                    {
                        if (!HasCallableAsyncVariant(method))
                            break;
                        method = Universes.Of(method).GetAsyncVariantMethod(method);
                    }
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
        public static void* NewInterfaceDispatchCell(MethodDesc interfaceMethod, LoadContext owner)
        {
            var cell = (nint*)owner.AllocateNative((ulong)(4 * sizeof(nint)));
            cell[2] = (nint)RuntimeTypes.Get(interfaceMethod.OwningType);
            cell[3] = RuntimeTypes.InterfaceSlot(interfaceMethod);
            return cell;
        }

        /// <summary>
        /// The method a <c>constrained. T</c> call reaches when T is known exactly, or null when the call stays
        /// virtual on a boxed or dereferenced <c>this</c>.
        /// </summary>
        private static MethodDesc ResolveConstrained(TypeDesc constrainedType, MethodDesc method)
        {
            MethodDesc implementation;
            if (method.Signature.IsStatic)
            {
                implementation = constrainedType.ResolveInterfaceMethodToStaticVirtualMethodOnType(method.GetMethodDefinition());
                if (implementation == null)
                {
                    constrainedType.ResolveInterfaceMethodToDefaultImplementationOnType(method.GetMethodDefinition(), out implementation);
                }
                if (implementation == null)
                    throw new NotSupportedException("unresolved static virtual: " + constrainedType.ToString() + " " + method.ToString());
            }
            else if (!constrainedType.IsValueType)
            {
                return null;
            }
            else
            {
                implementation = method.OwningType.IsInterface
                    ? constrainedType.ResolveInterfaceMethodToVirtualMethodOnType(method.GetMethodDefinition())
                    : constrainedType.FindVirtualFunctionTargetMethodOnObjectType(method.GetMethodDefinition());
                if (implementation == null || implementation.OwningType != constrainedType)
                    return null;                    // inherited from ValueType/Object: box and call virtually
            }
            return method.HasInstantiation ? implementation.MakeInstantiatedMethod(method.Instantiation) : implementation;
        }

        private static void GetFunctionEntryPoint(IntPtr self, IntPtr* exception, CORINFO_METHOD_STRUCT_* method, CORINFO_CONST_LOOKUP* result, CORINFO_ACCESS_FLAGS flags)
            => *result = DirectCallTarget(HandleToObject(method));

        /// <summary>
        /// Calls to IL methods go to their precode, which leads to their code (straight there once it is final); calls to
        /// bound native code go straight to it; string constructors go to their allocator; a multi-dimensional array's
        /// <c>Address</c> to its variant whose body takes the hidden array type argument (see <see cref="ArrayMethod"/>).
        /// </summary>
        /// <remarks>
        /// The JIT calls a constant address with <c>call rel32</c>: the code heap and the kernel image are within its reach.
        /// The precode, not the code, keeps cached code free of run-time facts (OS-Plan.md D40) and lets tier-0 code be freed (D42).
        /// </remarks>
        private static CORINFO_CONST_LOOKUP DirectCallTarget(MethodDesc method)
        {
            if (method.IsConstructor && method.OwningType.IsString)
                method = StringAllocator(method);
            if (method.IsArrayAddressMethod())
                method = ((ArrayType)method.OwningType).GetArrayMethod(ArrayMethodKind.AddressWithHiddenArg);
            CORINFO_CONST_LOOKUP lookup = default;
            lookup.accessType = InfoAccessType.IAT_VALUE;
            if (NativeBinding.IsNative(method))
            {
                lookup.addr = NativeBinding.Target(method);
                Note(lookup.addr, SymbolKind.NativeTarget, method);
            }
            else
            {
                lookup.addr = MethodEntryPoints.EntryPoint(method);
                Note(lookup.addr, SymbolKind.MethodEntry, method);
            }
            return lookup;
        }

        /// <summary>
        /// Always "required": the JIT then calls the P/Invoke like a managed method, and the call goes straight to
        /// the bound kernel export. The os.net ABI is blittable (CoreLib's LibraryImport stubs marshal in IL), and
        /// a thread never needs a GC transition: the collector stops the world with interrupts off.
        /// </summary>
        private static byte PInvokeMarshalingRequired(IntPtr self, IntPtr* exception, CORINFO_METHOD_STRUCT_* method, CORINFO_SIG_INFO* signature) => 1;

        private static CorInfoCallConvExtension GetUnmanagedCallConv(IntPtr self, IntPtr* exception, CORINFO_METHOD_STRUCT_* method, CORINFO_SIG_INFO* signature, bool* suppressGCTransition)
        {
            *suppressGCTransition = true;
            return CorInfoCallConvExtension.C;
        }

        /// <remarks>
        /// <para>Direct calls go to the target's precode (<see cref="MethodEntryPoints"/>), virtual calls
        /// through the vtable, interface calls through a dispatch cell.</para>
        /// <para>Code is never shared between generic instantiations, so a <c>constrained.</c> call always
        /// resolves now: a static virtual to its implementation; a value type's method to its own implementation
        /// (called with the byref <c>this</c>) or else boxed; a reference type's by dereferencing <c>this</c>.</para>
        /// </remarks>
        private static void GetCallInfo(IntPtr self, IntPtr* exception, CORINFO_RESOLVED_TOKEN* token, CORINFO_RESOLVED_TOKEN* constrainedToken,
            CORINFO_METHOD_STRUCT_* caller, CORINFO_CALLINFO_FLAGS flags, CORINFO_CALL_INFO* result)
        {
            MethodDesc method = HandleToObject(token->hMethod);
            bool loadFunction = (flags & CORINFO_CALLINFO_FLAGS.CORINFO_CALLINFO_LDFTN) != 0;
            bool virtualCall = (flags & CORINFO_CALLINFO_FLAGS.CORINFO_CALLINFO_CALLVIRT) != 0;
            CORINFO_THIS_TRANSFORM thisTransform = CORINFO_THIS_TRANSFORM.CORINFO_NO_THIS_TRANSFORM;
            if (constrainedToken != null)
            {
                TypeDesc constrainedType = HandleToObject(constrainedToken->hClass);
                MethodDesc resolved = ResolveConstrained(constrainedType, method);
                if (resolved != null)
                {
                    method = resolved;
                    virtualCall = false;
                }
                else
                {
                    thisTransform = constrainedType.IsValueType ? CORINFO_THIS_TRANSFORM.CORINFO_BOX_THIS : CORINFO_THIS_TRANSFORM.CORINFO_DEREF_THIS;
                }
            }
            bool sealedTarget = method.IsFinal || method.OwningType is MetadataType { IsSealed: true };
            bool vtableCall = virtualCall && method.IsVirtual && !sealedTarget;

            *result = default;
            result->hMethod = ObjectToHandle(method);
            result->methodFlags = GetMethodAttribs(self, exception, result->hMethod);
            result->classFlags = GetClassAttribs(self, exception, ObjectToHandle(method.OwningType));
            FillSignature(method, &result->sig);
            result->accessAllowed = CorInfoIsAccessAllowedResult.CORINFO_ACCESS_ALLOWED;
            result->thisTransform = thisTransform;
            result->contextHandle = ContextFromType(method.OwningType);
            if (vtableCall && method.HasInstantiation)
            {
                // Generic virtual methods have no slot: CORINFO_HELP_GVMLOOKUP_FOR_SLOT resolves them on the object
                // through this cell (it names the method and caches targets), then the code calls indirectly.
                result->kind = CORINFO_CALL_KIND.CORINFO_VIRTUALCALL_LDVIRTFTN;
                result->codePointerOrStubLookup.lookupKind.needsRuntimeLookup = false;
                result->codePointerOrStubLookup.constLookup.accessType = InfoAccessType.IAT_VALUE;
                result->codePointerOrStubLookup.constLookup.addr = NewGenericVirtualCell(method, t_owner);
                Recorder.NotePerSite(result->codePointerOrStubLookup.constLookup.addr, SymbolKind.GenericVirtualCell, method);
                return;
            }
            if (loadFunction)
            {
                if (vtableCall)
                {
                    // ldvirtftn: CORINFO_HELP_VIRTUAL_FUNC_PTR resolves the target on the object at run time.
                    result->kind = CORINFO_CALL_KIND.CORINFO_VIRTUALCALL_LDVIRTFTN;
                    return;
                }
                // ldftn: the method's stable entry point (its precode, or the native code it is bound to).
                result->kind = CORINFO_CALL_KIND.CORINFO_CALL;
                result->codePointerOrStubLookup.lookupKind.needsRuntimeLookup = false;
                result->codePointerOrStubLookup.constLookup.accessType = InfoAccessType.IAT_VALUE;
                result->codePointerOrStubLookup.constLookup.addr = MethodEntryPoints.EntryPoint(method);
                Note(result->codePointerOrStubLookup.constLookup.addr, SymbolKind.MethodEntry, method);
                return;
            }
            if (vtableCall && method.OwningType.IsInterface)
            {
                // RhpInterfaceDispatch (CORINFO_HELP_INTERFACEDISPATCH_FOR_SLOT) with the cell in r11; the
                // kernel's resolver reads a dynamic cell's interface and slot and caches the target in it.
                result->kind = CORINFO_CALL_KIND.CORINFO_VIRTUALCALL_STUB;
                result->codePointerOrStubLookup.lookupKind.needsRuntimeLookup = false;
                result->codePointerOrStubLookup.constLookup.accessType = InfoAccessType.IAT_PVALUE;
                result->codePointerOrStubLookup.constLookup.addr = NewInterfaceDispatchCell(method, t_owner);
                Recorder.NotePerSite(result->codePointerOrStubLookup.constLookup.addr, SymbolKind.InterfaceCell, method);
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
            result->codePointerOrStubLookup.constLookup = DirectCallTarget(method);
        }

        /// <summary>
        /// A string "constructor" call goes to the static <c>String.Ctor</c> with the same parameters, which allocates
        /// and returns the string (ILC's StringAllocatorMethodNode).
        /// </summary>
        private static MethodDesc StringAllocator(MethodDesc constructor)
        {
            var signature = new MethodSignatureBuilder(constructor.Signature);
            signature.Flags = MethodSignatureFlags.Static;
            signature.ReturnType = constructor.OwningType;
            return constructor.OwningType.GetMethod("Ctor"u8, signature.ToSignature())
                ?? throw new MissingMethodException("String.Ctor matching " + constructor.ToString());
        }
    }
}
