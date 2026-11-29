// GCToOSInterface, GCEvent and the minipal pieces upstream's GC needs (OS-Plan.md §3.9), over the kernel's C# exports.
// Replaces the GC's gcenv.unix.cpp and events.cpp, which assume POSIX.
#include "common.h"
#include "gcenv.h"
#include <minipal/mutex.h>
#include <minipal/time.h>
#include "osnet_gc.h"

uint32_t g_pageSizeUnixInl = 4096;
uint32_t g_totalCpuCount = 1;
AffinitySet g_processAffinitySet;

static uint8_t* s_heapBase;
static size_t s_heapSize;
static bool s_heapTaken;

static inline uint64_t SaveFlagsAndDisable()
{
    uint64_t flags;
    __asm__ volatile("pushfq; pop %0; cli" : "=r"(flags) : : "memory");
    return flags;
}

static inline void RestoreFlags(uint64_t flags)
{
    __asm__ volatile("push %0; popfq" : : "r"(flags) : "memory", "cc");
}

static inline bool InterruptsEnabled()
{
    uint64_t flags;
    __asm__ volatile("pushfq; pop %0" : "=r"(flags));
    return (flags & 0x200) != 0;
}

bool GCToOSInterface::Initialize()
{
    g_totalCpuCount = osnet_gcos_cpu_count();
    osnet_gcos_heap(&s_heapBase, &s_heapSize);
    if (!g_processAffinitySet.Initialize(g_totalCpuCount))
        return false;
    for (uint32_t i = 0; i < g_totalCpuCount; i++)
        g_processAffinitySet.Add(i);
    return true;
}

void GCToOSInterface::Shutdown() {}

uint64_t GCToOSInterface::GetCurrentThreadIdForLogging() { return osnet_gcos_thread_id(); }
uint32_t GCToOSInterface::GetCurrentProcessId() { return 1; }
bool GCToOSInterface::SetCurrentThreadIdealAffinity(uint16_t, uint16_t) { return false; }
bool GCToOSInterface::GetCurrentThreadIdealProc(uint16_t*) { return false; }
uint32_t GCToOSInterface::GetCurrentProcessorNumber() { return osnet_gcos_cpu_index(); }
bool GCToOSInterface::CanGetCurrentProcessorNumber() { return true; }
void GCToOSInterface::DebugBreak() { osnet_gcos_fatal("GC debug break"); }
void GCToOSInterface::Sleep(uint32_t sleepMSec) { osnet_gcos_sleep(sleepMSec); }
void GCToOSInterface::YieldThread(uint32_t) { osnet_gcos_yield(); }

void* GCToOSInterface::VirtualReserve(size_t size, size_t alignment, uint32_t, uint16_t)
{
    return osnet_gcos_reserve(size, alignment < 4096 ? 4096 : alignment);
}

// Kernel address space is never given back; the GC releases only what it reserved for structures it outgrew.
bool GCToOSInterface::VirtualRelease(void*, size_t) { return true; }

bool GCToOSInterface::VirtualCommit(void* address, size_t size, uint16_t)
{
    if ((uint8_t*)address >= s_heapBase && (uint8_t*)address < s_heapBase + s_heapSize)
        return true;
    return osnet_gcos_commit(address, size) != 0;
}

// The whole-RAM heap: mapped and zeroed at boot, handed over once (GCLargePages, which also means never decommitted).
void* GCToOSInterface::VirtualReserveAndCommitLargePages(size_t size, uint16_t)
{
    if (s_heapTaken || size > s_heapSize)
        return nullptr;
    s_heapTaken = true;
    return s_heapBase;
}

// Only bookkeeping is decommitted (never the heap, see above). It stays mapped; zeroing keeps the guarantee a later
// commit relies on.
bool GCToOSInterface::VirtualDecommit(void* address, size_t size)
{
    memset(address, 0, size);
    return true;
}

bool GCToOSInterface::VirtualReset(void*, size_t, bool) { return true; }
bool GCToOSInterface::SupportsWriteWatch() { return false; }
void GCToOSInterface::ResetWriteWatch(void*, size_t) {}
bool GCToOSInterface::GetWriteWatch(bool, void*, size_t, void**, uintptr_t* count) { *count = 0; return false; }

// The whole last-level cache, as upstream's Unix GCToOSInterface reports it; 0 if unknown. Upstream's own sizing from it
// does not apply here: GCgen0size is always configured and GCHeapHardLimit turns off its trim to the cache.
size_t GCToOSInterface::GetCacheSizePerLogicalCpu(bool)
{
    int found;
    int64_t configured = osnet_gcos_option("CacheSize", &found);
    return found ? (size_t)configured : osnet_gcos_cache_size();
}

bool GCToOSInterface::SetThreadAffinity(uint16_t) { return false; }
bool GCToOSInterface::BoostThreadPriority() { return false; }

const AffinitySet* GCToOSInterface::SetGCThreadsAffinitySet(uintptr_t, const AffinitySet* configAffinitySet)
{
    return &g_processAffinitySet;
}

size_t GCToOSInterface::GetVirtualMemoryLimit() { return (size_t)1 << 46; }
size_t GCToOSInterface::GetVirtualMemoryMaxAddress() { return (size_t)-1; }

uint64_t GCToOSInterface::GetPhysicalMemoryLimit(bool* is_restricted)
{
    if (is_restricted)
        *is_restricted = false;
    uint64_t total, available;
    osnet_gcos_memory(&total, &available);
    return total;
}

void GCToOSInterface::GetMemoryStatus(uint64_t restricted_limit, uint32_t* memory_load, uint64_t* available_physical, uint64_t* available_page_file)
{
    uint64_t total, available;
    osnet_gcos_memory(&total, &available);
    if (memory_load)
        *memory_load = total == 0 ? 0 : (uint32_t)((total - available) * 100 / total);
    if (available_physical)
        *available_physical = available;
    if (available_page_file)
        *available_page_file = 0;
}

uint32_t GCToOSInterface::GetTotalProcessorCount() { return g_totalCpuCount; }
uint32_t GCToOSInterface::GetMaxProcessorCount() { return g_totalCpuCount; }
bool GCToOSInterface::CanEnableGCNumaAware() { return false; }
bool GCToOSInterface::GetNumaInfo(uint16_t* total_nodes, uint32_t* max_procs_per_node) { return false; }
bool GCToOSInterface::CanEnableGCCPUGroups() { return false; }
bool GCToOSInterface::GetCPUGroupInfo(uint16_t* total_groups, uint32_t* max_procs_per_group) { return false; }

bool GCToOSInterface::GetProcessorForHeap(uint16_t heap_number, uint16_t* proc_no, uint16_t* node_no)
{
    *proc_no = (uint16_t)(heap_number % g_totalCpuCount);
    *node_no = 0;
    return true;
}

bool GCToOSInterface::ParseGCHeapAffinitizeRangesEntry(const char**, size_t*, size_t*) { return false; }

// ---- events: GC threads wait only for short GC-internal handoffs, so a waiter yields instead of blocking ----

class GCEvent::Impl
{
public:
    volatile bool signaled;
    bool manualReset;

    Impl(bool manual, bool initial) : signaled(initial), manualReset(manual) {}

    uint32_t Wait(uint32_t milliseconds)
    {
        uint64_t frequency = osnet_gcos_tick_frequency();
        uint64_t deadline = milliseconds == INFINITE ? UINT64_MAX : osnet_gcos_ticks() + frequency / 1000 * milliseconds;
        while (true)
        {
            if (manualReset ? __atomic_load_n(&signaled, __ATOMIC_ACQUIRE) : __atomic_exchange_n(&signaled, false, __ATOMIC_ACQ_REL))
                return WAIT_OBJECT_0;
            if (osnet_gcos_ticks() >= deadline)
                return WAIT_TIMEOUT;
            osnet_gcos_yield();
        }
    }
};

GCEvent::GCEvent() : m_impl(nullptr) {}

void GCEvent::CloseEvent()
{
    delete m_impl;
    m_impl = nullptr;
}

void GCEvent::Set() { __atomic_store_n(&m_impl->signaled, true, __ATOMIC_RELEASE); }
void GCEvent::Reset() { __atomic_store_n(&m_impl->signaled, false, __ATOMIC_RELEASE); }
uint32_t GCEvent::Wait(uint32_t timeout, bool) { return m_impl->Wait(timeout); }

bool GCEvent::CreateAutoEventNoThrow(bool initialState) { return (m_impl = new (nothrow) Impl(false, initialState)) != nullptr; }
bool GCEvent::CreateManualEventNoThrow(bool initialState) { return (m_impl = new (nothrow) Impl(true, initialState)) != nullptr; }
bool GCEvent::CreateOSAutoEventNoThrow(bool initialState) { return CreateAutoEventNoThrow(initialState); }
bool GCEvent::CreateOSManualEventNoThrow(bool initialState) { return CreateManualEventNoThrow(initialState); }

// ---- minipal ----

// A recursive spinlock held with interrupts off, so its holder is never stopped for a collection; in pthread_mutex_t's storage.
struct OsNetMutex
{
    uint32_t owner;     // CPU index + 1
    uint32_t depth;
    uint64_t flags;
};
static_assert(sizeof(OsNetMutex) <= sizeof(MINIPAL_MUTEX_IMPL), "mutex storage");

extern "C" bool minipal_mutex_init(minipal_mutex* mt)
{
    memset(mt, 0, sizeof(*mt));
    return true;
}

extern "C" void minipal_mutex_destroy(minipal_mutex*) {}

extern "C" void minipal_mutex_enter(minipal_mutex* mt)
{
    OsNetMutex* m = (OsNetMutex*)&mt->_impl;
    uint64_t flags = SaveFlagsAndDisable();
    uint32_t me = osnet_gcos_cpu_index() + 1;
    if (__atomic_load_n(&m->owner, __ATOMIC_RELAXED) == me)
    {
        m->depth++;
        return;
    }
    uint32_t expected = 0;
    while (!__atomic_compare_exchange_n(&m->owner, &expected, me, false, __ATOMIC_ACQUIRE, __ATOMIC_RELAXED))
    {
        expected = 0;
        __builtin_ia32_pause();
    }
    m->depth = 1;
    m->flags = flags;
}

extern "C" void minipal_mutex_leave(minipal_mutex* mt)
{
    OsNetMutex* m = (OsNetMutex*)&mt->_impl;
    if (--m->depth != 0)
        return;
    uint64_t flags = m->flags;
    __atomic_store_n(&m->owner, 0, __ATOMIC_RELEASE);
    RestoreFlags(flags);
}

// minipal_hires_ticks and its frequency come from 2-runtime/code/jit-native (osnet_pal.cpp): the TSC.
extern "C" int64_t minipal_lowres_ticks() { return (int64_t)(osnet_gcos_ticks() / (osnet_gcos_tick_frequency() / 1000)); }

// Only background GC asks for this, which is off; a full fence on this CPU is what it would add on x86.
extern "C" void minipal_memory_barrier_process_wide() { __atomic_thread_fence(__ATOMIC_SEQ_CST); }
