using System.Runtime;
using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Boot;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Drivers;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Platform;
using OsNet.Kernel.Runtime;
using OsNet.Kernel.Testing;
using OsNet.Kernel.Threading;
using OsNet.Kernel.Time;

namespace OsNet.Kernel
{
    internal static unsafe class KernelMain
    {
        /// <remarks>The shell and tests run app code here, and app code enters RyuJIT, whose recursion is deep.</remarks>
        private const ulong BootStackBytes = 1024 * 1024;

        private static BootRequests* s_boot;
        /// <summary>The TSC at kernel entry: counted from reset (or the VM's start), so it is also firmware's and Limine's time.</summary>
        private static ulong s_entryTicks;
        private static ulong s_gcHeapTicks, s_gcInitTicks;
        private static ulong s_bootStackBottom;
        private static ulong s_bootStackTop;

        /// <summary>Lowest mapped byte of the kernel's boot stack; the page below it is the unmapped guard.</summary>
        public static ulong BootStackBottom => s_bootStackBottom;

        /// <summary>Called once by <c>_start</c> on the bootstrap CPU, with SSE enabled and interrupts off, on the bootloader's stack.</summary>
        [RuntimeExport("osnet_kmain")]
        private static void Main()
        {
            s_entryTicks = Cpu.ReadTimestampCounter();
            PerCpu.InitializeBootstrap();
            Serial16550.Initialize();
            Qemu.Detect();
            s_boot = Limine.Requests();
            Console.FramebufferConsole.InitializeEarly(s_boot);
            Log.WriteLine("os.net: kernel entered");

            if (!s_boot->BaseRevisionSupported)
                Panic.Halt("bootloader does not support Limine base revision 6");
            RequireResponses(s_boot);
            CommandLine.Initialize(s_boot);
            BootModules.Initialize(s_boot);
            Runtime.Unwinding.FrameIterator.Trace = CommandLine.HasFlag("eh-trace");

            CpuFeatures.Detect();
            ExtendedState.Initialize();
            Gdt.Initialize();
            Interrupts.Initialize();

            var hhdm = (HhdmResponse*)s_boot->Hhdm.Response;
            BootRecord.Initialize(s_boot);          // before anything takes frames: the previous boot's record may be there
            PhysicalMemory.Initialize((MemmapResponse*)s_boot->Memmap.Response, hhdm->Offset, BootRecord.WindowBase, BootRecord.WindowBytes);
            KernelAddressSpace.Initialize(s_boot);
            KernelAddressSpace.RefillFrameReserve(PerCpu.This);
            TlbShootdown.Initialize();
            ulong gcStart = Cpu.ReadTimestampCounter();
            GcHeap.Initialize();                    // every free frame but the reserve: before anything else takes frames
            s_gcHeapTicks = Cpu.ReadTimestampCounter() - gcStart;
            PhysicalMemory.ResetLowestFree();
            PhysicalMemory.ReportExhausted = &ReserveReport.Write;
            NativeHeap.Initialize();
            BootRecord.Recover();
            Console.FramebufferConsole.Initialize();
            ThreadLocalStorage.Initialize();
            Scheduler.Initialize();                 // before managed code can throw: exceptions need a current thread
            Tsc.Initialize(s_boot);                 // the GC times its collections
            gcStart = Cpu.ReadTimestampCounter();
            GcEnvironment.Initialize(s_boot);       // before the first managed allocation
            s_gcInitTicks = Cpu.ReadTimestampCounter() - gcStart;
            Runtime.Unwinding.FrameIterator.Initialize();
            Modules.Initialize();
            Execution.ContextCollector.Initialize();

            s_bootStackTop = KernelAddressSpace.AllocateStack(BootStackBytes, out s_bootStackBottom, commitAll: true);
            Cpu.CallOnStack(s_bootStackTop, &MainOnKernelStack);
        }

        /// <summary>Continues boot on a kernel-owned, guard-paged stack; the bootloader's memory is no longer needed from here.</summary>
        private static void MainOnKernelStack()
        {
            Scheduler.AdoptBootStack(s_bootStackBottom, s_bootStackTop);
            InitializeCpus();
            StartBuiltInServices();
            Cpu.EnableInterrupts();
            Log.StartBuffering();

            Report();
            Reload.TrialBoot.Start();
            Watchdog.Start();
            Watchdog.StartTestHang();

            if (CommandLine.HasFlag("crash"))
                CrashDiagnostics.PageFaultInNestedCalls();

            if (CommandLine.TestMode)
                EndTestRun(KernelTests.RunAll());

            Log.Write("os.net: boot ok, ");
            Log.WriteDecimal(MillisecondsSinceEntry());
            Log.WriteLine(" ms after kernel entry");
            if (!CommandLine.HasFlag("recovery"))
                Execution.SystemHost.Run(CommandLine.TestMode ? "SelfTests=false" : "");     // after the suites (test.end=host), not again
            Console.KernelShell.Run();
        }

        /// <summary>Time, interrupt routing, the PCI configuration window and the application processors: the nucleus proper.</summary>
        private static void InitializeCpus()
        {
            RealTimeClock.Initialize();
            LocalApic.Initialize();
            Timer.Start();
            if (CommandLine.HasFlag("profile"))
                Diagnostics.Profiler.Start();
            Execution.Caching.CodeCache.Configure();
            // The boot image's cache is made without tiering: its code is optimized from the start.
            Execution.MethodEntryPoints.TieringEnabled = !CommandLine.HasFlag("notiering") && !Execution.Caching.CodeCache.Training;
            Execution.JitHost.UseRunTimeState = CommandLine.HasFlag("jit.runtimestate") && !Execution.Caching.CodeCache.Training;
            Execution.MethodEntryPoints.BindingEnabled = !CommandLine.HasFlag("jit.nobind");
            Scheduler.SetIdlePoll(CommandLine.Number("sched.idlepoll", CpuFeatures.Hypervisor ? Scheduler.DefaultIdlePollMicroseconds : 0));
            Execution.JitHost.CodeDumpFilter = CommandLine.Option("jit-code");
            if (Execution.JitHost.UseRunTimeState)
                Diagnostics.Log.WriteLine("jit: run-time state on: not relocatable, completed class constructors reported; nothing compiled is cached");
            Platform.Acpi.AcpiTables.Initialize(s_boot);
            Platform.Acpi.AcpiPower.Initialize();
            Platform.Acpi.Madt.Initialize();
            IoApic.Initialize();
            // The hardware watchdog's device is found on PCI and armed before the APs start, so a hang there resets too (A9).
            Drivers.Pci.PciBus.Initialize();
            AmdFch.Report();
            I6300Esb.Report();
            Watchdog.ArmHardwareForBoot();
            Smp.StartApplicationProcessors(s_boot);
            if (CommandLine.Option("crash") == "early")
                Panic.Halt("crash=early: a panic before the watchdog starts");
        }

        /// <summary>Console input. Storage and the network are the host's: it finds their devices through the capabilities.</summary>
        private static void StartBuiltInServices()
        {
            ThreadDump.Initialize();
            Console.ConsoleInput.Initialize();
            Console.KeyEvents.Initialize();
            Ps2Keyboard.Initialize();
            Serial16550.EnableInput();
        }

        /// <summary>What was found instead of assumed (Hardware-Plan.md H1): QEMU or not, the legacy devices, ACPI's reset and S5.</summary>
        private static void ReportMachine()
        {
            Log.Write(Qemu.Detected ? "  machine: QEMU" : "  machine: not QEMU");
            Log.Write(Serial16550.IsPresent ? "; COM1 answered" : "; no UART at COM1");
            Log.WriteLine(Ps2Keyboard.IsPresent ? "; an 8042 answered" : "; no 8042 answered");
            Platform.Acpi.AcpiPower.Report();
        }

        private static ulong MillisecondsSinceEntry() => Tsc.TicksToNanoseconds(Cpu.ReadTimestampCounter() - s_entryTicks) / 1_000_000;

        /// <summary>
        /// The verdict and what Hardware-Plan.md H1 measures, on the screen as well as serial; then a run that passed powers
        /// off (or reboots, <c>test.end=reboot</c>) after <c>test.hold=SECONDS</c>, and one that failed ends QEMU or, on any
        /// other machine, stays halted with its failures on the screen. With <c>test.end=host</c> either goes on to the host.
        /// </summary>
        private static void EndTestRun(bool passed)
        {
            ReportMachine();
            Log.Write("[test] machine: ");
            Log.WriteDecimal((ulong)Smp.OnlineCount);
            Log.Write(" of ");
            Log.WriteDecimal((ulong)Smp.CpuCount);
            Log.Write(" CPUs; ");
            Log.WriteDecimal(PhysicalMemory.ManagedBytes / (1024 * 1024));
            Log.Write(" MiB managed, GC heap ");
            Log.WriteDecimal(GcHeap.Bytes / (1024 * 1024));
            Log.Write(" MiB; kernel entered ");
            Log.WriteDecimal(Tsc.TicksToNanoseconds(s_entryTicks) / 1_000_000);
            Log.Write(" ms after reset; ");
            Log.WriteDecimal(MillisecondsSinceEntry());
            Log.WriteLine(" ms since");
            char* statistics = stackalloc char[1024];
            int length = Execution.Caching.CodeCache.Statistics(statistics, 1024);
            Log.Write("[test] ");
            Log.Write(statistics, System.Math.Min(length, 1024));
            Log.WriteChar('\n');
            Log.WriteLine(passed ? "os.net: kernel suites PASSED" : "os.net: kernel suites FAILED");
            // Failed too: a remote client reads the verdict and the failures from the host (Remote-Diagnostics-Plan.md §8).
            if (CommandLine.Option("test.end") == "host")
                return;
            if (!passed)
            {
                QemuDebugExit.Exit(QemuDebugExit.Failure);
                Log.WriteLine("os.net: halted with the failures on the screen");
                Cpu.HaltForever();
            }
            ulong hold = CommandLine.Number("test.hold", 0);
            bool reboot = CommandLine.Option("test.end") == "reboot";
            if (hold != 0)
            {
                Log.Write(reboot ? "os.net: rebooting in " : "os.net: powering off in ");
                Log.WriteDecimal(hold);
                Log.WriteLine(" s");
                Scheduler.Sleep(hold * 1000);
            }
            if (reboot)
                Machine.Reboot();
            Machine.PowerOff();
        }

        /// <summary>The RAM the memory map hands out in any form: the same in every boot of the machine, reloads included (Remote-Diagnostics-Plan.md A4); with <c>memmap</c>, every entry and its Limine type.</summary>
        private static void ReportMemoryMap()
        {
            var memmap = (MemmapResponse*)s_boot->Memmap.Response;
            ulong ram = 0, reclaimable = 0;
            for (ulong i = 0; i < memmap->EntryCount; i++)
            {
                MemmapEntry* entry = memmap->Entries[i];
                if (Reload.HandoverMemoryMap.IsRam(entry->Type))
                    ram += entry->Length;
                if (entry->Type == MemmapType.BootloaderReclaimable)
                    reclaimable += entry->Length;
            }
            Log.Write("  memory map: ");
            Log.WriteDecimal(ram / 1024);
            Log.Write(" KiB of RAM, ");
            Log.WriteDecimal(reclaimable / 1024);
            Log.Write(" KiB of it bootloader-reclaimable, ");
            Log.WriteDecimal(memmap->EntryCount);
            Log.WriteLine(" entries");
            if (!CommandLine.HasFlag("memmap"))
                return;
            for (ulong i = 0; i < memmap->EntryCount; i++)
            {
                MemmapEntry* entry = memmap->Entries[i];
                Log.Write("    ");
                Log.WriteHex(entry->Base);
                Log.Write("..");
                Log.WriteHex(entry->Base + entry->Length);
                Log.Write(" type ");
                Log.WriteDecimal((ulong)entry->Type);
                Log.Write(", ");
                Log.WriteDecimal(entry->Length / 1024);
                Log.WriteLine(" KiB");
            }
        }

        private static void RequireResponses(BootRequests* boot)
        {
            if (boot->Hhdm.Response == null)
                Panic.Halt("no HHDM response");
            if (boot->Memmap.Response == null)
                Panic.Halt("no memory map response");
            if (boot->ExecutableAddress.Response == null)
                Panic.Halt("no executable address response");
        }

        private static void Report()
        {
            var info = (BootloaderInfoResponse*)s_boot->BootloaderInfo.Response;
            if (info != null)
            {
                Log.Write("  bootloader: ");
                Log.WriteAscii(info->Name);
                Log.Write(" ");
                Log.WriteAscii(info->Version);
                Log.WriteChar('\n');
            }
            if (CommandLine.Text != null && *CommandLine.Text != 0)
            {
                Log.Write("  cmdline: ");
                Log.WriteAscii(CommandLine.Text);
                Log.WriteChar('\n');
            }

            Log.Write("  cpu: xsave=");
            Log.WriteDecimal(CpuFeatures.Xsave ? 1UL : 0);
            Log.Write(" nx=");
            Log.WriteDecimal(CpuFeatures.NoExecute ? 1UL : 0);
            Log.Write(" invariant-tsc=");
            Log.WriteDecimal(CpuFeatures.InvariantTsc ? 1UL : 0);
            Log.Write(" extended-state=");
            Log.WriteDecimal(ExtendedState.SaveAreaBytes);
            Log.Write(ExtendedState.Compacted ? " B compacted, isa=v" : " B, isa=v");
            Log.WriteDecimal((ulong)ExtendedState.Level);
            Log.Write(" of v");
            Log.WriteDecimal((ulong)CpuFeatures.InstructionLevel);
            Log.Write(", xcr0=");
            Log.WriteHex(ExtendedState.EnabledComponents);
            Log.WriteChar('\n');
            Log.Write("  cpus: ");
            Log.WriteDecimal((ulong)Smp.OnlineCount);
            Log.Write(" of ");
            Log.WriteDecimal((ulong)Smp.CpuCount);
            Log.WriteLine(" online");

            for (int i = 0; i < BootModules.Count; i++)
            {
                LimineFile* module = BootModules.Get(i);
                Log.Write("  module: ");
                Log.WriteAscii(module->Path);
                Log.Write(", ");
                Log.WriteDecimal(module->Size);
                Log.WriteLine(" B");
            }

            ReportMemoryMap();
            Log.Write("  memory: GC heap ");
            Log.WriteDecimal(GcHeap.Bytes / (1024 * 1024));
            Log.Write(" MiB; reserve ");
            Log.WriteDecimal(PhysicalMemory.FreeBytes / (1024 * 1024));
            Log.Write(" MiB free of ");
            Log.WriteDecimal(PhysicalMemory.ManagedBytes / (1024 * 1024));
            Log.Write(" MiB, page tables at ");
            Log.WriteHex(KernelAddressSpace.Tables->RootPhysical);
            Log.Write("; heap mapped in ");
            Log.WriteDecimal(Tsc.TicksToNanoseconds(s_gcHeapTicks) / 1_000_000);
            Log.Write(" ms, GC started in ");
            Log.WriteDecimal(Tsc.TicksToNanoseconds(s_gcInitTicks) / 1_000_000);
            Log.WriteLine(" ms");
            GcEnvironment.Gen0Budget(out ulong gen0Bytes, out ulong gen0MostBytes);
            Log.Write("  cache: L");
            Log.WriteDecimal(CpuFeatures.LastLevelCacheLevel);
            Log.Write(" ");
            Log.WriteDecimal(CpuFeatures.LastLevelCacheBytes / 1024);
            Log.Write(" KiB (cpuid ");
            Log.WriteHex(CpuFeatures.LastLevelCacheLeaf);
            Log.Write("); GC gen0 budget ");
            Log.WriteDecimal(gen0Bytes / 1024);
            Log.Write(" KiB, at most ");
            Log.WriteDecimal(gen0MostBytes / 1024);
            Log.WriteLine(" KiB");

            if (Console.FramebufferConsole.IsAvailable)
            {
                Log.Write("  console: ");
                Log.WriteDecimal(Console.FramebufferConsole.PixelWidth);
                Log.Write("x");
                Log.WriteDecimal(Console.FramebufferConsole.PixelHeight);
                Log.Write(" framebuffer, ");
                Log.WriteDecimal((ulong)Console.FramebufferConsole.Columns);
                Log.Write("x");
                Log.WriteDecimal((ulong)Console.FramebufferConsole.Rows);
                Log.Write(" cells at ");
                Log.WriteDecimal(Console.FramebufferConsole.FontScale);
                Log.WriteLine("x");
            }

            ReportMachine();
            Log.Write("  boot: kernel entered ");
            Log.WriteDecimal(Tsc.TicksToNanoseconds(s_entryTicks) / 1_000_000);
            Log.Write(" ms after reset (firmware and Limine), devices ready ");
            Log.WriteDecimal(MillisecondsSinceEntry());
            Log.WriteLine(" ms after that");

            Log.Write("  time: tsc ");
            Log.WriteDecimal(Tsc.Frequency / 1_000_000);
            Log.Write(" MHz, lapic ");
            Log.WriteDecimal(LocalApic.Id);
            Log.Write(" timer ");
            Log.WriteDecimal(LocalApic.TimerFrequency / 1000);
            Log.WriteLine(" kHz one-shot");
        }
    }
}
