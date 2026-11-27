using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Platform;
using OsNet.Kernel.Runtime;
using OsNet.Kernel.Threading;
using OsNet.Kernel.Time;

namespace OsNet.Kernel.Console
{
    /// <summary>
    /// The nucleus's recovery shell: inspects and controls the kernel when the system host (and its shell) is not
    /// running, because it stopped, failed, or the <c>recovery</c> flag skipped it. Serial and keyboard both reach it.
    /// </summary>
    internal static unsafe class KernelShell
    {
        private const string Prompt = "recovery> ";

        public static void Run()
        {
            Log.WriteLine("os.net recovery shell. Type 'help' for commands.");
            while (true)
            {
                Log.Write(Prompt);
                string line = LineEditor.ReadLine();
                if (line == null || line.Length == 0)
                    continue;
                Execute(line);
            }
        }

        private static void Execute(string line)
        {
            char* chars = StringData.Chars(line);
            int nameLength = 0;
            while (nameLength < line.Length && chars[nameLength] != ' ')
                nameLength++;
            int argumentStart = nameLength;
            while (argumentStart < line.Length && chars[argumentStart] == ' ')
                argumentStart++;

            if (Is(chars, nameLength, "help"))
                Help();
            else if (Is(chars, nameLength, "echo"))
                WriteChars(chars + argumentStart, line.Length - argumentStart, newLine: true);
            else if (Is(chars, nameLength, "clear"))
                Log.ClearScreen();
            else if (Is(chars, nameLength, "mem"))
                Memory();
            else if (Is(chars, nameLength, "gc"))
                Collect();
            else if (Is(chars, nameLength, "threads"))
                Threads();
            else if (Is(chars, nameLength, "uptime"))
                Uptime();
            else if (Is(chars, nameLength, "net"))
                ShowNetwork();
            else if (Is(chars, nameLength, "ping"))
                Ping(new string(chars, argumentStart, line.Length - argumentStart));
            else if (Is(chars, nameLength, "host"))
                LookUp(new string(chars, argumentStart, line.Length - argumentStart).Trim());
            else if (Is(chars, nameLength, "pci"))
                ListPci();
            else if (Is(chars, nameLength, "crash"))
                CrashDiagnostics.PageFaultInNestedCalls();
            else if (Is(chars, nameLength, "run"))
                RunApp(chars + argumentStart, line.Length - argumentStart);
            else if (Is(chars, nameLength, "init"))
                Execution.SystemHost.Run();
            else if (Is(chars, nameLength, "poweroff"))
                Machine.PowerOff();
            else if (Is(chars, nameLength, "reboot"))
                Machine.Reboot();
            else
            {
                Log.Write("unknown command: ");
                WriteChars(chars, nameLength, newLine: true);
            }
        }

        private static void Help()
        {
            Log.WriteLine("  help       this list");
            Log.WriteLine("  echo TEXT  print TEXT");
            Log.WriteLine("  clear      clear the screen");
            Log.WriteLine("  mem        physical memory and managed heap");
            Log.WriteLine("  gc         run a garbage collection");
            Log.WriteLine("  threads    scheduler statistics");
            Log.WriteLine("  uptime     time since boot");
            Log.WriteLine("  pci        PCI devices");
            Log.WriteLine("  net        network configuration");
            Log.WriteLine("  ping IP    send four ICMP echo requests");
            Log.WriteLine("  host NAME  look up a name's IPv4 addresses (DNS)");
            Log.WriteLine("  run APP .. run an IL app from the ramdisk (JIT-compiled) with arguments; the disk is the host's");
            Log.WriteLine("  init       start the system host (OsNet.Host) again");
            Log.WriteLine("  crash      fault on purpose (shows the panic path)");
            Log.WriteLine("  poweroff   stop the machine (exits QEMU)");
            Log.WriteLine("  reboot     restart the machine");
        }

        private static void ShowNetwork()
        {
            if (!Net.NetworkStack.IsAvailable)
            {
                Log.WriteLine("  no network device");
                return;
            }
            Log.WriteLine("  address " + Net.NetworkStack.Format(Net.NetworkStack.Address) + " mask " + Net.NetworkStack.Format(Net.NetworkStack.SubnetMask)
                + " gateway " + Net.NetworkStack.Format(Net.NetworkStack.Gateway) + " dns " + Net.NetworkStack.Format(Net.NetworkStack.DnsServer));
        }

        private static void Ping(string target)
        {
            if (!Net.NetworkStack.TryParse(target.Trim(), out uint address))
            {
                Log.WriteLine("usage: ping A.B.C.D");
                return;
            }
            for (ushort sequence = 1; sequence <= 4; sequence++)
            {
                long milliseconds = Net.NetworkStack.Ping(address, sequence);
                if (milliseconds < 0)
                {
                    Log.WriteLine("  no reply");
                }
                else
                {
                    Log.Write("  reply from " + Net.NetworkStack.Format(address) + ": seq ");
                    Log.WriteDecimal(sequence);
                    Log.Write(" time ");
                    Log.WriteDecimal((ulong)milliseconds);
                    Log.WriteLine(" ms");
                }
            }
        }

        private static void LookUp(string name)
        {
            if (name.Length == 0)
            {
                Log.WriteLine("usage: host NAME");
                return;
            }
            Net.Dns.Status status = Net.Dns.Resolve(name, out string canonicalName, out uint[] addresses);
            if (status != Net.Dns.Status.Success)
            {
                Log.WriteLine("  " + name + (status switch
                {
                    Net.Dns.Status.NoName => ": not found",
                    Net.Dns.Status.TryAgain => ": no answer from the DNS server",
                    _ => ": lookup failed",
                }));
                return;
            }
            if (!string.Equals(canonicalName, name, System.StringComparison.OrdinalIgnoreCase))
                Log.WriteLine("  " + name + " is an alias for " + canonicalName);
            foreach (uint address in addresses)
                Log.WriteLine("  " + canonicalName + " has address " + Net.NetworkStack.Format(address));
        }

        private static void ListPci()
        {
            foreach (Drivers.Pci.PciDevice device in Drivers.Pci.PciBus.Devices)
                Log.WriteLine("  " + device.ToString() + (device.Owner != null ? " (" + device.Owner + ")" : ""));
        }

        private static void Memory()
        {
            Log.Write("  physical: ");
            Log.WriteDecimal(PhysicalMemory.FreeBytes / 1024);
            Log.Write(" KiB free of ");
            Log.WriteDecimal(PhysicalMemory.ManagedBytes / 1024);
            Log.WriteLine(" KiB");
            Log.Write("  heap: ");
            Log.WriteDecimal(GcHeap.UsedBytes / 1024);
            Log.Write(" KiB used, ");
            Log.WriteDecimal(GcHeap.CommittedBytes / 1024);
            Log.Write(" KiB committed, ");
            Log.WriteDecimal(GcHeap.ObjectCount);
            Log.Write(" objects, ");
            Log.WriteDecimal(GarbageCollector.Collections);
            Log.WriteLine(" collections");
        }

        private static void Collect()
        {
            ulong start = Tsc.Now;
            GarbageCollector.Collect();
            Log.Write("  freed ");
            Log.WriteDecimal(GarbageCollector.LastFreedBytes / 1024);
            Log.Write(" KiB, live ");
            Log.WriteDecimal(GarbageCollector.LastLiveBytes / 1024);
            Log.Write(" KiB, in ");
            Log.WriteDecimal(Tsc.TicksToNanoseconds(Tsc.Now - start) / 1000);
            Log.WriteLine(" us");
        }

        private static int s_threadCount;

        private static void CountThread(ThreadControlBlock* thread)
        {
            s_threadCount++;
            if ((int)thread->Role < RoleCount)
                s_roleCounts[(int)thread->Role]++;
            if ((int)thread->WaitKind < WaitKindCount)
                s_waitCounts[(int)thread->WaitKind]++;
        }

        private static void Threads()
        {
            s_threadCount = 0;
            for (int i = 0; i < RoleCount; i++)
                s_roleCounts[i] = 0;
            for (int i = 0; i < WaitKindCount; i++)
                s_waitCounts[i] = 0;
            Scheduler.ForEachThread(&CountThread);
            Log.Write("  ");
            Log.WriteDecimal((ulong)s_threadCount);
            Log.Write(" threads, ");
            Log.WriteDecimal(Scheduler.ContextSwitches);
            Log.WriteLine(" context switches");
            Log.Write("  by role:");
            for (int i = 0; i < RoleCount; i++)
            {
                if (s_roleCounts[i] == 0)
                    continue;
                Log.Write(" ");
                Log.Write(Diagnostics.ThreadDump.Name((ThreadRole)i));
                Log.Write(" ");
                Log.WriteDecimal((ulong)s_roleCounts[i]);
            }
            Log.WriteChar('\n');
            Log.Write("  waiting:");
            for (int i = 1; i < WaitKindCount; i++)
            {
                Log.Write(" ");
                Log.Write(Diagnostics.ThreadDump.Name((WaitKind)i));
                Log.Write(" ");
                Log.WriteDecimal((ulong)s_waitCounts[i]);
            }
            Log.Write("; pool workers blocked ");
            Log.WriteDecimal((ulong)PoolScheduling.BlockedWorkers);
            Log.WriteChar('\n');
        }

        private const int RoleCount = (int)ThreadRole.Idle + 1;
        private const int WaitKindCount = (int)WaitKind.Io + 1;
        private static readonly int[] s_roleCounts = new int[RoleCount];
        private static readonly int[] s_waitCounts = new int[WaitKindCount];

        private static void Uptime()
        {
            ulong milliseconds = Tsc.NanosecondsSinceBoot / 1_000_000;
            Log.Write("  up ");
            Log.WriteDecimal(milliseconds / 1000);
            Log.Write(".");
            ulong fraction = milliseconds % 1000;
            if (fraction < 100) Log.WriteChar('0');
            if (fraction < 10) Log.WriteChar('0');
            Log.WriteDecimal(fraction);
            Log.WriteLine(" s");
        }

        /// <summary>Runs an IL app from the ramdisk and reports its exit code.</summary>
        private static void RunApp(char* name, int length)
        {
            if (length == 0)
            {
                Log.WriteLine("usage: run APP (an IL assembly in the ramdisk, without .dll)");
                return;
            }
            string commandLine = new string(name, 0, length);
            string app = commandLine.Split(' ', System.StringSplitOptions.RemoveEmptyEntries)[0];
            ulong start = Tsc.Now;
            ulong compiledBefore = Execution.JitHost.CompiledMethods;
            int exitCode = Execution.ExecutionEngine.RunCommandLine(commandLine);
            ulong milliseconds = Tsc.TicksToNanoseconds(Tsc.Now - start) / 1_000_000;
            Log.Write("  ");
            Log.Write(app);
            Log.Write(" exited with ");
            Log.WriteDecimal((ulong)exitCode);
            Log.Write(" after ");
            Log.WriteDecimal(milliseconds);
            Log.Write(" ms (");
            Log.WriteDecimal(Execution.JitHost.CompiledMethods - compiledBefore);
            Log.WriteLine(" methods JIT-compiled)");
        }

        private static bool Is(char* text, int length, string word)
        {
            if (length != word.Length)
                return false;
            char* w = StringData.Chars(word);
            for (int i = 0; i < length; i++)
            {
                if (text[i] != w[i])
                    return false;
            }
            return true;
        }

        private static void WriteChars(char* text, int length, bool newLine)
        {
            for (int i = 0; i < length; i++)
                Log.WriteChar(text[i]);
            if (newLine)
                Log.WriteChar('\n');
        }
    }
}
