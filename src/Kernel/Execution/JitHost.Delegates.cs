using System;
using System.Collections.Generic;
using Internal.IL;
using Internal.JitInterface;
using Internal.TypeSystem;
using MethodTable = OsNet.Kernel.Runtime.MethodTable;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Execution.Caching;
using OsNet.Kernel.Runtime.Jit;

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
            DelegateInfo info = Universes.Of(delegateType).GetDelegateInfo(delegateType.GetTypeDefinition());
            int targetParameters = target.Signature.Length + (target.Signature.IsStatic ? 0 : 1);
            bool closed = info.Signature.Length + 1 == targetParameters;
            MetadataType systemDelegate = (MetadataType)delegateType.Context.GetWellKnownType(WellKnownType.MulticastDelegate).BaseType;

            if (!target.Signature.IsStatic)
            {
                if (!closed)
                    return constructor;                 // open instance delegates: not supported yet (the ctor throws)
                return ObjectToHandle(systemDelegate.GetMethod("InitializeClosedInstance"u8, null));
            }

            MethodDesc thunk = info.Thunks[closed ? DelegateThunkKind.ClosedStaticThunk : DelegateThunkKind.OpenStaticThunk];
            if (delegateType is InstantiatedType instantiated)
                thunk = delegateType.Context.GetMethodForInstantiatedType(thunk, instantiated);
            data->pArg3 = MethodEntryPoints.EntryPoint(thunk);
            Note(data->pArg3, SymbolKind.MethodEntry, thunk);
            return ObjectToHandle(systemDelegate.GetMethod(closed ? "InitializeClosedStaticThunk"u8 : "InitializeOpenStaticThunk"u8, null));
        }

        /// <summary>The address <c>ldftn</c> yields: the method's stable entry point.</summary>
        private static void GetFunctionFixedEntryPoint(IntPtr self, IntPtr* exception, CORINFO_METHOD_STRUCT_* method, byte isUnsafeFunctionPointer, CORINFO_CONST_LOOKUP* result)
        {
            MethodDesc target = HandleToObject(method);
            result->accessType = InfoAccessType.IAT_VALUE;
            result->addr = MethodEntryPoints.EntryPoint(target);
            Note(result->addr, SymbolKind.MethodEntry, target);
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

        /// <summary>
        /// A generic virtual method call site's cell (CORINFO_HELP_GVMLOOKUP_FOR_SLOT's argument): the method, and a
        /// small cache of { count, (MethodTable, target)... } for the receiver types seen there. A cache is never
        /// changed once published; a new receiver type publishes a copy with one more entry.
        /// </summary>
        public struct GenericVirtualCell
        {
            public CORINFO_METHOD_STRUCT_* Method;
            public nint* Cache;
        }

        private const int MaxCallSiteTargets = 4;

        public static GenericVirtualCell* NewGenericVirtualCell(MethodDesc method, LoadContext owner)
        {
            var cell = (GenericVirtualCell*)owner.AllocateNative((ulong)sizeof(GenericVirtualCell));
            cell->Method = ObjectToHandle(method);
            return cell;
        }

        /// <summary>CORINFO_HELP_GVMLOOKUP_FOR_SLOT: a generic virtual method's target on <paramref name="obj"/>, named by its cell.</summary>
        public static void* GenericVirtualLookup(void* obj, GenericVirtualCell* cell)
        {
            if (obj == null)
                AppClassLibrary.Throw(AppClassLibrary.CreateRuntimeException(Universes.Of((MethodDesc)HandleToObject(cell->Method)), 8));
            nint methodTable = *(nint*)obj;
            nint* cache = (nint*)System.Threading.Volatile.Read(ref *(nint*)&cell->Cache);
            int count = cache == null ? 0 : (int)cache[0];
            for (int i = 0; i < count; i++)
            {
                if (cache[1 + 2 * i] == methodTable)
                    return (void*)cache[2 + 2 * i];
            }
            void* target = VirtualFunctionPointer(obj, null, cell->Method);
            if (count < MaxCallSiteTargets)
            {
                lock (s_dispatchLock)
                {
                    // Superseded caches are not freed: another CPU may be reading one.
                    cache = cell->Cache;
                    count = cache == null ? 0 : (int)cache[0];
                    if (count < MaxCallSiteTargets)
                    {
                        var copy = (nint*)OsNet.Kernel.Memory.NativeHeap.Allocate((ulong)((3 + 2 * count) * sizeof(nint)));
                        for (int i = 0; i < 2 * count; i++)
                            copy[1 + i] = cache[1 + i];
                        copy[1 + 2 * count] = methodTable;
                        copy[2 + 2 * count] = (nint)target;
                        copy[0] = count + 1;
                        System.Threading.Volatile.Write(ref *(nint*)&cell->Cache, (nint)copy);
                    }
                }
            }
            return target;
        }

        private static readonly System.Threading.Lock s_dispatchLock = new System.Threading.Lock();

        /// <summary>Targets resolved so far by (method handle, MethodTable); entries never change.</summary>
        private static readonly Dictionary<(nint Method, nint MethodTable), nint> s_dispatchTargets = new Dictionary<(nint, nint), nint>();

        /// <summary>
        /// CORINFO_HELP_VIRTUAL_FUNC_PTR, for <c>ldvirtftn</c>: the code a call of <paramref name="method"/> (a JIT-EE
        /// handle embedded in the caller) reaches on <paramref name="obj"/>. Resolved once per receiver type the way
        /// the call itself would be: interface methods through the kernel's dispatch resolver, class virtuals through
        /// the vtable, generic virtual methods through the type system.
        /// </summary>
        public static void* VirtualFunctionPointer(void* obj, MethodTable* declaringType, CORINFO_METHOD_STRUCT_* method)
        {
            if (obj == null)
                AppClassLibrary.Throw(AppClassLibrary.CreateRuntimeException(Universes.Of(HandleToObject(method)), 8));
            var key = ((nint)method, *(nint*)obj);
            lock (s_dispatchLock)
            {
                if (s_dispatchTargets.TryGetValue(key, out nint cached))
                    return (void*)cached;
            }
            void* target = ResolveVirtual(obj, HandleToObject(method));
            lock (s_dispatchLock)
                s_dispatchTargets.TryAdd(key, (nint)target);
            return target;
        }

        private static void* ResolveVirtual(void* obj, MethodDesc target)
        {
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
                AppClassLibrary.Throw(Universes.Of(objectType), "System", "EntryPointNotFoundException", objectType.ToString() + " does not implement " + target.ToString());
            }
            implementation = implementation.MakeInstantiatedMethod(target.Instantiation);
            return implementation.OwningType.IsValueType
                ? MethodEntryPoints.UnboxingStub(implementation)
                : MethodEntryPoints.EntryPoint(implementation);
        }
    }
}
