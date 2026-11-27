using System;
using System.Collections.Generic;
using System.Runtime;
using System.Runtime.CompilerServices;
using Internal.IL;
using Internal.JitInterface;
using Internal.TypeSystem;
using OsNet.Kernel.Execution.Caching;
using OsNet.Kernel.Runtime;
using OsNet.Kernel.Runtime.Jit;

namespace OsNet.Kernel.Execution
{
    /// <summary>Objects: class layout, fields, allocation, string literals and runtime helpers.</summary>
    internal static unsafe partial class JitHost
    {
        [RuntimeImport("RhpNewFast"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void NewFast();
        [RuntimeImport("RhpNewFinalizable"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void NewFinalizable();
        [RuntimeImport("RhpNewArrayFast"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void NewArrayFast();
        [RuntimeImport("RhpNewPtrArrayFast"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void NewPtrArrayFast();
        [RuntimeImport("RhpAssignRef"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void AssignRef();
        [RuntimeImport("RhpCheckedAssignRef"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void CheckedAssignRef();
        [RuntimeImport("RhpThrowEx"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void ThrowEx();
        [RuntimeImport("RhpThrowExact"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void ThrowExact();
        [RuntimeImport("RhpRethrow"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void Rethrow();
        [RuntimeImport("RhpStackProbe"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void StackProbe();
        [RuntimeImport("RhpInterfaceDispatch"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void InterfaceDispatch();
        [RuntimeImport("RhpReversePInvoke"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void ReversePInvoke();
        [RuntimeImport("RhpReversePInvokeReturn"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void ReversePInvokeReturn();
        [RuntimeImport("RhpFallbackFailFast"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void FallbackFailFast();
        [RuntimeImport("RhpGcPoll"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void GcPoll();
        [RuntimeImport("memset"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void NativeMemset();

        private static void RegisterObjectCallbacks()
        {
            Set(JitCallback.getClassSize, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, uint>)&GetClassSize);
            Set(JitCallback.getHeapClassSize, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, uint>)&GetHeapClassSize);
            Set(JitCallback.getClassAlignmentRequirement, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, byte, uint>)&GetClassAlignmentRequirement);
            Set(JitCallback.getClassGClayout, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, byte*, uint>)&GetClassGCLayout);
            Set(JitCallback.getClassNumInstanceFields, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, uint>)&GetClassNumInstanceFields);
            Set(JitCallback.getTypeLayout, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, CORINFO_TYPE_LAYOUT_NODE*, nuint*, GetTypeLayoutResult>)&GetTypeLayout);
            Set(JitCallback.getSystemVAmd64PassStructInRegisterDescriptor, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, SYSTEMV_AMD64_CORINFO_STRUCT_REG_PASSING_DESCRIPTOR*, byte>)&GetSystemVAmd64PassStructInRegisterDescriptor);
            Set(JitCallback.getFieldInfo, (delegate*<IntPtr, IntPtr*, CORINFO_RESOLVED_TOKEN*, CORINFO_METHOD_STRUCT_*, CORINFO_ACCESS_FLAGS, CORINFO_FIELD_INFO*, void>)&GetFieldInfo);
            Set(JitCallback.isFieldStatic, (delegate*<IntPtr, IntPtr*, CORINFO_FIELD_STRUCT_*, byte>)&IsFieldStatic);
            Set(JitCallback.getStaticFieldContent, (delegate*<IntPtr, IntPtr*, CORINFO_FIELD_STRUCT_*, byte*, int, int, byte, byte>)&GetStaticFieldContent);
            Set(JitCallback.getStaticFieldCurrentClass, (delegate*<IntPtr, IntPtr*, CORINFO_FIELD_STRUCT_*, byte*, CORINFO_CLASS_STRUCT_*>)&GetStaticFieldCurrentClass);
            Set(JitCallback.getIsClassInitedFlagAddress, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, CORINFO_CONST_LOOKUP*, int*, byte>)&GetIsClassInitedFlagAddress);
            Set(JitCallback.getStaticBaseAddress, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, byte, CORINFO_CONST_LOOKUP*, byte>)&GetStaticBaseAddress);
            Set(JitCallback.getArrayInitializationData, (delegate*<IntPtr, IntPtr*, CORINFO_FIELD_STRUCT_*, uint, void*>)&GetArrayInitializationData);
            Set(JitCallback.getSharedCCtorHelper, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, CorInfoHelpFunc>)&GetSharedCCtorHelper);
            Set(JitCallback.getFieldInClass, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, int, CORINFO_FIELD_STRUCT_*>)&GetFieldInClass);
            Set(JitCallback.getFieldOffset, (delegate*<IntPtr, IntPtr*, CORINFO_FIELD_STRUCT_*, uint>)&GetFieldOffset);
            Set(JitCallback.getFieldType, (delegate*<IntPtr, IntPtr*, CORINFO_FIELD_STRUCT_*, CORINFO_CLASS_STRUCT_**, CORINFO_CLASS_STRUCT_*, CorInfoType>)&GetFieldType);
            Set(JitCallback.getFieldClass, (delegate*<IntPtr, IntPtr*, CORINFO_FIELD_STRUCT_*, CORINFO_CLASS_STRUCT_*>)&GetFieldClass);
            Set(JitCallback.isSDArray, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, byte>)&IsSDArray);
            Set(JitCallback.getArrayRank, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, uint>)&GetArrayRank);
            Set(JitCallback.getChildType, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, CORINFO_CLASS_STRUCT_**, CorInfoType>)&GetChildType);
            Set(JitCallback.getParentType, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, CORINFO_CLASS_STRUCT_*>)&GetParentType);
            Set(JitCallback.embedClassHandle, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, void**, CORINFO_CLASS_STRUCT_*>)&EmbedClassHandle);
            Set(JitCallback.getTokenTypeAsHandle, (delegate*<IntPtr, IntPtr*, CORINFO_RESOLVED_TOKEN*, CORINFO_CLASS_STRUCT_*>)&GetTokenTypeAsHandle);
            Set(JitCallback.embedGenericHandle, (delegate*<IntPtr, IntPtr*, CORINFO_RESOLVED_TOKEN*, byte, CORINFO_METHOD_STRUCT_*, CORINFO_GENERICHANDLE_RESULT*, void>)&EmbedGenericHandle);
            Set(JitCallback.expandRawHandleIntrinsic, (delegate*<IntPtr, IntPtr*, CORINFO_RESOLVED_TOKEN*, CORINFO_METHOD_STRUCT_*, CORINFO_GENERICHANDLE_RESULT*, void>)&ExpandRawHandleIntrinsic);
            Set(JitCallback.getNewHelper, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, bool*, CorInfoHelpFunc>)&GetNewHelper);
            Set(JitCallback.getNewArrHelper, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, CorInfoHelpFunc>)&GetNewArrHelper);
            Set(JitCallback.canAllocateOnStack, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, byte>)&CanAllocateOnStack);
            Set(JitCallback.getHelperFtn, (delegate*<IntPtr, IntPtr*, CorInfoHelpFunc, CORINFO_CONST_LOOKUP*, CORINFO_METHOD_STRUCT_**, void>)&GetHelperFtn);
            Set(JitCallback.getStringLiteral, (delegate*<IntPtr, IntPtr*, CORINFO_MODULE_STRUCT_*, uint, char*, int, int, int>)&GetStringLiteral);
            Set(JitCallback.constructStringLiteral, (delegate*<IntPtr, IntPtr*, CORINFO_MODULE_STRUCT_*, uint, void**, InfoAccessType>)&ConstructStringLiteral);
            Set(JitCallback.getMethodVTableOffset, (delegate*<IntPtr, IntPtr*, CORINFO_METHOD_STRUCT_*, uint*, uint*, bool*, void>)&GetMethodVTableOffset);
            Set(JitCallback.getExactClasses, (delegate*<IntPtr, IntPtr*, CORINFO_CLASS_STRUCT_*, int, CORINFO_CLASS_STRUCT_**, int>)&GetExactClasses);
            Set(JitCallback.resolveVirtualMethod, (delegate*<IntPtr, IntPtr*, CORINFO_DEVIRTUALIZATION_INFO*, byte>)&ResolveVirtualMethod);
        }

        // ---- class layout ----

        private static uint GetClassSize(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* type)
            => (uint)HandleToObject(type).GetElementSize().AsInt;

        private static uint GetHeapClassSize(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* type)
            => (uint)((DefType)HandleToObject(type)).InstanceByteCount.AsInt;

        private static uint GetClassAlignmentRequirement(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* type, byte doubleAlignHint)
            => (uint)((DefType)HandleToObject(type)).InstanceFieldAlignment.AsInt;

        private static uint GetClassGCLayout(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* handle, byte* gcPointers)
        {
            var type = (MetadataType)HandleToObject(handle);
            int size = type.IsValueType ? type.GetElementSize().AsInt : type.InstanceByteCount.AsInt;
            new Span<byte>(gcPointers, (size + sizeof(void*) - 1) / sizeof(void*)).Clear();
            return type.ContainsGCPointers || type.IsByRefLike ? (uint)GatherClassGCLayout(type, gcPointers) : 0;
        }

        /// <summary>Marks each pointer-sized slot of <paramref name="type"/>'s instance data (upstream GatherClassGCLayout).</summary>
        private static int GatherClassGCLayout(MetadataType type, byte* gcPointers)
        {
            int count = 0;
            if (type.BaseType is { ContainsGCPointers: true } baseType)
                count += GatherClassGCLayout(baseType, gcPointers);
            foreach (FieldDesc field in type.GetFields())
            {
                if (field.IsStatic)
                    continue;
                TypeDesc fieldType = field.FieldType;
                byte* slot = gcPointers + field.Offset.AsInt / sizeof(void*);
                if (fieldType.IsValueType)
                {
                    var fieldDefType = (MetadataType)fieldType;
                    if (fieldDefType.ContainsGCPointers || fieldDefType.IsByRefLike)
                        count += GatherClassGCLayout(fieldDefType, slot);
                }
                else if (fieldType.IsGCPointer)
                {
                    *slot = (byte)CorInfoGCType.TYPE_GC_REF;
                    count++;
                }
                else if (fieldType.IsByRef)
                {
                    *slot = (byte)CorInfoGCType.TYPE_GC_BYREF;
                    count++;
                }

                if (type.IsInlineArray)
                {
                    // One element field, repeated: copy its pattern across the whole array.
                    if (count > 0)
                    {
                        int totalSlots = type.GetElementSize().AsInt / sizeof(void*);
                        int elementSlots = fieldType.GetElementSize().AsInt / sizeof(void*);
                        int perElement = count;
                        for (int offset = elementSlots; offset < totalSlots; offset += elementSlots)
                        {
                            Buffer.MemoryCopy(gcPointers, gcPointers + offset, elementSlots, elementSlots);
                            count += perElement;
                        }
                    }
                    break;
                }
            }
            return count;
        }

        private static uint GetClassNumInstanceFields(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* type)
        {
            uint count = 0;
            foreach (FieldDesc field in HandleToObject(type).GetFields())
            {
                if (!field.IsStatic)
                    count++;
            }
            return count;
        }

        /// <remarks>Not described: the JIT then does not promote the struct's fields independently (physical promotion).</remarks>
        private static GetTypeLayoutResult GetTypeLayout(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* type, CORINFO_TYPE_LAYOUT_NODE* nodes, nuint* nodeCount)
            => GetTypeLayoutResult.Failure;

        private static byte GetSystemVAmd64PassStructInRegisterDescriptor(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* type,
            SYSTEMV_AMD64_CORINFO_STRUCT_REG_PASSING_DESCRIPTOR* descriptor)
        {
            SystemVStructClassificator.GetSystemVAmd64PassStructInRegisterDescriptor(HandleToObject(type), out *descriptor);
            return 1;
        }

        // ---- fields ----

        private static void GetFieldInfo(IntPtr self, IntPtr* exception, CORINFO_RESOLVED_TOKEN* token, CORINFO_METHOD_STRUCT_* caller,
            CORINFO_ACCESS_FLAGS flags, CORINFO_FIELD_INFO* result)
        {
            FieldDesc field = HandleToObject(token->hField);
            *result = default;
            result->fieldType = AsCorInfoType(field.FieldType, &result->structType);
            result->accessAllowed = CorInfoIsAccessAllowedResult.CORINFO_ACCESS_ALLOWED;
            if (!field.IsStatic)
            {
                result->fieldAccessor = CORINFO_FIELD_ACCESSOR.CORINFO_FIELD_INSTANCE;
                result->offset = (uint)field.Offset.AsInt;
                return;
            }
            if (field.IsThreadStatic)
            {
                // The JIT calls the thread-static base helper with the class's MethodTable, then adds the offset.
                result->fieldAccessor = CORINFO_FIELD_ACCESSOR.CORINFO_FIELD_STATIC_SHARED_STATIC_HELPER;
                result->fieldFlags = CORINFO_FIELD_FLAGS.CORINFO_FLG_FIELD_STATIC;
                result->helper = field.HasGCStaticBase
                    ? CorInfoHelpFunc.CORINFO_HELP_GET_GCTHREADSTATIC_BASE
                    : CorInfoHelpFunc.CORINFO_HELP_GET_NONGCTHREADSTATIC_BASE;
                result->offset = (uint)field.Offset.AsInt;
                return;
            }

            // Statics live at fixed addresses (allocated now); a type with a class constructor makes the JIT call
            // initClass and, if told to, the static-base helper first. Whether the constructor already ran is not
            // asked: the code may be cached and run in a boot where it has not.
            result->fieldAccessor = CORINFO_FIELD_ACCESSOR.CORINFO_FIELD_STATIC_ADDRESS;
            result->fieldFlags = CORINFO_FIELD_FLAGS.CORINFO_FLG_FIELD_STATIC;
            if (field.HasRva)
                result->fieldFlags |= CORINFO_FIELD_FLAGS.CORINFO_FLG_FIELD_UNMANAGED;
            else if (field.OwningType.HasStaticConstructor)
                result->fieldFlags |= CORINFO_FIELD_FLAGS.CORINFO_FLG_FIELD_INITCLASS;
            if (field.IsInitOnly)
                result->fieldFlags |= CORINFO_FIELD_FLAGS.CORINFO_FLG_FIELD_FINAL;
            result->fieldLookup.accessType = InfoAccessType.IAT_VALUE;
            result->fieldLookup.addr = Statics.FieldAddress(field);
            Note(result->fieldLookup.addr, SymbolKind.StaticField, field);
        }

        /// <summary>The <paramref name="index"/>-th instance field, in metadata order.</summary>
        private static CORINFO_FIELD_STRUCT_* GetFieldInClass(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* type, int index)
        {
            int found = -1;
            foreach (FieldDesc field in HandleToObject(type).GetFields())
            {
                if (!field.IsStatic && ++found == index)
                    return ObjectToHandle(field);
            }
            throw new InvalidOperationException("no instance field " + index.ToString() + " in " + HandleToObject(type).ToString());
        }

        private static byte IsFieldStatic(IntPtr self, IntPtr* exception, CORINFO_FIELD_STRUCT_* field)
            => HandleToObject(field).IsStatic ? (byte)1 : (byte)0;

        /// <remarks>No folding of static readonly values yet: the JIT reads them at run time.</remarks>
        private static byte GetStaticFieldContent(IntPtr self, IntPtr* exception, CORINFO_FIELD_STRUCT_* field, byte* buffer, int bufferSize, int valueOffset, byte ignoreMovableObjects) => 0;

        /// <remarks>Unknown: no devirtualization from the current value of static readonly fields.</remarks>
        private static CORINFO_CLASS_STRUCT_* GetStaticFieldCurrentClass(IntPtr self, IntPtr* exception, CORINFO_FIELD_STRUCT_* field, byte* isSpeculative)
        {
            if (isSpeculative != null)
                *isSpeculative = 0;
            return null;
        }

        /// <summary>
        /// As ILC: the class construction context just before the non-GC statics, which the JIT tests inline (0 once
        /// initialized; NativeAOT ABI) so the static-base helper is called only until the constructor has run.
        /// </summary>
        private static byte GetIsClassInitedFlagAddress(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* type, CORINFO_CONST_LOOKUP* address, int* offset)
        {
            TypeDesc owner = HandleToObject(type);
            if (!Statics.TryGetInlineInitialization(owner, gcStatics: false, out void* context, out void* nonGCBase))
                return 0;
            address->accessType = InfoAccessType.IAT_VALUE;
            address->addr = nonGCBase;
            Note(nonGCBase, SymbolKind.StaticBase, owner, 0);
            *offset = (int)((byte*)context - (byte*)nonGCBase);
            return 1;
        }

        /// <summary>The statics base the JIT uses once the inline initialization check passes; statics never move.</summary>
        private static byte GetStaticBaseAddress(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* type, byte isGC, CORINFO_CONST_LOOKUP* address)
        {
            TypeDesc owner = HandleToObject(type);
            if (!Statics.TryGetInlineInitialization(owner, isGC != 0, out _, out void* staticBase))
                return 0;
            address->accessType = InfoAccessType.IAT_VALUE;
            address->addr = staticBase;
            Note(staticBase, SymbolKind.StaticBase, owner, isGC != 0 ? 1 : 0);
            return 1;
        }

        /// <summary><c>RuntimeHelpers.InitializeArray</c>: the RVA data the JIT copies into a new array.</summary>
        private static void* GetArrayInitializationData(IntPtr self, IntPtr* exception, CORINFO_FIELD_STRUCT_* handle, uint size)
        {
            FieldDesc field = HandleToObject(handle);
            if (!field.HasRva)
                return null;
            void* data = Statics.FieldAddress(field);
            Note(data, SymbolKind.StaticField, field);
            return data;
        }

        private static CorInfoHelpFunc GetSharedCCtorHelper(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* type)
            => CorInfoHelpFunc.CORINFO_HELP_GET_NONGCSTATIC_BASE;

        private static uint GetFieldOffset(IntPtr self, IntPtr* exception, CORINFO_FIELD_STRUCT_* field)
            => (uint)HandleToObject(field).Offset.AsInt;

        private static CorInfoType GetFieldType(IntPtr self, IntPtr* exception, CORINFO_FIELD_STRUCT_* field, CORINFO_CLASS_STRUCT_** structType, CORINFO_CLASS_STRUCT_* owner)
        {
            CORINFO_CLASS_STRUCT_* ignored;
            return AsCorInfoType(HandleToObject(field).FieldType, structType != null ? structType : &ignored);
        }

        private static CORINFO_CLASS_STRUCT_* GetFieldClass(IntPtr self, IntPtr* exception, CORINFO_FIELD_STRUCT_* field)
            => ObjectToHandle(HandleToObject(field).OwningType);

        // ---- arrays and type relationships ----

        private static byte IsSDArray(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* type)
            => HandleToObject(type).IsSzArray ? (byte)1 : (byte)0;

        private static uint GetArrayRank(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* type)
            => HandleToObject(type) is ArrayType array ? (uint)array.Rank : 0;

        private static CorInfoType GetChildType(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* handle, CORINFO_CLASS_STRUCT_** childClass)
        {
            *childClass = null;
            TypeDesc type = HandleToObject(handle);
            if (!type.IsParameterizedType)
                return CorInfoType.CORINFO_TYPE_UNDEF;
            TypeDesc element = ((ParameterizedType)type).ParameterType;
            CorInfoType result = AsCorInfoType(element, out TypeDesc nonPrimitive);
            if (result == CorInfoType.CORINFO_TYPE_VALUECLASS || result == CorInfoType.CORINFO_TYPE_CLASS)
                *childClass = ObjectToHandle(nonPrimitive);
            return result;
        }

        private static CORINFO_CLASS_STRUCT_* GetParentType(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* type)
        {
            TypeDesc parent = HandleToObject(type).BaseType;
            return parent == null ? null : ObjectToHandle(parent);
        }

        // ---- runtime handles and allocation ----

        /// <summary>Code embeds a class as its runtime MethodTable.</summary>
        private static CORINFO_CLASS_STRUCT_* EmbedClassHandle(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* type, void** indirection)
        {
            *indirection = null;
            return (CORINFO_CLASS_STRUCT_*)MethodTableOf(HandleToObject(type));
        }

        /// <summary>A type's MethodTable, noted for the cache.</summary>
        private static MethodTable* MethodTableOf(TypeDesc type)
        {
            MethodTable* methodTable = RuntimeTypes.Get(type);
            Note(methodTable, SymbolKind.MethodTable, type);
            return methodTable;
        }

        /// <summary>The handle type <c>ldtoken</c> pushes: RuntimeTypeHandle, RuntimeMethodHandle or RuntimeFieldHandle.</summary>
        private static CORINFO_CLASS_STRUCT_* GetTokenTypeAsHandle(IntPtr self, IntPtr* exception, CORINFO_RESOLVED_TOKEN* token)
        {
            WellKnownType type = token->hMethod != null ? WellKnownType.RuntimeMethodHandle
                : token->hField != null ? WellKnownType.RuntimeFieldHandle
                : WellKnownType.RuntimeTypeHandle;
            return ObjectToHandle(Compiling.GetWellKnownType(type));
        }

        /// <remarks>
        /// No shared generics yet, so every handle is a compile-time constant. Method and field handles are the
        /// JIT-EE handles themselves: enough for <c>RuntimeHelpers.InitializeArray</c>, which the JIT expands
        /// inline, but not yet for reflection over them.
        /// </remarks>
        private static void EmbedGenericHandle(IntPtr self, IntPtr* exception, CORINFO_RESOLVED_TOKEN* token, byte embedParent,
            CORINFO_METHOD_STRUCT_* caller, CORINFO_GENERICHANDLE_RESULT* result)
        {
            *result = default;
            result->lookup.lookupKind.needsRuntimeLookup = false;
            result->lookup.constLookup.accessType = InfoAccessType.IAT_VALUE;
            if (embedParent == 0 && token->hMethod != null)
            {
                // The JIT handle itself: ldvirtftn passes it to CORINFO_HELP_VIRTUAL_FUNC_PTR, and ldtoken to
                // CORINFO_HELP_METHODDESC_TO_STUBRUNTIMEMETHOD, which makes the RuntimeMethodHandle.
                result->handleType = CorInfoGenericHandleType.CORINFO_HANDLETYPE_METHOD;
                result->compileTimeHandle = (CORINFO_GENERIC_STRUCT_*)token->hMethod;
                result->lookup.constLookup.handle = (CORINFO_GENERIC_STRUCT_*)token->hMethod;
                Note(token->hMethod, SymbolKind.MethodHandle, HandleToObject(token->hMethod));
                return;
            }
            if (embedParent == 0 && token->hField != null)
            {
                result->handleType = CorInfoGenericHandleType.CORINFO_HANDLETYPE_FIELD;
                result->compileTimeHandle = (CORINFO_GENERIC_STRUCT_*)token->hField;
                result->lookup.constLookup.handle = (CORINFO_GENERIC_STRUCT_*)token->hField;
                Note(token->hField, SymbolKind.FieldHandle, HandleToObject(token->hField));
                return;
            }
            result->handleType = CorInfoGenericHandleType.CORINFO_HANDLETYPE_CLASS;
            result->compileTimeHandle = (CORINFO_GENERIC_STRUCT_*)token->hClass;
            result->lookup.lookupKind.needsRuntimeLookup = false;
            result->lookup.constLookup.accessType = InfoAccessType.IAT_VALUE;
            result->lookup.constLookup.handle = (CORINFO_GENERIC_STRUCT_*)MethodTableOf(HandleToObject(token->hClass));
        }

        /// <summary>
        /// NativeAOT's raw-handle intrinsics (CorInfoImpl.RyuJit expandRawHandleIntrinsic): <c>MethodTable.Of&lt;T&gt;()</c>
        /// and <c>EETypePtrOf&lt;T&gt;()</c> become T's MethodTable, <c>DefaultConstructorOf&lt;T&gt;()</c> its default
        /// constructor's entry point, <c>Activator.AllocatorOf&lt;T&gt;()</c> the allocation helper for T.
        /// </summary>
        /// <remarks>The token arrives unresolved: as upstream, it is resolved again from its scope.</remarks>
        private static void ExpandRawHandleIntrinsic(IntPtr self, IntPtr* exception, CORINFO_RESOLVED_TOKEN* token, CORINFO_METHOD_STRUCT_* caller, CORINFO_GENERICHANDLE_RESULT* result)
        {
            var method = (MethodDesc)HandleToObject(token->tokenScope).GetObject((int)token->token);
            TypeDesc type = method.Instantiation[0];
            *result = default;
            result->lookup.lookupKind.needsRuntimeLookup = false;
            result->lookup.constLookup.accessType = InfoAccessType.IAT_VALUE;
            if (method.Name.StringEquals("Of") || method.Name.StringEquals("EETypePtrOf"))
            {
                result->handleType = CorInfoGenericHandleType.CORINFO_HANDLETYPE_CLASS;
                result->lookup.constLookup.handle = (CORINFO_GENERIC_STRUCT_*)MethodTableOf(type);
            }
            else if (method.Name.StringEquals("DefaultConstructorOf"))
            {
                MethodDesc constructor = type.GetDefaultConstructor()
                    ?? throw new NotSupportedException("no default constructor: " + type.ToString());
                result->handleType = CorInfoGenericHandleType.CORINFO_HANDLETYPE_METHOD;
                result->lookup.constLookup.handle = (CORINFO_GENERIC_STRUCT_*)MethodEntryPoints.EntryPoint(constructor);
                Note(result->lookup.constLookup.handle, SymbolKind.MethodEntry, constructor);
            }
            else if (method.Name.StringEquals("AllocatorOf"))
            {
                // ILC's ObjectAllocator lookup: the allocation helper for the type, called with its MethodTable.
                result->handleType = CorInfoGenericHandleType.CORINFO_HANDLETYPE_UNKNOWN;
                result->lookup.constLookup.handle = type.HasFinalizer
                    ? (CORINFO_GENERIC_STRUCT_*)(delegate*<void>)&NewFinalizable
                    : (CORINFO_GENERIC_STRUCT_*)(delegate*<void>)&NewFast;
            }
            else
            {
                throw new NotSupportedException("raw handle intrinsic not supported: " + method.ToString());
            }
        }

        private static CorInfoHelpFunc GetNewHelper(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* type, bool* hasSideEffects)
        {
            bool finalizable = HandleToObject(type).HasFinalizer;
            *hasSideEffects = finalizable;
            return finalizable ? CorInfoHelpFunc.CORINFO_HELP_NEWSFAST_FINALIZE : CorInfoHelpFunc.CORINFO_HELP_NEWSFAST;
        }

        private static CorInfoHelpFunc GetNewArrHelper(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* type)
            => ((ArrayType)HandleToObject(type)).ElementType.IsGCPointer
                ? CorInfoHelpFunc.CORINFO_HELP_NEWARR_1_PTR
                : CorInfoHelpFunc.CORINFO_HELP_NEWARR_1_VC;

        /// <remarks>Stack allocation would need precise GC info for the frame; the GC scans stacks conservatively and does not trace through them.</remarks>
        private static byte CanAllocateOnStack(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* type) => 0;

        /// <summary>
        /// Runtime helpers: the kernel's runtime exports where ILC binds to them by name, and methods of the app
        /// domain's own CoreLib where ILC binds to managed code (JitHelper.GetEntryPoint).
        /// </summary>
        private static void GetHelperFtn(IntPtr self, IntPtr* exception, CorInfoHelpFunc helper, CORINFO_CONST_LOOKUP* entryPoint, CORINFO_METHOD_STRUCT_** method)
        {
            entryPoint->accessType = InfoAccessType.IAT_VALUE;
            entryPoint->addr = HelperAddress(Compiling, helper);
            Note(entryPoint->addr, SymbolKind.Helper, null, (long)helper);
            if (method != null)
                *method = null;
        }

        /// <summary>Where calls to <paramref name="helper"/> go from code of <paramref name="universe"/>.</summary>
        /// <remarks>Resolved once per universe (the CoreLib ones need a type-system lookup); racing threads resolve the same.</remarks>
        public static void* HelperAddress(AppTypeSystemContext universe, CorInfoHelpFunc helper)
        {
            void*[] helpers = universe.Helpers;
            if ((uint)helper >= (uint)helpers.Length)
                throw new NotSupportedException("JIT helper out of range");
            void* target = helpers[(int)helper];
            if (target == null)
                helpers[(int)helper] = target = HelperTarget(universe, helper);
            return target;
        }

        private static void* HelperTarget(AppTypeSystemContext universe, CorInfoHelpFunc helper)
        {
            void* CoreLibEntryPoint(string typeNamespace, string typeName, string methodName)
                => MethodEntryPoints.EntryPoint(universe.CoreLibMethod(typeNamespace, typeName, methodName));

            return helper switch
            {
                CorInfoHelpFunc.CORINFO_HELP_NEWSFAST => (delegate*<void>)&NewFast,
                CorInfoHelpFunc.CORINFO_HELP_NEWSFAST_FINALIZE => (delegate*<void>)&NewFinalizable,
                CorInfoHelpFunc.CORINFO_HELP_NEWARR_1_VC => (delegate*<void>)&NewArrayFast,
                CorInfoHelpFunc.CORINFO_HELP_NEWARR_1_DIRECT => (delegate*<void>)&NewArrayFast,
                CorInfoHelpFunc.CORINFO_HELP_NEWARR_1_PTR => (delegate*<void>)&NewPtrArrayFast,
                CorInfoHelpFunc.CORINFO_HELP_ASSIGN_REF => (delegate*<void>)&AssignRef,
                CorInfoHelpFunc.CORINFO_HELP_CHECKED_ASSIGN_REF => (delegate*<void>)&CheckedAssignRef,
                CorInfoHelpFunc.CORINFO_HELP_THROW => (delegate*<void>)&ThrowEx,
                CorInfoHelpFunc.CORINFO_HELP_RETHROW => (delegate*<void>)&Rethrow,
                CorInfoHelpFunc.CORINFO_HELP_THROWEXACT => (delegate*<void>)&ThrowExact,
                // Synchronized methods (ILC's JitHelper): the lock is `this`, or for static methods the type's Type object.
                CorInfoHelpFunc.CORINFO_HELP_MON_ENTER => CoreLibEntryPoint("System.Threading", "Monitor", "SynchronizedMethodEnter"),
                CorInfoHelpFunc.CORINFO_HELP_MON_EXIT => CoreLibEntryPoint("System.Threading", "Monitor", "SynchronizedMethodExit"),
                CorInfoHelpFunc.CORINFO_HELP_GETSYNCFROMCLASSHANDLE => CoreLibEntryPoint("System", "Type", "GetTypeFromMethodTable"),
                CorInfoHelpFunc.CORINFO_HELP_INTERFACEDISPATCH_FOR_SLOT => (delegate*<void>)&InterfaceDispatch,
                CorInfoHelpFunc.CORINFO_HELP_GVMLOOKUP_FOR_SLOT => (delegate*<void*, GenericVirtualCell*, void*>)&GenericVirtualLookup,
                CorInfoHelpFunc.CORINFO_HELP_VIRTUAL_FUNC_PTR => (delegate*<void*, MethodTable*, CORINFO_METHOD_STRUCT_*, void*>)&VirtualFunctionPointer,
                CorInfoHelpFunc.CORINFO_HELP_JIT_REVERSE_PINVOKE_ENTER => (delegate*<void>)&ReversePInvoke,
                CorInfoHelpFunc.CORINFO_HELP_JIT_REVERSE_PINVOKE_EXIT => (delegate*<void>)&ReversePInvokeReturn,
                CorInfoHelpFunc.CORINFO_HELP_FAIL_FAST => (delegate*<void>)&FallbackFailFast,
                CorInfoHelpFunc.CORINFO_HELP_POLL_GC => (delegate*<void>)&GcPoll,
                CorInfoHelpFunc.CORINFO_HELP_STACK_PROBE => (delegate*<void>)&StackProbe,
                CorInfoHelpFunc.CORINFO_HELP_NATIVE_MEMSET => (delegate*<void>)&NativeMemset,
                CorInfoHelpFunc.CORINFO_HELP_GET_NONGCSTATIC_BASE => (delegate*<MethodTable*, byte*>)&Statics.NonGCStaticBase,
                CorInfoHelpFunc.CORINFO_HELP_GET_NONGCSTATIC_BASE_NOCTOR => (delegate*<MethodTable*, byte*>)&Statics.NonGCStaticBase,
                CorInfoHelpFunc.CORINFO_HELP_GET_GCSTATIC_BASE => (delegate*<MethodTable*, byte*>)&Statics.GCStaticBase,
                CorInfoHelpFunc.CORINFO_HELP_GET_GCSTATIC_BASE_NOCTOR => (delegate*<MethodTable*, byte*>)&Statics.GCStaticBase,
                CorInfoHelpFunc.CORINFO_HELP_GET_GCTHREADSTATIC_BASE => (delegate*<MethodTable*, byte*>)&Statics.GCThreadStaticBase,
                CorInfoHelpFunc.CORINFO_HELP_GET_NONGCTHREADSTATIC_BASE => (delegate*<MethodTable*, byte*>)&Statics.NonGCThreadStaticBase,
                CorInfoHelpFunc.CORINFO_HELP_INITCLASS => (delegate*<MethodTable*, void>)&Statics.InitClass,
                CorInfoHelpFunc.CORINFO_HELP_RNGCHKFAIL => CoreLibEntryPoint("Internal.Runtime.CompilerHelpers", "ThrowHelpers", "ThrowIndexOutOfRangeException"),
                CorInfoHelpFunc.CORINFO_HELP_OVERFLOW => CoreLibEntryPoint("Internal.Runtime.CompilerHelpers", "ThrowHelpers", "ThrowOverflowException"),
                // Checked floating-point conversions and remainders, as ILC's JitHelper maps them.
                CorInfoHelpFunc.CORINFO_HELP_DBL2INT_OVF => CoreLibEntryPoint("System", "Math", "ConvertToInt32Checked"),
                CorInfoHelpFunc.CORINFO_HELP_DBL2UINT_OVF => CoreLibEntryPoint("System", "Math", "ConvertToUInt32Checked"),
                CorInfoHelpFunc.CORINFO_HELP_DBL2LNG_OVF => CoreLibEntryPoint("System", "Math", "ConvertToInt64Checked"),
                CorInfoHelpFunc.CORINFO_HELP_DBL2ULNG_OVF => CoreLibEntryPoint("System", "Math", "ConvertToUInt64Checked"),
                CorInfoHelpFunc.CORINFO_HELP_DBLREM => KernelExports.Find("fmod"),
                CorInfoHelpFunc.CORINFO_HELP_FLTREM => KernelExports.Find("fmodf"),
                CorInfoHelpFunc.CORINFO_HELP_THROWDIVZERO => CoreLibEntryPoint("Internal.Runtime.CompilerHelpers", "ThrowHelpers", "ThrowDivideByZeroException"),
                CorInfoHelpFunc.CORINFO_HELP_THROWNULLREF => CoreLibEntryPoint("Internal.Runtime.CompilerHelpers", "ThrowHelpers", "ThrowNullReferenceException"),
                CorInfoHelpFunc.CORINFO_HELP_THROW_ARGUMENTEXCEPTION => CoreLibEntryPoint("Internal.Runtime.CompilerHelpers", "ThrowHelpers", "ThrowArgumentException"),
                CorInfoHelpFunc.CORINFO_HELP_THROW_ARGUMENTOUTOFRANGEEXCEPTION => CoreLibEntryPoint("Internal.Runtime.CompilerHelpers", "ThrowHelpers", "ThrowArgumentOutOfRangeException"),
                CorInfoHelpFunc.CORINFO_HELP_THROW_NOT_IMPLEMENTED => CoreLibEntryPoint("Internal.Runtime.CompilerHelpers", "ThrowHelpers", "ThrowNotImplementedException"),
                CorInfoHelpFunc.CORINFO_HELP_THROW_PLATFORM_NOT_SUPPORTED => CoreLibEntryPoint("Internal.Runtime.CompilerHelpers", "ThrowHelpers", "ThrowPlatformNotSupportedException"),
                CorInfoHelpFunc.CORINFO_HELP_METHODDESC_TO_STUBRUNTIMEMETHOD => (delegate*<CORINFO_METHOD_STRUCT_*, void*>)&RuntimeMethodHandleOf,
                CorInfoHelpFunc.CORINFO_HELP_FIELDDESC_TO_STUBRUNTIMEFIELD => (delegate*<CORINFO_FIELD_STRUCT_*, void*>)&RuntimeFieldHandleOf,
                CorInfoHelpFunc.CORINFO_HELP_TYPEHANDLE_TO_RUNTIMETYPE => CoreLibEntryPoint("System", "Type", "GetTypeFromMethodTable"),
                CorInfoHelpFunc.CORINFO_HELP_TYPEHANDLE_TO_RUNTIMETYPE_MAYBENULL => CoreLibEntryPoint("System", "Type", "GetTypeFromMethodTableMaybeNull"),
                CorInfoHelpFunc.CORINFO_HELP_TYPEHANDLE_TO_RUNTIMETYPEHANDLE => CoreLibEntryPoint("System", "RuntimeTypeHandle", "GetRuntimeTypeHandleFromMethodTable"),
                CorInfoHelpFunc.CORINFO_HELP_TYPEHANDLE_TO_RUNTIMETYPEHANDLE_MAYBENULL => CoreLibEntryPoint("System", "RuntimeTypeHandle", "GetRuntimeTypeHandleFromMethodTable"),
                CorInfoHelpFunc.CORINFO_HELP_GETREFANY => CoreLibEntryPoint("System", "TypedReference", "GetRefAny"),
                CorInfoHelpFunc.CORINFO_HELP_NEW_MDARR => CoreLibEntryPoint("System", "Array", "Ctor"),
                CorInfoHelpFunc.CORINFO_HELP_ALLOC_CONTINUATION => CoreLibEntryPoint("System.Runtime.CompilerServices", "AsyncHelpers", "AllocContinuation"),
                CorInfoHelpFunc.CORINFO_HELP_NEW_MDARR_RARE => CoreLibEntryPoint("System", "Array", "CtorRare"),
                CorInfoHelpFunc.CORINFO_HELP_ARRADDR_ST => CoreLibEntryPoint("System.Runtime", "TypeCast", "StelemRef"),
                CorInfoHelpFunc.CORINFO_HELP_LDELEMA_REF => CoreLibEntryPoint("System.Runtime", "TypeCast", "LdelemaRef"),
                CorInfoHelpFunc.CORINFO_HELP_MEMSET => CoreLibEntryPoint("System", "SpanHelpers", "Fill"),
                CorInfoHelpFunc.CORINFO_HELP_MEMZERO => CoreLibEntryPoint("System", "SpanHelpers", "ClearWithoutReferences"),
                CorInfoHelpFunc.CORINFO_HELP_MEMCPY => CoreLibEntryPoint("System", "SpanHelpers", "Memmove"),
                CorInfoHelpFunc.CORINFO_HELP_ISINSTANCEOFINTERFACE => CoreLibEntryPoint("System.Runtime", "TypeCast", "IsInstanceOfInterface"),
                CorInfoHelpFunc.CORINFO_HELP_ISINSTANCEOFCLASS => CoreLibEntryPoint("System.Runtime", "TypeCast", "IsInstanceOfClass"),
                CorInfoHelpFunc.CORINFO_HELP_ISINSTANCEOFANY => CoreLibEntryPoint("System.Runtime", "TypeCast", "IsInstanceOfAny"),
                CorInfoHelpFunc.CORINFO_HELP_ISINSTANCEOFARRAY => CoreLibEntryPoint("System.Runtime", "TypeCast", "IsInstanceOfArray"),
                CorInfoHelpFunc.CORINFO_HELP_CHKCASTINTERFACE => CoreLibEntryPoint("System.Runtime", "TypeCast", "CheckCastInterface"),
                CorInfoHelpFunc.CORINFO_HELP_CHKCASTCLASS => CoreLibEntryPoint("System.Runtime", "TypeCast", "CheckCastClass"),
                CorInfoHelpFunc.CORINFO_HELP_CHKCASTCLASS_SPECIAL => CoreLibEntryPoint("System.Runtime", "TypeCast", "CheckCastClassSpecial"),
                CorInfoHelpFunc.CORINFO_HELP_CHKCASTANY => CoreLibEntryPoint("System.Runtime", "TypeCast", "CheckCastAny"),
                CorInfoHelpFunc.CORINFO_HELP_CHKCASTARRAY => CoreLibEntryPoint("System.Runtime", "TypeCast", "CheckCastArray"),
                CorInfoHelpFunc.CORINFO_HELP_ISINSTANCEOF_EXCEPTION => CoreLibEntryPoint("System.Runtime", "TypeCast", "IsInstanceOfException"),
                CorInfoHelpFunc.CORINFO_HELP_BOX => CoreLibEntryPoint("System.Runtime", "RuntimeExports", "RhBox"),
                CorInfoHelpFunc.CORINFO_HELP_BOX_NULLABLE => CoreLibEntryPoint("System.Runtime", "RuntimeExports", "RhBox"),
                CorInfoHelpFunc.CORINFO_HELP_UNBOX => CoreLibEntryPoint("System.Runtime", "RuntimeExports", "RhUnbox2"),
                CorInfoHelpFunc.CORINFO_HELP_UNBOX_NULLABLE => CoreLibEntryPoint("System.Runtime", "RuntimeExports", "RhUnboxNullable"),
                CorInfoHelpFunc.CORINFO_HELP_UNBOX_TYPETEST => CoreLibEntryPoint("System.Runtime", "RuntimeExports", "RhUnboxTypeTest"),
                CorInfoHelpFunc.CORINFO_HELP_BULK_WRITEBARRIER => CoreLibEntryPoint("System", "Buffer", "BulkMoveWithWriteBarrier"),
                _ => throw new NotSupportedException("JIT helper not supported yet: " + helper.ToString()),
            };
        }

        /// <summary>CORINFO_HELP_METHODDESC_TO_STUBRUNTIMEMETHOD: <c>ldtoken</c> of a method, from the JIT handle embedded in the code.</summary>
        private static void* RuntimeMethodHandleOf(CORINFO_METHOD_STRUCT_* method) => AppReflection.RuntimeMethodHandle(HandleToObject(method));

        /// <summary>CORINFO_HELP_FIELDDESC_TO_STUBRUNTIMEFIELD: <c>ldtoken</c> of a field.</summary>
        private static void* RuntimeFieldHandleOf(CORINFO_FIELD_STRUCT_* field) => AppReflection.RuntimeFieldHandle(HandleToObject(field));

        /// <summary>The literal's characters from <paramref name="startIndex"/>, for constant folding; returns the remaining length.</summary>
        private static int GetStringLiteral(IntPtr self, IntPtr* exception, CORINFO_MODULE_STRUCT_* scope, uint token, char* buffer, int size, int startIndex)
        {
            var text = (string)HandleToObject(scope).GetObject((int)token);
            int remaining = text.Length >= startIndex ? text.Length - startIndex : 0;
            if (buffer != null && remaining != 0)
                text.AsSpan(startIndex, Math.Min(size, remaining)).CopyTo(new Span<char>(buffer, size));
            return remaining;
        }

        /// <summary><c>ldstr</c>: the address of a GC handle that holds the interned app-world string.</summary>
        private static InfoAccessType ConstructStringLiteral(IntPtr self, IntPtr* exception, CORINFO_MODULE_STRUCT_* scope, uint token, void** value)
        {
            var text = (string)HandleToObject(scope).GetObject((int)token);
            nint handle = StringLiteralHandle(Compiling, text);
            *value = (void*)handle;
            Note(*value, SymbolKind.StringLiteral, text);
            return InfoAccessType.IAT_PVALUE;
        }

        /// <summary>The slot holding <paramref name="universe"/>'s interned string <paramref name="text"/>.</summary>
        /// <remarks>
        /// The trusted universe's is a strong GC handle. An isolated universe's literal must die with it: the string is
        /// pinned, its slot is in the universe's type memory, and the universe's keeper roots it (as a static would be).
        /// </remarks>
        public static nint StringLiteralHandle(AppTypeSystemContext universe, string text)
        {
            Dictionary<string, nint> literals = universe.StringLiterals;
            nint slot;
            lock (literals)
            {
                if (literals.TryGetValue(text, out slot))
                    return slot;
            }
            LoadContext owner = universe.Shared;
            owner.BeginUse();
            try
            {
                lock (literals)
                {
                    if (literals.TryGetValue(text, out slot))
                        return slot;
                    MethodTable* stringType = RuntimeTypes.Get(universe.GetWellKnownType(WellKnownType.String));
                    byte* str = (byte*)(owner.IsCollectible ? GcHeap.NewPinnedArray(stringType, text.Length) : GcHeap.NewArrayUnchecked(stringType, text.Length));
                    char* chars = (char*)(str + sizeof(void*) + sizeof(int));     // after MethodTable* and Length
                    for (int i = 0; i < text.Length; i++)
                        chars[i] = text[i];
                    if (owner.IsCollectible)
                    {
                        slot = (nint)owner.AllocateTypeMemory((ulong)sizeof(void*));
                        *(void**)slot = str;
                        owner.AddStaticRoot(str);
                    }
                    else
                    {
                        slot = (nint)RuntimeServices.AllocateHandle(str);
                    }
                    literals.Add(text, slot);
                    return slot;
                }
            }
            finally
            {
                owner.EndUse();
            }
        }

        // ---- virtual calls ----

        private static void GetMethodVTableOffset(IntPtr self, IntPtr* exception, CORINFO_METHOD_STRUCT_* method,
            uint* offsetOfIndirection, uint* offsetAfterIndirection, bool* isRelative)
        {
            // No vtable chunks: the slot is read straight from the MethodTable at offsetAfterIndirection.
            *offsetOfIndirection = (uint)CORINFO_VIRTUALCALL_NO_CHUNK.Value;
            *offsetAfterIndirection = (uint)RuntimeTypes.VTableSlotOffset(HandleToObject(method));
            *isRelative = false;
        }

        /// <remarks>
        /// -1: unknown. A JIT cannot know every subclass (more code may load later); 0 would claim the type
        /// has no instances at all.
        /// </remarks>
        private static int GetExactClasses(IntPtr self, IntPtr* exception, CORINFO_CLASS_STRUCT_* baseType, int maxExactClasses, CORINFO_CLASS_STRUCT_** exactClasses) => -1;

        /// <remarks>No devirtualization yet.</remarks>
        private static byte ResolveVirtualMethod(IntPtr self, IntPtr* exception, CORINFO_DEVIRTUALIZATION_INFO* info)
        {
            info->devirtualizedMethod = null;
            info->detail = CORINFO_DEVIRTUALIZATION_DETAIL.CORINFO_DEVIRTUALIZATION_UNKNOWN;
            return 0;
        }
    }
}
