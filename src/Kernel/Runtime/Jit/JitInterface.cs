using System.Runtime;
using System.Runtime.CompilerServices;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Memory;

namespace OsNet.Kernel.Runtime.Jit
{
    /// <summary>
    /// The execution engine's side of the JIT-EE interface: the JitInterfaceCallbacks table (ICorJitInfo) that
    /// upstream's wrapper (tools/aot/jitinterface) hands to RyuJIT.
    /// </summary>
    /// <remarks>
    /// <para>Spike stage (S1): methods are described directly by IL bytes and primitive signatures
    /// (<see cref="StaticMethod"/>), with no metadata, calls, or objects. Callbacks not implemented yet route to
    /// stubs in boot/entry.S that panic with the callback's name.</para>
    /// <para>Every callback receives (thisHandle, ppException, ...) and must not throw: an exception crossing
    /// the JIT's C++ frames would be fatal. Unwind and GC info are accepted but not yet registered, so
    /// generated code must not throw or be on the stack during a collection.</para>
    /// </remarks>
    internal static unsafe class JitInterface
    {
        [RuntimeImport("osnet_jit_stubs"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void UnimplementedStubs();

        [RuntimeImport("JitCompileMethod"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern int JitCompileMethod(void** exception, void* jit, void* thisHandle, void** callbacks,
            CorInfoMethodInfo* methodInfo, uint flags, byte** entry, uint* codeSize);

        private const int StubStride = 16;

        private static void** s_callbacks;
        private static StaticMethod* s_current;
        private static byte* s_methodName;

        /// <summary>A static method with primitive parameters and return type, given as raw IL.</summary>
        public struct StaticMethod
        {
            public byte* IL;
            public uint ILSize;
            public uint MaxStack;
            public CorInfoType ReturnType;
            /// <summary>Parameter types, one byte each; also the JIT's argument-list handles.</summary>
            public CorInfoType* ParameterTypes;
            public ushort ParameterCount;
            /// <summary>Local variable types, encoded like the parameters.</summary>
            public CorInfoType* LocalTypes;
            public ushort LocalCount;
        }

        /// <returns>The entry point of the generated code, or null if the JIT reported failure.</returns>
        public static void* CompileStatic(StaticMethod* method, out uint codeSize)
        {
            EnsureCallbacks();
            CorInfoMethodInfo info = default;
            info.Method = method;
            info.ILCode = method->IL;
            info.ILCodeSize = method->ILSize;
            info.MaxStack = method->MaxStack;
            info.Args.CallConv = JitConstants.CallConvDefault;
            info.Args.ReturnType = method->ReturnType;
            info.Args.ArgumentCount = method->ParameterCount;
            info.Args.Args = method->ParameterTypes;
            info.Locals.ReturnType = CorInfoType.Void;
            info.Locals.ArgumentCount = method->LocalCount;
            info.Locals.Args = method->LocalTypes;
            if (method->LocalCount != 0)
                info.Options = 0x10;   // CORINFO_OPT_INIT_LOCALS: zero-initialise locals, as C# compilers request

            s_current = method;
            void* exception = null;
            byte* entry = null;
            uint size = 0;
            int result = JitCompileMethod(&exception, RyuJit.Compiler, null, s_callbacks, &info, 0, &entry, &size);
            s_current = null;
            codeSize = size;
            if (result != JitConstants.Ok || exception != null)
            {
                Log.Write("jit: compileMethod failed, result ");
                Log.WriteDecimal((ulong)result);
                Log.WriteChar('\n');
                return null;
            }
            return entry;
        }

        private static void EnsureCallbacks()
        {
            if (s_callbacks != null)
                return;
            CodeHeap.Initialize();
            s_methodName = (byte*)NativeHeap.Allocate(16);
            s_methodName[0] = (byte)'j'; s_methodName[1] = (byte)'i'; s_methodName[2] = (byte)'t'; s_methodName[3] = 0;

            int count = (int)JitCallback.Count;
            s_callbacks = (void**)NativeHeap.AllocateZeroed((ulong)(count * sizeof(void*)));
            byte* stubs = (byte*)(delegate*<void>)&UnimplementedStubs;
            for (int i = 0; i < count; i++)
                s_callbacks[i] = stubs + i * StubStride;

            Set(JitCallback.getMethodAttribs, (delegate*<void*, void**, void*, uint>)&GetMethodAttribs);
            Set(JitCallback.setMethodAttribs, (delegate*<void*, void**, void*, int, void>)&SetMethodAttribs);
            Set(JitCallback.notifyMethodInfoUsage, (delegate*<void*, void**, void*, bool>)&NotifyMethodInfoUsage);
            Set(JitCallback.isIntrinsic, (delegate*<void*, void**, void*, bool>)&IsIntrinsic);
            Set(JitCallback.getMethodClass, (delegate*<void*, void**, void*, void*>)&GetMethodClass);
            Set(JitCallback.getClassAttribs, (delegate*<void*, void**, void*, uint>)&GetClassAttribs);
            Set(JitCallback.getJitFlags, (delegate*<void*, void**, byte*, uint, uint>)&GetJitFlags);
            Set(JitCallback.initClass, (delegate*<void*, void**, void*, void*, void*, int>)&InitClass);
            Set(JitCallback.getMethodHash, (delegate*<void*, void**, void*, uint>)&GetMethodHash);
            Set(JitCallback.getMethodDefFromMethod, (delegate*<void*, void**, void*, uint>)&GetMethodDefFromMethod);
            Set(JitCallback.getPgoInstrumentationResults, (delegate*<void*, void**, void*, void**, uint*, byte**, int*, bool*, int>)&GetPgoInstrumentationResults);
            Set(JitCallback.notifyInstructionSetUsage, (delegate*<void*, void**, int, bool, bool>)&NotifyInstructionSetUsage);
            Set(JitCallback.getEEInfo, (delegate*<void*, void**, CorInfoEEInfo*, void>)&GetEEInfo);
            Set(JitCallback.getExpectedTargetArchitecture, (delegate*<void*, void**, uint>)&GetExpectedTargetArchitecture);
            Set(JitCallback.getArgNext, (delegate*<void*, void**, byte*, byte*>)&GetArgNext);
            Set(JitCallback.getArgType, (delegate*<void*, void**, CorInfoSigInfo*, byte*, void**, int>)&GetArgType);
            Set(JitCallback.allocMem, (delegate*<void*, void**, AllocMemArgs*, void>)&AllocMem);
            Set(JitCallback.reserveUnwindInfo, (delegate*<void*, void**, bool, bool, uint, void>)&ReserveUnwindInfo);
            Set(JitCallback.allocUnwindInfo, (delegate*<void*, void**, byte*, byte*, uint, uint, uint, byte*, int, void>)&AllocUnwindInfo);
            Set(JitCallback.allocGCInfo, (delegate*<void*, void**, nuint, void*>)&AllocGCInfo);
            Set(JitCallback.allocateArray, (delegate*<void*, void**, nuint, void*>)&AllocateArray);
            Set(JitCallback.freeArray, (delegate*<void*, void**, void*, void>)&FreeArray);
            Set(JitCallback.setBoundaries, (delegate*<void*, void**, void*, uint, void*, void>)&SetBoundaries);
            Set(JitCallback.setVars, (delegate*<void*, void**, void*, uint, void*, void>)&SetVars);
            Set(JitCallback.recordCallSite, (delegate*<void*, void**, uint, CorInfoSigInfo*, void*, void>)&RecordCallSite);
            Set(JitCallback.recordRelocation, (delegate*<void*, void**, byte*, byte*, byte*, int, int, void>)&RecordRelocation);
            Set(JitCallback.reportFatalError, (delegate*<void*, void**, int, void>)&ReportFatalError);
            Set(JitCallback.getMethodNameFromMetadata, (delegate*<void*, void**, void*, byte**, byte**, byte**, nuint, byte*>)&GetMethodNameFromMetadata);
        }

        private static void Set(JitCallback slot, void* implementation) => s_callbacks[(int)slot] = implementation;

        [RuntimeExport("osnet_jit_unimplemented")]
        private static void Unimplemented(int slot)
        {
            Log.Write("jit: JIT-EE callback not implemented: ");
            Log.WriteLine(JitCallbackNames.Of(slot));
            Panic.Halt("unimplemented JIT-EE callback");
        }

        // ---- method and class queries (spike: one static method, no real types) ----

        private static uint GetMethodAttribs(void* self, void** exception, void* method) => JitConstants.MethodFlagStatic;
        private static void SetMethodAttribs(void* self, void** exception, void* method, int attributes) { }
        private static bool NotifyMethodInfoUsage(void* self, void** exception, void* method) => true;
        private static bool IsIntrinsic(void* self, void** exception, void* method) => false;
        private static void* GetMethodClass(void* self, void** exception, void* method) => (void*)0x1000;
        private static uint GetClassAttribs(void* self, void** exception, void* type) => 0;

        /// <summary>CORINFO_INITCLASS_INITIALIZED: spike methods belong to no type with a static constructor.</summary>
        private static int InitClass(void* self, void** exception, void* field, void* method, void* context) => 1;

        private static uint GetMethodHash(void* self, void** exception, void* method) => (uint)(ulong)method;

        private static uint GetMethodDefFromMethod(void* self, void** exception, void* method) => 0x0600_0001;

        /// <summary>No profile data (E_NOTIMPL).</summary>
        private static int GetPgoInstrumentationResults(void* self, void** exception, void* method, void** schema, uint* schemaCount, byte** data, int* source, bool* dynamicPgo)
        {
            *schema = null;
            *schemaCount = 0;
            *data = null;
            *source = 0;
            *dynamicPgo = false;
            return unchecked((int)0x8000_4001);
        }

        private static byte* GetMethodNameFromMetadata(void* self, void** exception, void* method, byte** className, byte** namespaceName, byte** enclosingClassNames, nuint maxEnclosing)
        {
            if (className != null) *className = s_methodName;
            if (namespaceName != null) *namespaceName = null;
            for (nuint i = 0; i < maxEnclosing; i++)
                enclosingClassNames[i] = null;
            return s_methodName;
        }

        // ---- environment ----

        /// <remarks>No flags: full optimization, baseline x64 instruction set (SSE2) until the kernel passes x86-64-v2 flags.</remarks>
        private static uint GetJitFlags(void* self, void** exception, byte* flags, uint size)
        {
            for (uint i = 0; i < size && i < JitConstants.JitFlagsSize; i++)
                flags[i] = 0;
            return JitConstants.JitFlagsSize;
        }

        private static void GetEEInfo(void* self, void** exception, CorInfoEEInfo* info)
        {
            *info = default;
            info->SizeOfReversePInvokeFrame = 16;
            info->OsPageSize = PhysicalMemory.FrameSize;
            info->MaxUncheckedOffsetForNullObject = PhysicalMemory.FrameSize - 1;   // well inside the unmapped null region
            info->TargetAbi = JitConstants.NativeAotAbi;
            info->OsType = JitConstants.TargetOsUnix;
        }

        private static bool NotifyInstructionSetUsage(void* self, void** exception, int instructionSet, bool supportEnabled) => supportEnabled;

        private static uint GetExpectedTargetArchitecture(void* self, void** exception) => JitConstants.ArchitectureX64;

        // ---- signatures: argument-list handles point at the method's one-byte parameter types ----

        private static byte* GetArgNext(void* self, void** exception, byte* argument) => argument + 1;

        private static int GetArgType(void* self, void** exception, CorInfoSigInfo* signature, byte* argument, void** valueClass)
        {
            *valueClass = null;
            return *argument;
        }

        // ---- code and data ----

        private static void AllocMem(void* self, void** exception, AllocMemArgs* arguments)
        {
            for (uint i = 0; i < arguments->ChunkCount; i++)
            {
                AllocMemChunk* chunk = &arguments->Chunks[i];
                chunk->BlockRW = CodeHeap.Allocate(chunk->Size, chunk->Alignment, out chunk->Block);
            }
        }

        private static void ReserveUnwindInfo(void* self, void** exception, bool isFunclet, bool isColdCode, uint unwindSize) { }

        private static void AllocUnwindInfo(void* self, void** exception, byte* hotCode, byte* coldCode, uint startOffset, uint endOffset, uint unwindSize, byte* unwindBlock, int funcKind) { }

        private static void* AllocGCInfo(void* self, void** exception, nuint size) => NativeHeap.Allocate(size);

        private static void* AllocateArray(void* self, void** exception, nuint bytes) => NativeHeap.Allocate(bytes);

        private static void FreeArray(void* self, void** exception, void* array) => NativeHeap.Free(array);

        /// <remarks>Debug info: arrays the JIT allocated with allocateArray and hands over to the EE, freed here until the debugger interface exists.</remarks>
        private static void SetBoundaries(void* self, void** exception, void* method, uint count, void* map) => NativeHeap.Free(map);

        private static void SetVars(void* self, void** exception, void* method, uint count, void* vars) => NativeHeap.Free(vars);

        private static void RecordCallSite(void* self, void** exception, uint offset, CorInfoSigInfo* signature, void* method) { }

        private static void RecordRelocation(void* self, void** exception, byte* location, byte* locationRW, byte* target, int type, int additionalDelta)
        {
            switch (type)
            {
                case JitConstants.RelocDirect:
                    *(ulong*)locationRW = (ulong)(target + additionalDelta);
                    break;
                case JitConstants.RelocRelative32:
                    *(int*)locationRW = (int)((long)target + additionalDelta - ((long)location + sizeof(int)));
                    break;
                default:
                    Panic.Halt("unsupported JIT relocation type");
                    break;
            }
        }

        private static void ReportFatalError(void* self, void** exception, int result)
        {
            Log.Write("jit: fatal error ");
            Log.WriteDecimal((ulong)result);
            Log.WriteChar('\n');
        }
    }
}
