// Freestanding C library subset for the in-kernel JIT. Only what the JIT imports (see README.md).
#include <stdarg.h>
#include <stddef.h>
#include <stdint.h>
#include "osnet_native.h"

int memcmp(const void* a, const void* b, size_t n)
{
    const unsigned char *x = a, *y = b;
    for (size_t i = 0; i < n; i++)
        if (x[i] != y[i])
            return x[i] < y[i] ? -1 : 1;
    return 0;
}

int bcmp(const void* a, const void* b, size_t n) { return memcmp(a, b, n); }

void* memchr(const void* s, int c, size_t n)
{
    const unsigned char* p = s;
    for (size_t i = 0; i < n; i++)
        if (p[i] == (unsigned char)c)
            return (void*)(p + i);
    return 0;
}

size_t strlen(const char* s) { size_t n = 0; while (s[n]) n++; return n; }
size_t strnlen(const char* s, size_t max) { size_t n = 0; while (n < max && s[n]) n++; return n; }

int strcmp(const char* a, const char* b)
{
    while (*a && *a == *b) { a++; b++; }
    return (unsigned char)*a - (unsigned char)*b;
}

int strncmp(const char* a, const char* b, size_t n)
{
    for (; n > 0; n--, a++, b++)
        if (*a != *b || !*a)
            return (unsigned char)*a - (unsigned char)*b;
    return 0;
}

static int lower(int c) { return c >= 'A' && c <= 'Z' ? c + 32 : c; }

int strcasecmp(const char* a, const char* b)
{
    while (*a && lower(*a) == lower(*b)) { a++; b++; }
    return lower((unsigned char)*a) - lower((unsigned char)*b);
}

char* strchr(const char* s, int c)
{
    for (;; s++) {
        if (*s == (char)c) return (char*)s;
        if (!*s) return 0;
    }
}

char* strstr(const char* hay, const char* needle)
{
    size_t n = strlen(needle);
    if (!n) return (char*)hay;
    for (; *hay; hay++)
        if (!strncmp(hay, needle, n))
            return (char*)hay;
    return 0;
}

char* strpbrk(const char* s, const char* accept)
{
    for (; *s; s++)
        if (strchr(accept, *s))
            return (char*)s;
    return 0;
}

char* strdup(const char* s)
{
    size_t n = strlen(s) + 1;
    char* copy = osnet_native_alloc(n);
    if (copy)
        for (size_t i = 0; i < n; i++) copy[i] = s[i];
    return copy;
}

long strtol(const char* s, char** end, int base)
{
    while (*s == ' ' || *s == '\t' || *s == '\n') s++;
    int negative = *s == '-';
    if (*s == '-' || *s == '+') s++;
    if ((base == 0 || base == 16) && s[0] == '0' && (s[1] == 'x' || s[1] == 'X')) { s += 2; base = 16; }
    else if (base == 0) base = s[0] == '0' ? 8 : 10;
    long value = 0;
    for (;; s++) {
        int digit = *s >= '0' && *s <= '9' ? *s - '0' : lower(*s) >= 'a' && lower(*s) <= 'z' ? lower(*s) - 'a' + 10 : 99;
        if (digit >= base) break;
        value = value * base + digit;
    }
    if (end) *end = (char*)s;
    return negative ? -value : value;
}

// glibc 2.38+ headers redirect strtol to this name.
long __isoc23_strtol(const char* s, char** end, int base) { return strtol(s, end, base); }

// ---- formatted output ----

typedef struct { char* buffer; size_t capacity; size_t length; } Sink;

static void put(Sink* sink, char c)
{
    if (sink->length + 1 < sink->capacity)
        sink->buffer[sink->length] = c;
    sink->length++;
}

static void put_number(Sink* sink, unsigned long long value, unsigned base, int upper, int negative, int width, int zero, int left)
{
    char digits[24];
    int count = 0;
    do {
        unsigned d = value % base;
        digits[count++] = (char)(d < 10 ? '0' + d : (upper ? 'A' : 'a') + d - 10);
        value /= base;
    } while (value);
    int total = count + negative;
    if (!left && !zero) for (; width > total; width--) put(sink, ' ');
    if (negative) put(sink, '-');
    if (!left && zero) for (; width > total; width--) put(sink, '0');
    while (count) put(sink, digits[--count]);
    if (left) for (; width > total; width--) put(sink, ' ');
}

int vsnprintf(char* buffer, size_t capacity, const char* format, va_list args)
{
    Sink sink = { buffer, capacity, 0 };
    for (const char* f = format; *f; f++) {
        if (*f != '%') { put(&sink, *f); continue; }
        f++;
        int left = 0, zero = 0, width = 0, precision = -1, longs = 0, size = 0;
        for (;; f++) {
            if (*f == '-') left = 1;
            else if (*f == '0') zero = 1;
            else if (*f == '+' || *f == ' ' || *f == '#') {}
            else break;
        }
        if (*f == '*') { width = va_arg(args, int); f++; }
        else while (*f >= '0' && *f <= '9') width = width * 10 + (*f++ - '0');
        if (*f == '.') {
            f++;
            precision = 0;
            if (*f == '*') { precision = va_arg(args, int); f++; }
            else while (*f >= '0' && *f <= '9') precision = precision * 10 + (*f++ - '0');
        }
        for (;; f++) {
            if (*f == 'l') longs++;
            else if (*f == 'z' || *f == 'j' || *f == 't') size = 1;
            else if (*f == 'h') {}
            else break;
        }
        int wide = longs || size;
        switch (*f) {
        case 'd': case 'i': {
            long long v = wide ? va_arg(args, long long) : va_arg(args, int);
            put_number(&sink, v < 0 ? (unsigned long long)-v : (unsigned long long)v, 10, 0, v < 0, width, zero, left);
            break;
        }
        case 'u': case 'x': case 'X': case 'o': {
            unsigned long long v = wide ? va_arg(args, unsigned long long) : va_arg(args, unsigned);
            put_number(&sink, v, *f == 'u' ? 10 : *f == 'o' ? 8 : 16, *f == 'X', 0, width, zero, left);
            break;
        }
        case 'p':
            put(&sink, '0'); put(&sink, 'x');
            put_number(&sink, (uintptr_t)va_arg(args, void*), 16, 0, 0, 0, 0, 0);
            break;
        case 'c': put(&sink, (char)va_arg(args, int)); break;
        case 's': {
            const char* s = va_arg(args, const char*);
            if (!s) s = "(null)";
            int n = (int)strlen(s);
            if (precision >= 0 && precision < n) n = precision;
            if (!left) for (int w = width; w > n; w--) put(&sink, ' ');
            for (int i = 0; i < n; i++) put(&sink, s[i]);
            if (left) for (int w = width; w > n; w--) put(&sink, ' ');
            break;
        }
        case '%': put(&sink, '%'); break;
        default:
            // Floating point and anything else is not needed by the JIT's release paths.
            put(&sink, '?');
            break;
        }
    }
    if (capacity)
        buffer[sink.length < capacity ? sink.length : capacity - 1] = 0;
    return (int)sink.length;
}

int vsprintf_s(char* buffer, size_t capacity, const char* format, va_list args)
{
    int n = vsnprintf(buffer, capacity, format, args);
    return (size_t)n < capacity ? n : -1;
}

int sprintf_s(char* buffer, size_t capacity, const char* format, ...)
{
    va_list args;
    va_start(args, format);
    int n = vsprintf_s(buffer, capacity, format, args);
    va_end(args);
    return n;
}

int sscanf_s(const char* buffer, const char* format, ...) { return 0; }

int memcpy_s(void* dest, size_t destSize, const void* src, size_t count)
{
    if (count > destSize) return 34;    // ERANGE
    for (size_t i = 0; i < count; i++) ((char*)dest)[i] = ((const char*)src)[i];
    return 0;
}

void* memmove(void* dest, const void* src, size_t n);

int memmove_s(void* dest, size_t destSize, const void* src, size_t count)
{
    if (count > destSize) return 34;
    memmove(dest, src, count);
    return 0;
}

// ---- stdio: no files; everything written goes to the kernel log ----

typedef struct OsNetFile OsNetFile;
OsNetFile* stdout = (OsNetFile*)1;

OsNetFile* fopen64(const char* path, const char* mode) { return 0; }
int fclose(OsNetFile* f) { return 0; }
int fflush(OsNetFile* f) { return 0; }
char* fgets(char* s, int n, OsNetFile* f) { return 0; }
int fseek(OsNetFile* f, long offset, int whence) { return -1; }
long ftell(OsNetFile* f) { return -1; }

int fputc(int c, OsNetFile* f)
{
    char ch = (char)c;
    osnet_log_write(&ch, 1);
    return c;
}

size_t fwrite(const void* data, size_t size, size_t count, OsNetFile* f)
{
    osnet_log_write(data, (int)(size * count));
    return count;
}

int vfprintf(OsNetFile* f, const char* format, va_list args)
{
    char text[512];
    int n = vsnprintf(text, sizeof text, format, args);
    osnet_log_write(text, n < (int)sizeof text ? n : (int)sizeof text - 1);
    return n;
}

int fprintf(OsNetFile* f, const char* format, ...)
{
    va_list args;
    va_start(args, format);
    int n = vfprintf(f, format, args);
    va_end(args);
    return n;
}
