// What upstream's GC needs from the C and C++ runtimes beyond 2-runtime/code/jit-native's, and the vector sort it links but may not use:
// the kernel's ISA floor has no AVX (OS-Plan.md D10), so the GC sorts with introsort.
#include <stddef.h>
#include <stdint.h>
#include <stdarg.h>
#include <new>
#include "osnet_gc.h"

extern "C" void* osnet_native_alloc(size_t size);
extern "C" void osnet_native_free(void* block);
extern "C" int vsnprintf(char* buffer, size_t capacity, const char* format, va_list args);

const std::nothrow_t std::nothrow{};

void* operator new(size_t size, const std::nothrow_t&) noexcept { return osnet_native_alloc(size); }
void* operator new[](size_t size, const std::nothrow_t&) noexcept { return osnet_native_alloc(size); }

enum class InstructionSet { AVX2 = 0, AVX512F = 1, NEON = 2 };
void InitSupportedInstructionSet(int32_t) {}
bool IsSupportedInstructionSet(InstructionSet) { return false; }
void do_vxsort_avx2(uint8_t**, uint8_t**, uint8_t*, uint8_t*) { osnet_gcos_fatal("vxsort without AVX2"); }
void do_vxsort_avx512(uint8_t**, uint8_t**, uint8_t*, uint8_t*) { osnet_gcos_fatal("vxsort without AVX-512"); }

extern "C"
{
    // Global destructors never run: the kernel does not exit.
    void* __dso_handle;
    int __cxa_atexit(void (*)(void*), void*, void*) { return 0; }

    unsigned long strtoul(const char* s, char** end, int base)
    {
        unsigned long value = 0;
        while (*s == ' ')
            s++;
        if (base == 0)
            base = (s[0] == '0' && (s[1] == 'x' || s[1] == 'X')) ? 16 : 10;
        if (base == 16 && s[0] == '0' && (s[1] == 'x' || s[1] == 'X'))
            s += 2;
        while (true)
        {
            int digit = *s >= '0' && *s <= '9' ? *s - '0' : *s >= 'a' && *s <= 'f' ? *s - 'a' + 10 : *s >= 'A' && *s <= 'F' ? *s - 'A' + 10 : 99;
            if (digit >= base)
                break;
            value = value * base + digit;
            s++;
        }
        if (end)
            *end = (char*)s;
        return value;
    }

    unsigned long __isoc23_strtoul(const char* s, char** end, int base) { return strtoul(s, end, base); }

    int snprintf(char* buffer, size_t capacity, const char* format, ...)
    {
        va_list args;
        va_start(args, format);
        int length = vsnprintf(buffer, capacity, format, args);
        va_end(args);
        return length;
    }

    // The GC's log files: there is no file system in the nucleus (fopen64 is 2-runtime/code/jit-native's).
    void* fopen(const char*, const char*) { return nullptr; }

    // EEThreadId's identity: the kernel thread.
    unsigned long pthread_self() { return (unsigned long)osnet_gcos_thread_id(); }
}
