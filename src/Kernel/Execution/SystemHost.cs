using System;
using OsNet.Kernel.Console;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// The system host (<c>OsNet.Host</c> in the ramdisk, OS-Plan.md §3.2): the Generic Host that boot hands over to,
    /// and the os.net ABI only it uses (<c>OsNetHost_*</c>): the kernel command line, the nucleus log, power, and
    /// handing the console back.
    /// </summary>
    internal static unsafe class SystemHost
    {
        public const string AssemblyName = "OsNet.Host";

        /// <summary>As for an app whose entry point fails (<c>OsNet.Runtime.AppHost</c>).</summary>
        private const int FailedToStart = 255;

        /// <summary>The thread running the host, which gets the console back when the host stops.</summary>
        private static ThreadControlBlock* s_runner;

        /// <summary>Runs the host on this thread until it stops; the caller then falls back to the recovery shell.</summary>
        /// <returns>The host's exit code; -1 if the ramdisk has no host.</returns>
        public static int Run()
        {
            s_runner = Scheduler.Current;
            ConsoleInput.Claim(null);
            Log.WriteLine("os.net: starting " + AssemblyName);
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
            ReturnConsole();
            Log.WriteLine(exitCode == -1 ? "os.net: no " + AssemblyName + " in the ramdisk"
                : "os.net: " + AssemblyName + " exited with " + exitCode.ToString() + "; recovery shell");
            return exitCode;
        }

        /// <summary>OsNetHost_CommandLine: the kernel command line into <paramref name="buffer"/>.</summary>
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
            return length;
        }

        /// <summary>OsNetHost_Log: one block of text into the nucleus log.</summary>
        public static void WriteLog(char* text, int length) => Log.Write(text, length);

        /// <summary>OsNetHost_PowerOff, once the host has stopped its services.</summary>
        public static void PowerOff() => Platform.Machine.PowerOff();

        /// <summary>OsNetHost_Reboot, once the host has stopped its services.</summary>
        public static void Reboot() => Platform.Machine.Reboot();

        /// <summary>
        /// OsNetHost_ReturnConsole: the console belongs to the nucleus again, so a host thread blocked reading it
        /// (the shell's) sees end of input and can stop.
        /// </summary>
        public static void ReturnConsole() => ConsoleInput.Claim(s_runner);
    }
}
