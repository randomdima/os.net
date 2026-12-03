using System.Runtime.InteropServices;

namespace OsNet.Drivers.Hardware
{
    /// <summary>
    /// The nucleus's hardware capabilities (<c>OsNetCap_*</c>, 1-boot/devices/capabilities/Capabilities.cs), as handles. Only
    /// the wrappers in this namespace call them; drivers see <see cref="PciFunction"/>, <see cref="MmioRegion"/>,
    /// <see cref="DmaBuffer"/>, <see cref="InterruptLine"/> and <see cref="PortRange"/>.
    /// </summary>
    internal static unsafe class Nucleus
    {
        /// <summary>Values of the kernel's thread roles and wait kinds (as <c>OsNet.Runtime.ThreadRoles</c>).</summary>
        public const int DriverRole = 7;
        public const int IoWait = 4;

        [DllImport("osnet", EntryPoint = "OsNetApps_SetThreadRole")]
        public static extern void SetThreadRole(int role);

        /// <summary>The calling thread's next wait is for I/O (the kernel's wait kinds, Scheduling-Plan.md S2).</summary>
        [DllImport("osnet", EntryPoint = "OsNetApps_ExpectWait")]
        public static extern void ExpectWait(int kind);

        [DllImport("osnet", EntryPoint = "OsNetCap_RamDisk")]
        public static extern int RamDisk(int index, byte** data, ulong* size);

        [DllImport("osnet", EntryPoint = "OsNetCap_PciRange")]
        public static extern int PciRange(int* startBus, int* endBus);

        [DllImport("osnet", EntryPoint = "OsNetCap_PciRead")]
        public static extern int PciRead(uint address, int offset, int width, uint* value);

        [DllImport("osnet", EntryPoint = "OsNetCap_PciOpen")]
        public static extern nint PciOpen(uint address);

        [DllImport("osnet", EntryPoint = "OsNetCap_PciConfigRead")]
        public static extern uint PciConfigRead(nint pci, int offset, int width);

        [DllImport("osnet", EntryPoint = "OsNetCap_PciConfigWrite")]
        public static extern int PciConfigWrite(nint pci, int offset, int width, uint value);

        [DllImport("osnet", EntryPoint = "OsNetCap_PciMapBar")]
        public static extern byte* PciMapBar(nint pci, int bar, ulong offset, ulong length, int caching);

        [DllImport("osnet", EntryPoint = "OsNetCap_PciBar")]
        public static extern int PciBar(nint pci, int bar, ulong* address, ulong* size);

        [DllImport("osnet", EntryPoint = "OsNetCap_PciMapReserved")]
        public static extern byte* PciMapReserved(nint pci, ulong physical, ulong length, int caching);

        [DllImport("osnet", EntryPoint = "OsNetCap_PciMsiX")]
        public static extern nint PciMsiX(nint pci, int entry);

        [DllImport("osnet", EntryPoint = "OsNetCap_PciClose")]
        public static extern void PciClose(nint pci);

        [DllImport("osnet", EntryPoint = "OsNetCap_InterruptWait")]
        public static extern int InterruptWait(nint line, int timeoutMilliseconds);

        [DllImport("osnet", EntryPoint = "OsNetCap_InterruptTake")]
        public static extern int InterruptTake(nint line);

        [DllImport("osnet", EntryPoint = "OsNetCap_InterruptDelivered")]
        public static extern long InterruptDelivered(nint line);

        [DllImport("osnet", EntryPoint = "OsNetCap_InterruptSoftware")]
        public static extern nint InterruptSoftware();

        [DllImport("osnet", EntryPoint = "OsNetCap_InterruptRaise")]
        public static extern void InterruptRaise(nint line);

        [DllImport("osnet", EntryPoint = "OsNetCap_InterruptClose")]
        public static extern void InterruptClose(nint line);

        [DllImport("osnet", EntryPoint = "OsNetCap_InterruptGroup")]
        public static extern nint InterruptGroup();

        [DllImport("osnet", EntryPoint = "OsNetCap_InterruptGroupAdd")]
        public static extern int InterruptGroupAdd(nint group, nint line);

        [DllImport("osnet", EntryPoint = "OsNetCap_InterruptGroupWait")]
        public static extern int InterruptGroupWait(nint group, int timeoutMilliseconds);

        [DllImport("osnet", EntryPoint = "OsNetCap_InterruptGroupWake")]
        public static extern void InterruptGroupWake(nint group);

        [DllImport("osnet", EntryPoint = "OsNetCap_DmaAllocate")]
        public static extern byte* DmaAllocate(ulong bytes, ulong* physical);

        [DllImport("osnet", EntryPoint = "OsNetCap_DmaFree")]
        public static extern void DmaFree(byte* address);

        [DllImport("osnet", EntryPoint = "OsNetCap_MemoryMap")]
        public static extern int MemoryMap(int index, ulong* start, ulong* length);

        [DllImport("osnet", EntryPoint = "OsNetCap_PortOpen")]
        public static extern nint PortOpen(int first, int count);

        [DllImport("osnet", EntryPoint = "OsNetCap_PortRead")]
        public static extern uint PortRead(nint range, int offset, int width);

        [DllImport("osnet", EntryPoint = "OsNetCap_PortWrite")]
        public static extern void PortWrite(nint range, int offset, int width, uint value);

        [DllImport("osnet", EntryPoint = "OsNetCap_PortClose")]
        public static extern void PortClose(nint range);

        [DllImport("osnet", EntryPoint = "OsNetCap_PciPanicWrites")]
        public static extern int PciPanicWrites(nint pci, int bar, uint* offsets, uint* values, int count);

        [DllImport("osnet", EntryPoint = "OsNetCap_FramebufferClaim")]
        public static extern int FramebufferClaim(FramebufferInfo* info);

        [DllImport("osnet", EntryPoint = "OsNetCap_FramebufferRelease")]
        public static extern void FramebufferRelease();

        [DllImport("osnet", EntryPoint = "OsNetCap_FramebufferEdid")]
        public static extern int FramebufferEdid(byte* destination, int capacity);

        [DllImport("osnet", EntryPoint = "OsNetCap_PhysicalRuns")]
        public static extern int PhysicalRuns(void* address, ulong bytes, ulong* runs, int capacity);
    }

    /// <summary>The framebuffer as OsNetCap_FramebufferClaim describes it (the nucleus's <c>Console.FramebufferInfo</c>).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct FramebufferInfo
    {
        public ulong Address;
        public ulong Width;
        public ulong Height;
        public ulong Pitch;
        public ushort BitsPerPixel;
        public byte RedSize;
        public byte RedShift;
        public byte GreenSize;
        public byte GreenShift;
        public byte BlueSize;
        public byte BlueShift;
        public ulong Physical;
    }
}
