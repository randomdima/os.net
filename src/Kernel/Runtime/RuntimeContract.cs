using System.Runtime;
using System.Runtime.CompilerServices;
using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Runtime.Unwinding;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Runtime
{
    /// <summary>
    /// Smaller entries of the real CoreLib's runtime contract (RuntimeImports.cs): queries, finalization and
    /// thread hooks. Signatures follow dotnet/runtime v11.0.0 nativeaot/System.Private.CoreLib. Booleans are
    /// returned as int, which suits both managed (byte) and marshalled (4-byte BOOL) callers.
    /// </summary>
    internal static unsafe class RuntimeContract
    {
        private static delegate* unmanaged<void> s_threadExitCallback;

        public static delegate* unmanaged<void> ThreadExitCallback => s_threadExitCallback;

        [RuntimeExport("RhNewString")]
        private static void* NewString(MethodTable* stringType, nint length) => GcHeap.NewArrayUnchecked(stringType, (int)length);

        /// <summary>The current thread's stack range (RuntimeHelpers.EnsureSufficientExecutionStack).</summary>
        [RuntimeExport("RhGetCurrentThreadStackBounds")]
        private static void GetCurrentThreadStackBounds(nint* low, nint* high)
        {
            ThreadControlBlock* thread = Scheduler.Current;
            *low = (nint)thread->StackBottom;
            *high = (nint)thread->StackTop;
        }

        [RuntimeExport("RhGetProcessCpuCount")]
        private static int ProcessCpuCount() => 1;

        [RuntimeExport("RhCurrentOSThreadId")]
        private static ulong CurrentThreadId() => Scheduler.Current->Id;

        /// <summary>The current thread's slot for CoreLib's non-inlined thread statics (<c>ref object[][]</c>).</summary>
        [RuntimeExport("RhGetThreadStaticStorage")]
        private static void** ThreadStaticStorage() => &Scheduler.Current->ThreadStaticStorage;

        [RuntimeExport("RhSetThreadExitCallback")]
        private static void SetThreadExitCallback(delegate* unmanaged<void> callback) => s_threadExitCallback = callback;

        [RuntimeExport("RhSpinWait")]
        private static void SpinWait(int iterations)
        {
            for (int i = 0; i < iterations; i++)
                Cpu.Pause();
        }

        [RuntimeExport("RhYield")]
        private static int YieldThread()
        {
            Scheduler.Yield();
            return 1;
        }

        [RuntimeExport("RhFindMethodStartAddress")]
        private static nint FindMethodStartAddress(nint code)
        {
            FrameDescription* fde = FrameIterator.Find((ulong)code);
            return fde == null ? 0 : (nint)fde->PcBegin;
        }

        /// <remarks>Finalizers are not run yet (no finalizer thread), so registration changes are accepted and ignored.</remarks>
        /// <summary>Size of the GCDesc that precedes <paramref name="type"/>, as <c>CGCDesc::GetSize</c> computes it.</summary>
        [RuntimeExport("RhGetGCDescSize")]
        private static int GetGCDescSize(MethodTable* type)
        {
            if (!type->ContainsGCPointers)
                return 0;
            long seriesCount = *((long*)type - 1);
            return seriesCount >= 0
                ? 8 + (int)seriesCount * 16                 // count + { size, offset } series
                : 8 + 16 + (int)(-seriesCount - 1) * 8;     // count + first series + { nptrs, skip } items
        }

        /// <remarks>The GC is not generational: every object is in generation 0.</remarks>
        [RuntimeExport("RhGetGeneration")]
        private static int GetGeneration(void* obj) => 0;

        /// <remarks>Upstream steps through unboxing and jump stubs; the kernel reports the address as the target.</remarks>
        [RuntimeExport("RhGetCodeTarget")]
        private static nint GetCodeTarget(nint code) => code;

        [RuntimeExport("RhGetTargetOfUnboxingAndInstantiatingStub")]
        private static nint GetTargetOfUnboxingAndInstantiatingStub(nint code) => 0;

        [RuntimeExport("RhReRegisterForFinalize")]
        private static int ReRegisterForFinalize(void* obj) => 1;

        [RuntimeExport("RhSuppressFinalize")]
        private static void SuppressFinalize(void* obj) { }

        /// <remarks>The collector does not run finalizers yet, so none are ever pending.</remarks>
        [RuntimeExport("RhWaitForPendingFinalizers")]
        private static void WaitForPendingFinalizers(int allowReentrantWait) { }

        /// <remarks>Thread statics are found by scanning each thread's TLS block, so no registration is needed.</remarks>
        [RuntimeExport("RhRegisterInlinedThreadStaticRoot")]
        private static void RegisterInlinedThreadStaticRoot(void** root, void* typeManager) { }

        [RuntimeImport("osnet_set_dispatch_cache"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void SetDispatchCache(byte* cache);

        private static bool s_dispatchCacheRegistered;

        /// <remarks>
        /// The first registration is the kernel CoreLib's cache, which RhpInterfaceDispatch probes and the kernel's
        /// RhpCidResolve_Worker fills, for app objects too. App CoreLibs register their own caches later; nothing
        /// uses those.
        /// </remarks>
        [RuntimeExport("RhpRegisterDispatchCache")]
        private static void RegisterDispatchCache(byte* cache)
        {
            if (s_dispatchCacheRegistered)
                return;
            s_dispatchCacheRegistered = true;
            SetDispatchCache(cache);
        }

        [RuntimeExport("RhUpdateFrozenSegment")]
        private static void UpdateFrozenSegment(nint segment, void* allocated, void* committed) { }

        [RuntimeExport("RhGetMemoryInfo")]
        private static void GetMemoryInfo(byte* info, int kind) { }

        [RuntimeExport("RhGetKnobValues")]
        private static uint GetKnobValues(byte*** keys, byte*** values)
        {
            *keys = null;
            *values = null;
            return 0;
        }

        [RuntimeExport("RhGetCrashInfoBuffer")]
        private static byte* GetCrashInfoBuffer(int* size)
        {
            *size = 0;
            return null;
        }

        [RuntimeExport("RhCreateCrashDumpIfEnabled")]
        private static void CreateCrashDumpIfEnabled(nint exceptionRecord) { }

        [RuntimeExport("RhGetRuntimeVersion")]
        private static byte* GetRuntimeVersion(int* length)
        {
            *length = 0;
            return null;
        }
    }
}
