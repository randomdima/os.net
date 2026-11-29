// ICorJitHost for the in-kernel JIT: memory from the kernel's native heap, configuration knobs at their defaults
// except on-stack replacement, which the engine does not support.
#include "jitpch.h"
#include "osnet_native.h"

namespace
{
    class OsNetJitHost : public ICorJitHost
    {
    public:
        void* allocateMemory(size_t size) override { return osnet_native_alloc(size); }
        void freeMemory(void* block) override { osnet_native_free(block); }
        // No on-stack replacement: tier-0 code with loops would stay slow for as long as the loop runs, so the
        // JIT compiles methods with loops optimized straight away (and reports it via setMethodAttribs).
        int getIntConfigValue(const char* name, int defaultValue) override
        {
            if (strcmp(name, "TC_QuickJitForLoops") == 0 || strcmp(name, "TC_OnStackReplacement") == 0)
                return 0;
            return defaultValue;
        }
        const char* getStringConfigValue(const char* name) override { return nullptr; }
        void freeStringConfigValue(const char* value) override {}
        void* allocateSlab(size_t size, size_t* actualSize) override
        {
            *actualSize = size;
            return osnet_native_alloc(size);
        }
        void freeSlab(void* slab, size_t actualSize) override { osnet_native_free(slab); }
    };

    // Constructed on first use: the kernel does not run C++ static constructors.
    alignas(OsNetJitHost) char s_hostStorage[sizeof(OsNetJitHost)];
    OsNetJitHost* s_host;
}

extern "C" ICorJitHost* osnet_jit_host()
{
    if (s_host == nullptr)
        s_host = new (s_hostStorage) OsNetJitHost();
    return s_host;
}
