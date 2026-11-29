// What the collection in progress was asked for and what it found, for the kernel's pause statistics
// (GcEnvironment.RestartEE). Upstream keeps these private to gc_heap; cdac_data<gc_heap>, its friend for the data contract
// reader, is not specialized in the GC's own sources, so this file specializes it as its reader. Compiled as the GC's
// sources are (workstation).
#include "gcinternal.h"

template<> struct cdac_data<WKS::gc_heap>
{
    static int Reason() { return (int)WKS::gc_heap::settings.reason; }
    static int CompactReason() { return WKS::gc_heap::gc_data_per_heap.get_mechanism(WKS::gc_heap_compact); }

    static void Survival(uint64_t* pinned, uint64_t* other)
    {
        *pinned = *other = 0;
        for (int generation = 0; generation <= WKS::gc_heap::settings.condemned_generation; generation++)
        {
            *pinned += WKS::gc_heap::gc_data_per_heap.gen_data[generation].pinned_surv;
            *other += WKS::gc_heap::gc_data_per_heap.gen_data[generation].npinned_surv;
        }
    }

    static void Gen0Budget(size_t* initial, size_t* most)
    {
        WKS::dynamic_data* gen0 = WKS::gc_heap::dynamic_data_of(0);
        *initial = WKS::dd_min_size(gen0);
        *most = WKS::dd_max_size(gen0);
    }
};

// The gc_reason of the collection in progress (gc.h: 0 allocation, 1 induced, 4 large allocation, ...).
extern "C" int osnet_gc_reason() { return cdac_data<WKS::gc_heap>::Reason(); }

// Why it compacts (gcrecord.h's gc_heap_compact_reason), or -1: none recorded, which with regions is also a compaction
// decide_on_compaction_space asked for (sweeping would not leave space for gen0's budget).
extern "C" int osnet_gc_compact_reason() { return cdac_data<WKS::gc_heap>::CompactReason(); }

// Bytes of the condemned generations that survived pinned (conservative roots pin) and not pinned.
extern "C" void osnet_gc_survival(uint64_t* pinned, uint64_t* other) { cdac_data<WKS::gc_heap>::Survival(pinned, other); }

// gen0's budget after initialization: the configured GCgen0size as the GC adjusted it, and the most its tuning may grant.
extern "C" void osnet_gc_gen0_budget(size_t* initial, size_t* most) { cdac_data<WKS::gc_heap>::Gen0Budget(initial, most); }
