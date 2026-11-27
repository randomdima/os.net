using System;
using ILCompiler;
using Internal.IL.Stubs;
using Internal.JitInterface;
using Internal.TypeSystem;
using OsNet.Kernel.Execution.Caching;
using OsNet.Kernel.Runtime.Jit;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// Runtime-async methods (.NET 11's async/await done by the JIT and CoreLib instead of compiler-generated state
    /// machines), as ILC's CorInfoImpl serves them: async variants of Task-returning methods, Task-returning thunks
    /// (NativeAotILProvider emits their IL), continuation types, and the resumption stub.
    /// </summary>
    internal static unsafe partial class JitHost
    {
        private static void RegisterAsyncCallbacks()
        {
            Set(JitCallback.getAsyncOtherVariant, (delegate*<IntPtr, IntPtr*, CORINFO_METHOD_STRUCT_*, bool*, CORINFO_METHOD_STRUCT_*>)&GetAsyncOtherVariant);
            Set(JitCallback.getAsyncInfo, (delegate*<IntPtr, IntPtr*, CORINFO_ASYNC_INFO*, void>)&GetAsyncInfo);
            Set(JitCallback.getAwaitReturnCall, (delegate*<IntPtr, IntPtr*, CORINFO_METHOD_STRUCT_*, CORINFO_CONTEXT_STRUCT**, CORINFO_LOOKUP*, CORINFO_METHOD_STRUCT_*>)&GetAwaitReturnCall);
            Set(JitCallback.getContinuationType, (delegate*<IntPtr, IntPtr*, nuint, bool*, nuint, CORINFO_CLASS_STRUCT_*>)&GetContinuationType);
            Set(JitCallback.getAsyncResumptionStub, (delegate*<IntPtr, IntPtr*, void**, CORINFO_METHOD_STRUCT_*>)&GetAsyncResumptionStub);
        }

        /// <summary>As ILC's CorInfoImpl.HasCallableAsyncVariant.</summary>
        private static bool HasCallableAsyncVariant(MethodDesc method)
            => method.GetTypicalMethodDefinition().Signature.ReturnsTaskOrValueTask()
               && !method.OwningType.IsDelegate
               && !(method.OwningType is MetadataType { IsComImport: true });

        /// <summary>The async variant of a Task-returning method, or the Task-returning method of an async variant.</summary>
        private static CORINFO_METHOD_STRUCT_* GetAsyncOtherVariant(IntPtr self, IntPtr* exception, CORINFO_METHOD_STRUCT_* handle, bool* variantIsThunk)
        {
            MethodDesc method = HandleToObject(handle);
            if (method.IsAsyncVariant())
            {
                method = method.GetTargetOfAsyncVariant();
            }
            else if (HasCallableAsyncVariant(method))
            {
                method = method.GetAsyncVariant();
            }
            else
            {
                *variantIsThunk = false;
                return null;
            }
            *variantIsThunk = method.IsAsyncThunk();
            return ObjectToHandle(method);
        }

        private static FieldDesc RequiredField(TypeDesc type, ReadOnlySpan<byte> name)
            => type.GetField(name) ?? throw new MissingFieldException(type.ToString(), System.Text.Encoding.UTF8.GetString(name));

        private static MethodDesc RequiredMethod(TypeDesc type, ReadOnlySpan<byte> name, MethodSignature signature)
            => type.GetMethod(name, signature) ?? throw new MissingMethodException(type.ToString(), System.Text.Encoding.UTF8.GetString(name));

        private static void GetAsyncInfo(IntPtr self, IntPtr* exception, CORINFO_ASYNC_INFO* info)
        {
            DefType continuation = ExecutionEngine.Context.ContinuationType;
            info->continuationClsHnd = ObjectToHandle(continuation);
            info->continuationNextFldHnd = ObjectToHandle(RequiredField(continuation, "Next"u8));
            info->continuationResumeInfoFldHnd = ObjectToHandle(RequiredField(continuation, "ResumeInfo"u8));
            info->continuationStateFldHnd = ObjectToHandle(RequiredField(continuation, "State"u8));
            info->continuationFlagsFldHnd = ObjectToHandle(RequiredField(continuation, "Flags"u8));
            DefType asyncHelpers = ExecutionEngine.Context.SystemModule.GetType("System.Runtime.CompilerServices"u8, "AsyncHelpers"u8);
            info->captureExecutionContextMethHnd = ObjectToHandle(RequiredMethod(asyncHelpers, "CaptureExecutionContext"u8, null));
            info->captureContinuationContextMethHnd = ObjectToHandle(RequiredMethod(asyncHelpers, "CaptureContinuationContext"u8, null));
            info->captureContextsMethHnd = ObjectToHandle(RequiredMethod(asyncHelpers, "CaptureContexts"u8, null));
            info->restoreContextsMethHnd = ObjectToHandle(RequiredMethod(asyncHelpers, "RestoreContexts"u8, null));
            info->restoreContextsOnSuspensionMethHnd = ObjectToHandle(RequiredMethod(asyncHelpers, "RestoreContextsOnSuspension"u8, null));
            info->restoreInlinedFrameContextsMethHnd = ObjectToHandle(RequiredMethod(asyncHelpers, "RestoreInlinedFrameContexts"u8, null));
            info->captureInlinedFrameTransitionWithContinuationContextMethHnd = ObjectToHandle(RequiredMethod(asyncHelpers, "CaptureInlinedFrameTransitionWithContinuationContext"u8, null));
            info->captureInlinedFrameTransitionNoContinuationContextMethHnd = ObjectToHandle(RequiredMethod(asyncHelpers, "CaptureInlinedFrameTransitionNoContinuationContext"u8, null));
            info->captureInlinedFrameTransitionContinueOnThreadPoolMethHnd = ObjectToHandle(RequiredMethod(asyncHelpers, "CaptureInlinedFrameTransitionContinueOnThreadPool"u8, null));
            info->finishSuspensionNoContinuationContextMethHnd = ObjectToHandle(RequiredMethod(asyncHelpers, "FinishSuspensionNoContinuationContext"u8, null));
            info->finishSuspensionWithContinuationContextMethHnd = ObjectToHandle(RequiredMethod(asyncHelpers, "FinishSuspensionWithContinuationContext"u8, null));
        }

        /// <summary>
        /// What an async-version thunk tail-awaits: <c>AsyncHelpers.TransparentAwait</c> over the Task-returning
        /// method's result type. Exact instantiation, so no instantiation argument is needed.
        /// </summary>
        private static CORINFO_METHOD_STRUCT_* GetAwaitReturnCall(IntPtr self, IntPtr* exception, CORINFO_METHOD_STRUCT_* callerHandle,
            CORINFO_CONTEXT_STRUCT** contextHandle, CORINFO_LOOKUP* instArg)
        {
            *instArg = default;
            instArg->constLookup.accessType = InfoAccessType.IAT_VALUE;
            MethodDesc caller = HandleToObject(callerHandle);
            MethodDesc taskReturningMethod = caller.GetTargetOfAsyncVariant();
            bool isValueTask = taskReturningMethod.Signature.ReturnType.IsValueType;
            TypeSystemContext context = caller.Context;
            DefType asyncHelpers = context.SystemModule.GetType("System.Runtime.CompilerServices"u8, "AsyncHelpers"u8);
            TypeDesc returnType = caller.Signature.ReturnType;
            MethodDesc result;
            if (returnType.IsVoid)
            {
                TypeDesc parameter = context.SystemModule.GetType("System.Threading.Tasks"u8, isValueTask ? "ValueTask"u8 : "Task"u8);
                var signature = new MethodSignature(MethodSignatureFlags.Static, 0, context.GetWellKnownType(WellKnownType.Void), [parameter]);
                result = RequiredMethod(asyncHelpers, "TransparentAwait"u8, signature);
            }
            else
            {
                TypeDesc variable = context.GetSignatureVariable(0, method: true);
                TypeDesc parameter = context.SystemModule.GetType("System.Threading.Tasks"u8, isValueTask ? "ValueTask`1"u8 : "Task`1"u8).MakeInstantiatedType(variable);
                var signature = new MethodSignature(MethodSignatureFlags.Static, 1, variable, [parameter]);
                result = RequiredMethod(asyncHelpers, "TransparentAwait"u8, signature).MakeInstantiatedMethod(returnType);
            }
            *contextHandle = ContextFromMethod(result);
            return ObjectToHandle(result);
        }

        /// <summary>A continuation type with the given GC layout (ILC's AsyncContinuationType); its MethodTable is built on use.</summary>
        private static CORINFO_CLASS_STRUCT_* GetContinuationType(IntPtr self, IntPtr* exception, nuint dataSize, bool* objRefs, nuint objRefsSize)
        {
            var builder = new GCPointerMapBuilder((int)dataSize, sizeof(void*));
            for (nuint i = 0; i < objRefsSize; i++)
            {
                if (objRefs[i])
                    builder.MarkGCPointer((int)i * sizeof(void*));
            }
            return ObjectToHandle(ExecutionEngine.Context.GetContinuationType(builder.ToGCMap()));
        }

        /// <summary>The resumption stub of the method being compiled (ILC's AsyncResumptionStub), by its entry point.</summary>
        private static CORINFO_METHOD_STRUCT_* GetAsyncResumptionStub(IntPtr self, IntPtr* exception, void** entryPoint)
        {
            CompilerTypeSystemContext context = ExecutionEngine.Context;
            MethodDesc stub = context.GetAsyncResumptionStub(s_methodBeingCompiled, context.GeneratedAssembly.GetGlobalModuleType());
            *entryPoint = MethodEntryPoints.EntryPoint(stub);
            Note(*entryPoint, SymbolKind.MethodEntry, stub);
            return ObjectToHandle(stub);
        }
    }
}
