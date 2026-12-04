using System;
using System.Collections.Generic;
using OsNet.Kernel.Boot;
using OsNet.Kernel.Console;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// The system host (<c>OsNet.Host</c> in the ramdisk, OS-Plan.md §3.2): the Generic Host that boot hands over to,
    /// and the os.net ABI only system assemblies use (<c>OsNetHost_*</c>): the kernel command line, the nucleus log,
    /// the ramdisk, console input, power, start and stop, and handing the console back.
    /// </summary>
    internal static unsafe class SystemHost
    {
        public const string AssemblyName = "OsNet.Host";

        /// <summary>As for an app whose entry point fails (<c>OsNet.Runtime.AppHost</c>).</summary>
        private const int FailedToStart = 255;

        private const ulong StackBytes = 1024 * 1024;

        /// <summary>The thread running the host, which gets the console back when the host stops.</summary>
        private static ThreadControlBlock* s_runner;
        /// <summary>Configuration added to the kernel command line for this run of the host (tests).</summary>
        private static string s_extraOptions = "";
        private static readonly KernelEvent s_started = new KernelEvent(autoReset: false);
        private static readonly KernelEvent s_stopRequested = new KernelEvent(autoReset: false);
        private static ThreadControlBlock* s_background;
        private static int s_backgroundExitCode;
        private static readonly List<(string Name, bool Passed)> s_testResults = new List<(string, bool)>();
        private static readonly KernelEvent s_testsDone = new KernelEvent(autoReset: false);

        /// <summary>Runs the host on this thread until it stops; the caller then falls back to the recovery shell.</summary>
        /// <param name="extraOptions">Appended to the kernel command line the host configures itself from.</param>
        /// <returns>The host's exit code; -1 if the ramdisk has no host.</returns>
        public static int Run(string extraOptions = "")
        {
            s_runner = Scheduler.Current;
            s_extraOptions = extraOptions;
            s_started.Reset();
            s_stopRequested.Reset();
            ConsoleInput.Claim(null);
            Log.WriteLine("os.net: starting " + AssemblyName);
            Watchdog.HostStarting();
            int exitCode;
            try
            {
                exitCode = ExecutionEngine.Run(AssemblyName);
            }
            catch (Exception e)
            {
                Log.WriteLine("os.net: " + AssemblyName + " did not start: " + e.Message);
                exitCode = FailedToStart;
            }
            Watchdog.HostEnded();
            ReturnConsole();
            Log.WriteLine(exitCode == -1 ? "os.net: no " + AssemblyName + " in the ramdisk"
                : "os.net: " + AssemblyName + " exited with " + exitCode.ToString() + "; recovery shell");
            return exitCode;
        }

        /// <summary>Runs the host on a thread of its own (tests); <see cref="StopBackground"/> ends it.</summary>
        public static void StartInBackground(string extraOptions)
        {
            s_extraOptions = extraOptions;
            s_started.Reset();
            s_background = Scheduler.Create(&RunInBackground, null, joinable: true, StackBytes);
        }

        private static void RunInBackground(void* argument) => s_backgroundExitCode = Run(s_extraOptions);

        /// <summary>Waits until the host's services have started (OsNetHost_Started).</summary>
        /// <returns>False on timeout.</returns>
        public static bool WaitStarted(ulong milliseconds) => s_started.Wait(milliseconds);

        /// <summary>Asks the background host to stop and waits for it.</summary>
        /// <returns>Its exit code.</returns>
        public static int StopBackground()
        {
            s_stopRequested.Set();
            Scheduler.Join(s_background);
            s_background = null;
            return s_backgroundExitCode;
        }

        /// <summary>Self-test results the host reported (OsNetHost_TestResult), once it said it is done or the time is up.</summary>
        public static List<(string Name, bool Passed)> WaitTestResults(ulong milliseconds)
        {
            bool done = s_testsDone.Wait(milliseconds);
            var results = new List<(string, bool)>(s_testResults);
            if (!done)
                results.Add(("host.self_tests_finish", false));
            return results;
        }

        /// <summary>OsNetHost_CommandLine: the kernel command line (and this run's extra options) into <paramref name="buffer"/>.</summary>
        /// <returns>Its full length: when over <paramref name="capacity"/>, only a prefix was written.</returns>
        public static int CommandLine(char* buffer, int capacity)
        {
            byte* text = Boot.CommandLine.Text;
            int length = 0;
            for (; text != null && text[length] != 0; length++)
            {
                if (length < capacity)
                    buffer[length] = (char)text[length];
            }
            if (s_extraOptions.Length == 0)
                return length;
            if (length < capacity)
                buffer[length] = ' ';
            length++;
            foreach (char c in s_extraOptions)
            {
                if (length < capacity)
                    buffer[length] = c;
                length++;
            }
            return length;
        }

        /// <summary>OsNetHost_Log: one block of text into the nucleus log.</summary>
        public static void WriteLog(char* text, int length) => Log.Write(text, length);

        /// <summary>OsNetHost_LogRead: the log's history from <paramref name="position"/> on, as <see cref="Log.ReadHistory"/>.</summary>
        public static int ReadLog(byte* buffer, int count, ulong* position) => Log.ReadHistory(buffer, count, position);

        /// <summary>OsNetHost_LogScreenOnly: 1 when the screen is the log's only output (no UART), so the host's terminal shows the log.</summary>
        public static int LogScreenOnly() => Log.ScreenOnly ? 1 : 0;

        /// <summary>OsNetHost_PowerOff, once the host has stopped its services.</summary>
        public static void PowerOff() => Platform.Machine.PowerOff();

        /// <summary>OsNetHost_Reboot, once the host has stopped its services.</summary>
        public static void Reboot() => Platform.Machine.Reboot();

        /// <summary>
        /// OsNetHost_RecoveryReset: the host's supervision gives up on this boot (Remote-Diagnostics-Plan.md A7). The cause is
        /// logged and sealed in the boot record as the failure's line, then the machine resets with the host still running:
        /// stopping it first could hang, which is what the reset is for.
        /// </summary>
        public static void RecoveryReset(char* cause, int length)
        {
            ulong position = Log.HistoryEnd;
            Log.Write("recovery: ");
            Log.Write(cause, length);
            Log.WriteChar('\n');
            BootRecord.Fail(BootCause.Recovery, position);
            Platform.Machine.Reboot();
        }

        /// <summary>
        /// OsNetHost_ReturnConsole: the console belongs to the nucleus again, so a host thread blocked reading it
        /// (the shell's) sees end of input and can stop.
        /// </summary>
        public static void ReturnConsole()
        {
            KeyEvents.Claim(false);                 // the keyboard types into the console again, for the recovery shell
            ConsoleInput.Claim(s_runner);
        }

        /// <summary>OsNetHost_ConsoleRead: the next typed character, waiting for it; -1 while another thread owns the console.</summary>
        public static int ConsoleRead() => ConsoleInput.TryRead(out char c) ? c : -1;

        /// <summary>OsNetHost_ConsoleType: a character typed into the console by the host's input service (keys no app holds).</summary>
        public static void ConsoleType(char c) => ConsoleInput.Push(c);

        /// <summary>OsNetHost_KeyEventsClaim: the host takes the PS/2 keyboard's key events (1), or gives them back (0).</summary>
        public static void KeyEventsClaim(int claim) => KeyEvents.Claim(claim != 0);

        /// <summary>OsNetHost_KeyEventsRead: waits for PS/2 key events (HID usages, 0x8000 on a release, 0xFFFF after an overflow); -1 once given back.</summary>
        public static int KeyEventsRead(ushort* buffer, int capacity) => KeyEvents.Read(buffer, capacity);

        /// <summary>
        /// OsNetHost_KeyboardLeds: shows <paramref name="mask"/> on the PS/2 keyboard's LEDs (bit 0 Scroll, 1 Num, 2 Caps
        /// Lock); -1 only asks. Returns the LED reports the keyboard acknowledged so far.
        /// </summary>
        public static int KeyboardLeds(int mask)
        {
            if (mask >= 0)
                Drivers.Ps2Keyboard.SetLeds((byte)mask);
            return Drivers.Ps2Keyboard.LedReports;
        }

        /// <summary>OsNetHost_GcStatistics: the collections since the last reset (<see cref="Runtime.GcStatistics"/>), as lines.</summary>
        public static int GcStatistics(char* buffer, int capacity, int reset)
        {
            int length = Runtime.GcStatistics.Format(buffer, capacity);
            if (reset != 0)
                Runtime.GcStatistics.Reset();
            return length;
        }

        /// <summary>
        /// OsNetHost_CpuTimes: nanoseconds since boot, CPUs online, nanoseconds all CPUs spent halted, context switches,
        /// wake IPIs and timer interrupts since boot, in that order, as many as <paramref name="count"/> holds.
        /// </summary>
        /// <returns>How many were written.</returns>
        public static int CpuTimes(ulong* values, int count)
        {
            ulong* all = stackalloc ulong[6];
            all[0] = Time.Tsc.NanosecondsSinceBoot;
            all[1] = (ulong)Arch.X64.Smp.OnlineCount;
            all[2] = Threading.Scheduler.IdleNanoseconds;
            all[3] = Threading.Scheduler.ContextSwitches;
            all[4] = Threading.Scheduler.WakeIpis;
            all[5] = Time.Timer.Interrupts;
            int written = count < 6 ? count : 6;
            for (int i = 0; i < written; i++)
                values[i] = all[i];
            return written;
        }

        /// <summary>
        /// OsNetHost_ThreadUsage: owner <paramref name="owner"/>'s live threads, nanoseconds they ran, bytes they allocated
        /// (exited threads' included in both) and exited threads, in that order, as many as <paramref name="count"/> holds.
        /// </summary>
        /// <returns>How many were written.</returns>
        public static int ThreadUsage(int owner, ulong* values, int count)
        {
            Threading.Scheduler.OwnerUsage(owner, out int threads, out ulong run, out long allocated, out int exited);
            ulong* all = stackalloc ulong[4];
            all[0] = (ulong)threads;
            all[1] = run;
            all[2] = (ulong)allocated;
            all[3] = (ulong)exited;
            int written = count < 4 ? count : 4;
            for (int i = 0; i < written; i++)
                values[i] = all[i];
            return written;
        }

        /// <summary>OsNetHost_Cpuid: CPUID leaf <paramref name="leaf"/>, subleaf <paramref name="subleaf"/>, on the calling CPU, as EAX, EBX, ECX, EDX.</summary>
        public static void Cpuid(uint leaf, uint subleaf, uint* registers)
        {
            Arch.X64.CpuidResult result = Arch.X64.Cpu.Cpuid(leaf, subleaf);
            registers[0] = result.Eax;
            registers[1] = result.Ebx;
            registers[2] = result.Ecx;
            registers[3] = result.Edx;
        }

        /// <summary>OsNetHost_SetThreadOwner: charges the calling thread to <paramref name="owner"/> from now on (an app's first thread).</summary>
        public static void SetThreadOwner(int owner) => Threading.Scheduler.SetOwner(owner);

        /// <summary>OsNetHost_ForgetThreadOwner: drops what exited threads left with <paramref name="owner"/>.</summary>
        public static void ForgetThreadOwner(int owner) => Threading.Scheduler.ForgetOwner(owner);

        /// <summary>
        /// OsNetHost_Memory: bytes of physical memory the frame allocator manages, bytes of it free now, and the fewest free
        /// since boot, in that order, as many as <paramref name="count"/> holds.
        /// </summary>
        /// <returns>How many were written.</returns>
        public static int Memory(ulong* values, int count)
        {
            ulong* all = stackalloc ulong[3];
            all[0] = OsNet.Kernel.Memory.PhysicalMemory.ManagedBytes;
            all[1] = OsNet.Kernel.Memory.PhysicalMemory.FreeBytes;
            all[2] = OsNet.Kernel.Memory.PhysicalMemory.LowestFreeBytes;
            int written = count < 3 ? count : 3;
            for (int i = 0; i < written; i++)
                values[i] = all[i];
            return written;
        }

        /// <summary>OsNetHost_Profile: 0 starts a new sampling window (<see cref="Diagnostics.Profiler"/>), 1 reports it to the log and stops.</summary>
        public static void Profile(int action)
        {
            if (action == 0)
                Diagnostics.Profiler.Start();
            else
                Diagnostics.Profiler.Report();
        }

        /// <summary>OsNetHost_Started: every hosted service has started.</summary>
        public static void Started() => s_started.Set();

        /// <summary>OsNetHost_WaitForStop: 1 once the nucleus asks the host to stop, 0 after <paramref name="milliseconds"/>.</summary>
        public static int WaitForStop(int milliseconds) => s_stopRequested.Wait((ulong)milliseconds) ? 1 : 0;

        /// <summary>OsNetHost_TestResult: one host self-test's verdict (kernel command line <c>test</c>).</summary>
        public static void TestResult(char* name, int length, int passed)
        {
            lock (s_testResults)
                s_testResults.Add((new string(name, 0, length), passed != 0));
        }

        /// <summary>OsNetHost_TestsDone.</summary>
        public static void TestsDone() => s_testsDone.Set();

        /// <summary>OsNetHost_RamdiskCount: the boot modules (the ramdisk's files).</summary>
        public static int RamdiskCount() => BootModules.Count;

        /// <summary>OsNetHost_RamdiskFile: module <paramref name="index"/>'s path (NUL-terminated, as Limine gives it) and contents, read-only.</summary>
        /// <returns>0, or -1 for an index out of range or a disk image (OsNetCap_RamDisk's).</returns>
        public static int RamdiskFile(int index, byte** path, byte** data, ulong* size)
        {
            if (index < 0 || index >= BootModules.Count || BootModules.IsDisk(BootModules.Get(index)))
                return -1;
            LimineFile* file = BootModules.Get(index);
            *path = file->Path;
            *data = file->Address;
            *size = file->Size;
            return 0;
        }
    }
}
