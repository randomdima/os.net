// PAL, utilcode and minipal functions the JIT imports, on kernel services. Compiled with the JIT's own
// flags and headers so every signature matches its declaration.
#include "jitpch.h"
#include "cycletimer.h"
#include "minipal/utf8.h"
#include "minipal/time.h"
#include "minipal/log.h"
#include "osnet_native.h"

extern "C" VOID PALAPI RaiseException(DWORD code, DWORD flags, DWORD argCount, CONST ULONG_PTR* args)
{
    // The JIT reports fatal internal errors this way. osnet_native_fatal fails the method being compiled
    // (a managed InvalidProgramException unwinding past these frames), and panics outside a compilation.
    char message[64];
    sprintf_s(message, sizeof message, "JIT RaiseException 0x%x", (unsigned)code);
    osnet_native_fatal(message);
}

extern "C" VOID PALAPI DebugBreak() { osnet_native_fatal("JIT DebugBreak"); }
extern "C" VOID PALAPI OutputDebugStringA(LPCSTR text) { osnet_log_write(text, (int)strlen(text)); }
extern "C" int PALAPI PAL_InitializeDLL() { return 0; }

// The JIT holds these only around one-time global initialisation; it compiles on one thread at a time.
CRITSEC_COOKIE ClrCreateCriticalSection(CrstType, CrstFlags) { return (CRITSEC_COOKIE)1; }
void ClrDeleteCriticalSection(CRITSEC_COOKIE) {}
void ClrEnterCriticalSection(CRITSEC_COOKIE) {}
void ClrLeaveCriticalSection(CRITSEC_COOKIE) {}

static uint64_t ReadTsc()
{
    uint32_t low, high;
    __asm__ volatile("rdtsc" : "=a"(low), "=d"(high));
    return ((uint64_t)high << 32) | low;
}

double CycleTimer::CyclesPerSecond() { return (double)osnet_tsc_frequency(); }
bool CycleTimer::GetThreadCyclesS(uint64_t* cycles) { *cycles = ReadTsc(); return true; }

extern "C" int64_t minipal_hires_ticks() { return (int64_t)ReadTsc(); }
extern "C" int64_t minipal_hires_tick_frequency() { return (int64_t)osnet_tsc_frequency(); }

extern "C" size_t minipal_convert_utf16_to_utf8(const CHAR16_T* source, size_t sourceLength, char* destination, size_t destinationLength, unsigned int flags)
{
    size_t written = 0;
    for (size_t i = 0; i < sourceLength; i++) {
        uint32_t c = source[i];
        if (c >= 0xD800 && c <= 0xDBFF && i + 1 < sourceLength) {
            c = 0x10000 + ((c - 0xD800) << 10) + (source[++i] - 0xDC00);
        }
        char bytes[4];
        int n;
        if (c < 0x80) { bytes[0] = (char)c; n = 1; }
        else if (c < 0x800) { bytes[0] = (char)(0xC0 | (c >> 6)); bytes[1] = (char)(0x80 | (c & 0x3F)); n = 2; }
        else if (c < 0x10000) { bytes[0] = (char)(0xE0 | (c >> 12)); bytes[1] = (char)(0x80 | ((c >> 6) & 0x3F)); bytes[2] = (char)(0x80 | (c & 0x3F)); n = 3; }
        else { bytes[0] = (char)(0xF0 | (c >> 18)); bytes[1] = (char)(0x80 | ((c >> 12) & 0x3F)); bytes[2] = (char)(0x80 | ((c >> 6) & 0x3F)); bytes[3] = (char)(0x80 | (c & 0x3F)); n = 4; }
        if (destinationLength != 0) {
            if (written + n > destinationLength)
                return 0;
            for (int k = 0; k < n; k++)
                destination[written + k] = bytes[k];
        }
        written += n;
    }
    return written;
}

extern "C" int minipal_log_vprint(minipal_log_flags flags, const char* format, va_list args)
{
    char text[512];
    int n = vsnprintf(text, sizeof text, format, args);
    osnet_log_write(text, n < (int)sizeof text ? n : (int)sizeof text - 1);
    return n;
}

// Host CPU features for JitGetProcessorFeatures (upstream jitwrapper.cpp). The kernel passes the JIT its
// instruction-set flags explicitly, so the wrapper's query is unused.
extern "C" int minipal_getcpufeatures() { return 0; }
