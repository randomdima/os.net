using System;
using ILCompiler;
using Internal.IL;
using Internal.JitInterface;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;
using OsNet.Kernel.Runtime.Jit;

namespace OsNet.Kernel.Execution
{
    /// <summary>Methods, signatures and IL.</summary>
    internal static unsafe partial class JitHost
    {
        private static void RegisterMethodCallbacks()
        {
            Set(JitCallback.isIntrinsic, (delegate*<IntPtr, IntPtr*, CORINFO_METHOD_STRUCT_*, byte>)&IsIntrinsic);
            Set(JitCallback.notifyMethodInfoUsage, (delegate*<IntPtr, IntPtr*, CORINFO_METHOD_STRUCT_*, byte>)&NotifyMethodInfoUsage);
            Set(JitCallback.getMethodAttribs, (delegate*<IntPtr, IntPtr*, CORINFO_METHOD_STRUCT_*, uint>)&GetMethodAttribs);
            Set(JitCallback.setMethodAttribs, (delegate*<IntPtr, IntPtr*, CORINFO_METHOD_STRUCT_*, CorInfoMethodRuntimeFlags, void>)&SetMethodAttribs);
            Set(JitCallback.getMethodSig, (delegate*<IntPtr, IntPtr*, CORINFO_METHOD_STRUCT_*, CORINFO_SIG_INFO*, CORINFO_CLASS_STRUCT_*, void>)&GetMethodSig);
            Set(JitCallback.getMethodInfo, (delegate*<IntPtr, IntPtr*, CORINFO_METHOD_STRUCT_*, CORINFO_METHOD_INFO*, CORINFO_CONTEXT_STRUCT*, byte>)&GetMethodInfo);
            Set(JitCallback.haveSameMethodDefinition, (delegate*<IntPtr, IntPtr*, CORINFO_METHOD_STRUCT_*, CORINFO_METHOD_STRUCT_*, byte>)&HaveSameMethodDefinition);
            Set(JitCallback.canInline, (delegate*<IntPtr, IntPtr*, CORINFO_METHOD_STRUCT_*, CORINFO_METHOD_STRUCT_*, CorInfoInline>)&CanInline);
            Set(JitCallback.beginInlining, (delegate*<IntPtr, IntPtr*, CORINFO_METHOD_STRUCT_*, CORINFO_METHOD_STRUCT_*, void>)&BeginInlining);
            Set(JitCallback.reportInliningDecision, (delegate*<IntPtr, IntPtr*, CORINFO_METHOD_STRUCT_*, CORINFO_METHOD_STRUCT_*, CorInfoInline, byte*, void>)&ReportInliningDecision);
            Set(JitCallback.canTailCall, (delegate*<IntPtr, IntPtr*, CORINFO_METHOD_STRUCT_*, CORINFO_METHOD_STRUCT_*, CORINFO_METHOD_STRUCT_*, byte, byte>)&CanTailCall);
            Set(JitCallback.reportTailCallDecision, (delegate*<IntPtr, IntPtr*, CORINFO_METHOD_STRUCT_*, CORINFO_METHOD_STRUCT_*, byte, CorInfoTailCall, byte*, void>)&ReportTailCallDecision);
            Set(JitCallback.getEHinfo, (delegate*<IntPtr, IntPtr*, CORINFO_METHOD_STRUCT_*, uint, CORINFO_EH_CLAUSE*, void>)&GetEHInfo);
            Set(JitCallback.getMethodClass, (delegate*<IntPtr, IntPtr*, CORINFO_METHOD_STRUCT_*, CORINFO_CLASS_STRUCT_*>)&GetMethodClass);
            Set(JitCallback.getMethodHash, (delegate*<IntPtr, IntPtr*, CORINFO_METHOD_STRUCT_*, uint>)&GetMethodHash);
            Set(JitCallback.getMethodDefFromMethod, (delegate*<IntPtr, IntPtr*, CORINFO_METHOD_STRUCT_*, uint>)&GetMethodDefFromMethod);
            Set(JitCallback.getMethodNameFromMetadata, (delegate*<IntPtr, IntPtr*, CORINFO_METHOD_STRUCT_*, byte**, byte**, byte**, nuint, byte*>)&GetMethodNameFromMetadata);
            Set(JitCallback.printMethodName, (delegate*<IntPtr, IntPtr*, CORINFO_METHOD_STRUCT_*, byte*, nuint, nuint*, nuint>)&PrintMethodName);
            Set(JitCallback.getPgoInstrumentationResults, (delegate*<IntPtr, IntPtr*, CORINFO_METHOD_STRUCT_*, PgoInstrumentationSchema**, uint*, byte**, PgoSource*, bool*, HRESULT>)&GetPgoInstrumentationResults);
            Set(JitCallback.methodMustBeLoadedBeforeCodeIsRun, (delegate*<IntPtr, IntPtr*, CORINFO_METHOD_STRUCT_*, void>)&MethodMustBeLoadedBeforeCodeIsRun);
            Set(JitCallback.getArgNext, (delegate*<IntPtr, IntPtr*, CORINFO_ARG_LIST_STRUCT_*, CORINFO_ARG_LIST_STRUCT_*>)&GetArgNext);
            Set(JitCallback.getArgType, (delegate*<IntPtr, IntPtr*, CORINFO_SIG_INFO*, CORINFO_ARG_LIST_STRUCT_*, CORINFO_CLASS_STRUCT_**, CorInfoTypeWithMod>)&GetArgType);
            Set(JitCallback.getArgClass, (delegate*<IntPtr, IntPtr*, CORINFO_SIG_INFO*, CORINFO_ARG_LIST_STRUCT_*, CORINFO_CLASS_STRUCT_*>)&GetArgClass);
            Set(JitCallback.getLocationOfThisType, (delegate*<IntPtr, IntPtr*, CORINFO_METHOD_STRUCT_*, CORINFO_LOOKUP_KIND*, void>)&GetLocationOfThisType);
            Set(JitCallback.findCallSiteSig, (delegate*<IntPtr, IntPtr*, CORINFO_MODULE_STRUCT_*, uint, CORINFO_CONTEXT_STRUCT*, CORINFO_SIG_INFO*, void>)&FindCallSiteSig);
            Set(JitCallback.getArrayIntrinsicID, (delegate*<IntPtr, IntPtr*, CORINFO_METHOD_STRUCT_*, CorInfoArrayIntrinsic>)&GetArrayIntrinsicID);
        }

        /// <summary>Where a method's generic context comes from: nowhere, since every instantiation is compiled exactly.</summary>
        private static void GetLocationOfThisType(IntPtr self, IntPtr* exception, CORINFO_METHOD_STRUCT_* context, CORINFO_LOOKUP_KIND* result)
            => *result = default;

        /// <summary>The signature of the method a call-site token names, in its method's IL.</summary>
        private static void FindCallSiteSig(IntPtr self, IntPtr* exception, CORINFO_MODULE_STRUCT_* scope, uint token, CORINFO_CONTEXT_STRUCT* context, CORINFO_SIG_INFO* sig)
        {
            FillSignature((MethodDesc)HandleToObject(scope).GetObject((int)token), sig);
            sig->scope = scope;
            sig->token = (mdToken)token;
        }

        /// <summary>Multi-dimensional array accessors the JIT may expand inline (as ILC's getArrayIntrinsicID).</summary>
        private static CorInfoArrayIntrinsic GetArrayIntrinsicID(IntPtr self, IntPtr* exception, CORINFO_METHOD_STRUCT_* method)
            => HandleToObject(method) is ArrayMethod arrayMethod
                ? arrayMethod.Kind switch
                {
                    ArrayMethodKind.Get => CorInfoArrayIntrinsic.GET,
                    ArrayMethodKind.Set => CorInfoArrayIntrinsic.SET,
                    ArrayMethodKind.Address => CorInfoArrayIntrinsic.ADDRESS,
                    _ => CorInfoArrayIntrinsic.ILLEGAL,
                }
                : CorInfoArrayIntrinsic.ILLEGAL;

        private static void FillMethodInfo(MethodDesc method, MethodIL il, CORINFO_METHOD_INFO* info)
        {
            *info = default;
            info->ftn = ObjectToHandle(method);
            info->scope = ObjectToHandle(il);
            byte[] code = il.GetILBytes();
            info->ILCode = Pin(code);
            info->ILCodeSize = (uint)code.Length;
            info->maxStack = (uint)il.MaxStack;
            info->EHcount = (uint)il.GetExceptionRegions().Length;
            info->options = il.IsInitLocals ? CorInfoOptions.CORINFO_OPT_INIT_LOCALS : 0;
            // As ILC: user-written runtime-async methods save and restore the async contexts (thunks are transparent);
            // an async-version thunk's IL is the Task-returning method's.
            if (method.RequiresSaveRestoreOfAsyncContexts())
                info->options |= CorInfoOptions.CORINFO_ASYNC_SAVE_CONTEXTS;
            if (method.SupportsAsyncVersionCodegen())
                info->options |= CorInfoOptions.CORINFO_ASYNC_VERSION;
            info->regionKind = CorInfoRegionKind.CORINFO_REGION_NONE;
            FillSignature(method, &info->args);
            FillLocalsSignature(il.GetLocals(), &info->locals);
        }

        /// <remarks>Exact generic instantiations only: shared canonical code would need a hidden instantiation argument.</remarks>
        private static void FillSignature(MethodDesc method, CORINFO_SIG_INFO* sig)
        {
            if (method.IsSharedByGenericInstantiations)
                throw new NotSupportedException("shared generic code is not supported yet: " + method.ToString());
            FillSignature(method.Signature, sig);
            // As ILC: callers of an array's Address pass the array type, which the body checks the element type against.
            if (method.IsArrayAddressMethod())
                sig->callConv |= CorInfoCallConv.CORINFO_CALLCONV_PARAMTYPE;
            if (method.IsAsyncCall())
                sig->callConv |= CorInfoCallConv.CORINFO_CALLCONV_ASYNCCALL;
            Instantiation typeInstantiation = method.OwningType.Instantiation;
            sig->sigInst.classInstCount = (uint)typeInstantiation.Length;
            if (typeInstantiation.Length != 0)
                sig->sigInst.classInst = JitInstantiation(typeInstantiation);
            sig->sigInst.methInstCount = (uint)method.Instantiation.Length;
            if (method.Instantiation.Length != 0)
                sig->sigInst.methInst = JitInstantiation(method.Instantiation);
        }

        private static CORINFO_CLASS_STRUCT_** JitInstantiation(Instantiation instantiation)
        {
            var handles = new IntPtr[instantiation.Length];
            for (int i = 0; i < handles.Length; i++)
                handles[i] = (IntPtr)ObjectToHandle(instantiation[i]);
            return (CORINFO_CLASS_STRUCT_**)Pin(handles);
        }

        private static void FillSignature(MethodSignature signature, CORINFO_SIG_INFO* sig)
        {
            *sig = default;
            sig->callConv = (CorInfoCallConv)(signature.Flags & MethodSignatureFlags.UnmanagedCallingConventionMask);
            if (!signature.IsStatic)
                sig->callConv |= CorInfoCallConv.CORINFO_CALLCONV_HASTHIS;
            if (signature.IsExplicitThis)
                sig->callConv |= CorInfoCallConv.CORINFO_CALLCONV_EXPLICITTHIS;
            if (signature.GenericParameterCount != 0)
                sig->callConv |= CorInfoCallConv.CORINFO_CALLCONV_GENERIC;
            sig->_retType = (byte)AsCorInfoType(signature.ReturnType, &sig->retTypeClass);
            sig->retTypeSigClass = ObjectToHandle(signature.ReturnType);
            sig->numArgs = (ushort)signature.Length;
            sig->args = null;                       // the argument index (getArgNext/getArgType)
            sig->sigInst.methInstCount = (uint)signature.GenericParameterCount;
            sig->methodSignature = (MethodSignatureInfo*)ObjectToHandle(signature);
        }

        private static void FillLocalsSignature(LocalVariableDefinition[] locals, CORINFO_SIG_INFO* sig)
        {
            *sig = default;
            sig->callConv = CorInfoCallConv.CORINFO_CALLCONV_DEFAULT;
            sig->_retType = (byte)CorInfoType.CORINFO_TYPE_VOID;
            sig->flags = CorInfoSigInfoFlags.CORINFO_SIGFLAG_IS_LOCAL_SIG;
            sig->numArgs = (ushort)locals.Length;
            sig->methodSignature = (MethodSignatureInfo*)ObjectToHandle(locals);
        }

        private static byte IsIntrinsic(IntPtr self, IntPtr* exception, CORINFO_METHOD_STRUCT_* handle)
        {
            MethodDesc method = HandleToObject(handle);
            return method.IsIntrinsic || IsHardwareIntrinsic(method) ? (byte)1 : (byte)0;
        }

        /// <summary>
        /// As ILC's HardwareIntrinsicHelpers.IsHardwareIntrinsic: every method of an [Intrinsic] class in
        /// System.Runtime.Intrinsics.X86 (or nested in one). Their CoreLib bodies are self-calls the JIT must expand.
        /// </summary>
        private static bool IsHardwareIntrinsic(MethodDesc method)
        {
            TypeDesc owningType = method.OwningType;
            if (!owningType.IsIntrinsic || owningType.HasInstantiation)
                return false;
            var owner = (MetadataType)owningType;
            MetadataType containing = owner.ContainingType;
            string ns = containing?.ContainingType?.GetNamespace() ?? containing?.GetNamespace() ?? owner.GetNamespace();
            return ns == "System.Runtime.Intrinsics.X86";
        }

        private static byte NotifyMethodInfoUsage(IntPtr self, IntPtr* exception, CORINFO_METHOD_STRUCT_* method) => 1;

        private static uint GetMethodAttribs(IntPtr self, IntPtr* exception, CORINFO_METHOD_STRUCT_* handle)
        {
            MethodDesc method = HandleToObject(handle);
            CorInfoFlag result = 0;
            if (method.Signature.IsStatic)
                result |= CorInfoFlag.CORINFO_FLG_STATIC;
            if (method.IsSynchronized)
                result |= CorInfoFlag.CORINFO_FLG_SYNCH;
            if (method.IsIntrinsic || IsHardwareIntrinsic(method))
                result |= CorInfoFlag.CORINFO_FLG_INTRINSIC;
            if (method.IsVirtual)
            {
                result |= CorInfoFlag.CORINFO_FLG_VIRTUAL;
                if (method.IsFinal || method.OwningType is MetadataType { IsSealed: true })
                    result |= CorInfoFlag.CORINFO_FLG_FINAL;
            }
            if (method.IsAbstract)
                result |= CorInfoFlag.CORINFO_FLG_ABSTRACT;
            if (method.IsConstructor || method.IsStaticConstructor)
                result |= CorInfoFlag.CORINFO_FLG_CONSTRUCTOR;
            if (method.IsPInvoke)
                result |= CorInfoFlag.CORINFO_FLG_PINVOKE;
            if (method.IsAggressiveOptimization)
                result |= CorInfoFlag.CORINFO_FLG_AGGRESSIVE_OPT;
            if (method.IsNoInlining || method.IsNoOptimization)
                result |= CorInfoFlag.CORINFO_FLG_DONT_INLINE;
            else if (method.IsAggressiveInlining)
                result |= CorInfoFlag.CORINFO_FLG_FORCEINLINE;
            if (method.IsInternalCall)
                result |= CorInfoFlag.CORINFO_FLG_NOGCCHECK;
            if (method.OwningType.IsDelegate && method.Name.StringEquals("Invoke"))
            {
                // The JIT calls through the delegate's fields itself (offsets in getEEInfo).
                result |= CorInfoFlag.CORINFO_FLG_DELEGATE_INVOKE | CorInfoFlag.CORINFO_FLG_FINAL;
            }
            return (uint)result;
        }

        /// <remarks>Methods compile lazily through their precode (<see cref="MethodEntryPoints"/>).</remarks>
        private static void MethodMustBeLoadedBeforeCodeIsRun(IntPtr self, IntPtr* exception, CORINFO_METHOD_STRUCT_* method) { }

        private static void SetMethodAttribs(IntPtr self, IntPtr* exception, CORINFO_METHOD_STRUCT_* method, CorInfoMethodRuntimeFlags attributes)
        {
            if ((attributes & CorInfoMethodRuntimeFlags.CORINFO_FLG_SWITCHED_TO_OPTIMIZED) != 0 && HandleToObject(method) == s_methodBeingCompiled)
                s_switchedToOptimized = true;
        }

        private static void GetMethodSig(IntPtr self, IntPtr* exception, CORINFO_METHOD_STRUCT_* method, CORINFO_SIG_INFO* sig, CORINFO_CLASS_STRUCT_* memberParent)
            => FillSignature(HandleToObject(method), sig);

        private static byte GetMethodInfo(IntPtr self, IntPtr* exception, CORINFO_METHOD_STRUCT_* handle, CORINFO_METHOD_INFO* info, CORINFO_CONTEXT_STRUCT* context)
        {
            MethodDesc method = HandleToObject(handle);
            MethodIL il = GetMethodIL(method);
            if (il == null)
            {
                *info = default;
                return 0;
            }
            FillMethodInfo(method, il, info);
            return 1;
        }

        private static byte HaveSameMethodDefinition(IntPtr self, IntPtr* exception, CORINFO_METHOD_STRUCT_* first, CORINFO_METHOD_STRUCT_* second)
            => HandleToObject(first).GetTypicalMethodDefinition() == HandleToObject(second).GetTypicalMethodDefinition() ? (byte)1 : (byte)0;

        private static CorInfoInline CanInline(IntPtr self, IntPtr* exception, CORINFO_METHOD_STRUCT_* caller, CORINFO_METHOD_STRUCT_* callee)
        {
            MethodDesc method = HandleToObject(callee);
            // As ILC: an async callee brings suspension points that a non-async method cannot host.
            if (method.IsAsyncCall() && !s_methodBeingCompiled.IsAsyncCall())
                return CorInfoInline.INLINE_FAIL;
            return !method.IsSharedByGenericInstantiations && GetMethodIL(method) != null ? CorInfoInline.INLINE_PASS : CorInfoInline.INLINE_NEVER;
        }

        private static void BeginInlining(IntPtr self, IntPtr* exception, CORINFO_METHOD_STRUCT_* inliner, CORINFO_METHOD_STRUCT_* inlinee) { }

        private static void ReportInliningDecision(IntPtr self, IntPtr* exception, CORINFO_METHOD_STRUCT_* inliner, CORINFO_METHOD_STRUCT_* inlinee, CorInfoInline result, byte* reason) { }

        /// <remarks>As upstream: no implicit tail calls out of the entry point or out of NoInlining methods.</remarks>
        private static byte CanTailCall(IntPtr self, IntPtr* exception, CORINFO_METHOD_STRUCT_* caller, CORINFO_METHOD_STRUCT_* declaredCallee, CORINFO_METHOD_STRUCT_* exactCallee, byte isTailPrefix)
        {
            if (isTailPrefix != 0)
                return 1;
            MethodDesc method = HandleToObject(caller);
            if (method is EcmaMethod ecma && ecma.Module.EntryPoint == method)
                return 0;
            return method.IsNoInlining ? (byte)0 : (byte)1;
        }

        private static void ReportTailCallDecision(IntPtr self, IntPtr* exception, CORINFO_METHOD_STRUCT_* caller, CORINFO_METHOD_STRUCT_* callee, byte isTailPrefix, CorInfoTailCall result, byte* reason) { }

        private static void GetEHInfo(IntPtr self, IntPtr* exception, CORINFO_METHOD_STRUCT_* method, uint index, CORINFO_EH_CLAUSE* clause)
        {
            ILExceptionRegion region = GetMethodIL(HandleToObject(method)).GetExceptionRegions()[index];
            clause->Flags = (CORINFO_EH_CLAUSE_FLAGS)region.Kind;
            clause->TryOffset = (uint)region.TryOffset;
            clause->TryLength = (uint)region.TryLength;
            clause->HandlerOffset = (uint)region.HandlerOffset;
            clause->HandlerLength = (uint)region.HandlerLength;
            clause->ClassTokenOrOffset = (uint)(region.Kind == ILExceptionRegionKind.Filter ? region.FilterOffset : region.ClassToken);
        }

        private static CORINFO_CLASS_STRUCT_* GetMethodClass(IntPtr self, IntPtr* exception, CORINFO_METHOD_STRUCT_* method)
            => ObjectToHandle(HandleToObject(method).OwningType);

        private static uint GetMethodHash(IntPtr self, IntPtr* exception, CORINFO_METHOD_STRUCT_* method)
            => (uint)HandleToObject(method).GetHashCode();

        private static uint GetMethodDefFromMethod(IntPtr self, IntPtr* exception, CORINFO_METHOD_STRUCT_* method)
            => HandleToObject(method).GetTypicalMethodDefinition() is EcmaMethod ecma
                ? (uint)System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(ecma.Handle)
                : 0;

        private static byte* GetMethodNameFromMetadata(IntPtr self, IntPtr* exception, CORINFO_METHOD_STRUCT_* handle,
            byte** className, byte** namespaceName, byte** enclosingClassNames, nuint maxEnclosingClassNames)
        {
            MethodDesc method = HandleToObject(handle);
            if (className != null)
                *className = null;
            if (namespaceName != null)
                *namespaceName = null;
            for (nuint i = 0; i < maxEnclosingClassNames; i++)
                enclosingClassNames[i] = null;

            if (method.GetTypicalMethodDefinition() is not EcmaMethod)
                return null;
            if (method.OwningType is MetadataType owner)
            {
                if (className != null)
                    *className = PinUtf8(owner.GetName());
                // A nested type has no namespace of its own: report the outermost enclosing type's, as upstream does
                // (the JIT finds e.g. Sse41.X64 intrinsics by it).
                string ns = owner.GetNamespace();
                MetadataType containing = owner.ContainingType;
                for (nuint i = 0; containing != null; i++, containing = containing.ContainingType)
                {
                    if (i < maxEnclosingClassNames)
                        enclosingClassNames[i] = PinUtf8(containing.GetName());
                    ns = containing.GetNamespace();
                }
                if (namespaceName != null)
                    *namespaceName = PinUtf8(ns);
            }
            return PinUtf8(method.GetName());
        }

        private static nuint PrintMethodName(IntPtr self, IntPtr* exception, CORINFO_METHOD_STRUCT_* method, byte* buffer, nuint bufferSize, nuint* requiredSize)
            => PrintString(HandleToObject(method).ToString(), buffer, bufferSize, requiredSize);

        /// <summary>The print* callbacks' contract: copy what fits, NUL-terminated, and report the full size.</summary>
        private static nuint PrintString(string text, byte* buffer, nuint bufferSize, nuint* requiredSize)
        {
            if (requiredSize != null)
                *requiredSize = (nuint)text.Length + 1;
            if (bufferSize == 0)
                return 0;
            nuint length = (nuint)text.Length < bufferSize - 1 ? (nuint)text.Length : bufferSize - 1;
            for (nuint i = 0; i < length; i++)
                buffer[i] = text[(int)i] < 0x80 ? (byte)text[(int)i] : (byte)'?';
            buffer[length] = 0;
            return length;
        }

        private static HRESULT GetPgoInstrumentationResults(IntPtr self, IntPtr* exception, CORINFO_METHOD_STRUCT_* method,
            PgoInstrumentationSchema** schema, uint* schemaCount, byte** data, PgoSource* source, bool* dynamicPgo)
        {
            *schema = null;
            *schemaCount = 0;
            *data = null;
            *source = PgoSource.Unknown;
            *dynamicPgo = false;
            return HRESULT.E_NOTIMPL;
        }

        // Argument-list handles are argument indexes into the signature object behind sig->methodSignature.

        private static CORINFO_ARG_LIST_STRUCT_* GetArgNext(IntPtr self, IntPtr* exception, CORINFO_ARG_LIST_STRUCT_* argument)
            => (CORINFO_ARG_LIST_STRUCT_*)((nint)argument + 1);

        private static CorInfoTypeWithMod GetArgType(IntPtr self, IntPtr* exception, CORINFO_SIG_INFO* sig, CORINFO_ARG_LIST_STRUCT_* argument, CORINFO_CLASS_STRUCT_** valueClass)
        {
            TypeDesc type = ArgumentType(sig, argument, out bool pinned);
            CorInfoTypeWithMod result = (CorInfoTypeWithMod)AsCorInfoType(type, valueClass);
            return pinned ? result | CorInfoTypeWithMod.CORINFO_TYPE_MOD_PINNED : result;
        }

        private static CORINFO_CLASS_STRUCT_* GetArgClass(IntPtr self, IntPtr* exception, CORINFO_SIG_INFO* sig, CORINFO_ARG_LIST_STRUCT_* argument)
            => ObjectToHandle(ArgumentType(sig, argument, out _));

        private static TypeDesc ArgumentType(CORINFO_SIG_INFO* sig, CORINFO_ARG_LIST_STRUCT_* argument, out bool pinned)
        {
            int index = (int)(nint)argument;
            object signature = HandleToObject((void*)sig->methodSignature);
            if (signature is MethodSignature method)
            {
                pinned = false;
                return method[index];
            }
            LocalVariableDefinition local = ((LocalVariableDefinition[])signature)[index];
            pinned = local.IsPinned;
            return local.Type;
        }
    }
}
