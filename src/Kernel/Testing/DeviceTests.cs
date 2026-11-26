using System;
using OsNet.Kernel.Drivers.Pci;
using OsNet.Kernel.Drivers.Storage;
using OsNet.Kernel.FileSystems;

namespace OsNet.Kernel.Testing
{
    /// <summary>Device discovery and drivers on QEMU's q35 machine.</summary>
    internal static unsafe class DeviceTests
    {
        public static void Register(ref TestRun run)
        {
            run.Run("pci.enumerates_q35", &EnumeratesQ35);
            run.Run("virtio_blk.read_write", &VirtioBlockReadsAndWrites);
            run.Run("virtio.msix_interrupts", &VirtioUsesMsiX);
            run.Run("net.dhcp", &DhcpConfiguresAddress);
            run.Run("net.ping_gateway", &PingsGateway);
            run.Run("net.ping_after_idle", &PingsAfterIdle);
            run.Run("net.dns_resolves", &DnsResolves);
            run.Run("fat.reads_files", &FatReadsFiles);
            run.Run("fat.writes_files", &FatWritesFiles);
            run.Run("fat.handles_share_a_file", &FatHandlesShareAFile);
        }

        /// <summary>QEMU's user-mode network hands out 10.0.2.15 with gateway 10.0.2.2 (DHCP runs from boot, in the background).</summary>
        private static void DhcpConfiguresAddress()
        {
            for (int i = 0; i < 500 && Net.NetworkStack.Address == 0; i++)
                Threading.Scheduler.Sleep(10);
            Assert.Equal(0x0A00_020F, Net.NetworkStack.Address, "address 10.0.2.15");
            Assert.Equal(0x0A00_0202, Net.NetworkStack.Gateway, "gateway 10.0.2.2");
            Assert.Equal(0xFFFF_FF00, Net.NetworkStack.SubnetMask, "/24");
        }

        private static void PingsGateway()
        {
            long milliseconds = Net.NetworkStack.Ping(0x0A00_0202, 1, timeoutMilliseconds: 2000);
            Assert.True(milliseconds >= 0, "echo reply from the gateway (ARP resolved, ICMP answered)");
        }

        /// <summary>
        /// A ping after the receive thread has been processing frames on its own: the two pollers share the device.
        /// (Inbound pings are answered too, but QEMU's user-mode network never sends any, so that is not tested here.)
        /// </summary>
        private static void PingsAfterIdle()
        {
            Threading.Scheduler.Sleep(200);
            Assert.True(Net.NetworkStack.Ping(0x0A00_0202, 2, timeoutMilliseconds: 2000) >= 0, "echo reply after idling");
        }

        /// <summary>The host-side test DNS server: tools/echo-server.py answers on the echo port + 1, reached as 10.0.2.2.</summary>
        internal static void UseTestDnsServer()
        {
            Net.Dns.ServerOverride = 0x0A00_0202;
            Net.Dns.ServerPortOverride = 5556;
        }

        /// <summary>A, multiple A, CNAME then A, NXDOMAIN, and the names resolved locally.</summary>
        private static void DnsResolves()
        {
            for (int i = 0; i < 500 && Net.NetworkStack.Address == 0; i++)
                Threading.Scheduler.Sleep(10);
            UseTestDnsServer();
            Assert.Equal((ulong)Net.Dns.Status.Success, (ulong)Net.Dns.Resolve("echo.osnet.test", out _, out uint[] echo), "echo.osnet.test");
            Assert.True(echo != null && echo.Length == 1 && echo[0] == 0x0A00_0202, "echo.osnet.test is 10.0.2.2");
            Net.Dns.Resolve("multi.osnet.test", out _, out uint[] multi);
            Assert.True(multi != null && multi.Length == 2 && multi[1] == 0xC000_0202, "two addresses");
            Net.Dns.Resolve("alias.osnet.test", out string canonical, out _);
            Assert.True(canonical == "echo.osnet.test", "canonical name from the CNAME");
            Assert.Equal((ulong)Net.Dns.Status.NoName, (ulong)Net.Dns.Resolve("missing.osnet.test", out _, out _), "NXDOMAIN");
            Net.Dns.Resolve("localhost", out _, out uint[] local);
            Assert.True(local[0] == 0x7F00_0001, "localhost");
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
        /// <summary>Both devices route their queues to MSI-X vectors, and a disk read is completed by one.</summary>
        private static void VirtioUsesMsiX()
        {
            if (VirtioBlock.Devices.Count == 0 || Drivers.Network.VirtioNet.Device == null)
            {
                Assert.True(false, "virtio-blk and virtio-net present");
                return;
            }
            Assert.True(VirtioBlock.Devices[0].UsesInterrupts, "virtio-blk request queue has an MSI-X vector");
            Assert.True(Drivers.Network.VirtioNet.Device.ReceiveInterrupts, "virtio-net receive queue has an MSI-X vector");
            long before = Arch.X64.DeviceInterrupts.Delivered;
            VirtioBlock.Devices[0].Read(0, new byte[512]);
            Assert.True(Arch.X64.DeviceInterrupts.Delivered > before, "the read completed through an interrupt");
        }

        private static void VirtioBlockReadsAndWrites()
        {
            Assert.Equal(1, (ulong)VirtioBlock.Devices.Count, "one virtio-blk disk");
            if (VirtioBlock.Devices.Count == 0)
                return;
            VirtioBlock disk = VirtioBlock.Devices[0];
            Assert.Equal(128UL * 1024 * 1024 / 512, disk.SectorCount, "capacity of the 128 MiB test disk");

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
    
        /// <summary>The FAT32 test disk built from disk/: a root file, a nested one, and a multi-cluster long-named file.</summary>
        private static void FatReadsFiles()
        {
            if (VirtioBlock.Devices.Count == 0)
            {
                Assert.True(false, "no disk");
                return;
            }
            FatVolume volume = FatVolume.Mount(VirtioBlock.Devices[0]);
            Assert.True(volume != null && volume.IsFat32, "FAT32 volume");
            if (volume == null)
                return;

            FatVolume.Entry? readme = volume.Find("/README.TXT");
            Assert.True(readme.HasValue && !readme.Value.IsDirectory && readme.Value.Size == 52, "readme.txt found case-insensitively, 52 bytes");
            var text = new byte[64];
            int read = readme.HasValue ? volume.Read(readme.Value, 0, text) : 0;
            Assert.True(System.Text.Encoding.ASCII.GetString(text, 0, read).StartsWith("os.net data disk\n", StringComparison.Ordinal), "readme.txt content");

            FatVolume.Entry? nested = volume.Find("docs/nested.txt");
            Assert.True(nested.HasValue && nested.Value.Size == 52, "nested file in a subdirectory");

            FatVolume.Entry? pattern = volume.Find("docs/A long file name.bin");
            Assert.True(pattern.HasValue && pattern.Value.Size == 20480, "long file name, 20480 bytes");
            if (pattern.HasValue)
            {
                var chunk = new byte[5000];
                int got = volume.Read(pattern.Value, 12345, chunk);
                bool matches = got == 5000;
                for (int i = 0; i < got && matches; i++)
                    matches = chunk[i] == (byte)"0123456789abcdef"[(12345 + i) % 16];
                Assert.True(matches, "read across clusters at an offset");
                Assert.Equal(0, (ulong)volume.Read(pattern.Value, 20480, chunk), "read at end of file");
            }

            var names = new System.Collections.Generic.List<string>();
            foreach (FatVolume.Entry entry in volume.List(volume.Find("docs").Value))
                names.Add(entry.Name);
            Assert.True(names.Count == 2 && names.Contains("nested.txt") && names.Contains("A long file name.bin"), "docs/ lists both files");
        }
    
        /// <summary>
        /// Create, write across clusters, read back, truncate, extend, delete; a directory that grows past one cluster;
        /// and the changes seen through a fresh mount (on-disk state, not driver memory).
        /// </summary>
        private static void FatWritesFiles()
        {
            if (VirtioBlock.Devices.Count == 0)
            {
                Assert.True(false, "no disk");
                return;
            }
            FatVolume volume = FatVolume.Mount(VirtioBlock.Devices[0]);
            FatVolume.Entry file = volume.Create(volume.Root, "Written by the kernel.txt", isDirectory: false);
            var data = new byte[3000];
            for (int i = 0; i < data.Length; i++)
                data[i] = (byte)('a' + i % 26);
            file = volume.Write(file, 0, data);
            file = volume.Write(file, 2990, new byte[] { (byte)'X', (byte)'Y', (byte)'Z', 0, 0, 0, 0, 0, 0, 0, (byte)'!', (byte)'?' });
            Assert.Equal(3002, file.Size, "size after overlapping append");

            FatVolume fresh = FatVolume.Mount(VirtioBlock.Devices[0]);
            FatVolume.Entry? reread = fresh.Find("written BY the kernel.TXT");
            Assert.True(reread.HasValue && reread.Value.Size == 3002, "new file found through a fresh mount, case-insensitively");
            var back = new byte[3002];
            int read = reread.HasValue ? fresh.Read(reread.Value, 0, back) : 0;
            Assert.True(read == 3002 && back[0] == (byte)'a' && back[2989] == data[2989] && back[2990] == (byte)'X' && back[3001] == (byte)'?',
                "contents read back across clusters");

            file = volume.SetLength(file, 10);
            Assert.Equal(10, file.Size, "truncated");
            file = volume.SetLength(file, 1000);
            var extended = new byte[1000];
            volume.Read(file, 0, extended);
            Assert.True(extended[9] == (byte)'j' && extended[10] == 0 && extended[999] == 0, "extension reads as zeros");

            FatVolume.Entry directory = volume.Create(volume.Root, "many", isDirectory: true);
            for (int i = 0; i < 40; i++)
                volume.Create(directory, "file number " + i + " with a long name.dat", isDirectory: false);
            Assert.Equal(40, (ulong)volume.List(directory).Count, "40 long-named files: the directory grew");
            Assert.True(volume.Find("many/file number 39 with a long name.dat").HasValue, "the last one is found");

            bool refused = false;
            try
            {
                volume.Delete(directory);
            }
            catch (FatVolume.FatException e)
            {
                refused = e.Errno == Errno.ENOTEMPTY;
            }
            Assert.True(refused, "a non-empty directory is not removed");
            foreach (FatVolume.Entry entry in volume.List(directory))
                volume.Delete(entry);
            volume.Delete(directory);
            volume.Delete(file);
            Assert.True(volume.Find("many") == null && volume.Find("Written by the kernel.txt") == null, "removed");
        }

        /// <summary>Two lookups of one file share its entry: both writers extend one chain, and unlink makes both stale.</summary>
        private static void FatHandlesShareAFile()
        {
            VfsNode disk = Vfs.Resolve("/disk", out _);
            if (disk == null)
            {
                Assert.True(false, "no /disk");
                return;
            }
            Assert.Equal(0, (ulong)disk.Create("shared.txt", directory: false, out _), "created");
            VfsNode first = Vfs.Resolve("/disk/shared.txt", out _);
            VfsNode second = Vfs.Resolve("/disk/SHARED.TXT", out _);
            Assert.True(first != null && first == second, "one node per file");

            Assert.Equal(0, (ulong)first.Write(0, "hello"u8), "first writer");
            Assert.Equal(0, (ulong)second.Write(5, " world"u8), "second writer, continuing the first's chain");
            var back = new byte[11];
            Assert.True(first.Length == 11 && first.Read(0, back) == 11 && back[0] == (byte)'h' && back[10] == (byte)'d', "both writes in one file");

            Assert.Equal(0, (ulong)first.MoveTo(disk, "renamed.txt"), "renamed");
            Assert.True(second.Name == "renamed.txt" && Vfs.Resolve("/disk/renamed.txt", out _) == first, "the rename is seen through every handle");

            Assert.Equal(0, (ulong)disk.Remove("renamed.txt"), "removed");
            Assert.Equal((ulong)Errno.ENOENT, (ulong)second.Write(0, "late"u8), "a removed file refuses writes");
            Assert.Equal(0, (ulong)first.Read(0, back), "and reads as empty");
        }
    }
}
