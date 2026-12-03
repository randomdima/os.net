using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Threading;
using OsNet.Drivers.Amd.Discovery;
using OsNet.Drivers.Amd.Firmware;
using OsNet.Drivers.Amd.Gfx;
using OsNet.Drivers.Amd.Memory;
using OsNet.Drivers.Amd.Registers;

namespace OsNet.Drivers.Amd
{
    /// <summary>How long each kind of answer may take; <see cref="Amdgpu"/> is amdgpu's, the simulator's tests use shorter ones.</summary>
    /// <param name="Handshake">A register handshake: <c>usec_timeout</c>, 100 ms.</param>
    /// <param name="PspCommand">A PSP command's fence: <c>psp_timeout</c>, 20,000 waits of 60-100 µs, so 2 s.</param>
    /// <param name="PspMailboxSettle">amdgpu's <c>mdelay(20)</c> after a mailbox command, "handshake issue with hardware".</param>
    /// <param name="SmuResponse">An SMU message: <c>usec_timeout</c> times 20 (<c>smu_v13_0_4_init_msg_ctl()</c>), 2 s.</param>
    /// <param name="EnginePoll">
    /// The RLC's autoload and the CP's idle: amdgpu counts 100,000 polls of 1 µs plus register reads, not time. At the 0.5 to
    /// 10.8 µs a register read took on the device (R5) that is 0.2 to 2 s, so 2 s.
    /// </param>
    public sealed record BringUpTimeouts(TimeSpan Handshake, TimeSpan PspCommand, TimeSpan PspMailboxSettle, TimeSpan SmuResponse, TimeSpan EnginePoll)
    {
        public static readonly BringUpTimeouts Amdgpu = new(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(20),
            TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
    }

    /// <summary>
    /// What earlier os.net instances left in the GPU since the platform last reset it: GPU-Device-Plan.md §4.3's marker.
    /// A reload carries it on the new boot's command line (<see cref="GpuHandOffWord"/>); a reset (a trial's expiry, the
    /// watchdog, a reboot) restarts the platform, the GPU included, and the firmware's boot has no word.
    /// </summary>
    public enum GpuHandOff
    {
        /// <summary>The firmware's state: no instance since the platform's reset sent the PSP or the SMU anything.</summary>
        FirmwareState,
        /// <summary>An instance ran the engines and stopped them cleanly: CP and SDMA halted, TMR and rings destroyed; the graphics core stays powered with its RLC running, as amdgpu leaves an APU with an IMU.</summary>
        EnginesStopped,
        /// <summary>An instance ran the engines and a step of its stop failed, or it never stopped them.</summary>
        Unclean,
        /// <summary>
        /// An instance stopped the engines as amdgpu's unload does (<see cref="EngineStopMode.Unload"/>, the default): the
        /// PMFW told <c>PrepareMp1ForUnload</c>, then <c>DESTROY_TMR</c> and <c>DESTROY_RINGS</c>; the next start runs the
        /// whole sequence again, as amdgpu's next load does (on the 780M since 2026-12-03, GPU-Device-Plan.md §10).
        /// </summary>
        Unloaded,
    }

    /// <summary>How the engines stop (Tech-Debt S114): what the next start in the same boot, or after a reload, may then do.</summary>
    public enum EngineStopMode
    {
        /// <summary>amdgpu's unload: <c>PrepareMp1ForUnload</c>, then the PSP's <c>DESTROY_TMR</c> and <c>DESTROY_RINGS</c>.</summary>
        Unload,
        /// <summary>R6's stop, amdgpu's suspend without <c>PrepareMp1ForUnload</c>: the next start needs a platform reset.</summary>
        Destroy,
        /// <summary>
        /// amdgpu's hibernation: a mode-2 reset first ("to prevent GC/RLC/PMFW from entering an invalid state",
        /// <c>smu_v13_0_4_system_features_control()</c> under <c>in_s4</c>), then as <see cref="Unload"/>.
        /// </summary>
        ResetThenUnload,
    }

    /// <summary>The reload's word for <see cref="GpuHandOff"/>: <c>Gpu.Amd.Previous=stopped|unclean</c>; none for the firmware's state.</summary>
    public static class GpuHandOffWord
    {
        public const string Key = "Gpu.Amd.Previous";

        public static string Format(GpuHandOff state) => state switch
        {
            GpuHandOff.EnginesStopped => $"{Key}=stopped",
            GpuHandOff.Unclean => $"{Key}=unclean",
            GpuHandOff.Unloaded => $"{Key}=unloaded",
            _ => null,
        };

        /// <summary>The configuration's value (<c>Gpu:Amd:Previous</c>); an unknown value counts as unclean, which a start refuses.</summary>
        public static GpuHandOff Parse(string value) => value switch
        {
            null or "" or "firmware" => GpuHandOff.FirmwareState,
            "stopped" => GpuHandOff.EnginesStopped,
            "unloaded" => GpuHandOff.Unloaded,
            _ => GpuHandOff.Unclean,
        };

        /// <summary>
        /// The state after an instance stopped: one that changed nothing (<paramref name="left"/> is the firmware's state)
        /// leaves the GPU as it was <paramref name="found"/>; one that did started over with a reset, so what its stop left
        /// is the whole story.
        /// </summary>
        public static GpuHandOff After(GpuHandOff found, GpuHandOff left) => left == GpuHandOff.FirmwareState ? found : left;
    }

    /// <summary>How the driver starts: R5's part alone, or with the engines (R6), and what it needs for them.</summary>
    public sealed class AmdGpuOptions
    {
        /// <summary>Start the PSP, the SMU and the graphics core's engines after R5's part (<c>gpu amd start --engines</c>).</summary>
        public bool Engines { get; init; }

        /// <summary>Also start R7's kernel queues, SDMA0's ring and a compute queue (<c>gpu amd start --queues</c>); implies <see cref="Engines"/>.</summary>
        public bool Queues { get; init; }

        /// <summary>The firmware the PSP loads; required with <see cref="Engines"/>.</summary>
        public GpuFirmware Firmware { get; init; }

        public GpuHandOff Previous { get; init; }

        public BringUpTimeouts Timeouts { get; init; } = BringUpTimeouts.Amdgpu;

        /// <summary>The pinned system-memory block's size (<see cref="SystemMemoryHeap.DefaultBytes"/>; whole pages, at most the GART's).</summary>
        public ulong SystemMemoryBytes { get; init; } = SystemMemoryHeap.DefaultBytes;

        /// <summary>How the display's ports show frames: flips of the surface address, or copies into the firmware framebuffer (<c>Gpu.Amd.Present</c>).</summary>
        public Display.PresentPath Present { get; init; }

        /// <summary>The EDID the firmware read from the display it lit (the nucleus's framebuffer EDID); null or empty when it gave none.</summary>
        public byte[] MonitorEdid { get; init; }

        /// <summary>These options for a start that finds the GPU as <paramref name="previous"/> says.</summary>
        public AmdGpuOptions After(GpuHandOff previous) => new()
        {
            Engines = Engines, Queues = Queues, Firmware = Firmware, Previous = previous, Timeouts = Timeouts, SystemMemoryBytes = SystemMemoryBytes,
            Present = Present, MonitorEdid = MonitorEdid,
        };
    }

    /// <summary>
    /// The TMR's size and alignment from <c>LOAD_TOC</c>'s answer (<c>psp_tmr_init()</c>): 1 MiB-aligned
    /// (<c>PSP_TMR_ALIGNMENT</c>), and naturally aligned when the size is a power of two, as the hardware prefers.
    /// </summary>
    public static class TmrPlacement
    {
        /// <summary>A sanity bound on the answer, 16 times amdgpu's 4 MiB default (<c>PSP_TMR_SIZE</c>): more is not a TMR for six images.</summary>
        public const ulong MaxBytes = 64UL << 20;

        public const ulong DefaultBytes = 4UL << 20;

        /// <exception cref="BringUpStoppedException">An answer of 0, not whole 4 KiB pages (<c>buf_size</c>'s rule), or past <see cref="MaxBytes"/>.</exception>
        public static (ulong Bytes, ulong Alignment) For(uint answered)
        {
            if (answered == 0 || answered % 4096 != 0 || answered > MaxBytes)
                throw new BringUpStoppedException($"psp: LOAD_TOC answered a TMR of 0x{answered:x} bytes, not 4 KiB pages up to {MaxBytes >> 20} MiB");
            ulong bytes = (answered + PspDriver.PSP_TMR_ALIGNMENT - 1) & ~((ulong)PspDriver.PSP_TMR_ALIGNMENT - 1);
            return (bytes, BitOperations.IsPow2(bytes) ? bytes : PspDriver.PSP_TMR_ALIGNMENT);
        }
    }

    /// <summary>
    /// GPU-Device-Plan.md R6's part of the driver: the firmware loaded through the PSP, the graphics core powered by the
    /// SMU, and the RLC, CP and SDMA running with no queue (GPU-Device-Bringup.md steps 18-41 less the queues), then
    /// stopped as amdgpu's suspend stops them. Built on R5's <see cref="AmdGpu"/>, whose memory and register log it uses.
    /// </summary>
    /// <remarks>
    /// <para><b>Placement, as amdgpu on an APU</b> (<c>amdgpu_bo_create_kernel()</c> domains, VRAM tried first): the PSP's
    /// ring, fence and command buffer, the TMR and the SMU's driver table in the carve-out, reached through the system
    /// aperture; the TOC's private buffer and the firmware images in system memory through the GART. The ring in the
    /// carve-out keeps the PSP's own traffic off the GART.</para>
    /// <para><b>Only from the firmware's state.</b> A start that is handed an earlier instance's state
    /// (<see cref="GpuHandOff"/>) or finds <c>C2PMSG_71</c> non-zero (which <c>DESTROY_RINGS</c> leaves set, and a platform
    /// reset clears, on the 780M) is refused: on the device neither way back worked (GPU-Device-Plan.md §10, "R6 on the
    /// device"). A mode-2 reset after the stop's <c>DESTROY_TMR</c> was never answered, since the PMFW's reset has the PSP
    /// reload the IMU and RLC from the TMR, which amdgpu keeps registered for it (<c>amdgpu_device_ip_suspend_phase2()</c>);
    /// and the whole sequence again without a reset, as amdgpu initialises an APU (<c>soc21_need_reset_on_init()</c>), lost
    /// the PMFW at its first message after <c>AUTOLOAD_RLC</c>, where amdgpu's unload would have sent
    /// <c>PrepareMp1ForUnload</c>. A start after an instance that unloaded (<see cref="GpuHandOff.Unloaded"/>) runs the
    /// whole sequence again with no reset, which works on the 780M, in the same boot and after a reload (Tech-Debt S114).</para>
    /// <para><b>Stopping</b>, in <c>amdgpu_device_ip_suspend()</c>'s order: SDMA halted, the CP halted, nothing to the SMU,
    /// then the PSP's <c>DESTROY_TMR</c> and <c>DESTROY_RINGS</c>; R5's stop then puts every register back, the GC hub's
    /// among them. By default (<see cref="EngineStopMode.Unload"/>) the PMFW is first told <c>PrepareMp1ForUnload</c>, as
    /// amdgpu's unload does from <c>smu_hw_fini()</c> (<c>smu_v13_0_4_system_features_control()</c>); on the 780M the
    /// firmware's display kept scanning through it (Bringup §8's concern). A step that fails is logged, the others still run, and the state
    /// handed on is <see cref="GpuHandOff.Unclean"/>.</para>
    /// </remarks>
    public sealed class AmdEngines
    {
        /// <summary>The PSP's buffers: <c>psp_ring_init()</c>'s 4 KiB ring, the fence and command buffers.</summary>
        private const ulong PspPage = 4096;

        private readonly AmdGpu _gpu;
        private readonly AmdGpuOptions _options;
        private readonly RegisterLog _log;
        private readonly BringUpTimeouts _timeouts;
        private readonly Lock _metricsLock = new Lock();
        private PspV13_0_4 _psp;
        private SmuV13_0_4 _smu;
        private GfxV11_0 _gfx;
        private SdmaV6_0 _sdma;
        private GpuMemory _ring, _fence, _command, _private, _images, _tmr, _driverTable, _clearState;
        private Registers.GcRegisters _gc;
        private bool _changed, _ringCreated, _tmrRegistered, _cpStarted, _sdmaStarted, _stopped;
        private SmuMetrics? _metrics;
        private long _metricsAt;

        internal AmdEngines(AmdGpu gpu, AmdGpuOptions options)
        {
            _gpu = gpu;
            _options = options;
            _log = gpu.Exchanges;
            _timeouts = options.Timeouts;
        }

        public GfxhubV3_0 GfxHub { get; private set; }

        /// <summary><c>GB_ADDR_CONFIG</c> as the graphics core reported it: what images are laid out by (<see cref="Gfx11Surfaces"/>).</summary>
        public uint AddressConfig { get; private set; }

        /// <summary>R7's kernel queues, when started with <see cref="AmdGpuOptions.Queues"/>; else null.</summary>
        public AmdQueues Queues { get; private set; }

        /// <summary>True once <see cref="ResetInPlace"/> reset the graphics core and started it again.</summary>
        public bool Reinitialised { get; private set; }

        /// <summary>How long <see cref="ResetInPlace"/> waits after the PMFW answered the mode-2 reset before touching the core: a quarter of the engines' poll, 500 ms with amdgpu's timeouts.</summary>
        private TimeSpan ModeTwoSettle => _timeouts.EnginePoll / 4;

        /// <summary>In-place mode-2 resets that brought the engines back (<see cref="ResetInPlace"/>).</summary>
        public int ModeTwoResets { get; private set; }

        public bool Running { get; private set; }

        /// <summary>Every <c>LOAD_IP_FW</c> sent, in order: the PSP's type and the bytes.</summary>
        public IReadOnlyList<(PspFirmwareType Type, int Bytes)> Loaded => _loaded;

        public ulong TmrOffset => _tmr == null ? 0 : _tmr.GpuAddress - _gpu.CarveOut.GpuBase;
        public ulong TmrBytes => _tmr?.Length ?? 0;

        private readonly List<(PspFirmwareType Type, int Bytes)> _loaded = [];

        /// <summary>Why the engines cannot run on these IP versions, or null (GPU-Device-Bringup.md §1: GC 11.0.1 with MP0 and MP1 13.0.4).</summary>
        public static string Refusal(IpSelection ip)
        {
            static bool Is(IpBlock block, int major, int minor, int revision) => block != null && (block.Version.Major, block.Version.Minor, block.Version.Revision) == (major, minor, revision);
            IpBlock gc = ip.Table.Find(HardwareId.Gc), mp0 = ip.Table.Find(HardwareId.Mp0), mp1 = ip.Table.Find(HardwareId.Mp1), sdma = ip.Table.Find(HardwareId.Sdma0);
            if (!(Is(gc, 11, 0, 1) || Is(gc, 11, 0, 4)) || ip.Registers.Gc == null)
                return $"GC {gc?.Version.ToString() ?? "absent"}: only gfx_v11_0.c's GC 11.0.1 and 11.0.4 are ported";
            if (!Is(mp0, 13, 0, 4) || ip.Registers.Mp0 == null)
                return $"MP0 {mp0?.Version.ToString() ?? "absent"}: only psp_v13_0_4.c is ported (13.0.11's psp_v13_0.c carries flash and USB-C functions that are never ported)";
            if (!Is(mp1, 13, 0, 4) || ip.Registers.Mp1 == null)
                return $"MP1 {mp1?.Version.ToString() ?? "absent"}: only smu_v13_0_4_ppt.c's MP1 13.0.4 mailbox is ported";
            if (sdma == null || sdma.Version.Major != 6 || sdma.Version.Minor != 0)
                return $"SDMA0 {sdma?.Version.ToString() ?? "absent"}: only sdma_v6_0.c is ported";
            return null;
        }

        internal void BringUp()
        {
            IpSelection ip = _gpu.Ip;
            _log.Line("amdgpu: engines (GPU-Device-Plan R6; GPU-Device-Bringup steps 18-41 without the queues)");
            if (Refusal(ip) is { } refusal)
                throw new BringUpStoppedException(refusal);
            GpuFirmware firmware = _options.Firmware ?? throw new BringUpStoppedException("no firmware: the engines need /system/amdgpu-firmware.tar (device images)");
            AmdRegisters regs = ip.Registers;
            _psp = new PspV13_0_4(regs.Mp0, _log, _timeouts);
            _smu = new SmuV13_0_4(regs.Mp1, _log, _timeouts);
            _gfx = new GfxV11_0(regs.Gc, _log, _timeouts);
            _gc = regs.Gc;
            int sdmaInstances = ip.Table.Find(HardwareId.Sdma1) != null ? 2 : 1;
            _sdma = new SdmaV6_0(regs.Gc, _log, sdmaInstances);

            _log.Line("amdgpu: the PSP and SMU as found (psp_v13_0_4_is_sos_alive, GPU-Device-Plan §4.3)");
            if (!_psp.SecureOsAlive)
                throw new BringUpStoppedException("psp: C2PMSG_81 is 0: no secure OS, which amdgpu would load and os.net never does");
            bool ringFound = _psp.RingRegistered;
            if (_options.Previous == GpuHandOff.Unloaded)
                _log.Line($"  handed {_options.Previous}, {(ringFound ? "a ring once registered" : "no ring")}: the earlier instance stopped as amdgpu's unload does; " +
                          "the whole sequence again, as amdgpu's next load (Tech-Debt S114)");
            else if (_options.Previous != GpuHandOff.FirmwareState || ringFound)
                throw new BringUpStoppedException($"handed {_options.Previous}, {(ringFound ? "a ring registered" : "no ring")}: an earlier instance ran the engines " +
                                                  "since the platform's last reset, and only a platform reset (a reboot) gives a start the firmware's state " +
                                                  "(GPU-Device-Plan §4.3, Tech-Debt S114; a stop that unloads, the default, avoids it)");
            else
                _log.Line("  the firmware's state: no ring, nothing handed on");

            LoadFirmware(firmware);
            PowerUp();
            StartGraphics(ip);
            Verify();
            if (_options.Queues)
                StartQueues();
            Running = true;
            _log.Line($"amdgpu: engines running: {_loaded.Count} images through the PSP, TMR {TmrBytes >> 20} MiB at carve-out 0x{TmrOffset:x}, " +
                      $"{_psp.Commands} PSP commands, {_smu.Messages} SMU messages");
        }

        /// <summary>Bringup steps 18-25: buffers, the ring, <c>LOAD_TOC</c>, the TMR, every image, <c>AUTOLOAD_RLC</c>.</summary>
        private void LoadFirmware(GpuFirmware firmware)
        {
            CarveOut carveOut = _gpu.CarveOut;
            _log.Line("amdgpu: the PSP's buffers (psp_ring_init, psp_sw_init): ring, fence and command buffer in the carve-out, the private buffer in system memory");
            _ring = carveOut.Allocate(PspPage, PspPage, "the PSP's ring");
            _fence = carveOut.Allocate(PspDriver.PSP_FENCE_BUFFER_SIZE, PspPage, "the PSP's fence");
            _command = carveOut.Allocate(PspDriver.PSP_CMD_BUFFER_SIZE, PspPage, "the PSP's command buffer");
            _private = _gpu.SystemMemory.Allocate(PspDriver.PSP_1_MEG, "the PSP's private buffer", PspDriver.PSP_1_MEG);
            _log.Line($"  ring at GPU 0x{_ring.GpuAddress:x}, fence 0x{_fence.GpuAddress:x}, command 0x{_command.GpuAddress:x}, private 0x{_private.GpuAddress:x}");
            _changed = true;
            _ringCreated = true;
            _psp.CreateRing(new PspBuffers(_ring, _fence, _command, _private));

            uint answered = _psp.LoadToc(firmware.Toc.Payload.Span);
            (ulong bytes, ulong alignment) = TmrPlacement.For(answered);
            try
            {
                _tmr = carveOut.Allocate(bytes, alignment, "the PSP's TMR");
            }
            catch (OutOfMemoryException) when (alignment > PspDriver.PSP_TMR_ALIGNMENT)
            {
                _tmr = carveOut.Allocate(bytes, PspDriver.PSP_TMR_ALIGNMENT, "the PSP's TMR");
            }
            _log.Line($"amdgpu: the TMR (psp_tmr_init): {bytes >> 10} KiB at carve-out 0x{TmrOffset:x} (GPU 0x{_tmr.GpuAddress:x}, physical 0x{_tmr.Physical:x}); " +
                      "never touched by the CPU once registered");
            _tmrRegistered = true;
            _psp.SetupTmr(_tmr);

            IReadOnlyList<(FirmwareImage Image, FirmwareRegion Region)> order = firmware.LoadOrder;
            if (order.Count == 0 || order[^1].Region.Id != UcodeId.RlcG)
                throw new BringUpStoppedException("the load order does not end with RLC G, after which AUTOLOAD_RLC follows");
            ulong total = 0;
            foreach ((FirmwareImage _, FirmwareRegion region) in order)
                total += AlignPage((ulong)region.Length);
            _images = _gpu.SystemMemory.Allocate(total, "the firmware images");
            _log.Line($"amdgpu: {order.Count} images, {total >> 10} KiB, in system memory at GPU 0x{_images.GpuAddress:x} (amdgpu_ucode_init_bo), " +
                      "loaded in psp_load_non_psp_fw()'s order");
            ulong offset = 0;
            foreach ((FirmwareImage image, FirmwareRegion region) in order)
            {
                image.Of(region).Span.CopyTo(_images.Span(offset, region.Length));
                Interlocked.MemoryBarrier();
                _psp.LoadIpFirmware(region.Type, _images.GpuAddress + offset, (uint)region.Length);
                _loaded.Add((region.Type, region.Length));
                offset += AlignPage((ulong)region.Length);
            }
            _psp.AutoloadRlc();
        }

        /// <summary>Bringup steps 28-31: the PMFW's flags and versions, <c>EnableGfxImu</c>, the driver table's address.</summary>
        private void PowerUp()
        {
            _smu.CheckFirmware();
            _smu.ReadVersions();
            _smu.EnableGfxImu();
            _driverTable = _gpu.CarveOut.Allocate(PspPage, PspPage, "the SMU's driver table");
            _smu.SetDriverTable(_driverTable);
        }

        /// <summary>Bringup steps 33-38 and 41's first part, in <c>gfx_v11_0_hw_init()</c>'s and <c>sdma_v6_0_start()</c>'s order.</summary>
        private void StartGraphics(IpSelection ip, bool afterReset = false)
        {
            _gfx.AwaitAutoload();
            if (Reinitialised || afterReset)
            {
                _log.Line("amdgpu: GFXOFF held off before the core is touched again (GPU-Device-Bringup §3: an earlier instance may have allowed it)");
                _smu.DisallowGfxOff();
            }
            AddressConfig = _gfx.ReadAddressConfig();
            GfxHub = new GfxhubV3_0(ip.Registers.Gc, _log, _timeouts);
            GfxHub.EnableGart(_gpu.FrameBuffer, _gpu.SystemMemory.Gart, _gpu.ScratchPhysical, _gpu.DummyPhysical);
            _gfx.ApplyGoldenSettings(ip.Table.Find(HardwareId.Gc).Version);
            _gfx.InitConstants();
            StartClearState();
            _gfx.EnableSaveRestoreMachine();
            _cpStarted = true;
            _gfx.StartMicroEngines();
            _sdmaStarted = true;
            _sdma.Start();
        }

        /// <summary>
        /// <c>gfx_v11_0_rlc_resume()</c>'s clear-state buffer under PSP loading (<c>gfx_v11_0_init_csb()</c>), before the
        /// save/restore machine: amdgpu's <c>clear_state_obj</c>, here in system memory, filled by
        /// <c>gfx_v11_0_get_csb_buffer()</c>.
        /// </summary>
        private void StartClearState()
        {
            int dwords = ClearStateBuffer.Dwords;
            _clearState ??= _gpu.SystemMemory.Allocate((ulong)dwords * 4, "the RLC's clear-state buffer");
            ClearStateBuffer.Write(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(_clearState.Span(0, dwords * 4)), _gc.PA_SC_TILE_STEERING_OVERRIDE);
            _gfx.InitClearStateBuffer(_clearState.GpuAddress, (uint)dwords * 4);
        }

        /// <summary>
        /// R7's and R10's queues, in <c>gfx_v11_0_cp_resume()</c>'s and <c>sdma_v6_0_start()</c>'s order: the CP's doorbell
        /// ranges, SDMA's context-empty interrupt, then SDMA0's ring, the compute queue and the graphics ring (the legacy
        /// ring after the compute queues, as <c>gfx_v11_0_cp_resume()</c> resumes it), each ring-tested.
        /// </summary>
        private void StartQueues(bool afterReset = false)
        {
            IDoorbells doorbells = _gpu.Doorbells ?? throw new BringUpStoppedException("the nucleus refused to map the doorbell BAR (BAR 2)");
            _gfx.SetDoorbellRanges();
            _sdma.EnableContextEmptyInterrupt();
            SdmaRing sdma = SdmaRing.Create(_gpu.SystemMemory, _sdma, 0, doorbells, _log);
            ComputeQueue compute;
            try
            {
                compute = ComputeQueue.Create(_gpu.SystemMemory, _gfx, ComputeQueue.DefaultSlot, doorbells, _log);
            }
            catch
            {
                sdma.Dispose();
                throw;
            }
            GraphicsQueue graphics;
            try
            {
                graphics = GraphicsQueue.Create(_gpu.SystemMemory, _gfx, doorbells, _log, _gc.PA_SC_TILE_STEERING_OVERRIDE);
            }
            catch
            {
                sdma.Dispose();
                compute.Dispose();
                throw;
            }
            Queues = new AmdQueues(_log, _gpu.Nbio, _gpu.Incidents, sdma, compute, graphics);
            Queues.Start(_gpu.Interrupts, afterReset);
        }

        /// <summary>The success test: RLC booted, CP unhalted and idle, every SDMA engine unhalted and idle.</summary>
        private void Verify()
        {
            GfxState state = _gfx.ReadState();
            _log.Line($"amdgpu: the engines' status: {state}");
            if (!state.RlcBooted || !state.MicroEnginesRunning || !state.Idle)
                throw new BringUpStoppedException($"gfx: not running and idle: {state}");
            for (int i = 0; i < _sdma.Instances; i++)
            {
                (bool halted, bool idle, uint status) = _sdma.State(i);
                _log.Line($"  SDMA{i}: {(halted ? "halted" : "running")}, SDMA{i}_STATUS_REG 0x{status:x8} ({(idle ? "idle" : "busy")})");
                if (halted || !idle)
                    throw new BringUpStoppedException($"sdma: engine {i} is {(halted ? "halted" : "busy")} (SDMA{i}_STATUS_REG 0x{status:x8})");
            }
            if (_smu.ReadTemperatures(_driverTable, logIt: true) is { } t)
                _log.Line($"amdgpu: temperatures: graphics {t.Graphics:F2} °C, SoC {t.Soc:F2} °C");
        }

        /// <summary>
        /// The graphics core reset in place, as amdgpu's recovery resets an APU with an IMU (<c>amdgpu_device_gpu_recover()</c>
        /// with mode 2): the queues dequeued and SDMA and the CP halted; the PSP left alone, its ring and TMR kept
        /// (<c>amdgpu_device_ip_suspend_phase2()</c> skips its suspend, <c>amdgpu_device_fw_loading()</c> its reload), so the
        /// PMFW has the PSP reload the IMU and RLC from the TMR; nothing else to the SMU (<c>smu_disable_dpms()</c> returns
        /// early for MP1 13.0.4 in a reset); <c>GfxDeviceDriverReset</c>; then the graphics core, SDMA and the queues
        /// started again without <c>EnableGfxImu</c> (<c>smu_set_gfx_imu_enable()</c> skips it in a reset).
        /// </summary>
        /// <exception cref="BringUpStoppedException">A step did not answer; the engines are then stopped as far as they stop.</exception>
        internal void ResetInPlace()
        {
            if (!Running || !_tmrRegistered)
                throw new BringUpStoppedException("a mode-2 reset needs running engines and the TMR they were loaded into");
            _log.Line("amdgpu: mode-2 reset in place (amdgpu_device_gpu_recover: the PSP's ring and TMR kept)");
            Running = false;
            try
            {
                if (Queues != null && !Queues.Stop(_timeouts.Handshake))
                    _log.Line("amdgpu: the compute queue stayed on its slot: the reset takes it");
                // A hung engine does not go idle; amdgpu logs that and resets anyway (gfx_v11_0_cp_gfx_enable()).
                foreach ((string what, Action halt) in (ReadOnlySpan<(string, Action)>)[("SDMA", _sdma.Halt), ("the CP", _gfx.HaltMicroEngines)])
                {
                    try
                    {
                        halt();
                    }
                    catch (BringUpStoppedException e)
                    {
                        _log.Line($"amdgpu: {what} did not halt ({e.Message}); the reset takes it");
                    }
                }
                (string, uint)[] outside = _gpu.OutsideTheCore();
                _smu.ResetMode2();
                // Not amdgpu's: its resume runs other blocks first. On the 780M every queue the reset found was dead after
                // a start right behind the PMFW's answer (Tech-Debt S119), so the core is given time to come back.
                _log.Line($"amdgpu: {ModeTwoSettle.TotalMilliseconds:F0} ms for the graphics core after the PMFW's answer");
                Thread.Sleep(ModeTwoSettle);
                _gpu.ResumeOutsideTheCore(outside);
                Queues?.Dispose();
                Queues = null;
                StartGraphics(_gpu.Ip, afterReset: true);
                Verify();
                if (_options.Queues)
                    StartQueues(afterReset: true);
                Running = true;
                Reinitialised = true;
                ModeTwoResets++;
            }
            catch (BringUpStoppedException)
            {
                Stop();
                throw;
            }
        }

        /// <summary>
        /// Stops what was started, in amdgpu's suspend order (see the remarks), and says what it leaves: R5's stop then
        /// puts the registers back. Each step's failure is logged and the next still runs; memory an engine that did not
        /// halt might still write is kept, never freed.
        /// </summary>
        internal GpuHandOff Stop(EngineStopMode mode = EngineStopMode.Unload)
        {
            if (_stopped)
                return Left;
            _stopped = true;
            Running = false;
            var failed = new List<string>();
            void Step(string what, Action step)
            {
                try
                {
                    step();
                }
                catch (Exception e) when (e is BringUpStoppedException or InvalidOperationException)
                {
                    _log.Line($"amdgpu: engines: stopping: {what}: {e.Message}");
                    failed.Add(what);
                }
            }
            _log.Line("amdgpu: engines: stopping (amdgpu_device_ip_suspend: SDMA, GFX, SMU, PSP)");
            if (Queues != null)
                Step("the compute queue's dequeue", () =>
                {
                    if (!Queues.Stop(_timeouts.Handshake))
                        throw new BringUpStoppedException("the compute queue stayed on its slot");
                });
            if (_sdmaStarted)
                Step("SDMA's halt", _sdma.Halt);
            if (_cpStarted)
                Step("the CP's halt", _gfx.HaltMicroEngines);
            bool quiet = failed.Count == 0;
            if (_smu?.Unanswered == true)
                failed.Add("a message the SMU never answered");
            bool unloaded = false;
            if (mode == EngineStopMode.Destroy || _smu == null || !_changed)
                _log.Line("amdgpu: engines: no PrepareMp1ForUnload (GPU-Device-Bringup §8); the core stays powered, its RLC running");
            else if (failed.Count > 0)
                _log.Line("amdgpu: engines: no unload: a step before it failed");
            else
            {
                // smu_hw_fini() before psp_hw_fini(), as amdgpu's unload orders them (Tech-Debt S114's try).
                _log.Line($"amdgpu: engines: unloading as amdgpu does{(mode == EngineStopMode.ResetThenUnload ? ", after a mode-2 reset as its hibernation does" : "")}");
                int before = failed.Count;
                if (mode == EngineStopMode.ResetThenUnload && _tmrRegistered)
                    Step("the mode-2 reset before the unload", _smu.ResetMode2);
                if (failed.Count == before)
                    Step("PrepareMp1ForUnload", _smu.PrepareForUnload);
                unloaded = failed.Count == before;
            }
            if (_tmrRegistered && _psp.HasRing)
                Step("DESTROY_TMR", () =>
                {
                    _psp.DestroyTmr();
                    _tmrRegistered = false;
                });
            if (_ringCreated)
                Step("DESTROY_RINGS", _psp.DestroyRings);

            Step("freeing the engines' memory", () =>
            {
                if (quiet)
                {
                    _images?.Dispose();
                    _private?.Dispose();
                    _clearState?.Dispose();
                    Queues?.Dispose();
                }
                else
                    _log.Line("amdgpu: engines: an engine did not halt: its system memory stays mapped and allocated, never reused");
                _ring?.Dispose();
                _fence?.Dispose();
                _command?.Dispose();
                _driverTable?.Dispose();
                if (_tmrRegistered)
                    _log.Line($"amdgpu: engines: the TMR at carve-out 0x{TmrOffset:x} may still be the PSP's: kept out of the allocator");
                else
                    _tmr?.Dispose();
            });
            GfxHub?.Disable();
            Left = !_changed ? GpuHandOff.FirmwareState : failed.Count > 0 ? GpuHandOff.Unclean : unloaded ? GpuHandOff.Unloaded : GpuHandOff.EnginesStopped;
            _log.Line($"amdgpu: engines: stopped, leaving {Left}{(failed.Count > 0 ? " (failed: " + string.Join(", ", failed) + ")" : "")}");
            return Left;
        }

        /// <summary>What <see cref="Stop"/> left, once it ran.</summary>
        public GpuHandOff Left { get; private set; }

        /// <summary>The temperatures, from a metrics table at most 1 s old (amdgpu caches the table the same way).</summary>
        public SmuTemperatures? Temperatures() => Metrics(TimeSpan.FromSeconds(1))?.Temperatures;

        /// <summary>The PMFW's metrics, from a table at most <paramref name="maxAge"/> old; null when the engines are not running or the layout is unknown.</summary>
        public SmuMetrics? Metrics(TimeSpan maxAge)
        {
            lock (_metricsLock)
            {
                if (!Running || _driverTable == null)
                    return null;
                if (_metrics == null || Stopwatch.GetElapsedTime(_metricsAt) > maxAge)
                {
                    try
                    {
                        _metrics = _smu.ReadMetrics(_driverTable);
                        _metricsAt = Stopwatch.GetTimestamp();
                    }
                    catch (BringUpStoppedException e)
                    {
                        _log.Line($"amdgpu: metrics: {e.Message}");
                        return null;
                    }
                }
                return _metrics;
            }
        }

        /// <summary>The engines' state, a line each.</summary>
        public IEnumerable<string> Describe()
        {
            yield return $"engines: {(Running ? "running" : "stopped, left " + Left)}; found {_options.Previous}{(Reinitialised ? $", re-initialised by {ModeTwoResets} mode-2 resets" : "")}";
            if (_psp != null)
                yield return $"psp: {(_psp.HasRing ? "ring at GPU 0x" + _ring.GpuAddress.ToString("x") : "no ring")}, {_psp.Commands} commands; TMR {TmrBytes >> 10} KiB at carve-out 0x{TmrOffset:x}; " +
                             $"{_loaded.Count} images ({string.Join(", ", _loaded.Select(l => l.Type))})";
            if (_smu != null)
            {
                uint v = _smu.FirmwareVersion ?? 0;
                SmuTemperatures? t = Temperatures();
                yield return $"smu: PMFW {v >> 16 & 0xff}.{v >> 8 & 0xff}.{v & 0xff}, interface {_smu.DriverInterfaceVersion}, {_smu.Messages} messages" +
                             (t is { } temperature ? $"; graphics {temperature.Graphics:F1} °C, SoC {temperature.Soc:F1} °C" : "");
            }
            if (Running)
            {
                yield return $"gfx: {_gfx.ReadState()}";
                for (int i = 0; i < _sdma.Instances; i++)
                {
                    (bool halted, bool idle, uint status) = _sdma.State(i);
                    yield return $"sdma{i}: {(halted ? "halted" : "running")}, {(idle ? "idle" : "busy")} (0x{status:x8})";
                }
                if (Queues != null)
                {
                    foreach (string line in Queues.Describe())
                        yield return line;
                }
            }
        }

        private static ulong AlignPage(ulong bytes) => (bytes + PageTableEntry.PageSize - 1) & ~(PageTableEntry.PageSize - 1);
    }
}
