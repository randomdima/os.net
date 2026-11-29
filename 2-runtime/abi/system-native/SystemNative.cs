using System;
using System.Runtime;
using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Threading;
using OsNet.Kernel.Time;

namespace OsNet.Kernel.Platform
{
    /// <summary>
    /// The BCL's OS ABI (<c>libSystem.Native</c> exports, OS-Plan.md D6) as far as the kernel world reaches it,
    /// implemented directly on kernel services. These are <c>SystemNative_*</c> function shapes, not Linux system
    /// calls; anything without a kernel counterpart fails cleanly instead of pretending.
    /// </summary>
    /// <remarks>Synchronization exports live in <see cref="Futex"/> and <see cref="LowLevelMonitor"/>.</remarks>
    internal static unsafe class SystemNative
    {
        private const long MapFailed = -1;

        private static ulong s_randomState;

        [RuntimeExport("SystemNative_Malloc")]
        internal static void* Malloc(nuint size) => NativeHeap.Allocate(size);

        /// <summary>NativeMemory.AllocZeroed; null when the product overflows.</summary>
        [RuntimeExport("SystemNative_Calloc")]
        internal static void* Calloc(nuint count, nuint size)
        {
            if (size != 0 && count > nuint.MaxValue / size)
                return null;
            return NativeHeap.AllocateZeroed(count * size);
        }

        [RuntimeExport("SystemNative_Free")]
        internal static void Free(void* pointer) => NativeHeap.Free(pointer);

        [RuntimeExport("SystemNative_AlignedAlloc")]
        internal static void* AlignedAlloc(nuint alignment, nuint size) => NativeHeap.AllocateAligned(alignment, size);

        [RuntimeExport("SystemNative_AlignedFree")]
        internal static void AlignedFree(void* pointer) => NativeHeap.FreeAligned(pointer);

        /// <summary>Anonymous mappings only: mapping files is not supported (ENOTSUP).</summary>
        [RuntimeExport("SystemNative_MMap")]
        internal static void* MMap(void* address, ulong length, int protection, int flags, nint fd, long offset)
        {
            if (fd != -1)
            {
                Scheduler.Current->Errno = Errno.ENOTSUP;
                return (void*)MapFailed;
            }
            return (void*)KernelAddressSpace.AllocateZeroed(length);
        }

        [RuntimeExport("SystemNative_MUnmap")]
        internal static int MUnmap(void* address, ulong length)
        {
            KernelAddressSpace.FreeZeroed((ulong)address, length);
            return 0;
        }

        /// <summary>Mappings are always read/write/no-execute; protection changes are accepted and ignored.</summary>
        [RuntimeExport("SystemNative_MProtect")]
        private static int MProtect(void* address, ulong length, int protection) => 0;

        /// <summary>The kernel release (uname -r) for <c>Environment.OSVersion</c>: a heap copy, which the caller frees.</summary>
        [RuntimeExport("SystemNative_GetUnixRelease")]
        private static byte* GetUnixRelease() => CopyToHeap("0.1.0-os.net"u8);

        /// <summary>
        /// The executable's path, as minipal_getexepath gives it: a heap copy the caller frees.
        /// <c>AppContext.BaseDirectory</c> is its directory.
        /// </summary>
        /// <remarks>
        /// All apps share one domain, which caches the answer, so it names the runtime in <c>/system</c> (beside the
        /// framework) rather than any one app. The file does not exist.
        /// </remarks>
        [RuntimeExport("SystemNative_GetProcessPath")]
        private static byte* GetProcessPath() => CopyToHeap("/system/osnet"u8);

        private static byte* CopyToHeap(ReadOnlySpan<byte> text)
        {
            var copy = (byte*)NativeHeap.Allocate((ulong)text.Length + 1);
            text.CopyTo(new Span<byte>(copy, text.Length));
            copy[text.Length] = 0;
            return copy;
        }

        [RuntimeExport("SystemNative_GetEnv")]
        private static byte* GetEnv(byte* name) => null;

        [RuntimeExport("SystemNative_GetErrNo")]
        private static int GetErrNo() => Scheduler.Current->Errno;

        [RuntimeExport("SystemNative_SetErrNo")]
        private static void SetErrNo(int value) => Scheduler.Current->Errno = value;

        /// <summary>Monotonic time in nanoseconds (Stopwatch.Frequency on Unix is 1e9).</summary>
        [RuntimeExport("SystemNative_GetTimestamp")]
        private static ulong GetTimestamp() => Tsc.NanosecondsSinceBoot;

        /// <summary>
        /// The leading fields of Interop.Sys.ProcessCpuInformation: its kernel-time slot carries the CPUs' total idle
        /// time; the user-time slot after it is unused.
        /// </summary>
        private struct CpuSample
        {
            public ulong Nanoseconds;
            public ulong IdleNanoseconds;
        }

        /// <summary>
        /// Busy share of all CPUs since <paramref name="previous"/>, in percent, and records the new sample there. The
        /// thread pool gates starvation injection and hill climbing on it. Everything not halted counts as busy.
        /// </summary>
        [RuntimeExport("SystemNative_GetCpuUtilization")]
        private static double GetCpuUtilization(CpuSample* previous)
        {
            ulong now = Tsc.NanosecondsSinceBoot;
            ulong idle = Scheduler.IdleNanoseconds;
            double capacity = (double)(now - previous->Nanoseconds) * Smp.OnlineCount;
            double busy = capacity - (idle - previous->IdleNanoseconds);
            previous->Nanoseconds = now;
            previous->IdleNanoseconds = idle;
            return capacity > 0 && busy > 0 ? busy * 100 / capacity : 0;
        }

        /// <summary>UTC wall-clock time in 100 ns ticks since 1970-01-01 (CoreLib adds DateTime.UnixEpochTicks).</summary>
        [RuntimeExport("SystemNative_GetSystemTimeAsTicks")]
        private static long GetSystemTimeAsTicks() => RealTimeClock.UtcNowTicks - RealTimeClock.UnixEpochTicks;

        [RuntimeExport("SystemNative_GetLowResolutionTimestamp")]
        private static long GetLowResolutionTimestamp() => (long)(Tsc.NanosecondsSinceBoot / 1_000_000);

        /// <summary>
        /// splitmix64 over a shared counter seeded from the TSC: adequate for hashing seeds, never for cryptography. A call
        /// claims its stretch of the sequence with one atomic add, so callers on other CPUs never wait (Tech-Debt R20).
        /// </summary>
        [RuntimeExport("SystemNative_GetNonCryptographicallySecureRandomBytes")]
        private static void GetRandomBytes(byte* buffer, int length)
        {
            const ulong Golden = 0x9E37_79B9_7F4A_7C15;
            if (System.Threading.Volatile.Read(ref s_randomState) == 0)
                System.Threading.Interlocked.CompareExchange(ref s_randomState, Tsc.Now | 1, 0);
            ulong words = (ulong)(length + 7) / 8;
            ulong state = System.Threading.Interlocked.Add(ref s_randomState, words * Golden) - words * Golden;
            for (int i = 0; i < length; i += 8)
            {
                state += Golden;
                ulong z = state;
                z = (z ^ (z >> 30)) * 0xBF58_476D_1CE4_E5B9;
                z = (z ^ (z >> 27)) * 0x94D0_49BB_1331_11EB;
                z ^= z >> 31;
                for (int b = 0; b < 8 && i + b < length; b++)
                    buffer[i + b] = (byte)(z >> (8 * b));
            }
        }

        /// <summary>The CPU's DRNG (RDRAND). Fails (-1) without one: there is no other entropy source yet.</summary>
        [RuntimeExport("SystemNative_GetCryptographicallySecureRandomBytes")]
        internal static int GetSecureRandomBytes(byte* buffer, int length)
        {
            if (!CpuFeatures.Rdrand)
                return -1;
            for (int i = 0; i < length; i += sizeof(ulong))
            {
                ulong value;
                // Intel's DRNG guide: retry up to 10 times; persistent failure means a broken DRNG.
                int attempt = 0;
                while (Cpu.TryReadRandom(&value) == 0)
                {
                    if (++attempt == 10)
                        return -1;
                }
                for (int b = 0; b < sizeof(ulong) && i + b < length; b++)
                    buffer[i + b] = (byte)(value >> (8 * b));
            }
            return 0;
        }

        [RuntimeExport("SystemNative_Log")]
        private static void LogMessage(byte* message, int length)
        {
            for (int i = 0; i < length; i++)
                Log.WriteChar((char)message[i]);
        }

        [RuntimeExport("SystemNative_LogError")]
        private static void LogError(byte* message, int length) => LogMessage(message, length);

        [RuntimeExport("SystemNative_SchedGetCpu")]
        private static int SchedGetCpu() => PerCpu.This->Index;

        [RuntimeExport("SystemNative_Abort")]
        private static void Abort() => Panic.Halt("SystemNative_Abort");
    }
}
