using System;
using OsNet.Kernel.Drivers.Pci;
using OsNet.Kernel.Drivers.Storage;

namespace OsNet.Kernel.Testing
{
    /// <summary>Device discovery and drivers on QEMU's q35 machine.</summary>
    internal static unsafe class DeviceTests
    {
        public static void Register(ref TestRun run)
        {
            run.Run("pci.enumerates_q35", &EnumeratesQ35);
            run.Run("virtio_blk.read_write", &VirtioBlockReadsAndWrites);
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
        /// The test disk (make test attaches build/osnet-disk.img, writes discarded): the FAT boot sector's signature
        /// and OEM name, then a write and read-back of the last sector, across a multi-page transfer.
        /// </summary>
        private static void VirtioBlockReadsAndWrites()
        {
            Assert.Equal(1, (ulong)VirtioBlock.Devices.Count, "one virtio-blk disk");
            if (VirtioBlock.Devices.Count == 0)
                return;
            VirtioBlock disk = VirtioBlock.Devices[0];
            Assert.Equal(64UL * 1024 * 1024 / 512, disk.SectorCount, "capacity of the 64 MiB test disk");

            var boot = new byte[512];
            disk.Read(0, boot);
            Assert.True(boot[510] == 0x55 && boot[511] == 0xAA, "boot sector signature");
            Assert.True(boot[3] == (byte)'m' && boot[4] == (byte)'k' && boot[5] == (byte)'f', "OEM name of mkfs.fat");

            var pattern = new byte[3 * 4096];
            for (int i = 0; i < pattern.Length; i++)
                pattern[i] = (byte)(i * 7);
            ulong last = disk.SectorCount - (ulong)(pattern.Length / 512);
            disk.Write(last, pattern);
            var readBack = new byte[pattern.Length];
            disk.Read(last, readBack);
            Assert.True(readBack.AsSpan().SequenceEqual(pattern), "multi-page write reads back");
        }
    }
}
