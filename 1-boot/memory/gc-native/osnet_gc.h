// The kernel's side of upstream's GC (OS-Plan.md §3.9): C# exports the glue calls (OsNet.Kernel.Runtime.GcEnvironment), and
// the entry points C# calls into the GC (osnet_gc_*, implemented in osnet_gc_ee.cpp).
#pragma once
#include <stddef.h>
#include <stdint.h>

struct ScanContext;
struct gc_alloc_context;
class Object;
typedef void promote_func(Object**, ScanContext*, uint32_t);
typedef void enum_alloc_context_func(gc_alloc_context*, void*);

extern "C"
{
    // ---- implemented in C# ----

    // The premapped whole-RAM heap: [*base, *base + *size), zeroed at boot.
    void osnet_gcos_heap(uint8_t** base, size_t* size);
    // Kernel address space for the GC's bookkeeping, committed on demand (zeroed frames).
    void* osnet_gcos_reserve(size_t size, size_t alignment);
    int osnet_gcos_commit(void* address, size_t size);
    void osnet_gcos_memory(uint64_t* total, uint64_t* available);
    uint32_t osnet_gcos_cpu_count(void);
    // The last-level cache's size from CPUID (CpuFeatures), 0 if unknown.
    size_t osnet_gcos_cache_size(void);
    uint32_t osnet_gcos_cpu_index(void);
    uint64_t osnet_gcos_thread_id(void);
    void osnet_gcos_sleep(uint32_t milliseconds);
    void osnet_gcos_yield(void);
    uint64_t osnet_gcos_ticks(void);
    uint64_t osnet_gcos_tick_frequency(void);
    // A `gc.<key>=<number>` kernel option, else 0 with *found false.
    int64_t osnet_gcos_option(const char* key, int* found);
    void osnet_gcos_log(const char* text);
    [[noreturn]] void osnet_gcos_fatal(const char* reason);

    void osnet_gcee_suspend(void);
    void osnet_gcee_restart(void);
    void osnet_gcee_scan_roots(promote_func* fn, ScanContext* sc, int condemned, int maxGeneration);
    void osnet_gcee_start_work(int condemned, int maxGeneration);
    void osnet_gcee_done(int condemned);
    void osnet_gcee_heap_object(Object* obj);
    // A boundary between the GC's phases, for the pause split (GcEnvironment.GcPhase).
    void osnet_gcee_phase(int phase);
    uint8_t* osnet_gcee_loader_allocator(Object* obj);
    gc_alloc_context* osnet_gcee_alloc_context(void);
    void osnet_gcee_enum_alloc_contexts(enum_alloc_context_func* fn, void* param);
    void* osnet_gcee_thread(void);
    void osnet_gcee_enable_finalization(void);
    void* osnet_gcee_free_type(void);

    // ---- implemented in osnet_gc_ee.cpp, called from C# and 1-boot/machine/boot/entry.S ----

    extern uint8_t* g_lowest_address;
    extern uint8_t* g_highest_address;
    extern uint8_t* g_ephemeral_low;
    extern uint8_t* g_ephemeral_high;
    extern uint32_t* g_card_table;
    extern uint32_t* g_card_bundle_table;
    extern uint8_t* g_write_watch_table;
}
