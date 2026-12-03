using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using OsNet.Drivers.Amd.Nbio;
using OsNet.Drivers.Amd.Discovery;
using OsNet.Drivers.Amd.Display;
using OsNet.Drivers.Amd.Firmware;
using OsNet.Drivers.Amd.Gfx;
using OsNet.Drivers.Amd.Interrupts;
using OsNet.Drivers.Amd.Memory;
using OsNet.Drivers.Amd.Registers;
using OsNet.Drivers.Hardware;

namespace OsNet.Drivers.Amd
{
    /// <summary>What the driver needs from the machine: the PCI function's capabilities, or a model of them in the tests.</summary>
    public interface IAmdGpuHardware : ISystemMemorySource, IDisposable
    {
        /// <summary>BAR 5, the registers.</summary>
        IRegisterSpace Registers { get; }

        uint RegistersLength { get; }

        /// <summary>The carve-out at its physical address, write-combining (<c>OsNetCap_PciMapReserved</c>); null if refused.</summary>
        DeviceMemory MapCarveOut(ulong physical, ulong length);

        /// <summary>MSI-X entry 0, which the IH signals; null without one (the driver then polls).</summary>
        InterruptLine OpenInterrupt();

        /// <summary>The doorbell BAR's first page (BAR 2), uncached; null if refused.</summary>
        IDoorbells MapDoorbells();

        /// <summary>Writes into BAR 5 the nucleus makes on a panic (<see cref="PciFunction.SetPanicWrites"/>); empty clears them. False if refused.</summary>
        bool SetPanicWrites(ReadOnlySpan<PanicWrite> writes);
    }

    /// <summary>The PCI function's own capabilities: BAR 5, the carve-out, MSI-X, and the frames of the driver's pinned block.</summary>
    /// <remarks>
    /// The command register is never written: bus mastering and memory decoding stay as the firmware left them (on), so
    /// closing the function leaves the display's scanout running (<c>OsNetCap_PciClose</c>, GPU-Device-Plan.md R1).
    /// </remarks>
    public sealed class PciGpuHardware(PciFunction function, MmioRegion registers) : IAmdGpuHardware
    {
        public PciFunction Function => function;
        public IRegisterSpace Registers => registers;
        public uint RegistersLength => registers.Length;

        /// <summary>Blocks a GPU may still reach (<see cref="KeepForever"/>): referenced for the rest of the boot.</summary>
        private static readonly List<byte[]> s_kept = [];

        /// <summary>BAR 5 mapped; null if the function has no such BAR.</summary>
        public static PciGpuHardware Open(PciFunction function)
        {
            if (function.Bar(5) is not { } bar || bar.Size > uint.MaxValue)
                return null;
            MmioRegion mmio = function.MapBar(5, 0, (uint)bar.Size);
            return mmio == null ? null : new PciGpuHardware(function, mmio);
        }

        public DeviceMemory MapCarveOut(ulong physical, ulong length) => function.MapReservedMemory(physical, length, MemoryCaching.WriteCombining);

        public InterruptLine OpenInterrupt() => function.OpenMsiX(0);

        public IDoorbells MapDoorbells() => function.MapBar(2, 0, MmioDoorbells.MappedBytes) is { } page ? new MmioDoorbells(page) : null;

        public bool SetPanicWrites(ReadOnlySpan<PanicWrite> writes) => function.SetPanicWrites(5, writes);

        public unsafe PhysicalRun[] PhysicalRuns(byte* address, ulong bytes) => Hardware.PhysicalRuns.Of(address, bytes);

        public void KeepForever(byte[] block)
        {
            lock (s_kept)
                s_kept.Add(block);
        }

        public void Dispose() => function.Dispose();
    }

    /// <summary>
    /// GPU-Device-Plan.md R5's driver for an AMD integrated GPU of the SOC21 family (the 780M): the discovery table read
    /// through the GPU's own window, the IP blocks chosen by version (<see cref="IpSelection"/>), NBIO set up, MMHUB's
    /// VMID 0 with a flat GART over system memory and the system aperture over the carve-out, allocators for both, and
    /// the IH's ring on MSI-X (GPU-Device-Bringup.md steps 1-17).
    /// </summary>
    /// <remarks>
    /// <para><b>R5's part touches no graphics-core register,</b> and sends no SMU message; R6's engines
    /// (<see cref="AmdEngines"/>, <see cref="AmdGpuOptions.Engines"/>) start there. GFXOFF only concerns a powered core, and
    /// this one stays unpowered until R6 has the PSP load the RLC's firmware and asks the SMU for <c>EnableGfxImu</c>
    /// (Bringup §3). amdgpu sends no <c>DisallowGfxOff</c> at init either: GFXOFF stays disallowed until something allows
    /// it, and os.net never sends <c>AllowGfxOff</c> before its power stage.</para>
    /// <para><b>Leaving:</b> <see cref="Dispose"/> stops the IH, unmaps what the GART maps, and writes every register the
    /// driver changed back to the value it found (<see cref="RegisterLog.PutBack"/>), and only then lets its pinned
    /// system memory go (<see cref="SystemMemoryHeap"/>, which it alone owns), so a reload, or the next start,
    /// finds the GPU as the firmware left it, with the display still scanning out. A start that stops on an unexpected
    /// answer leaves the same way.</para>
    /// </remarks>
    public sealed unsafe class AmdGpu : IDisposable
    {
        /// <summary>VMID 0's translated range for the engines, amdgpu's 512 MiB (<c>gmc_v11_0_mc_init()</c>).</summary>
        public const ulong GartSize = 512UL << 20;

        /// <summary>
        /// RADV's 32-bit window (Tech-Debt S113, GPU-Pipeline-Format.md §6): the 48-bit address space's high half starts
        /// here (amdgpu's <c>AMDGPU_GMC_HOLE_END</c> less the sign extension, libdrm's <c>high_va_offset</c>), and shaders
        /// reach its first 4 GiB with a 32-bit pointer and <see cref="SystemMemoryHeap.Address32High"/>. The pinned block is
        /// mapped here a second time, so descriptor sets, push-constant buffers and vertex-buffer tables in it are
        /// reachable as RADV's code expects.
        /// </summary>
        public const ulong Address32Window = 0x8000_0000_0000;

        /// <summary>
        /// The engines' range ends where the window begins, so one flat VMID 0 table of <see cref="GartSize"/> plus the
        /// window's <see cref="GartSize"/> covers both (2 MiB of entries). amdgpu places its GART the same way, just below
        /// the hole (<c>amdgpu_gmc_gart_location()</c>, <c>AMDGPU_GART_PLACEMENT_HIGH</c>), but rounds the start down to
        /// 4 GiB because "VCE doesn't like it when BOs cross a 4GB segment"; os.net drives no VCE or VCN, and the rounding
        /// would leave 3.5 GiB between the two ranges for the flat table to cover (7 MiB of carve-out for nothing). R5's
        /// device run had the GART at 0x7fff00000000; only the start's value changed.
        /// </summary>
        public const ulong GartStart = Address32Window - GartSize;

        /// <summary>The flat table's whole range: the engines' half and the window's.</summary>
        public const ulong TranslatedBytes = 2 * GartSize;

        /// <summary><c>AMDGPU_VBIOS_VGA_ALLOCATION</c>: what amdgpu reserves for a framebuffer in VGA mode.</summary>
        private const ulong VgaAllocation = 9UL << 20;

        /// <summary>
        /// The carve-out's top the firmware uses: the discovery table's 64 KiB, and memory below it the firmware
        /// addresses (it left <c>MM_INDEX</c> at offset 0x1fe087fc, R1), so the top 2 MiB.
        /// </summary>
        private const ulong FirmwareTop = 2UL << 20;

        private readonly IAmdGpuHardware _hardware;
        private readonly Action<string> _log;
        private readonly AmdGpuOptions _options;
        private readonly List<IDisposable> _registrations = [];
        private InterruptLine _line;
        private GpuMemory _scratch;
        private GpuMemory _ring, _writePointer;
        private long _faults;
        private int _disposed;

        private AmdGpu(IAmdGpuHardware hardware, Action<string> log, AmdGpuOptions options)
        {
            _hardware = hardware;
            _log = log;
            _options = options ?? new AmdGpuOptions();
            Started = Stopwatch.GetTimestamp();
        }

        public long Started { get; }

        /// <summary>Hangs and faults, each named by its queue and the submission running then (GPU-Device-Plan.md R13a).</summary>
        public GpuIncidents Incidents { get; } = new GpuIncidents();

        /// <summary>How <see cref="Dispose"/> stops the engines (Tech-Debt S114); set by <c>gpu amd stop --unload</c>.</summary>
        public EngineStopMode StopMode { get; set; }
        public IpSelection Ip { get; private set; }
        public AmdMmio Mmio { get; private set; }
        public RegisterLog Exchanges { get; private set; }
        public FrameBufferWindow FrameBuffer { get; private set; }
        public CarveOut CarveOut { get; private set; }
        public SystemMemoryHeap SystemMemory { get; private set; }

        /// <summary>Whom both heaps' blocks are charged to: the driver, the Vulkan backend, each app (GPU-Device-Plan.md R13b).</summary>
        public GpuMemoryAccounts MemoryAccounts { get; } = new GpuMemoryAccounts();
        public MmhubV3_0_1 MemoryHub { get; private set; }
        public InterruptDispatcher Interrupts { get; private set; }
        public NbioV7_7 Nbio { get; private set; }

        /// <summary>The doorbell aperture, mapped when a queue first needs it; null if the nucleus refused it.</summary>
        public IDoorbells Doorbells => _doorbells ??= _hardware.MapDoorbells();

        private IDoorbells _doorbells;

        /// <summary>R6's engines when started with <see cref="AmdGpuOptions.Engines"/>, else null.</summary>
        public AmdEngines Engines { get; private set; }

        /// <summary>The display pipe the firmware lit, lent as presentation ports (GPU-Device-Plan.md R11); null when none was found.</summary>
        public AmdDisplay Display { get; private set; }

        /// <summary>BAR 5 as the display's pipe reads it, by byte offset.</summary>
        internal IRegisterSpace Registers => _hardware.Registers;

        internal IAmdGpuHardware Hardware => _hardware;

        /// <summary>What stopping left for the next instance (GPU-Device-Plan.md §4.3); meaningful once disposed.</summary>
        public GpuHandOff LeftBehind { get; private set; }

        /// <summary>The page the system aperture answers for an address it cannot place (amdgpu's <c>mem_scratch</c>).</summary>
        internal ulong ScratchPhysical => _scratch.Physical;

        /// <summary>The page faulting accesses land in (amdgpu's <c>dummy_page_addr</c>): the system-memory block's last.</summary>
        internal ulong DummyPhysical => SystemMemory.DummyPhysical;

        /// <summary>The firmware framebuffer's reservation at the carve-out's start, in bytes.</summary>
        public ulong FirmwareFramebuffer { get; private set; }

        public long Faults => Interlocked.Read(ref _faults);

        public string LastFault { get; private set; }

        /// <summary>
        /// Brings the GPU up as far as R5 goes; owns <paramref name="hardware"/> from here on. Each register exchange goes
        /// to <paramref name="log"/>.
        /// </summary>
        /// <exception cref="BringUpStoppedException">An answer was not the expected one; what was written is put back, and the hardware closed.</exception>
        public static AmdGpu Start(IAmdGpuHardware hardware, Action<string> log, AmdGpuOptions options = null)
        {
            var gpu = new AmdGpu(hardware, log, options);
            try
            {
                gpu.BringUp();
                return gpu;
            }
            catch (Exception e)
            {
                log($"amdgpu: stopped: {e.Message}");
                gpu.Dispose();
                throw new BringUpStoppedException(e.Message) { Left = gpu.LeftBehind };
            }
        }

        private void BringUp()
        {
            IRegisterSpace bar = _hardware.Registers;
            _log("amdgpu: discovery (amdgpu_discovery_get_tmr_info)");
            long waited = Stopwatch.GetTimestamp();
            uint c2pmsg33;
            while (((c2pmsg33 = bar.Read32(FixedRegisters.MP0_SMN_C2PMSG_33 * 4)) & 0x80000000) == 0)
            {
                if (Stopwatch.GetElapsedTime(waited) > TimeSpan.FromSeconds(2))
                    throw new BringUpStoppedException($"MP0_SMN_C2PMSG_33 0x{c2pmsg33:x8}: the firmware's init did not finish within 2 s");
                Thread.Sleep(1);
            }
            uint memSize = bar.Read32(FixedRegisters.RCC_CONFIG_MEMSIZE * 4);
            _log($"  MP0_SMN_C2PMSG_33: 0x{c2pmsg33:x8}, RCC_CONFIG_MEMSIZE: {memSize} MiB");
            if (memSize == 0 || memSize == uint.MaxValue)
                throw new BringUpStoppedException($"RCC_CONFIG_MEMSIZE reads 0x{memSize:x}: no carve-out size");
            ulong carveOutBytes = (ulong)memSize << 20;
            byte[] table = new MmIndexWindow(bar).Read(carveOutBytes - IpDiscoveryTable.OffsetFromTop, IpDiscoveryTable.ReservedBytes);
            if (!IpDiscoveryTable.HasSignature(table))
            {
                // On the 780M, after a mode-2 reset the window reads the carve-out's top as all-ones until a platform reset
                // (GPU-Device-Plan.md §10, "R13a on the device"); an unloaded earlier instance of this driver read the real
                // table, which R1 captured, so it stands in.
                if (_options.Previous != GpuHandOff.Unloaded || BitConverter.ToUInt32(table) != uint.MaxValue)
                    throw new BringUpStoppedException($"no discovery table at the carve-out's top (0x{BitConverter.ToUInt32(table):x8})");
                _log("  the window reads the carve-out's top as all-ones, as after a mode-2 reset since the platform's: the 780M's table R1 captured stands in");
                table = SimulatedGpu.Discovery780m();
            }
            Ip = IpSelection.Select(IpDiscoveryTable.Parse(table));
            foreach (string line in Ip.Lines)
                _log($"  {line}");
            if (Ip.Refusal != null)
                throw new BringUpStoppedException(Ip.Refusal);

            Mmio = new AmdMmio(bar, _hardware.RegistersLength, Ip.Registers.Nbio);
            Exchanges = new RegisterLog(Mmio, _log);
            MemoryHub = Ip.MemoryHub(Exchanges);
            _log("amdgpu: the frame buffer's window, read (mmhub_v3_0_1_get_fb_location)");
            FrameBuffer = MemoryHub.ReadFrameBuffer();
            if (FrameBuffer.Size != carveOutBytes)
                throw new BringUpStoppedException($"MMHUB's frame buffer ({FrameBuffer}) is not RCC_CONFIG_MEMSIZE's {memSize} MiB");
            if (MemoryHub.ContextZeroEnabled)
                _log("  VMID 0 is on: not the firmware's state (it leaves it off); a driver before this one did not put it back. Programmed again.");

            DeviceMemory carveOut = _hardware.MapCarveOut(FrameBuffer.Physical, FrameBuffer.Size)
                ?? throw new BringUpStoppedException($"the nucleus refused to map the carve-out at 0x{FrameBuffer.Physical:x}");
            CarveOut = new CarveOut(carveOut, FrameBuffer.Base, FrameBuffer.Physical, MemoryAccounts);
            FirmwareFramebuffer = FirmwareFramebufferBytes();
            CarveOut.Reserve(0, FirmwareFramebuffer, "the firmware's framebuffer, scanned out");
            CarveOut.Reserve(FrameBuffer.Size - FirmwareTop, FirmwareTop, "the firmware's: the discovery table and what it indexes below");
            _log($"  carve-out: {FrameBuffer}; reserved {FirmwareFramebuffer >> 10} KiB at 0 and {FirmwareTop >> 10} KiB at the top");

            NbioV7_7 nbio = Nbio = Ip.Nbio(Exchanges);
            nbio.Init();

            _log("amdgpu: system memory: one pinned block (GPU-Device-Plan §3.5, OS-Plan D72)");
            if (_options.SystemMemoryBytes > GartSize)
                throw new BringUpStoppedException($"system memory of {_options.SystemMemoryBytes >> 20} MiB does not fit the {GartSize >> 20} MiB GART");
            try
            {
                SystemMemory = SystemMemoryHeap.Create(_options.SystemMemoryBytes, _hardware, MemoryAccounts);
            }
            catch (Exception e) when (e is OutOfMemoryException or InvalidOperationException or ArgumentOutOfRangeException)
            {
                throw new BringUpStoppedException($"no system memory: {e.Message}");
            }
            _log($"  {SystemMemory.Size >> 20} MiB pinned in {SystemMemory.CreateMilliseconds:F1} ms, {SystemMemory.Runs} physical runs; dummy page at 0x{DummyPhysical:x}");

            _log("amdgpu: VMID 0 (gmc_v11_0_gart_init, gmc_v11_0_hw_init)");
            GpuMemory scratch = _scratch = CarveOut.Allocate(PageTableEntry.PageSize, PageTableEntry.PageSize, "the system aperture's default page");
            GpuMemory pageTable = CarveOut.Allocate(TranslatedBytes / PageTableEntry.PageSize * 8, PageTableEntry.PageSize, "VMID 0's page table");
            // Every change reaches both hubs once the graphics core's is on (amdgpu_gart_invalidate_tlb() flushes every hub).
            var gart = new Gart(pageTable, GartStart, TranslatedBytes, DummyPhysical, () =>
            {
                MemoryHub.FlushTlb();
                Engines?.GfxHub?.FlushTlb();
            });
            gart.Clear();
            _log($"  GART: {GartSize >> 20} MiB at 0x{gart.Start:x} and the 32-bit window's first {GartSize >> 20} MiB at 0x{Address32Window:x}, to 0x{gart.End:x}; " +
                 $"its table at carve-out 0x{pageTable.GpuAddress - FrameBuffer.Base:x} (physical 0x{pageTable.Physical:x}); dummy page at 0x{DummyPhysical:x}, " +
                 $"default page at 0x{scratch.Physical:x}");
            MemoryHub.EnableGart(FrameBuffer, gart, scratch.Physical, DummyPhysical);
            SystemMemory.Map(gart, Address32Window);
            _log($"  system memory mapped at GPU 0x{SystemMemory.GpuBase:x} and 0x{Address32Window:x} in {SystemMemory.MapMilliseconds:F1} ms, one TLB flush");

            _log("amdgpu: the IH (ih_v6_0_irq_init)");
            _ring = SystemMemory.Allocate(IhV6_0.RingBytes, "the IH's ring");
            _writePointer = SystemMemory.Allocate(PageTableEntry.PageSize, "the IH's write pointer");
            _line = _hardware.OpenInterrupt();
            _log(_line != null ? "  MSI-X entry 0 routed" : "  no MSI-X vector: the ring is polled");
            IhV6_0 ih = Ip.InterruptHandler(Exchanges);
            _log($"  ring at GPU 0x{_ring.GpuAddress:x} (physical 0x{_ring.Physical:x}), write pointer at GPU 0x{_writePointer.GpuAddress:x}");
            ih.Enable(_ring.GpuAddress, IhV6_0.RingBytes, _writePointer.GpuAddress, nbio, DummyPhysical);
            Interrupts = new InterruptDispatcher(ih, _ring, _writePointer, _line);
            _registrations.Add(Interrupts.Register(IhClient.Vmc, VmcSources.VM_FAULT, OnFault));
            _registrations.Add(Interrupts.Register(IhClient.Gfx, GfxSources.UTCL2_FAULT, OnGcFault));
            _registrations.Add(Interrupts.Register(IhClient.Gfx, GfxSources.SQ_INTERRUPT_ID, OnShaderInterrupt));
            Interrupts.Start();
            _log($"amdgpu: running: {Exchanges.Writes} register writes, {Exchanges.Touched} registers to put back on stop");
            if (_options.Engines || _options.Queues)
            {
                Engines = new AmdEngines(this, _options);
                Engines.BringUp();
                _log($"amdgpu: running with its engines: {Exchanges.Writes} register writes, {Exchanges.Touched} registers to put back on stop");
            }
            Display = AmdDisplay.Open(this, _options.Present, _log, _options.MonitorEdid);
        }

        /// <summary>
        /// The last step of a hung queue's recovery (GPU-Device-Plan.md R7), when its own reset did not bring it back: the
        /// graphics core reset by the SMU (mode 2) with the PSP's TMR kept, and the core, SDMA and R7's queues started
        /// again, as amdgpu recovers an APU with an IMU (<see cref="AmdEngines.ResetInPlace"/>).
        /// </summary>
        /// <exception cref="BringUpStoppedException">The engines did not come back; the driver stays up without them.</exception>
        /// <param name="incident">The hang it answers, which gets the outcome.</param>
        public void ResetEngines(GpuIncident incident = null)
        {
            AmdEngines engines = Engines ?? throw new InvalidOperationException("the engines are not running");
            _log("amdgpu: resetting the graphics core (mode 2) and starting the engines again");
            try
            {
                engines.ResetInPlace();
            }
            catch (BringUpStoppedException e)
            {
                incident?.Resolve($"mode-2 reset: the engines did not come back ({e.Message})");
                throw;
            }
            string sdma = engines.Queues?.Sdma.Unavailable is { } why ? "; SDMA0 out of use: " + why : "";
            incident?.Resolve($"mode-2 reset: the engines back, every queue's work in flight faulted{sdma}");
        }

        /// <summary>
        /// The registers outside the graphics core that its queues depend on (the doorbell aperture, HDP's remap, MMHUB's
        /// VMID 0, the IH's ring), as read now: what a mode-2 reset is compared by (Tech-Debt S119).
        /// </summary>
        internal (string Name, uint Value)[] OutsideTheCore()
        {
            AmdRegisters regs = Ip.Registers;
            return
            [
                ("RCC_DOORBELL_APER_EN", Mmio.Read(regs.Nbio.RCC_DEV0_EPF0_0_RCC_DOORBELL_APER_EN)),
                ("REMAP_HDP_MEM_FLUSH_CNTL", Mmio.Read(regs.Nbio.BIF_BX0_REMAP_HDP_MEM_FLUSH_CNTL)),
                ("MMVM_CONTEXT0_CNTL", Mmio.Read(regs.Mmhub.MMVM_CONTEXT_CNTL(0))),
                ("MMMC_VM_MX_L1_TLB_CNTL", Mmio.Read(regs.Mmhub.MMMC_VM_MX_L1_TLB_CNTL)),
                ("MMVM_L2_CNTL", Mmio.Read(regs.Mmhub.MMVM_L2_CNTL)),
                ("IH_RB_CNTL", Mmio.Read(regs.Osssys.IH_RB_CNTL)),
                ("IH_RB_BASE", Mmio.Read(regs.Osssys.IH_RB_BASE)),
            ];
        }

        /// <summary>
        /// After a mode-2 reset, what <c>amdgpu_device_ip_resume_phase1()</c> resumes before the graphics core: COMMON
        /// (NBIO's init, the doorbell aperture) and GMC (MMHUB's VMID 0), written again as at the start; the IH only
        /// reported, since its ring's pointers are the dispatcher's.
        /// </summary>
        internal void ResumeOutsideTheCore((string Name, uint Value)[] before)
        {
            (string Name, uint Value)[] after = OutsideTheCore();
            var changed = new List<string>();
            for (int i = 0; i < after.Length; i++)
            {
                if (after[i].Value != before[i].Value)
                    changed.Add($"{after[i].Name} 0x{before[i].Value:x8} -> 0x{after[i].Value:x8}");
            }
            _log($"amdgpu: after the mode-2 reset, outside the graphics core: {(changed.Count == 0 ? "nothing changed" : string.Join(", ", changed))}");
            _log("amdgpu: COMMON and GMC resumed as amdgpu_device_ip_resume_phase1() does");
            Nbio.Init();
            MemoryHub.EnableGart(FrameBuffer, SystemMemory.Gart, ScratchPhysical, DummyPhysical);
        }

        /// <summary>
        /// The firmware framebuffer's size: the scanned-out viewport's height times its pitch, or amdgpu's VGA allocation in
        /// VGA mode (<c>gmc_v11_0_get_vbios_fb_size()</c>, which takes the pitch register as it is; DC writes it less one, so
        /// one row more here), rounded up to 1 MiB.
        /// </summary>
        private ulong FirmwareFramebufferBytes()
        {
            DcnRegisters dcn = Ip.Registers.Dcn ?? throw new BringUpStoppedException("no display registers: the firmware framebuffer's size is unknown");
            ulong bytes;
            if ((Exchanges.Inspect(dcn.D1VGA_CONTROL) & DcnRegisters.D1VGA_CONTROL__D1VGA_MODE_ENABLE_MASK) != 0)
            {
                bytes = VgaAllocation;
            }
            else
            {
                uint viewport = Exchanges.Inspect(dcn.HUBP_DCSURF_PRI_VIEWPORT_DIMENSION(0));
                uint pitch = Exchanges.Inspect(dcn.HUBPREQ_DCSURF_SURFACE_PITCH(0));
                ulong height = Field.Get(viewport, DcnRegisters.HUBP_DCSURF_PRI_VIEWPORT_DIMENSION__PRI_VIEWPORT_HEIGHT_MASK, DcnRegisters.HUBP_DCSURF_PRI_VIEWPORT_DIMENSION__PRI_VIEWPORT_HEIGHT__SHIFT);
                ulong pixels = Field.Get(pitch, DcnRegisters.HUBPREQ_DCSURF_SURFACE_PITCH__PITCH_MASK, DcnRegisters.HUBPREQ_DCSURF_SURFACE_PITCH__PITCH__SHIFT) + 1;
                bytes = height * pixels * 4;
            }
            return (bytes + (1UL << 20) - 1) & ~((1UL << 20) - 1);
        }

        /// <summary>MMHUB's protection fault: a client outside the graphics core, so no queue's submission is charged.</summary>
        private void OnFault(in IvEntry entry)
        {
            (uint status, ulong address) = MemoryHub.TakeFault();
            ulong page = (ulong)entry.Data0 << 12 | (ulong)(entry.Data1 & 0xF) << 44;
            Interlocked.Increment(ref _faults);
            string fault = $"VM fault: vmid {entry.Vmid} page 0x{page:x}, MMVM_L2_PROTECTION_FAULT_STATUS 0x{status:x8} at 0x{address:x}";
            LastFault = fault;
            _log($"amdgpu: {fault}");
            Incidents.Record(GpuIncidentKind.VmFault, null, [], fault);
        }

        /// <summary>
        /// A GC hub fault (<c>gmc_v11_0_process_interrupt()</c> for the GFX client's UTCL2 source): the page from the entry,
        /// the client and kind from <c>GCVM_L2_PROTECTION_FAULT_STATUS</c> once the engines have the hub; charged to the
        /// submissions the client's queues were running (<see cref="GfxhubV3_0.QueuesOf"/>).
        /// </summary>
        private void OnGcFault(in IvEntry entry)
        {
            ulong page = (ulong)entry.Data0 << 12 | (ulong)(entry.Data1 & 0xF) << 44;
            Interlocked.Increment(ref _faults);
            uint? client = null;
            string status = "the GC hub not set up";
            if (Engines?.GfxHub is { } hub)
            {
                (uint bits, ulong address) = hub.TakeFault();
                client = GfxhubV3_0.Client(bits);
                status = $"GCVM_L2_PROTECTION_FAULT_STATUS 0x{bits:x8} ({GfxhubV3_0.Describe(bits)}) at 0x{address:x}";
            }
            string fault = $"GC VM fault: vmid {entry.Vmid} page 0x{page:x} (src_data 0x{entry.Data0:x8} 0x{entry.Data1:x8}), {status}";
            LastFault = fault;
            _log($"amdgpu: {fault}");
            AmdQueues queues = Engines?.Queues;
            KernelRing[] rings = queues == null || client == null ? [] : GfxhubV3_0.QueuesOf(client.Value) switch
            {
                GcClientQueues.Sdma => [queues.Sdma],
                GcClientQueues.Compute => [queues.Compute],
                GcClientQueues.Graphics => [queues.Graphics],
                GcClientQueues.Shaders => [queues.Compute, queues.Graphics],
                _ => [],
            };
            string queueName = rings.Length == 1 ? rings[0].Name : rings.Length > 1 ? "compute or graphics" : null;
            Incidents.Record(GpuIncidentKind.GcFault, queueName, AmdQueues.Suspects(rings), fault);
        }

        /// <summary>
        /// The SQ's interrupt (<c>kfd_int_process_v11.c</c>'s <c>SQ_INTERRUPT_WORD_*</c>): an error's type (0 EDC_FUE,
        /// 1 illegal instruction, 2 memory violation, 3 EDC_FED) and the wave's place; logged, since nothing traps a wave yet.
        /// </summary>
        private void OnShaderInterrupt(in IvEntry entry)
        {
            uint encoding = (entry.Data1 >> 6) & 3;
            string what = encoding switch
            {
                2 => $"error type {(entry.Data0 >> 21) & 0xF} ({((entry.Data0 >> 21) & 0xF) switch { 0 => "EDC_FUE", 1 => "illegal instruction", 2 => "memory violation", 3 => "EDC_FED", _ => "?" }}), " +
                     $"detail 0x{entry.Data0 & 0x1FFFFF:x}",
                1 => $"wave message, data 0x{entry.Data0 & 0xFFFFFF:x}",
                _ => $"auto, 0x{entry.Data0 & 0x1FF:x}",
            };
            string wave = encoding == 0 ? "" : $"; SH {(entry.Data0 >> 25) & 1}, wave {entry.Data0 >> 27}, SIMD {entry.Data1 & 3}, WGP {(entry.Data1 >> 2) & 0xF}";
            Interlocked.Increment(ref _shaderInterrupts);
            string line = $"SQ interrupt: {what}{wave}";
            LastShaderInterrupt = line;
            _log($"amdgpu: {line}");
            // An error's wave ran on a queue the entry does not name: every queue running shaders is a suspect.
            if (encoding == 2 && Engines?.Queues is { } queues)
                Incidents.Record(GpuIncidentKind.ShaderError, "compute or graphics", AmdQueues.Suspects(queues.Compute, queues.Graphics), line);
        }

        private long _shaderInterrupts;

        /// <summary>The last SQ interrupt, decoded, if any.</summary>
        public string LastShaderInterrupt { get; private set; }

        /// <summary>The driver's state, a line each, for <c>gpu amd status</c> and the admin service.</summary>
        public IEnumerable<string> Describe()
        {
            yield return $"running for {Stopwatch.GetElapsedTime(Started).TotalSeconds:F0} s";
            foreach (string line in Ip.Lines)
                yield return line;
            if (Engines == null)
                yield return "gfx: GFXOFF never allowed; no SMU message sent; the graphics core waits for R6's EnableGfxImu (gpu amd start --engines)";
            else
            {
                foreach (string line in Engines.Describe())
                    yield return line;
            }
            yield return $"carve-out: {FrameBuffer}, {CarveOut.FreeBytes >> 20} MiB free";
            foreach ((ulong offset, ulong length, string why) in CarveOut.Reserved)
                yield return $"  reserved 0x{offset:x}+{length >> 10} KiB: {why}";
            Gart gart = SystemMemory.Gart;
            yield return $"gart: {gart.Size >> 20} MiB at 0x{gart.Start:x} (the 32-bit window from 0x{Address32Window:x}), {gart.MappedBytes >> 10} KiB mapped; TLB flushes {MemoryHub.Flushes} (last {MemoryHub.LastFlushMicroseconds:F1} µs)";
            yield return $"system memory: {SystemMemory.Size >> 20} MiB pinned at GPU 0x{SystemMemory.GpuBase:x}, {SystemMemory.Runs} physical runs, " +
                         $"{SystemMemory.FreeBytes >> 10} KiB free, {SystemMemory.Live} allocations";
            foreach (string line in MemoryAccounts.Describe())
                yield return line;
            yield return $"ih: ring {IhV6_0.RingBytes >> 10} KiB at 0x{_ring.GpuAddress:x}; MSI-X {(Interrupts.Delivered < 0 ? "none (polled)" : Interrupts.Delivered + " delivered")}, " +
                         $"entries {Interrupts.Entries} (DCN {Interrupts.CountFor(IhClient.Dcn)}, VMC {Interrupts.CountFor(IhClient.Vmc)}), unhandled {Interrupts.Unhandled}, overflows {Interrupts.Overflows}";
            foreach ((uint client, uint source, long count, IvEntry first) in Interrupts.UnhandledBySource())
                yield return $"  unhandled client 0x{client:x2} source 0x{source:x2}: {count}, the first {first}";
            yield return $"faults: {Faults}{(LastFault != null ? "; last " + LastFault : "")}; SQ interrupts {Interlocked.Read(ref _shaderInterrupts)}{(LastShaderInterrupt != null ? "; last " + LastShaderInterrupt : "")}";
            yield return Incidents.Summary();
            IReadOnlyList<GpuIncident> recent = Incidents.Recent();
            for (int i = Math.Max(0, recent.Count - 3); i < recent.Count; i++)
                yield return $"  {recent[i]}";
            if (Display != null)
            {
                foreach (string line in Display.Describe())
                    yield return line;
            }
        }

        /// <summary>
        /// Stops the engines and the IH, frees what they used, unmaps the system-memory block, puts every register written
        /// back, and only then lets the block go (<see cref="SystemMemoryHeap"/>'s order); then closes the function.
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            bool putBack = false;
            try
            {
                // First: the console's framebuffer back on the display before the carve-out's buffers and the IH go.
                Step(() => Display?.Dispose());
                Step(() => LeftBehind = Engines?.Stop(StopMode) ?? GpuHandOff.FirmwareState);
                Step(() =>
                {
                    Interrupts?.Dispose();
                    foreach (IDisposable registration in _registrations)
                        registration.Dispose();
                    if (Ip?.Registers.Osssys is { } oss && Exchanges?.Touched > 0)
                        Mmio.Write(oss.IH_RB_CNTL, Mmio.Read(oss.IH_RB_CNTL) & ~(OsssysRegisters.IH_RB_CNTL__RB_ENABLE_MASK | OsssysRegisters.IH_RB_CNTL__ENABLE_INTR_MASK));
                });
                Step(() =>
                {
                    _ring?.Dispose();
                    _writePointer?.Dispose();
                });
                // Unmapped while VMID 0 is still on, so the flush reaches a working hub.
                Step(() =>
                {
                    if (SystemMemory != null && !SystemMemory.Unmap())
                        _log($"amdgpu: {SystemMemory.Live} system-memory allocations still live: the block stays mapped");
                });
                putBack = Step(() =>
                {
                    if (Exchanges?.Touched > 0)
                    {
                        _log("amdgpu: putting back what was written");
                        _log($"amdgpu: {Exchanges.PutBack()} registers put back");
                    }
                });
            }
            finally
            {
                _line?.Dispose();
                if (SystemMemory != null && !SystemMemory.Release(putBack))
                    _log($"amdgpu: the {SystemMemory.Size >> 20} MiB system-memory block is kept for the rest of the boot: the GPU may still reach it");
                _hardware.Dispose();
            }
        }

        /// <summary>One part of stopping; a failure is logged and the next part still runs. False if it failed.</summary>
        private bool Step(Action step)
        {
            try
            {
                step();
                return true;
            }
            catch (Exception e) when (e is BringUpStoppedException or InvalidOperationException)
            {
                _log($"amdgpu: stopping: {e.Message}");
                return false;
            }
        }
    }
}
