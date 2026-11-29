// C++ runtime pieces for the in-kernel JIT. No C++ exception can be thrown yet (see README.md): every
// entry point that only exception handling reaches panics with its name.
#include <stddef.h>
#include <stdint.h>
#include "osnet_native.h"

void* operator new(size_t size) { return osnet_native_alloc(size); }
void* operator new[](size_t size) { return osnet_native_alloc(size); }
void operator delete(void* block) noexcept { osnet_native_free(block); }
void operator delete[](void* block) noexcept { osnet_native_free(block); }
void operator delete(void* block, size_t) noexcept { osnet_native_free(block); }
void operator delete[](void* block, size_t) noexcept { osnet_native_free(block); }

namespace std
{
    void terminate() noexcept { osnet_native_fatal("std::terminate"); }
}

extern "C"
{
    // Function-local statics, initialised once although several threads compile at a time (Itanium ABI: byte 0 is
    // "done", which compiled code tests inline; byte 1 is ours, "being initialised"; return 1 when the caller must
    // initialise). A thread that finds another one initialising spins: initialisers are short and run once.
    int __cxa_guard_acquire(uint64_t* guard)
    {
        uint8_t* done = (uint8_t*)guard;
        uint8_t* busy = done + 1;
        while (true)
        {
            if (__atomic_load_n(done, __ATOMIC_ACQUIRE))
                return 0;
            if (!__atomic_exchange_n(busy, 1, __ATOMIC_ACQUIRE))
            {
                if (__atomic_load_n(done, __ATOMIC_ACQUIRE))
                {
                    __atomic_store_n(busy, 0, __ATOMIC_RELEASE);
                    return 0;
                }
                return 1;
            }
            __builtin_ia32_pause();
        }
    }

    void __cxa_guard_release(uint64_t* guard)
    {
        __atomic_store_n((uint8_t*)guard, 1, __ATOMIC_RELEASE);
        __atomic_store_n((uint8_t*)guard + 1, 0, __ATOMIC_RELEASE);
    }

    void __cxa_guard_abort(uint64_t* guard) { __atomic_store_n((uint8_t*)guard + 1, 0, __ATOMIC_RELEASE); }

    [[noreturn]] void __cxa_pure_virtual() { osnet_native_fatal("pure virtual call"); }

    void* __cxa_allocate_exception(size_t) { osnet_native_fatal("C++ throw (JIT internal error)"); }
    [[noreturn]] void __cxa_throw(void*, void*, void (*)(void*)) { osnet_native_fatal("C++ throw (JIT internal error)"); }
    void* __cxa_begin_catch(void*) { osnet_native_fatal("C++ catch"); }
    void __cxa_end_catch() { osnet_native_fatal("C++ catch"); }
    [[noreturn]] void __cxa_rethrow() { osnet_native_fatal("C++ rethrow"); }
    [[noreturn]] void _Unwind_Resume(void*) { osnet_native_fatal("C++ unwind"); }

    // Referenced from unwind tables of functions with cleanups; called only while an exception unwinds.
    int __gxx_personality_v0(int, int, uint64_t, void*, void*) { osnet_native_fatal("C++ personality"); }

    // Type-info vtables that catch clauses reference by address; never dispatched through without exceptions.
    void* _ZTVN10__cxxabiv117__class_type_infoE[4];
    void* _ZTVN10__cxxabiv120__si_class_type_infoE[4];
    void* _ZTVN10__cxxabiv119__pointer_type_infoE[4];
}
