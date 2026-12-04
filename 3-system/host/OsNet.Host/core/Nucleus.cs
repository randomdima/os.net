using System;
using System.Runtime.InteropServices;

namespace OsNet.Host
{
    /// <summary>The os.net ABI the host alone uses (<c>OsNetHost_*</c>, bound to the nucleus by entry point).</summary>
    internal static unsafe class Nucleus
    {
        [DllImport("osnet", EntryPoint = "OsNetHost_CommandLine")]
        private static extern int CommandLineNative(char* buffer, int capacity);

        [DllImport("osnet", EntryPoint = "OsNetHost_Log")]
        private static extern void LogNative(char* text, int length);

        /// <summary>The log's history from <paramref name="position"/> on (its oldest byte if that is gone, its end if past it), advancing it; bytes copied.</summary>
        [DllImport("osnet", EntryPoint = "OsNetHost_LogRead")]
        public static extern int LogRead(byte* buffer, int count, ulong* position);

        [DllImport("osnet", EntryPoint = "OsNetHost_PowerOff")]
        public static extern void PowerOff();

        [DllImport("osnet", EntryPoint = "OsNetHost_Reboot")]
        public static extern void Reboot();

        [DllImport("osnet", EntryPoint = "OsNetHost_RecoveryReset")]
        private static extern void RecoveryResetNative(char* cause, int length);

        /// <summary>
        /// Resets the machine now, the host still running, with <paramref name="cause"/> sealed in the boot record as why
        /// (Remote-Diagnostics-Plan.md A7); does not return.
        /// </summary>
        public static void RecoveryReset(string cause)
        {
            fixed (char* text = cause)
                RecoveryResetNative(text, cause.Length);
        }

        // ---- reload (Remote-Diagnostics-Plan.md A4) ----

        [DllImport("osnet", EntryPoint = "OsNetHost_ReloadBegin")]
        public static extern void ReloadBegin();

        /// <returns>Where to write the file's <paramref name="size"/> bytes; null when memory is short.</returns>
        [DllImport("osnet", EntryPoint = "OsNetHost_ReloadFile")]
        public static extern byte* ReloadFile(int kernel, char* path, int pathLength, char* text, int textLength, ulong size, byte* sha256);

        /// <returns>0 when ready; otherwise the refusal's length.</returns>
        [DllImport("osnet", EntryPoint = "OsNetHost_ReloadPrepare")]
        private static extern int ReloadPrepareNative(char* commandLine, int length, char* message, int capacity);

        [DllImport("osnet", EntryPoint = "OsNetHost_ReloadCancel")]
        public static extern void ReloadCancel();

        /// <summary>Starts the prepared nucleus, once the host has stopped; returns only if nothing was prepared.</summary>
        [DllImport("osnet", EntryPoint = "OsNetHost_Reload")]
        public static extern void Reload();

        /// <summary>Ends a reloaded boot's trial; 1 if it was on one.</summary>
        [DllImport("osnet", EntryPoint = "OsNetHost_ReloadConfirm")]
        public static extern int ReloadConfirm();

        /// <summary>Whole seconds left in this boot's trial; -1 when not on trial.</summary>
        [DllImport("osnet", EntryPoint = "OsNetHost_ReloadTrial")]
        public static extern int ReloadTrial();

        /// <summary>Tells the nucleus's watchdog the host is alive (Remote-Diagnostics-Plan.md A6).</summary>
        /// <returns>Milliseconds until the next feed is due; 0 when the watchdog is off.</returns>
        [DllImport("osnet", EntryPoint = "OsNetHost_WatchdogFeed")]
        public static extern int WatchdogFeed();

        [DllImport("osnet", EntryPoint = "OsNetHost_WatchdogStatus")]
        private static extern int WatchdogStatusNative(char* buffer, int capacity);

        /// <summary>The watchdogs' state, for the shell's <c>watchdog</c> (Remote-Diagnostics-Plan.md A7).</summary>
        public static string WatchdogStatus()
        {
            const int Capacity = 512;
            char* buffer = stackalloc char[Capacity];
            return new string(buffer, 0, WatchdogStatusNative(buffer, Capacity));
        }

        /// <returns>Null when the handover is ready; otherwise why the image was refused.</returns>
        public static string ReloadPrepare(string commandLine)
        {
            const int Capacity = 512;
            char* message = stackalloc char[Capacity];
            int length;
            fixed (char* line = commandLine)
                length = ReloadPrepareNative(line, commandLine.Length, message, Capacity);
            return length == 0 ? null : new string(message, 0, Math.Min(length, Capacity));
        }

        /// <summary>Types a character into the console (the shell's line editor reads it), from keys no app holds.</summary>
        [DllImport("osnet", EntryPoint = "OsNetHost_ConsoleType")]
        public static extern void ConsoleType(char c);

        /// <summary>Takes (1) or gives back (0) the PS/2 keyboard's key events; given back, the keyboard types into the console itself.</summary>
        [DllImport("osnet", EntryPoint = "OsNetHost_KeyEventsClaim")]
        public static extern void KeyEventsClaim(int claim);

        /// <summary>Waits for PS/2 key events: HID usages, 0x8000 set on a release, 0xFFFF after an overflow; -1 once given back.</summary>
        [DllImport("osnet", EntryPoint = "OsNetHost_KeyEventsRead")]
        public static extern int KeyEventsRead(ushort* buffer, int capacity);

        /// <summary>
        /// Shows <paramref name="mask"/> on the PS/2 keyboard's LEDs (bit 0 Scroll Lock, 1 Num Lock, 2 Caps Lock; -1 only
        /// asks) without waiting; returns the LED reports the keyboard acknowledged so far.
        /// </summary>
        [DllImport("osnet", EntryPoint = "OsNetHost_KeyboardLeds")]
        public static extern int KeyboardLeds(int mask);

        /// <summary>Gives the console back to the nucleus: a thread blocked reading it sees end of input.</summary>
        [DllImport("osnet", EntryPoint = "OsNetHost_ReturnConsole")]
        public static extern void ReturnConsole();

        /// <summary>Every hosted service has started: the nucleus's tests wait for this.</summary>
        [DllImport("osnet", EntryPoint = "OsNetHost_Started")]
        public static extern void Started();

        /// <summary>1 once the nucleus asks the host to stop; 0 after <paramref name="milliseconds"/>.</summary>
        [DllImport("osnet", EntryPoint = "OsNetHost_WaitForStop")]
        public static extern int WaitForStop(int milliseconds);

        [DllImport("osnet", EntryPoint = "OsNetHost_TestResult")]
        private static extern void TestResultNative(char* name, int length, int passed);

        [DllImport("osnet", EntryPoint = "OsNetHost_TestsDone")]
        public static extern void TestsDone();

        [DllImport("osnet", EntryPoint = "OsNetHost_GcStatistics")]
        private static extern int GcStatisticsNative(char* buffer, int capacity, int reset);

        /// <summary>
        /// Collections, pauses and fragmentation since the last reset, then a line per generation splitting its pauses into
        /// phases; <paramref name="reset"/> starts a new window.
        /// </summary>
        public static string GcStatistics(bool reset)
        {
            const int Capacity = 4096;
            char* buffer = stackalloc char[Capacity];
            int length = GcStatisticsNative(buffer, Capacity, reset ? 1 : 0);
            return new string(buffer, 0, Math.Min(length, Capacity)).TrimEnd('\n');
        }

        [DllImport("osnet", EntryPoint = "OsNetHost_CpuTimes")]
        private static extern int CpuTimesNative(ulong* values, int count);

        /// <summary>
        /// Time since boot, CPU time spent busy (not halted) on every CPU together, context switches, wake IPIs and timer
        /// interrupts since boot, as one line for the shell's `cpu` (measurements diff two of them).
        /// </summary>
        public static string CpuTimes()
        {
            ulong* v = stackalloc ulong[6];
            if (CpuTimesNative(v, 6) < 6)
                return "cpu: not available";
            double upMs = v[0] / 1e6;
            double busyMs = (v[0] * v[1] - v[2]) / 1e6;
            return FormattableString.Invariant(
                $"cpu: {v[1]} CPUs, up {upMs:F3} ms, busy {busyMs:F3} ms, switches {v[3]}, wake IPIs {v[4]}, timer interrupts {v[5]}");
        }

        /// <summary>The raw values of <see cref="CpuTimes"/>: nanoseconds since boot, CPUs, idle nanoseconds of all CPUs, context switches; false if unavailable.</summary>
        public static bool CpuValues(out ulong upNanoseconds, out int processors, out ulong idleNanoseconds, out ulong switches)
        {
            ulong* v = stackalloc ulong[4];
            bool ok = CpuTimesNative(v, 4) == 4;
            (upNanoseconds, processors, idleNanoseconds, switches) = ok ? (v[0], (int)v[1], v[2], v[3]) : (0, 0, 0, 0);
            return ok;
        }

        [DllImport("osnet", EntryPoint = "OsNetHost_Memory")]
        private static extern int MemoryNative(ulong* values, int count);

        /// <summary>Physical memory the nucleus manages, free now, and the fewest free since boot; false if unavailable.</summary>
        public static bool Memory(out ulong managedBytes, out ulong freeBytes, out ulong lowestFreeBytes)
        {
            ulong* v = stackalloc ulong[3];
            bool ok = MemoryNative(v, 3) == 3;
            (managedBytes, freeBytes, lowestFreeBytes) = ok ? (v[0], v[1], v[2]) : (0, 0, 0);
            return ok;
        }

        [DllImport("osnet", EntryPoint = "OsNetHost_Cpuid")]
        private static extern void CpuidNative(uint leaf, uint subleaf, uint* registers);

        /// <summary>CPUID <paramref name="leaf"/> on the calling CPU.</summary>
        public static (uint Eax, uint Ebx, uint Ecx, uint Edx) Cpuid(uint leaf, uint subleaf = 0)
        {
            uint* r = stackalloc uint[4];
            CpuidNative(leaf, subleaf, r);
            return (r[0], r[1], r[2], r[3]);
        }

        [DllImport("osnet", EntryPoint = "OsNetHost_ThreadUsage")]
        private static extern int ThreadUsageNative(int owner, ulong* values, int count);

        /// <summary>
        /// What the scheduler charged to <paramref name="owner"/> (an app's id; 0 the system's shared threads): its live threads,
        /// the CPU time and allocated bytes of its threads, exited ones included, and how many exited; false if unavailable.
        /// </summary>
        public static bool ThreadUsage(int owner, out int threads, out long cpuNanoseconds, out long allocatedBytes, out int exited)
        {
            ulong* v = stackalloc ulong[4];
            bool ok = ThreadUsageNative(owner, v, 4) == 4;
            (threads, cpuNanoseconds, allocatedBytes, exited) = ok ? ((int)v[0], (long)v[1], (long)v[2], (int)v[3]) : (0, 0L, 0L, 0);
            return ok;
        }

        /// <summary>Charges the calling thread to app <paramref name="owner"/> from now on; what it did before stays with its previous owner.</summary>
        [DllImport("osnet", EntryPoint = "OsNetHost_SetThreadOwner")]
        public static extern void SetThreadOwner(int owner);

        /// <summary>Forgets what exited threads left with app <paramref name="owner"/>: its usage is no longer asked for.</summary>
        [DllImport("osnet", EntryPoint = "OsNetHost_ForgetThreadOwner")]
        public static extern void ForgetThreadOwner(int owner);

        /// <summary>0: start a new window of the nucleus's sampling profiler; 1: report it to the nucleus log and stop.</summary>
        [DllImport("osnet", EntryPoint = "OsNetHost_Profile")]
        public static extern void Profile(int action);

        // ---- load contexts (OS-Plan.md §3.7): one per app ----

        [DllImport("osnet", EntryPoint = "OsNetApps_List")]
        public static extern int ListRamdiskApps(char* buffer, int capacity);

        [DllImport("osnet", EntryPoint = "OsNetHost_CreateContext")]
        public static extern int CreateContext(char* name, int length);

        /// <returns>1 if the image was taken.</returns>
        [DllImport("osnet", EntryPoint = "OsNetHost_ProvideImage")]
        public static extern int ProvideImage(int context, char* name, int nameLength, byte* image, int length);

        /// <returns>The exit code; -1 no such assembly; -2 it cannot load; -3 it has no entry point.</returns>
        [DllImport("osnet", EntryPoint = "OsNetHost_RunContext")]
        public static extern int RunContext(int context, char* commandLine, int length);

        [DllImport("osnet", EntryPoint = "OsNetHost_RunContextImage")]
        public static extern int RunContextImage(int context, byte* image, int length, char* arguments, int argumentsLength);

        [DllImport("osnet", EntryPoint = "OsNetHost_StartupType")]
        public static extern nint StartupType(int context, char* name, int length);

        [DllImport("osnet", EntryPoint = "OsNetHost_UnloadContext")]
        public static extern void UnloadContext(int context);

        /// <returns>0 live, 1 unloading, 2 collected.</returns>
        [DllImport("osnet", EntryPoint = "OsNetHost_ContextState")]
        public static extern int ContextState(int context);

        /// <returns>The requested name's length, its context in <paramref name="context"/>; -1 if no request came in time.</returns>
        [DllImport("osnet", EntryPoint = "OsNetHost_WaitAssemblyRequest")]
        public static extern int WaitAssemblyRequest(int* context, char* buffer, int capacity, int milliseconds);

        [DllImport("osnet", EntryPoint = "OsNetHost_AnswerAssemblyRequest")]
        public static extern void AnswerAssemblyRequest(int found);

        [DllImport("osnet", EntryPoint = "OsNetHost_StopAssemblyRequests")]
        public static extern void StopAssemblyRequests();

        // ---- isolated universes (OS-Plan.md §3.11, P9) ----

        /// <returns>The universe's id (its root context's); -1 if it could not be created.</returns>
        [DllImport("osnet", EntryPoint = "OsNetHost_CreateIsolated")]
        private static extern int CreateIsolatedNative(char* name, int length);

        /// <returns>The exit code (255 failed, 143 ended by its teardown); -1 no such universe or assembly.</returns>
        [DllImport("osnet", EntryPoint = "OsNetHost_RunIsolated")]
        private static extern int RunIsolatedNative(int universe, char* commandLine, int length, char* baseDirectory, int baseDirectoryLength);

        /// <returns>How many of its threads were still alive.</returns>
        [DllImport("osnet", EntryPoint = "OsNetHost_TeardownIsolated")]
        public static extern int TeardownIsolated(int universe);

        /// <returns>The call's id; 0 on timeout; -1 if refused.</returns>
        [DllImport("osnet", EntryPoint = "OsNetHost_CrossReceive")]
        public static extern long CrossReceive(byte** request, int* length, int* source, int timeoutMilliseconds);

        public static int CreateIsolated(string name)
        {
            fixed (char* chars = name)
                return CreateIsolatedNative(chars, name.Length);
        }

        public static int RunIsolated(int universe, string commandLine, string baseDirectory)
        {
            fixed (char* command = commandLine)
            fixed (char* directory = baseDirectory)
                return RunIsolatedNative(universe, command, commandLine.Length, directory, baseDirectory.Length);
        }

        // ---- the JIT code cache (OS-Plan.md P8) ----

        /// <returns>The methods the image holds; -1 if the engine refused it; -2 if caching is off or the context is gone.</returns>
        [DllImport("osnet", EntryPoint = "OsNetHost_CodeCacheImport")]
        private static extern int CodeCacheImport(int context, char* name, int nameLength, byte* image, int length);

        /// <returns>The image's length (in <paramref name="image"/>, freed with <see cref="CodeCacheFree"/>); 0 if unchanged or empty.</returns>
        [DllImport("osnet", EntryPoint = "OsNetHost_CodeCacheExport")]
        private static extern int CodeCacheExport(int context, int scope, int ifChanged, byte** image);

        [DllImport("osnet", EntryPoint = "OsNetHost_CodeCacheFree")]
        private static extern void CodeCacheFree(byte* image);

        /// <summary>Methods the engine linked or compiled since boot: unchanged while it is quiet.</summary>
        [DllImport("osnet", EntryPoint = "OsNetHost_CodeCacheActivity")]
        public static extern long CodeActivity();

        [DllImport("osnet", EntryPoint = "OsNetHost_CodeCacheStatistics")]
        private static extern int CodeCacheStatisticsNative(char* buffer, int capacity);

        /// <summary>Hands the engine a cache image for context <paramref name="context"/> (0: shared); its method count, or negative.</summary>
        public static int ImportCode(int context, string name, byte* image, int length)
        {
            fixed (char* chars = name)
                return CodeCacheImport(context, chars, name.Length, image, length);
        }

        /// <summary>An image of context <paramref name="context"/>'s code, in the nucleus's memory; null if there is none (or no change).</summary>
        /// <param name="scope">0: all its code; 1: the shared context's beyond the boot image's.</param>
        public static CodeImage ExportCode(int context, int scope, bool ifChanged)
        {
            byte* image;
            int length = CodeCacheExport(context, scope, ifChanged ? 1 : 0, &image);
            return length > 0 ? new CodeImage(image, length) : null;
        }

        /// <summary>
        /// A code cache image the nucleus exported, in native memory until disposed: megabytes that need not fit in the GC
        /// heap, which the host shares with every app.
        /// </summary>
        public sealed class CodeImage(byte* bytes, int length) : IDisposable
        {
            private byte* _bytes = bytes;

            public int Length { get; } = length;

            public ReadOnlySpan<byte> Bytes => _bytes == null ? throw new ObjectDisposedException(nameof(CodeImage)) : new ReadOnlySpan<byte>(_bytes, Length);

            public void Dispose()
            {
                byte* bytes = _bytes;
                _bytes = null;
                if (bytes != null)
                    CodeCacheFree(bytes);
            }
        }

        public static string CodeCacheStatistics()
        {
            int length = CodeCacheStatisticsNative(null, 0);
            var text = new string('\0', length);
            fixed (char* chars = text)
                CodeCacheStatisticsNative(chars, length);
            return text;
        }

        public static int CreateContext(string name)
        {
            fixed (char* chars = name)
                return CreateContext(chars, name.Length);
        }

        public static bool ProvideImage(int context, string name, byte[] image)
        {
            fixed (char* chars = name)
            fixed (byte* bytes = image)
                return ProvideImage(context, chars, name.Length, bytes, image.Length) != 0;
        }

        public static int RunContext(int context, string commandLine)
        {
            fixed (char* chars = commandLine)
                return RunContext(context, chars, commandLine.Length);
        }

        public static nint StartupType(int context, string assembly)
        {
            fixed (char* chars = assembly)
                return StartupType(context, chars, assembly.Length);
        }

        /// <summary>Reports one self-test's verdict to the nucleus's test run.</summary>
        public static void TestResult(string name, bool passed)
        {
            fixed (char* chars = name)
                TestResultNative(chars, name.Length, passed ? 1 : 0);
        }

        /// <summary>The kernel command line, as the bootloader passed it.</summary>
        public static string CommandLine()
        {
            int length = CommandLineNative(null, 0);
            var text = new string('\0', length);
            fixed (char* chars = text)
                CommandLineNative(chars, length);
            return text;
        }

        /// <summary>Writes <paramref name="text"/> to the nucleus log (serial; the screen only while no terminal holds it) in one piece.</summary>
        public static void Log(string text)
        {
            fixed (char* chars = text)
                LogNative(chars, text.Length);
        }

        public static void Log(ReadOnlySpan<char> text)
        {
            fixed (char* chars = text)
                LogNative(chars, text.Length);
        }
    }
}
