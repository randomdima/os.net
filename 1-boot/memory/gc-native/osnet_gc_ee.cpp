// IGCToCLR for upstream's standalone GC (OS-Plan.md §3.9), forwarding to the kernel's C# runtime
// (OsNet.Kernel.Runtime.GcEnvironment), and the C entry points the kernel calls into the GC.
// Ported in part from dotnet/runtime src/coreclr/nativeaot/Runtime/gcenv.ee.cpp and GCMemoryHelpers.inl (v11.0.0, MIT).
#include "common.h"
#include "gcenv.h"
#include "gc.h"
#include "osnet_gc.h"

// What the write barriers in 1-boot/machine/boot/entry.S read; the GC sets them through StompWriteBarrier.
extern "C"
{
    uint8_t* g_lowest_address;
    uint8_t* g_highest_address;
    uint8_t* g_ephemeral_low;
    uint8_t* g_ephemeral_high;
    uint32_t* g_card_table;
    uint32_t* g_card_bundle_table;
    uint8_t* g_write_watch_table;
    bool g_sw_ww_enabled_for_gc_heap;
}

extern "C" int snprintf(char* buffer, size_t capacity, const char* format, ...);
extern "C" HRESULT GC_Initialize(IGCToCLR* clrToGC, IGCHeap** gcHeap, IGCHandleManager** gcHandleManager, GcDacVars* gcDacVars);
extern "C" void GC_VersionInfo(VersionInfo* info);

static IGCHeap* s_heap;
static IGCHandleManager* s_handles;
static IGCHandleStore* s_store;
static GcDacVars s_dacVars;

// Handle and finalization-queue updates take several stores (a handle's slot and its clump's age, for one); a collection
// must not see half of them, so they run with interrupts off, out of reach of the stop IPI.
class NoStop
{
    uint64_t _flags;

public:
    NoStop() { __asm__ volatile("pushfq; pop %0; cli" : "=r"(_flags) : : "memory"); }
    ~NoStop() { __asm__ volatile("push %0; popfq" : : "r"(_flags) : "memory", "cc"); }
};

static inline bool InterruptsEnabled()
{
    uint64_t flags;
    __asm__ volatile("pushfq; pop %0" : "=r"(flags));
    return (flags & 0x200) != 0;
}

// Cooperative mode is "interrupts off": the stop IPI cannot reach a CPU in it. The kernel's GC entry points
// (GcEnvironment) enter it with interrupts on and record that in the CPU's flag, which is what lets the GC open a
// preemptive window to wait; on any other path the GC runs on as it is.
extern "C" int osnet_gcee_cooperative(int set);

// Phase boundaries the GC reports through callbacks it makes anyway (GcEnvironment.GcPhase): marking starts, marking
// from roots, handles and cards ends, and handles are aged once relocation and compaction (or the sweep) are done.
enum { PhaseMarkBegin = 2, PhaseMarkEnd = 6, PhaseAged = 8 };

class OsNetGCToCLR final : public IGCToCLR
{
public:
    void SuspendEE(SUSPEND_REASON) override { osnet_gcee_suspend(); }
    void RestartEE(bool) override { osnet_gcee_restart(); }
    void GcScanRoots(promote_func* fn, int condemned, int max_gen, ScanContext* sc) override { osnet_gcee_scan_roots(fn, sc, condemned, max_gen); }
    void GcStartWork(int condemned, int max_gen) override { osnet_gcee_start_work(condemned, max_gen); }
    void BeforeGcScanRoots(int, bool, bool) override { osnet_gcee_phase(PhaseMarkBegin); }
    void AfterGcScanRoots(int, int, ScanContext*) override { osnet_gcee_phase(PhaseMarkEnd); }
    void GcDone(int condemned) override { osnet_gcee_done(condemned); }
    bool RefCountedHandleCallbacks(Object*) override { return false; }
    void SyncBlockCacheWeakPtrScan(HANDLESCANPROC, uintptr_t, uintptr_t) override {}
    void SyncBlockCacheDemote(int) override { osnet_gcee_phase(PhaseAged); }
    void SyncBlockCachePromotionsGranted(int) override { osnet_gcee_phase(PhaseAged); }
    uint32_t GetActiveSyncBlockCount() override { return 0; }
    bool IsPreemptiveGCDisabled() override { return !InterruptsEnabled(); }

    bool EnablePreemptiveGC() override
    {
        if (!osnet_gcee_cooperative(-1))
            return false;
        osnet_gcee_cooperative(0);
        __asm__ volatile("sti" ::: "memory");
        return true;
    }

    void DisablePreemptiveGC() override
    {
        __asm__ volatile("cli" ::: "memory");
        osnet_gcee_cooperative(1);
    }

    Thread* GetThread() override { return (Thread*)osnet_gcee_thread(); }
    gc_alloc_context* GetAllocContext() override { return osnet_gcee_alloc_context(); }
    void GcEnumAllocContexts(enum_alloc_context_func* fn, void* param) override { osnet_gcee_enum_alloc_contexts(fn, param); }
    uint8_t* GetLoaderAllocatorObjectForGC(Object* pObject) override { return osnet_gcee_loader_allocator(pObject); }
    bool CreateThread(void (*)(void*), void*, bool, const char*) override { return false; }
    void DiagGCStart(int, bool) override {}
    void DiagUpdateGenerationBounds() override {}
    void DiagGCEnd(size_t, int, int, bool) override {}
    void DiagWalkFReachableObjects(void*) override {}
    void DiagWalkSurvivors(void*, bool) override {}
    void DiagWalkUOHSurvivors(void*, int) override {}
    void DiagWalkBGCSurvivors(void*) override {}

    void StompWriteBarrier(WriteBarrierParameters* args) override
    {
        switch (args->operation)
        {
        case WriteBarrierOp::StompResize:
            // The card table before the bounds: a store the new bounds cover must find a table that covers it.
            __atomic_store_n(&g_card_table, args->card_table, __ATOMIC_RELEASE);
            g_card_bundle_table = args->card_bundle_table;
            if (g_sw_ww_enabled_for_gc_heap && args->write_watch_table != nullptr)
                g_write_watch_table = args->write_watch_table;
            __atomic_store_n(&g_lowest_address, args->lowest_address, __ATOMIC_RELEASE);
            __atomic_store_n(&g_highest_address, args->highest_address, __ATOMIC_RELEASE);
            return;
        case WriteBarrierOp::StompEphemeral:
            g_ephemeral_low = args->ephemeral_low;
            g_ephemeral_high = args->ephemeral_high;
            return;
        case WriteBarrierOp::Initialize:
            g_card_table = args->card_table;
            g_card_bundle_table = args->card_bundle_table;
            g_write_watch_table = args->write_watch_table;
            g_lowest_address = args->lowest_address;
            g_highest_address = args->highest_address;
            g_ephemeral_low = args->ephemeral_low;
            g_ephemeral_high = args->ephemeral_high;
            return;
        case WriteBarrierOp::SwitchToWriteWatch:
            g_write_watch_table = args->write_watch_table;
            g_sw_ww_enabled_for_gc_heap = true;
            return;
        case WriteBarrierOp::SwitchToNonWriteWatch:
            g_write_watch_table = nullptr;
            g_sw_ww_enabled_for_gc_heap = false;
            return;
        }
    }

    void EnableFinalization(bool gcHasWorkForFinalizerThread) override
    {
        if (gcHasWorkForFinalizerThread)
            osnet_gcee_enable_finalization();
    }

    void HandleFatalError(unsigned int) override { osnet_gcos_fatal("the GC failed"); }
    bool EagerFinalized(Object*) override { return false; }
    MethodTable* GetFreeObjectMethodTable() override { return (MethodTable*)osnet_gcee_free_type(); }

    bool GetBooleanConfigValue(const char* privateKey, const char* publicKey, bool* value) override
    {
        int64_t number;
        if (!GetIntConfigValue(privateKey, publicKey, &number))
            return false;
        *value = number != 0;
        return true;
    }

    bool GetIntConfigValue(const char* privateKey, const char* publicKey, int64_t* value) override
    {
        int found;
        int64_t configured = osnet_gcos_option(privateKey, &found);
        if (found)
        {
            *value = configured;
            return true;
        }
        // Defaults (OS-Plan.md §3.9): conservative stacks, no background or server GC threads, and the whole-RAM heap,
        // mapped at boot and handed over as "large pages" so it is never decommitted.
        uint8_t* base;
        size_t size;
        osnet_gcos_heap(&base, &size);
        if (strcmp(privateKey, "gcConservative") == 0)
            *value = 1;
        else if (strcmp(privateKey, "gcConcurrent") == 0 || strcmp(privateKey, "gcServer") == 0)
            *value = 0;
        else if (strcmp(privateKey, "GCLargePages") == 0)
            *value = 1;
        else if (strcmp(privateKey, "GCRegionRange") == 0)
            *value = (int64_t)size;
        else if (strcmp(privateKey, "GCRegionSize") == 0)
        {
            // A 256th of the heap, 1 to 4 MiB. Upstream sizes regions for a range at least twice the memory it may use;
            // here the range is the memory, so what regions waste is lost: each generation holds at least one region and
            // LOH and POH a large one (8 units) each, 76 MiB of a 240 MiB heap at upstream's 4 MiB, and free basic
            // regions back a large one only once the GC has returned them to the range, which it does gradually, not
            // when a large allocation fails (OS-Plan D56).
            size_t region = (size_t)1 << 20;
            while (region < ((size_t)4 << 20) && region * 2 * 256 <= size)
                region *= 2;
            *value = (int64_t)region;
        }
        else if (strcmp(privateKey, "GCgen0size") == 0)
        {
            // An eighth of the heap, at most the last-level cache, 8 to 32 MiB (32 MiB at 512 MiB of RAM). From the cache
            // size the GC would take about 3 MiB under TCG, and each collection has a fixed cost (every CPU stopped, the
            // old generation's cards scanned): under KVM a sixteenth gave the allocation benchmark 173 collections and
            // 28% of its time in them, an eighth 95 and 18%, with Roslyn, HTTP and their heaps unchanged
            // (Runtime-Perf-Plan.md §14). A gen0 larger than the cache slows allocation itself (Tech-Debt R40). The floor
            // wins over the cache: P7's benchmark ran at half speed on 8 CPUs with a 3 MiB budget (OS-Plan.md P7).
            size_t gen0 = size / 8;
            size_t cache = GCToOSInterface::GetCacheSizePerLogicalCpu(true);
            if (cache != 0 && gen0 > cache)
                gen0 = cache;
            *value = (int64_t)(gen0 < ((size_t)8 << 20) ? ((size_t)8 << 20) : gen0 > ((size_t)32 << 20) ? ((size_t)32 << 20) : gen0);
        }
        else if (strcmp(privateKey, "GCHeapHardLimit") == 0)
            *value = (int64_t)(size + size / 32);       // the heap plus its bookkeeping (card, brick and mark tables)
        else
            return false;
        return true;
    }

    bool GetStringConfigValue(const char*, const char*, const char**) override { return false; }
    void FreeStringConfigValue(const char*) override {}
    bool IsGCThread() override { return false; }
    bool WasCurrentThreadCreatedByGC() override { return false; }
    void WalkAsyncPinnedForPromotion(Object*, ScanContext*, promote_func*) override {}
    void WalkAsyncPinned(Object*, void*, void (*)(Object*, Object*, void*)) override {}
    IGCToCLREventSink* EventSink() override { return nullptr; }
    uint32_t GetTotalNumSizedRefHandles() override { return 0; }
    bool AnalyzeSurvivorsRequested(int) override { return false; }
    void AnalyzeSurvivorsFinished(size_t, int, uint64_t, void (*)()) override {}
    void VerifySyncTableEntry() override {}
    void UpdateGCEventStatus(int, int, int, int) override {}
    void LogStressMsg(unsigned, unsigned, const StressLogMsg&) override {}
    uint32_t GetCurrentProcessCpuCount() override { return osnet_gcos_cpu_count(); }
    void DiagAddNewRegion(int, uint8_t*, uint8_t*, uint8_t*) override {}
    void LogErrorToHost(const char* message) override { osnet_gcos_log(message); }
    uint64_t GetThreadOSThreadId(Thread*) override { return osnet_gcos_thread_id(); }
    void TriggerClientBridgeProcessing(MarkCrossReferencesArgs*) override {}
    bool IsClientBridgeProcessingActive() override { return false; }
};

static OsNetGCToCLR s_toClr;

extern "C"
{
    // Before any managed allocation: the kernel's statics are its first objects.
    int osnet_gc_initialize()
    {
        VersionInfo info = { EE_INTERFACE_MAJOR_VERSION, 0, 0, "os.net" };
        GC_VersionInfo(&info);
        if (FAILED(GC_Initialize(&s_toClr, &s_heap, &s_handles, &s_dacVars)))
            return 0;
        if (FAILED(s_heap->Initialize()) || !s_handles->Initialize())
            return 0;
        s_store = s_handles->GetGlobalHandleStore();
        return 1;
    }

    Object* osnet_gc_alloc(gc_alloc_context* context, size_t size, uint32_t flags) { return s_heap->Alloc(context, size, flags); }
    void osnet_gc_publish(uint8_t* obj) { s_heap->PublishObject(obj); }
    int osnet_gc_collect(int generation, int mode) { return (int)s_heap->GarbageCollect(generation, false, mode); }
    int osnet_gc_collection_count(int generation) { return s_heap->CollectionCount(generation, 0); }
    int osnet_gc_max_generation() { return (int)s_heap->GetMaxGeneration(); }
    unsigned osnet_gc_generation(Object* obj) { return s_heap->WhichGeneration(obj); }
    size_t osnet_gc_bytes_in_use() { return s_heap->GetTotalBytesInUse(); }
    uint64_t osnet_gc_allocated_bytes() { return s_heap->GetTotalAllocatedBytes(); }
    int64_t osnet_gc_pause_duration() { return s_heap->GetTotalPauseDuration(); }
    int osnet_gc_is_promoted(Object* obj) { return s_heap->IsPromoted(obj) ? 1 : 0; }
    int osnet_gc_in_heap(void* address) { return s_heap->IsHeapPointer(address, false) ? 1 : 0; }

    // Every object of every generation, large and pinned ones too, to osnet_gcee_heap_object; with the world stopped.
    void osnet_gc_walk_heap()
    {
        s_heap->DiagWalkHeap([](Object* obj, void*) { osnet_gcee_heap_object(obj); return true; }, nullptr, (int)s_heap->GetMaxGeneration(), true);
    }
    void osnet_gc_fix_alloc_context(gc_alloc_context* context) { NoStop noStop; s_heap->FixAllocContext(context, nullptr, nullptr); }

    // After a collection: heap size and the free space between its objects, as of that collection.
    void osnet_gc_last_info(uint64_t* heapBytes, uint64_t* fragmentedBytes, uint32_t* generation, int* compacted)
    {
        uint64_t highLoad, totalAvailable, memLoad, committed, promoted, pinned, finalizing, index;
        uint32_t pausePct;
        bool compaction, concurrent;
        uint64_t genInfo[5 * 4] = {};
        uint64_t pauseInfo[2] = {};
        s_heap->GetMemoryInfo(&highLoad, &totalAvailable, &memLoad, heapBytes, fragmentedBytes, &committed, &promoted,
                              &pinned, &finalizing, &index, generation, &pausePct, &compaction, &concurrent, genInfo, pauseInfo, 0);
        *compacted = compaction ? 1 : 0;
    }

    // Why the GC refused an allocation: its last OOM record and where its heap went (logged before the kernel halts).
    void osnet_gc_report_oom()
    {
        static const char* const reasons[] = { "none", "budget", "can't commit", "can't reserve", "no LOH space", "low memory", "unproductive full GC" };
        const oom_history* oom = s_dacVars.oom_info;
        uint64_t highLoad, totalAvailable, memLoad, heapBytes, fragmentedBytes, committed, promoted, pinned, finalizing, index;
        uint32_t generation, pausePct;
        bool compaction, concurrent;
        uint64_t genInfo[5 * 4] = {};
        uint64_t pauseInfo[2] = {};
        s_heap->GetMemoryInfo(&highLoad, &totalAvailable, &memLoad, &heapBytes, &fragmentedBytes, &committed, &promoted,
                              &pinned, &finalizing, &index, &generation, &pausePct, &compaction, &concurrent, genInfo, pauseInfo, 0);
        char line[200];
        snprintf(line, sizeof line, "out of memory (%s) allocating %zu bytes: heap %llu KiB, %llu KiB of it free between objects, %llu KiB committed of %llu KiB",
                 (unsigned)oom->reason < sizeof reasons / sizeof *reasons ? reasons[oom->reason] : "?", oom->alloc_size,
                 (unsigned long long)(heapBytes >> 10), (unsigned long long)(fragmentedBytes >> 10),
                 (unsigned long long)(committed >> 10), (unsigned long long)(totalAvailable >> 10));
        osnet_gcos_log(line);
    }

    void* osnet_gc_handle_alloc(Object* obj, int type) { NoStop noStop; return s_store->CreateHandleOfType(obj, (HandleType)type); }
    void* osnet_gc_handle_alloc_dependent(Object* primary, Object* secondary) { NoStop noStop; return s_store->CreateDependentHandle(primary, secondary); }
    void osnet_gc_handle_free(void* handle) { NoStop noStop; s_handles->DestroyHandleOfUnknownType((OBJECTHANDLE)handle); }
    void osnet_gc_handle_set(void* handle, Object* obj) { NoStop noStop; s_handles->StoreObjectInHandle((OBJECTHANDLE)handle, obj); }
    Object* osnet_gc_handle_get_dependent(void* handle) { return s_handles->GetDependentHandleSecondary((OBJECTHANDLE)handle); }
    void osnet_gc_handle_set_dependent(void* handle, Object* secondary) { NoStop noStop; s_handles->SetDependentHandleSecondary((OBJECTHANDLE)handle, secondary); }
    int osnet_gc_handle_type(void* handle) { return (int)s_handles->HandleFetchType((OBJECTHANDLE)handle); }
    Object* osnet_gc_handle_compare_exchange(void* handle, Object* value, Object* comparand)
    {
        NoStop noStop;
        return s_handles->InterlockedCompareExchangeObjectInHandle((OBJECTHANDLE)handle, value, comparand);
    }

    Object* osnet_gc_next_finalizable() { NoStop noStop; return s_heap->GetNextFinalizable(); }
    size_t osnet_gc_finalizable_count() { return s_heap->GetNumberOfFinalizable(); }
    int osnet_gc_register_for_finalization(Object* obj) { NoStop noStop; return s_heap->RegisterForFinalization(-1, obj) ? 1 : 0; }
    void osnet_gc_set_finalization_run(Object* obj) { NoStop noStop; s_heap->SetFinalizationRun(obj); }

    // A conservative or precise root: called by the kernel's scan with the GC's callback.
    void osnet_gc_promote(promote_func* fn, Object** slot, ScanContext* sc, uint32_t flags) { fn(slot, sc, flags); }
    int osnet_gc_scan_is_promotion(ScanContext* sc) { return sc->promotion ? 1 : 0; }

    // Card marking after a copy of references into [destination, destination + length) (RhBulkMoveWithWriteBarrier).
    void osnet_gc_bulk_barrier(void* destination, size_t length)
    {
        uint8_t* start = (uint8_t*)destination;
        if (length == 0 || start < g_lowest_address || start >= g_highest_address)
            return;
        if (g_sw_ww_enabled_for_gc_heap)
        {
            size_t first = (size_t)start >> 12;
            size_t last = ((size_t)start + length - 1) >> 12;
            memset(&g_write_watch_table[first], 0xFF, last - first + 1);
        }
        size_t startAddress = (size_t)start;
        size_t endAddress = startAddress + length;
        for (size_t clump = startAddress >> 11; clump < (endAddress + 0x7FF) >> 11; clump++)
        {
            uint8_t* card = (uint8_t*)g_card_table + clump;
            if (*card != 0xFF)
                *card = 0xFF;
        }
        for (size_t bundle = startAddress >> 21; bundle < (endAddress + 0x1FFFFF) >> 21; bundle++)
        {
            uint8_t* bundleByte = (uint8_t*)g_card_bundle_table + bundle;
            if (*bundleByte != 0xFF)
                *bundleByte = 0xFF;
        }
    }
}
