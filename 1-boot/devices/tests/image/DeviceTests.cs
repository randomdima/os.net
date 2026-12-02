using System;
using OsNet.Kernel.Drivers.Pci;

namespace OsNet.Kernel.Testing
{
    /// <summary>Device discovery and the hardware capabilities on QEMU's q35 machine.</summary>
    internal static unsafe class DeviceTests
    {
        public static void Register(ref TestRun run)
        {
            run.Run("pci.enumerates_q35", &EnumeratesQ35);
            run.Run("caps.refuse_what_is_taken", &CapabilitiesRefuseWhatIsTaken);
            run.Run("caps.dma", &CapabilitiesAllocateDma);
            run.Run("caps.physical_runs", &CapabilitiesFindPhysicalRuns);
            run.Run("caps.interrupt_lines", &InterruptLinesWait);
        }

        /// <summary>q35's host bridge (8086:29c0) at 00:00.0 and its ICH9 LPC bridge (8086:2918) at 00:1f.0.</summary>
        private static void EnumeratesQ35()
        {
            PciDevice host = PciBus.Find(0x8086, 0x29C0);
            Assert.True(host != null && host.Bus == 0 && host.Device == 0 && host.Function == 0, "q35 host bridge at 00:00.0");
            PciDevice lpc = PciBus.Find(0x8086, 0x2918);
            Assert.True(lpc != null && lpc.Device == 0x1F && lpc.Class == 0x06 && lpc.Subclass == 0x01, "ICH9 LPC (ISA bridge) at 00:1f.0");
        }

        /// <summary>
        /// Capabilities refuse what someone else drives: the nucleus's own ports; a function opens once at a time, and
        /// closing it frees it for the next driver.
        /// </summary>
        private static void CapabilitiesRefuseWhatIsTaken()
        {
            PciDevice lpc = PciBus.Find(0x8086, 0x2918);
            ushort command = lpc == null ? (ushort)0 : lpc.ReadWord(0x04);
            nint first = lpc == null ? 0 : Platform.Capabilities.PciOpen(lpc.Address);
            Assert.True(first != 0, "a free function opens");
            Assert.Equal(0, (ulong)Platform.Capabilities.PciOpen(lpc.Address), "once at a time");
            Assert.Equal(0x2918, Platform.Capabilities.PciConfigRead(first, 2, 2), "its configuration space");
            Platform.Capabilities.PciClose(first);
            Assert.Equal(command, lpc.ReadWord(0x04), "closing what was only read leaves the command register as found");
            nint second = Platform.Capabilities.PciOpen(lpc.Address);
            Assert.True(second != 0, "closing frees it");
            Platform.Capabilities.PciClose(second);

            uint value;
            Assert.True(Platform.Capabilities.PciRead(0, 0, 4, &value) == 0 && value == 0x29C0_8086, "enumeration reads any function");
            Assert.Equal(0, (ulong)Platform.Capabilities.PortOpen(0x3F8, 8), "COM1 is the nucleus's");
            Assert.Equal(0, (ulong)Platform.Capabilities.PortOpen(0x60, 1), "so is PS/2");
            nint post = Platform.Capabilities.PortOpen(0x80, 1);
            Assert.True(post != 0, "the POST port is free");
            Platform.Capabilities.PortWrite(post, 0, 1, 0x42);
            Platform.Capabilities.PortClose(post);
        }

        /// <summary>DMA memory: zeroed, page-aligned, physically contiguous, and given back.</summary>
        private static void CapabilitiesAllocateDma()
        {
            ulong physical;
            byte* memory = (byte*)Platform.Capabilities.DmaAllocate(3 * 4096 + 1, &physical);
            Assert.True(memory != null && physical % 4096 == 0, "page-aligned");
            bool zero = true;
            for (int i = 0; memory != null && i < 4 * 4096; i++)
                zero &= memory[i] == 0;
            Assert.True(zero, "zeroed, four pages");
            Assert.True(memory != null && (ulong)memory == Memory.PhysicalMemory.ToVirtual(physical), "in the direct map");
            Platform.Capabilities.DmaFree(memory);
            Assert.False(Memory.PhysicalMemory.IsAllocated(physical) || Memory.PhysicalMemory.IsAllocated(physical + 3 * 4096), "freed");
        }

        /// <summary>
        /// A pinned GC array's physical runs (OsNet.Drivers' system-memory heaps give them to a device): they cover it, the
        /// direct map reaches the same bytes through them, and they hold across a collection; the kernel image and an
        /// unmapped address are refused.
        /// </summary>
        private static void CapabilitiesFindPhysicalRuns()
        {
            const int Bytes = 3 << 20;
            byte[] block = System.GC.AllocateArray<byte>(Bytes, pinned: true);
            const int Most = Bytes / 4096 + 1;
            ulong[] pairs = new ulong[2 * Most];
            fixed (byte* start = block)
            fixed (ulong* runs = pairs)
            {
                int count = Platform.Capabilities.PhysicalRuns(start + 100, Bytes - 100, runs, Most);
                Assert.InRange(1, Most, (ulong)count, "a run a page at most");
                ulong total = 0;
                for (int i = 0; i < count && i < Most; i++)
                    total += runs[2 * i + 1];
                Assert.Equal(Bytes - 100, total, "the runs cover the range");
                Assert.Equal(Memory.KernelAddressSpace.Tables->Translate((ulong)start + 100), runs[0], "the first run starts at the range's byte");
                *(byte*)Memory.PhysicalMemory.ToVirtual(runs[0]) = 0x5A;
                Assert.Equal(0x5A, block[100], "the same memory through the direct map");
                System.GC.Collect();
                Assert.Equal(runs[0], Memory.KernelAddressSpace.Tables->Translate((ulong)start + 100), "unmoved by a collection");
                Assert.Equal(unchecked((ulong)-1), (ulong)Platform.Capabilities.PhysicalRuns((void*)Memory.KernelImage.Current.Start, 4096, runs, Most), "the kernel image is not RAM to hand out");
                Assert.Equal(unchecked((ulong)-1), (ulong)Platform.Capabilities.PhysicalRuns((void*)0x1000, 4096, runs, Most), "nothing is mapped at 4 KiB");
            }
            System.GC.KeepAlive(block);
        }

        /// <summary>
        /// An interrupt line through the real vector path: a raised interrupt ends a blocking wait, a quiet line times out,
        /// a group wakes for its member, and closing ends every wait with -1.
        /// </summary>
        private static void InterruptLinesWait()
        {
            nint line = Platform.Capabilities.InterruptSoftware();
            Assert.True(line != 0, "a vector for the line");
            Platform.Capabilities.InterruptRaise(line);
            Assert.Equal(1, (ulong)Platform.Capabilities.InterruptWait(line, 1000), "the raised interrupt");
            Assert.Equal(0, (ulong)Platform.Capabilities.InterruptWait(line, 20), "then a timeout");
            Platform.Capabilities.InterruptRaise(line);
            Platform.Capabilities.InterruptRaise(line);
            Threading.Scheduler.Sleep(20);
            Assert.Equal(2, (ulong)Platform.Capabilities.InterruptTake(line), "two raised, taken at once");

            nint group = Platform.Capabilities.InterruptGroup();
            Assert.Equal(0, (ulong)Platform.Capabilities.InterruptGroupAdd(group, line), "joined");
            Platform.Capabilities.InterruptRaise(line);
            Assert.Equal(1, (ulong)Platform.Capabilities.InterruptGroupWait(group, 1000), "the group wakes for its line");
            Assert.Equal(1, (ulong)Platform.Capabilities.InterruptTake(line), "and the line has it");
            Assert.True(Platform.Capabilities.InterruptDelivered(line) == 4, "four delivered");

            Platform.Capabilities.InterruptClose(line);
            Assert.Equal(unchecked((ulong)-1), (ulong)(long)Platform.Capabilities.InterruptWait(line, 1000), "closed");
            Platform.Capabilities.InterruptGroupClose(group);
        }
    }
}
