using System;
using Internal.JitInterface;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Runtime.Jit;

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
            Set(JitCallback.allocGCInfo, (delegate*<IntPtr, IntPtr*, nuint, void*>)&AllocGCInfo);
            Set(JitCallback.allocateArray, (delegate*<IntPtr, IntPtr*, nuint, void*>)&AllocateArray);
            Set(JitCallback.freeArray, (delegate*<IntPtr, IntPtr*, void*, void>)&FreeArray);
            Set(JitCallback.setBoundaries, (delegate*<IntPtr, IntPtr*, CORINFO_METHOD_STRUCT_*, uint, void*, void>)&SetBoundaries);
            Set(JitCallback.setVars, (delegate*<IntPtr, IntPtr*, CORINFO_METHOD_STRUCT_*, uint, void*, void>)&SetVars);
            Set(JitCallback.recordCallSite, (delegate*<IntPtr, IntPtr*, uint, CORINFO_SIG_INFO*, CORINFO_METHOD_STRUCT_*, void>)&RecordCallSite);
            Set(JitCallback.recordRelocation, (delegate*<IntPtr, IntPtr*, void*, void*, void*, CorInfoReloc, int, void>)&RecordRelocation);
            Set(JitCallback.getRelocTypeHint, (delegate*<IntPtr, IntPtr*, void*, CorInfoReloc>)&GetRelocTypeHint);
            Set(JitCallback.reportFatalError, (delegate*<IntPtr, IntPtr*, CorJitResult, void>)&ReportFatalError);
        }

        /// <remarks>
        /// Full optimization; interface calls through the dispatch helper, as NativeAOT does; baseline x64
        /// instruction set (SSE2) until the kernel passes x86-64-v2 flags.
        /// </remarks>
        private static uint GetJitFlags(IntPtr self, IntPtr* exception, CORJIT_FLAGS* flags, uint size)
        {
            *flags = default;
            flags->Set(CorJitFlag.CORJIT_FLAG_USE_DISPATCH_HELPERS);
            return (uint)sizeof(CORJIT_FLAGS);
        }

        private static byte NotifyInstructionSetUsage(IntPtr self, IntPtr* exception, InstructionSet instructionSet, byte supported) => supported;

        private static void GetEEInfo(IntPtr self, IntPtr* exception, CORINFO_EE_INFO* info)
        {
            *info = default;
            info->sizeOfReversePInvokeFrame = 16;
            info->osPageSize = (nuint)PhysicalMemory.FrameSize;
            info->maxUncheckedOffsetForNullObject = (nuint)PhysicalMemory.FrameSize - 1;   // inside the unmapped null page
            info->targetAbi = CORINFO_RUNTIME_ABI.CORINFO_NATIVEAOT_ABI;
            info->osType = CORINFO_OS.CORINFO_UNIX;
        }

        /// <summary>CORINFO_ARCH_X64 (the CorInfoArch enum, not the PE machine type).</summary>
        private static uint GetExpectedTargetArchitecture(IntPtr self, IntPtr* exception) => (uint)CorInfoArch.CORINFO_ARCH_X64;

        private static void AllocMem(IntPtr self, IntPtr* exception, AllocMemArgs* arguments)
        {
            for (uint i = 0; i < arguments->chunksCount; i++)
            {
                AllocMemChunk* chunk = &arguments->chunks[i];
                chunk->blockRW = CodeHeap.Allocate(chunk->size, chunk->alignment, out byte* block);
                chunk->block = block;
            }
        }

        private static void ReserveUnwindInfo(IntPtr self, IntPtr* exception, byte isFunclet, byte isColdCode, uint unwindSize) { }

        private static void AllocUnwindInfo(IntPtr self, IntPtr* exception, byte* hotCode, byte* coldCode, uint startOffset, uint endOffset, uint unwindSize, byte* unwindBlock, CorJitFuncKind kind) { }

        private static void* AllocGCInfo(IntPtr self, IntPtr* exception, nuint size) => NativeHeap.Allocate(size);

        private static void* AllocateArray(IntPtr self, IntPtr* exception, nuint bytes) => NativeHeap.Allocate(bytes);

        private static void FreeArray(IntPtr self, IntPtr* exception, void* array) => NativeHeap.Free(array);

        /// <remarks>Debug info: arrays the JIT allocated with allocateArray and hands over; freed until a debugger interface exists.</remarks>
        private static void SetBoundaries(IntPtr self, IntPtr* exception, CORINFO_METHOD_STRUCT_* method, uint count, void* map) => NativeHeap.Free(map);

        private static void SetVars(IntPtr self, IntPtr* exception, CORINFO_METHOD_STRUCT_* method, uint count, void* vars) => NativeHeap.Free(vars);

        private static void RecordCallSite(IntPtr self, IntPtr* exception, uint offset, CORINFO_SIG_INFO* signature, CORINFO_METHOD_STRUCT_* method) { }

        private static void RecordRelocation(IntPtr self, IntPtr* exception, void* location, void* locationRW, void* target, CorInfoReloc type, int addend)
        {
            switch (type)
            {
                case CorInfoReloc.DIRECT:
                    *(ulong*)locationRW = (ulong)((byte*)target + addend);
                    break;
                case CorInfoReloc.RELATIVE32:
                    long delta = (long)target + addend - ((long)location + sizeof(int));
                    if (delta != (int)delta)
                        Panic.Halt("JIT rel32 relocation out of range");
                    *(int*)locationRW = (int)delta;
                    break;
                default:
                    Panic.Halt("unsupported JIT relocation type");
                    break;
            }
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
