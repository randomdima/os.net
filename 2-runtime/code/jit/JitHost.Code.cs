using System;
using System.Collections.Generic;
using ILCompiler;
using Internal.JitInterface;
using Internal.TypeSystem;
using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Execution.Caching;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Runtime.Jit;
using OsNet.Kernel.Runtime.Unwinding;

namespace OsNet.Kernel.Execution
{
    /// <summary>The environment, and the code and data the JIT produces.</summary>
    internal static unsafe partial class JitHost
    {
        private static void RegisterCodeCallbacks()
        {
            Set(JitCallback.getJitFlags, (delegate*<IntPtr, IntPtr*, CORJIT_FLAGS*, uint, uint>)&GetJitFlags);
            Set(JitCallback.notifyInstructionSetUsage, (delegate*<IntPtr, IntPtr*, InstructionSet, byte, byte>)&NotifyInstructionSetUsage);
            Set(JitCallback.getEEInfo, (delegate*<IntPtr, IntPtr*, CORINFO_EE_INFO*, void>)&GetEEInfo);
            Set(JitCallback.getExpectedTargetArchitecture, (delegate*<IntPtr, IntPtr*, uint>)&GetExpectedTargetArchitecture);
            Set(JitCallback.allocMem, (delegate*<IntPtr, IntPtr*, AllocMemArgs*, void>)&AllocMem);
            Set(JitCallback.reserveUnwindInfo, (delegate*<IntPtr, IntPtr*, byte, byte, uint, void>)&ReserveUnwindInfo);
            Set(JitCallback.allocUnwindInfo, (delegate*<IntPtr, IntPtr*, byte*, byte*, uint, uint, uint, byte*, CorJitFuncKind, void>)&AllocUnwindInfo);
            Set(JitCallback.setEHcount, (delegate*<IntPtr, IntPtr*, uint, void>)&SetEHCount);
            Set(JitCallback.setEHinfo, (delegate*<IntPtr, IntPtr*, uint, CORINFO_EH_CLAUSE*, void>)&SetEHInfo);
            Set(JitCallback.allocGCInfo, (delegate*<IntPtr, IntPtr*, nuint, void*>)&AllocGCInfo);
            Set(JitCallback.allocateArray, (delegate*<IntPtr, IntPtr*, nuint, void*>)&AllocateArray);
            Set(JitCallback.freeArray, (delegate*<IntPtr, IntPtr*, void*, void>)&FreeArray);
            Set(JitCallback.setBoundaries, (delegate*<IntPtr, IntPtr*, CORINFO_METHOD_STRUCT_*, uint, void*, void>)&SetBoundaries);
            Set(JitCallback.setVars, (delegate*<IntPtr, IntPtr*, CORINFO_METHOD_STRUCT_*, uint, void*, void>)&SetVars);
            Set(JitCallback.recordCallSite, (delegate*<IntPtr, IntPtr*, uint, CORINFO_SIG_INFO*, CORINFO_METHOD_STRUCT_*, void>)&RecordCallSite);
            Set(JitCallback.recordRelocation, (delegate*<IntPtr, IntPtr*, void*, void*, void*, CorInfoReloc, int, void>)&RecordRelocation);
            Set(JitCallback.getAddrOfCaptureThreadGlobal, (delegate*<IntPtr, IntPtr*, void**, int*>)&GetAddrOfCaptureThreadGlobal);
            Set(JitCallback.getGSCookie, (delegate*<IntPtr, IntPtr*, IntPtr*, IntPtr**, void>)&GetGSCookie);
            Set(JitCallback.getRelocTypeHint, (delegate*<IntPtr, IntPtr*, void*, CorInfoReloc>)&GetRelocTypeHint);
            Set(JitCallback.reportFatalError, (delegate*<IntPtr, IntPtr*, CorJitResult, void>)&ReportFatalError);
        }

        /// <summary>
        /// The <c>jit.runtimestate</c> kernel command-line flag, for measuring what OS-Plan.md D40 costs (Runtime-Perf-Plan.md
        /// S0): code is compiled without CORJIT_FLAG_RELOC, and a class whose constructor has completed is reported
        /// initialized. Such code holds only in this boot, so it is never cached.
        /// </summary>
        public static bool UseRunTimeState;

        private const string RunTimeStateUncacheable = "compiled with run-time state (jit.runtimestate)";

        /// <remarks>
        /// Full optimization, or tier 0 when asked (<see cref="MethodEntryPoints"/>); interface calls through the
        /// dispatch helper, as NativeAOT does; relocatable, as ILC compiles, so every address in the code is reported and
        /// the code can be cached (<see cref="CodeCache"/>), unless <see cref="UseRunTimeState"/>; the ISA the saved state
        /// allows (<see cref="InstructionSets"/>).
        /// </remarks>
        private static uint GetJitFlags(IntPtr self, IntPtr* exception, CORJIT_FLAGS* flags, uint size)
        {
            *flags = default;
            flags->Set(CorJitFlag.CORJIT_FLAG_USE_DISPATCH_HELPERS);
            if (!UseRunTimeState)
                flags->Set(CorJitFlag.CORJIT_FLAG_RELOC);
            if (s_tier0)
                flags->Set(CorJitFlag.CORJIT_FLAG_TIER0);
            if (s_minOpts)
                flags->Set(CorJitFlag.CORJIT_FLAG_MIN_OPT);
            flags->InstructionSetFlags = InstructionSets;
            if (s_methodBeingCompiled.IsAsyncCall())
                flags->Set(CorJitFlag.CORJIT_FLAG_ASYNC);
            if (s_methodBeingCompiled.IsUnmanagedCallersOnly)
                flags->Set(CorJitFlag.CORJIT_FLAG_REVERSE_PINVOKE);    // native callers: RhpReversePInvoke in prolog and epilog
            return (uint)sizeof(CORJIT_FLAGS);
        }

        /// <summary>
        /// What the extended state saved on interrupt entry allows (<see cref="ExtendedState.Level"/>, OS-Plan.md D59): x86-64-v2,
        /// plus AVX/AVX2 at v3 and AVX-512 at v4, as upstream CoreCLR passes them. No vector-width marker is passed, so
        /// the JIT sizes Vector128/256/512 acceleration from these alone; Vector&lt;T&gt; stays 16 bytes, which the type system's
        /// layout assumes (<see cref="AppTypeSystemContext"/>). Cached code is keyed to it.
        /// </summary>
        public static InstructionSetFlags InstructionSets
        {
            get
            {
                InstructionSetFlags instructionSets = default;
                instructionSets.AddInstructionSet(InstructionSet.X64_X86Base);
                instructionSets.AddInstructionSet(InstructionSet.X64_VectorT128);
                if (ExtendedState.Level >= IsaLevel.V3)
                {
                    instructionSets.AddInstructionSet(InstructionSet.X64_AVX);
                    instructionSets.AddInstructionSet(InstructionSet.X64_AVX2);
                }
                if (ExtendedState.Level >= IsaLevel.V4)
                {
                    instructionSets.AddInstructionSet(InstructionSet.X64_AVX512);
                    if (CpuFeatures.Avx512Vbmi)
                        instructionSets.AddInstructionSet(InstructionSet.X64_AVX512v2);
                    if (CpuFeatures.Avx512Vbmi2)
                        instructionSets.AddInstructionSet(InstructionSet.X64_AVX512v3);
                }
                instructionSets.Set64BitInstructionSetVariants(TargetArchitecture.X64);
                instructionSets.ExpandInstructionSetByImplication(TargetArchitecture.X64);
                return instructionSets;
            }
        }

        private static byte NotifyInstructionSetUsage(IntPtr self, IntPtr* exception, InstructionSet instructionSet, byte supported) => supported;

        private static void GetEEInfo(IntPtr self, IntPtr* exception, CORINFO_EE_INFO* info)
        {
            *info = default;
            // NativeAOT Delegate: the target object, then the function pointer (upstream CorInfoImpl.getEEInfo).
            info->offsetOfDelegateInstance = 2 * (uint)sizeof(void*);
            info->offsetOfDelegateFirstTarget = 3 * (uint)sizeof(void*);
            info->sizeOfReversePInvokeFrame = 16;
            info->osPageSize = (nuint)PhysicalMemory.FrameSize;
            info->maxUncheckedOffsetForNullObject = (nuint)PhysicalMemory.FrameSize - 1;   // inside the unmapped null page
            info->targetAbi = CORINFO_RUNTIME_ABI.CORINFO_NATIVEAOT_ABI;
            info->osType = CORINFO_OS.CORINFO_UNIX;
        }

        /// <summary>CORINFO_ARCH_X64 (the CorInfoArch enum, not the PE machine type).</summary>
        private static uint GetExpectedTargetArchitecture(IntPtr self, IntPtr* exception) => (uint)CorInfoArch.CORINFO_ARCH_X64;

        /// <remarks>
        /// At least 16-byte aligned: a code address with bit 1 set reads as a NativeAOT fat function pointer
        /// (generic-dictionary pointer) to ILC-compiled kernel code that calls it through a <c>delegate*</c>.
        /// </remarks>
        private static void AllocMem(IntPtr self, IntPtr* exception, AllocMemArgs* arguments)
        {
            for (uint i = 0; i < arguments->chunksCount; i++)
            {
                AllocMemChunk* chunk = &arguments->chunks[i];
                chunk->blockRW = t_owner.AllocateCode(chunk->size, Math.Max(chunk->alignment, 16u), out byte* block);
                chunk->block = block;
                s_codeChunks.Add(((nint)block, chunk->size));
                Recorder.Chunks.Add(new CodeChunk { Start = (nint)block, Size = chunk->size, Alignment = chunk->alignment, Flags = chunk->flags });
            }
        }

        /// <summary>Code chunks of this thread's compilation in progress, released if it fails.</summary>
        [ThreadStatic] private static List<(nint Start, ulong Size)> t_codeChunks;

        private static List<(nint Start, ulong Size)> s_codeChunks => t_codeChunks ??= new List<(nint, ulong)>();

        /// <summary>
        /// Frees what a failed compilation allocated: its code (when nothing was allocated after it) and unwind copies. An
        /// app's stay with its load context, which frees them.
        /// </summary>
        private static void DiscardFailedCompilation()
        {
            if (!t_owner.IsCollectible)
            {
                for (int i = s_codeChunks.Count - 1; i >= 0; i--)
                    CodeHeap.ReleaseIfLast((byte*)s_codeChunks[i].Start, s_codeChunks[i].Size);
                foreach (JitFrames.Region region in s_unwindRegions)
                    NativeHeap.Free(region.Cfi);
                if (t_gcInfo != null)
                    NativeHeap.Free(t_gcInfo);
            }
            t_gcInfo = null;
            s_unwindRegions.Clear();
            s_codeChunks.Clear();
        }

        private static void ReserveUnwindInfo(IntPtr self, IntPtr* exception, byte isFunclet, byte isColdCode, uint unwindSize) { }

        /// <summary>One function or funclet: its range in the method's code and its CFI unwind codes (copied: the JIT frees its buffer).</summary>
        private static void AllocUnwindInfo(IntPtr self, IntPtr* exception, byte* hotCode, byte* coldCode, uint startOffset, uint endOffset, uint unwindSize, byte* unwindBlock, CorJitFuncKind kind)
        {
            var cfi = (JitCfiCode*)t_owner.Track(NativeHeap.Allocate(unwindSize == 0 ? 1 : unwindSize));
            Buffer.MemoryCopy(unwindBlock, cfi, unwindSize, unwindSize);
            s_unwindRegions.Add(new JitFrames.Region
            {
                StartOffset = startOffset,
                EndOffset = endOffset,
                Kind = kind,
                Cfi = cfi,
                CfiCount = (int)(unwindSize / (uint)sizeof(JitCfiCode)),
            });
        }

        private static void SetEHCount(IntPtr self, IntPtr* exception, uint count) => s_ehClauses = new CORINFO_EH_CLAUSE[count];

        /// <summary>A clause with native offsets from the start of the method (funclets included).</summary>
        private static void SetEHInfo(IntPtr self, IntPtr* exception, uint index, CORINFO_EH_CLAUSE* clause) => s_ehClauses[index] = *clause;

        /// <summary>The compilation's GC info, recorded with its frames (<see cref="FrameDescription.GcInfo"/>).</summary>
        [ThreadStatic] private static byte* t_gcInfo;

        /// <remarks>An app's goes with its load context; a failed compilation's is freed (<see cref="DiscardFailedCompilation"/>).</remarks>
        private static void* AllocGCInfo(IntPtr self, IntPtr* exception, nuint size)
        {
            Recorder.GcInfoSize = (uint)size;
            return t_gcInfo = (byte*)t_owner.Track(NativeHeap.Allocate(size));
        }

        private static void* AllocateArray(IntPtr self, IntPtr* exception, nuint bytes) => NativeHeap.Allocate(bytes);

        private static void FreeArray(IntPtr self, IntPtr* exception, void* array) => NativeHeap.Free(array);

        /// <remarks>Debug info: arrays the JIT allocated with allocateArray and hands over; freed until a debugger interface exists.</remarks>
        private static void SetBoundaries(IntPtr self, IntPtr* exception, CORINFO_METHOD_STRUCT_* method, uint count, void* map) => NativeHeap.Free(map);

        private static void SetVars(IntPtr self, IntPtr* exception, CORINFO_METHOD_STRUCT_* method, uint count, void* vars) => NativeHeap.Free(vars);

        private static void RecordCallSite(IntPtr self, IntPtr* exception, uint offset, CORINFO_SIG_INFO* signature, CORINFO_METHOD_STRUCT_* method) { }

        /// <remarks>
        /// Applied now and recorded by symbol (<see cref="CompileRecorder"/>). For a data section's entries (jump tables,
        /// async resume info) the JIT passes the writable address as <paramref name="location"/>, so the location is found
        /// by chunk rather than trusted.
        /// </remarks>
        private static void RecordRelocation(IntPtr self, IntPtr* exception, void* location, void* locationRW, void* target, CorInfoReloc type, int addend)
        {
            List<(nint Start, ulong Size)> chunks = s_codeChunks;
            for (int i = 0; i < chunks.Count; i++)
            {
                nint start = chunks[i].Start;
                nint writable = (nint)CodeHeap.WritableAlias((void*)start);
                nint offset = (nint)location >= start && (nint)location < start + (nint)chunks[i].Size ? (nint)location - start
                    : (nint)location >= writable && (nint)location < writable + (nint)chunks[i].Size ? (nint)location - writable
                    : -1;
                if (offset < 0)
                    continue;
                CodeCache.Apply((byte*)(start + offset), (byte*)(writable + offset), target, type, addend);
                Recorder.Relocation(i, (uint)offset, type, target, addend);
                return;
            }
            Panic.Halt("JIT relocation outside the method's memory");
        }

        /// <summary>
        /// The stack-buffer guard value methods with unsafe buffers check on return (failure calls CORINFO_HELP_FAIL_FAST).
        /// A constant: it guards against accidental overruns, not attackers (apps are trusted, OS-Plan.md D5).
        /// </summary>
        private static void GetGSCookie(IntPtr self, IntPtr* exception, IntPtr* cookieValue, IntPtr** cookieAddress)
        {
            if (cookieValue != null)
                *cookieValue = unchecked((IntPtr)0x2B992DDFA23249D6);
            if (cookieAddress != null)
                *cookieAddress = null;
        }

        [System.Runtime.RuntimeImport("RhpTrapThreads"), System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.InternalCall)]
        private static extern void TrapThreads();

        /// <summary>The flag inlined GC polls test: the kernel's RhpTrapThreads, which is never set.</summary>
        private static int* GetAddrOfCaptureThreadGlobal(IntPtr self, IntPtr* exception, void** indirection)
        {
            *indirection = null;
            return (int*)(delegate*<void>)&TrapThreads;
        }

        /// <remarks>Code heap, kernel image and heaps are more than 2 GiB apart: absolute addresses, no RIP-relative hint.</remarks>
        private static CorInfoReloc GetRelocTypeHint(IntPtr self, IntPtr* exception, void* target) => CorInfoReloc.NONE;

        private static void ReportFatalError(IntPtr self, IntPtr* exception, CorJitResult result)
        {
            Log.Write("jit: fatal error ");
            Log.WriteHex((ulong)(uint)result);
            Log.WriteChar('\n');
        }
    }
}
