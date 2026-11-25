using System.Runtime;
using Internal.Runtime.CompilerHelpers;
using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Boot;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Drivers;
using OsNet.Kernel.Platform;

namespace OsNet.Kernel
{
    internal static unsafe class KernelMain
    {
        /// <summary>Called once by <c>_start</c> on the bootstrap CPU, with SSE enabled and interrupts off.</summary>
        [RuntimeExport("osnet_kmain")]
        private static void Main()
        {
            Serial16550.Initialize();
            Log.WriteLine("os.net: kernel entered");

            BootRequests* boot = Limine.Requests();
            if (!boot->BaseRevisionSupported)
                Panic("bootloader does not support Limine base revision 6");

            ReportBootloader(boot);
            ReportHhdm(boot);
            ReportExecutable(boot);
            ReportMemory(boot);

            Log.WriteLine("os.net: boot ok");
            QemuDebugExit.Exit(QemuDebugExit.Success);
            Cpu.HaltForever();
        }

        private static void ReportBootloader(BootRequests* boot)
        {
            var info = (BootloaderInfoResponse*)boot->BootloaderInfo.Response;
            if (info == null)
                return;
            Log.Write("  bootloader: ");
            Log.WriteAscii(info->Name);
            Log.Write(" ");
            Log.WriteAscii(info->Version);
            Log.WriteChar('\n');
        }

        private static void ReportHhdm(BootRequests* boot)
        {
            var hhdm = (HhdmResponse*)boot->Hhdm.Response;
            if (hhdm == null)
                Panic("no HHDM response");
            Log.Write("  hhdm offset: ");
            Log.WriteHex(hhdm->Offset);
            Log.WriteChar('\n');
        }

        private static void ReportExecutable(BootRequests* boot)
        {
            var exe = (ExecutableAddressResponse*)boot->ExecutableAddress.Response;
            if (exe == null)
                Panic("no executable address response");
            Log.Write("  kernel: phys ");
            Log.WriteHex(exe->PhysicalBase);
            Log.Write(" virt ");
            Log.WriteHex(exe->VirtualBase);
            Log.WriteChar('\n');
        }

        private static void ReportMemory(BootRequests* boot)
        {
            var memmap = (MemmapResponse*)boot->Memmap.Response;
            if (memmap == null)
                Panic("no memory map response");

            ulong usableBytes = 0;
            for (ulong i = 0; i < memmap->EntryCount; i++)
            {
                MemmapEntry* entry = memmap->Entries[i];
                if (entry->Type == MemmapType.Usable)
                    usableBytes += entry->Length;
            }

            Log.Write("  memory map: ");
            Log.WriteDecimal(memmap->EntryCount);
            Log.Write(" entries, ");
            Log.WriteDecimal(usableBytes / (1024 * 1024));
            Log.WriteLine(" MiB usable");
        }

        private static void Panic(string message)
        {
            Log.Write("os.net: PANIC: ");
            Log.WriteLine(message);
            QemuDebugExit.Exit(QemuDebugExit.Failure);
            Cpu.HaltForever();
        }

        /// <summary>Target of the corelib's compiler-generated checks until exception dispatch exists (M2).</summary>
        [RuntimeExport("osnet_fail_fast")]
        private static void FailFast(FailFastReason reason)
        {
            Log.Write("os.net: PANIC: fail-fast, reason ");
            Log.WriteDecimal((ulong)reason);
            Log.WriteChar('\n');
            QemuDebugExit.Exit(QemuDebugExit.Failure);
            Cpu.HaltForever();
        }
    }
}
