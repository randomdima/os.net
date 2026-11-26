using System;
using OsNet.Kernel.Drivers.Pci;

namespace OsNet.Kernel.Testing
{
    /// <summary>Device discovery, the nucleus's drivers and the hardware capabilities on QEMU's q35 machine.</summary>
    internal static unsafe class DeviceTests
    {
        public static void Register(ref TestRun run)
        {
            run.Run("pci.enumerates_q35", &EnumeratesQ35);
            run.Run("caps.refuse_what_is_taken", &CapabilitiesRefuseWhatIsTaken);
            run.Run("caps.dma", &CapabilitiesAllocateDma);
            run.Run("caps.interrupt_lines", &InterruptLinesWait);
            run.Run("net.dhcp", &DhcpConfiguresAddress);
            run.Run("net.ping_gateway", &PingsGateway);
            run.Run("net.ping_after_idle", &PingsAfterIdle);
            run.Run("net.dns_resolves", &DnsResolves);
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
        /// Capabilities refuse what someone else drives: the nucleus's virtio-net and its own ports; a function opens once
        /// at a time, and closing it frees it for the next driver.
        /// </summary>
        private static void CapabilitiesRefuseWhatIsTaken()
        {
            PciDevice net = PciBus.Find(0x1AF4, 0x1041);
            Assert.True(net != null && net.Owner == "virtio-net", "virtio-net belongs to the nucleus");
            if (net != null)
                Assert.Equal(0, (ulong)Platform.Capabilities.PciOpen(net.Address), "the host cannot open virtio-net");
            PciDevice lpc = PciBus.Find(0x8086, 0x2918);
            nint first = lpc == null ? 0 : Platform.Capabilities.PciOpen(lpc.Address);
            Assert.True(first != 0, "a free function opens");
            Assert.Equal(0, (ulong)Platform.Capabilities.PciOpen(lpc.Address), "once at a time");
            Assert.Equal(0x2918, Platform.Capabilities.PciConfigRead(first, 2, 2), "its configuration space");
            Platform.Capabilities.PciClose(first);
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
