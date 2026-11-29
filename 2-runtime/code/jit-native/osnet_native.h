// Kernel services exported from C# (OsNet.Kernel.Runtime.Jit.NativeSupport) to the JIT's native support code.
#pragma once
#include <stddef.h>

#ifdef __cplusplus
extern "C" {
#endif
void* osnet_native_alloc(size_t size);
void osnet_native_free(void* block);
void osnet_log_write(const char* text, int length);
__attribute__((noreturn)) void osnet_native_fatal(const char* reason);
unsigned long long osnet_tsc_frequency(void);
#ifdef __cplusplus
}
#endif
