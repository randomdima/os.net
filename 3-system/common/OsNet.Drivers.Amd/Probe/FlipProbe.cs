using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using OsNet.Drivers.Amd.Discovery;
using OsNet.Drivers.Amd.Display;
using OsNet.Drivers.Amd.Registers;
using OsNet.Drivers.Display;
using OsNet.Drivers.Hardware;
using OsNet.Drivers.Pci;

namespace OsNet.Drivers.Amd.Probe
{
    /// <summary>What <see cref="FlipProbe.Run"/> does beyond reading.</summary>
    public enum FlipProbeMode
    {
        /// <summary>Reads, measures the vertical blank, and flips to a second buffer and back in both flip types.</summary>
        Measure,
        /// <summary>Shows the console's framebuffer again if the pipe shows anything else; nothing more.</summary>
        Restore,
        /// <summary>Reads only: what the pipe shows and fetches, and the frame counter with the machine's clock.</summary>
        Status,
    }

    /// <summary>
    /// GPU-Device-Plan.md R4: on an AMD integrated GPU whose firmware lit the display, what of the carve-out is in use,
    /// the vertical blank as the timing generator shows it, and a second buffer in the carve-out shown by writing the
    /// pipe's surface address (<see cref="DcnScanout"/>), then the console's framebuffer shown back.
    /// </summary>
    /// <remarks>
    /// <para>Writes: the pipe's surface address and its flip type (<see cref="DcnScanout"/>), and the GPU's
    /// <c>MM_INDEX</c> pair, put back (<see cref="MmIndexWindow"/>), for the discovery table and for reading the second
    /// buffer as the GPU sees it. No other register, no mode or timing change, no PSP or SMU message.</para>
    /// <para>The console's framebuffer comes back on every way out: the measurement's own end, an exception, and the
    /// host stopping (<paramref name="stopping"/>: a reload or a reboot asked for while a buffer is held). A panic or a
    /// reset that skips the host's stop leaves the pipe as it was: a reset re-runs the firmware, which lights the
    /// display again; a reload of an image with this probe finds it with <c>gpu flip</c>, which refuses to measure and
    /// says so, and <c>gpu flip restore</c> puts the console back.</para>
    /// </remarks>
    public static unsafe class FlipProbe
    {
        /// <summary>The second buffer's distance from the firmware framebuffer's start is rounded up to this.</summary>
        private const ulong BufferAlignment = 2UL << 20;
        private const ulong MiB = 1UL << 20;
        /// <summary>The census's unit: the discovery table's reservation, the smallest the firmware is known to protect (R1).</summary>
        private const ulong ScanGrain = 64UL << 10;
        private static readonly TimeSpan FlipTimeout = TimeSpan.FromMilliseconds(100);
        /// <summary>Colour bars, left to right (SMPTE order, full intensity), as 0xAARRGGBB.</summary>
        private static readonly uint[] Bars = [0xFFFFFFFF, 0xFFFFFF00, 0xFF00FFFF, 0xFF00FF00, 0xFFFF00FF, 0xFFFF0000, 0xFF0000FF, 0xFF000000];

        /// <param name="console">Where the console draws: the surface the pipe must show at the start and the end.</param>
        /// <param name="rounds">Flips to the second buffer and back, per flip type.</param>
        /// <param name="frames">Vertical blanks timed.</param>
        /// <param name="hold">How long the second buffer stays shown after the measurement (for a capture meanwhile); zero for none.</param>
        /// <param name="stopping">Signalled when the host stops: the console's framebuffer is shown again at once.</param>
        public static void Run(PciFunctionInfo gpu, FramebufferPlacement console, FlipProbeMode mode, int rounds, int frames, TimeSpan hold,
                               CancellationToken stopping, TextWriter output)
        {
            using PciFunction pci = PciFunction.Open(gpu.Address);
            if (pci == null)
            {
                output.WriteLine("gpu flip: the function is held by a driver; nothing done");
                return;
            }
            var session = new Session(pci, console, output);
            if (!session.Open())
                return;
            switch (mode)
            {
                case FlipProbeMode.Restore:
                    session.Restore();
                    break;
                case FlipProbeMode.Status:
                    session.Status();
                    break;
                default:
                    session.Measure(rounds, frames, hold, stopping);
                    break;
            }
        }

        private sealed class Session(PciFunction pci, FramebufferPlacement console, TextWriter output)
        {
            private MmioRegion _mmio;
            private MmIndexWindow _window;
            private DcnRegisters _dcn;
            private DcnScanout _scanout;
            private ulong _fbBase, _fbOffset, _carveOutBytes;
            /// <summary>The console's framebuffer as the GPU addresses it.</summary>
            private ulong _consoleSurface;
            /// <summary>Held around every flip and by <see cref="StopFlipping"/>, so no flip follows the host's stop.</summary>
            private readonly Lock _gate = new Lock();
            private bool _stopped;

            /// <summary>The host is stopping (a reload or a reboot): the console's framebuffer now, and no flip after it.</summary>
            private void StopFlipping()
            {
                lock (_gate)
                {
                    _stopped = true;
                    _scanout.ShowFirmwareSurface(FlipTimeout);
                }
            }

            /// <summary>Shows <paramref name="surface"/> unless the host has begun to stop.</summary>
            private bool Show(ulong surface, bool immediate)
            {
                lock (_gate)
                {
                    if (_stopped)
                        return false;
                    _scanout.Show(surface, immediate);
                    return true;
                }
            }

            public bool Open()
            {
                if (pci.Bar(5) is not { } bar || bar.Size > uint.MaxValue || (_mmio = pci.MapBar(5, 0, (uint)bar.Size)) == null)
                {
                    output.WriteLine("gpu flip: no register BAR");
                    return false;
                }
                _window = new MmIndexWindow(_mmio);
                var reader = new RegisterReader(_mmio);
                uint memSize = reader.ReadFixed(FixedRegisters.RCC_CONFIG_MEMSIZE);
                if (memSize is 0 or uint.MaxValue)
                {
                    output.WriteLine("gpu flip: no carve-out size (RCC_CONFIG_MEMSIZE)");
                    return false;
                }
                _carveOutBytes = (ulong)memSize << 20;
                byte[] bytes = _window.Read(_carveOutBytes - IpDiscoveryTable.OffsetFromTop, IpDiscoveryTable.ReservedBytes);
                IpDiscoveryTable table;
                try
                {
                    table = IpDiscoveryTable.Parse(bytes);
                }
                catch (InvalidDataException e)
                {
                    output.WriteLine($"gpu flip: the discovery table: {e.Message}");
                    return false;
                }
                _dcn = AmdRegisters.From(table).Dcn;
                if (_dcn == null)
                {
                    output.WriteLine($"gpu flip: DCN {table.Find(HardwareId.Dmu)?.Version.ToString() ?? "absent"}, not one of {DcnRegisters.Versions}");
                    return false;
                }
                // DCN's own copy of the frame-buffer window: the addresses the display engine resolves (R1: equal to MMHUB's).
                _fbBase = Address24(reader, _dcn.DCN_VM_FB_LOCATION_BASE, DcnRegisters.DCN_VM_FB_LOCATION_BASE__FB_BASE_MASK);
                _fbOffset = Address24(reader, _dcn.DCN_VM_FB_OFFSET, DcnRegisters.DCN_VM_FB_OFFSET__FB_OFFSET_MASK);
                _scanout = DcnScanout.Inherit(_mmio, _dcn, out string why);
                if (_scanout == null)
                {
                    output.WriteLine($"gpu flip: {why}");
                    return false;
                }
                _consoleSurface = ConsoleSurface();
                output.WriteLine($"gpu flip: DCN {_dcn.Version}, frame buffer at GPU 0x{_fbBase:x} = CPU 0x{_fbOffset:x}, {_carveOutBytes >> 20} MiB; " +
                                 $"pipe {_scanout.Pipe} on OTG{_scanout.TimingGenerator} shows GPU 0x{_scanout.RequestedSurface:x}, the console draws at GPU " +
                                 (_consoleSurface == 0 ? "(outside the carve-out)" : $"0x{_consoleSurface:x}"));
                return _consoleSurface != 0;
            }

            /// <summary>The console's framebuffer's GPU address: through BAR 0, which maps the carve-out from offset 0 (R1), or the carve-out's CPU address.</summary>
            private ulong ConsoleSurface()
            {
                if (pci.Bar(0) is { } aperture && console.Physical >= aperture.Address && console.Physical - aperture.Address < aperture.Size)
                    return _fbBase + (console.Physical - aperture.Address);
                if (console.Physical >= _fbOffset && console.Physical - _fbOffset < _carveOutBytes)
                    return _fbBase + (console.Physical - _fbOffset);
                return 0;
            }

            public void Restore()
            {
                ulong shown = _scanout.RequestedSurface;
                if (shown == _consoleSurface && _scanout.ScanningSurface == _consoleSurface)
                {
                    output.WriteLine("gpu flip: the pipe shows the console's framebuffer; nothing to do");
                    return;
                }
                _scanout.Show(_consoleSurface);
                bool took = _scanout.WaitForFlip(FlipTimeout);
                output.WriteLine($"gpu flip: the pipe showed 0x{shown:x}; the console's 0x{_consoleSurface:x} {(took ? "shown again" : "written, NOT TAKEN")}, fetching 0x{_scanout.ScanningSurface:x}");
            }

            /// <summary>
            /// The frame counter beside the machine's clock, read back to back, so two readings far apart, timed on the
            /// development machine as well, give the refresh rate against both clocks.
            /// </summary>
            public void Status()
            {
                ulong requested = _scanout.RequestedSurface, fetched = _scanout.ScanningSurface;
                uint frame = _scanout.FrameCount;
                long ticks = Stopwatch.GetTimestamp();
                output.WriteLine($"status: frame {frame} at {Ms(ticks):F3} ms of the machine's Stopwatch (frequency {Stopwatch.Frequency} Hz); the pipe requests 0x{requested:x}, " +
                                 $"fetches 0x{fetched:x}: {(requested == _consoleSurface && fetched == _consoleSurface ? "the console's framebuffer" : "NOT the console's framebuffer")}");
            }

            public void Measure(int rounds, int frames, TimeSpan hold, CancellationToken stopping)
            {
                if (_scanout.RequestedSurface != _consoleSurface)
                {
                    output.WriteLine($"gpu flip: the pipe does not show the console's framebuffer (0x{_scanout.RequestedSurface:x}, the console 0x{_consoleSurface:x}): " +
                                     "a flip was left behind; gpu flip restore shows it again. Nothing measured");
                    return;
                }
                State("firmware");
                Census(out ulong freeStart, out ulong freeEnd);
                VerticalBlank(frames);

                ulong offset = AlignUp(_scanout.SurfaceBytes, BufferAlignment);
                if (offset + _scanout.SurfaceBytes > freeEnd || offset < freeStart)
                {
                    output.WriteLine($"gpu flip: the second buffer at carve-out offset 0x{offset:x} is not in the free range [0x{freeStart:x}, 0x{freeEnd:x}); no flip");
                    return;
                }
                DeviceMemory buffer = pci.MapReservedMemory(_fbOffset + offset, _scanout.SurfaceBytes, MemoryCaching.WriteCombining);
                if (buffer == null)
                {
                    output.WriteLine("gpu flip: the nucleus refused the second buffer's mapping; no flip");
                    return;
                }
                ulong second = _fbBase + offset;
                if (!Fill(buffer, offset))
                    return;

                uint underflowBefore = Read(_dcn.HUBP_DCHUBP_CNTL(_scanout.Pipe));
                using CancellationTokenRegistration onStop = stopping.Register(StopFlipping);
                try
                {
                    foreach (bool immediate in _scanout.FirmwareFlipImmediate ? new[] { true, false } : new[] { false, true })
                        Flips(second, immediate, rounds);
                    if (hold > TimeSpan.Zero)
                        Hold(second, hold, stopping);
                }
                finally
                {
                    bool back = _scanout.ShowFirmwareSurface(FlipTimeout);
                    output.WriteLine($"restore: the console's framebuffer {(back ? "shown again" : "written, NOT TAKEN within 100 ms")}");
                }
                State("after");
                uint underflowAfter = Read(_dcn.HUBP_DCHUBP_CNTL(_scanout.Pipe));
                output.WriteLine($"  DCHUBP_CNTL 0x{underflowBefore:x8} before the flips, 0x{underflowAfter:x8} after: underflow status " +
                                 $"{Get(underflowBefore, DcnRegisters.HUBP_DCHUBP_CNTL__HUBP_UNDERFLOW_STATUS_MASK, DcnRegisters.HUBP_DCHUBP_CNTL__HUBP_UNDERFLOW_STATUS__SHIFT)} -> " +
                                 $"{Get(underflowAfter, DcnRegisters.HUBP_DCHUBP_CNTL__HUBP_UNDERFLOW_STATUS_MASK, DcnRegisters.HUBP_DCHUBP_CNTL__HUBP_UNDERFLOW_STATUS__SHIFT)}, timeout status " +
                                 $"{Get(underflowBefore, DcnRegisters.HUBP_DCHUBP_CNTL__HUBP_TIMEOUT_STATUS_MASK, DcnRegisters.HUBP_DCHUBP_CNTL__HUBP_TIMEOUT_STATUS__SHIFT)} -> " +
                                 $"{Get(underflowAfter, DcnRegisters.HUBP_DCHUBP_CNTL__HUBP_TIMEOUT_STATUS_MASK, DcnRegisters.HUBP_DCHUBP_CNTL__HUBP_TIMEOUT_STATUS__SHIFT)}");
            }

            /// <summary>The pipe's and its timing generator's registers that a flip and the vertical blank depend on.</summary>
            private void State(string when)
            {
                int p = _scanout.Pipe, o = _scanout.TimingGenerator;
                uint flip = Read(_dcn.HUBPREQ_DCSURF_FLIP_CONTROL(p)), flip2 = Read(_dcn.HUBPREQ_DCSURF_FLIP_CONTROL2(p));
                output.WriteLine($"state ({when}): pipe {p} requests 0x{_scanout.RequestedSurface:x}, fetches 0x{_scanout.ScanningSurface:x} (EARLIEST_INUSE), " +
                                 $"{_scanout.Width}x{_scanout.Height} pitch {_scanout.PitchPixels} format {_scanout.PixelFormat}, VMID {Get(Read(_dcn.HUBPREQ_VMID_SETTINGS_0(p)), DcnRegisters.HUBPREQ_VMID_SETTINGS_0__VMID_MASK, DcnRegisters.HUBPREQ_VMID_SETTINGS_0__VMID__SHIFT)}, " +
                                 $"SURFACE_CONTROL 0x{Read(_dcn.HUBPREQ_DCSURF_SURFACE_CONTROL(p)):x8}");
                output.WriteLine($"  FLIP_CONTROL 0x{flip:x8}: type {(Get(flip, DcnRegisters.HUBPREQ_DCSURF_FLIP_CONTROL__SURFACE_FLIP_TYPE_MASK, DcnRegisters.HUBPREQ_DCSURF_FLIP_CONTROL__SURFACE_FLIP_TYPE__SHIFT) != 0 ? "immediate" : "at vertical update")}, " +
                                 $"update lock {Get(flip, DcnRegisters.HUBPREQ_DCSURF_FLIP_CONTROL__SURFACE_UPDATE_LOCK_MASK, DcnRegisters.HUBPREQ_DCSURF_FLIP_CONTROL__SURFACE_UPDATE_LOCK__SHIFT)}, " +
                                 $"VUPDATE skip {Get(flip, DcnRegisters.HUBPREQ_DCSURF_FLIP_CONTROL__SURFACE_FLIP_VUPDATE_SKIP_NUM_MASK, DcnRegisters.HUBPREQ_DCSURF_FLIP_CONTROL__SURFACE_FLIP_VUPDATE_SKIP_NUM__SHIFT)}, " +
                                 $"pending {Get(flip, DcnRegisters.HUBPREQ_DCSURF_FLIP_CONTROL__SURFACE_FLIP_PENDING_MASK, DcnRegisters.HUBPREQ_DCSURF_FLIP_CONTROL__SURFACE_FLIP_PENDING__SHIFT)}, " +
                                 $"master lock status {Get(flip, DcnRegisters.HUBPREQ_DCSURF_FLIP_CONTROL__HUBPREQ_MASTER_UPDATE_LOCK_STATUS_MASK, DcnRegisters.HUBPREQ_DCSURF_FLIP_CONTROL__HUBPREQ_MASTER_UPDATE_LOCK_STATUS__SHIFT)}, " +
                                 $"stereo {Get(flip, DcnRegisters.HUBPREQ_DCSURF_FLIP_CONTROL__SURFACE_FLIP_IN_STEREOSYNC_MASK, DcnRegisters.HUBPREQ_DCSURF_FLIP_CONTROL__SURFACE_FLIP_IN_STEREOSYNC__SHIFT)}, " +
                                 $"pending delay {Get(flip, DcnRegisters.HUBPREQ_DCSURF_FLIP_CONTROL__SURFACE_FLIP_PENDING_DELAY_MASK, DcnRegisters.HUBPREQ_DCSURF_FLIP_CONTROL__SURFACE_FLIP_PENDING_DELAY__SHIFT)}; " +
                                 $"FLIP_CONTROL2 0x{flip2:x8} (triple buffer {Get(flip2, DcnRegisters.HUBPREQ_DCSURF_FLIP_CONTROL2__SURFACE_TRIPLE_BUFFER_ENABLE_MASK, DcnRegisters.HUBPREQ_DCSURF_FLIP_CONTROL2__SURFACE_TRIPLE_BUFFER_ENABLE__SHIFT)}, " +
                                 $"GSL {Get(flip2, DcnRegisters.HUBPREQ_DCSURF_FLIP_CONTROL2__SURFACE_GSL_ENABLE_MASK, DcnRegisters.HUBPREQ_DCSURF_FLIP_CONTROL2__SURFACE_GSL_ENABLE__SHIFT)})");
                uint lockValue = Read(_dcn.OTG_OTG_MASTER_UPDATE_LOCK(o)), vstartup = Read(_dcn.OTG_OTG_VSTARTUP_PARAM(o)), vupdate = Read(_dcn.OTG_OTG_VUPDATE_PARAM(o));
                output.WriteLine($"  OTG{o}: {_scanout.VerticalTotal} lines, v blank {_scanout.VerticalBlankStart}..{_scanout.VerticalBlankEnd}; " +
                                 $"MASTER_UPDATE_LOCK 0x{lockValue:x8}, VSTARTUP_START {Get(vstartup, DcnRegisters.OTG_OTG_VSTARTUP_PARAM__VSTARTUP_START_MASK, DcnRegisters.OTG_OTG_VSTARTUP_PARAM__VSTARTUP_START__SHIFT)}, " +
                                 $"VUPDATE offset {Get(vupdate, DcnRegisters.OTG_OTG_VUPDATE_PARAM__VUPDATE_OFFSET_MASK, DcnRegisters.OTG_OTG_VUPDATE_PARAM__VUPDATE_OFFSET__SHIFT)} " +
                                 $"width {Get(vupdate, DcnRegisters.OTG_OTG_VUPDATE_PARAM__VUPDATE_WIDTH_MASK, DcnRegisters.OTG_OTG_VUPDATE_PARAM__VUPDATE_WIDTH__SHIFT)}, " +
                                 $"VUPDATE_KEEPOUT 0x{Read(_dcn.OTG_OTG_VUPDATE_KEEPOUT(o)):x8}, GLOBAL_CONTROL0 0x{Read(_dcn.OTG_OTG_GLOBAL_CONTROL0(o)):x8}");
                Register[] controls = [_dcn.OTG_OTG_VERTICAL_INTERRUPT0_CONTROL(o), _dcn.OTG_OTG_VERTICAL_INTERRUPT1_CONTROL(o), _dcn.OTG_OTG_VERTICAL_INTERRUPT2_CONTROL(o)];
                Register[] positions = [_dcn.OTG_OTG_VERTICAL_INTERRUPT0_POSITION(o), _dcn.OTG_OTG_VERTICAL_INTERRUPT1_POSITION(o), _dcn.OTG_OTG_VERTICAL_INTERRUPT2_POSITION(o)];
                var interrupts = new List<string>();
                for (int i = 0; i < 3; i++)
                    interrupts.Add($"{i}: control 0x{Read(controls[i]):x8} position 0x{Read(positions[i]):x8}");
                output.WriteLine($"  vertical interrupts (enable is control bit 8, the line position bits 0-14): {string.Join("; ", interrupts)}");
            }

            /// <summary>
            /// What in the carve-out something set up uses, by its registers, and what the CPU reads there, 64 KiB at a
            /// time: all zero, all ones (memory the firmware protects reads so, R1), or other data. Data is no proof of
            /// use (memory nobody cleared keeps what it held); the registers decide.
            /// </summary>
            private void Census(out ulong freeStart, out ulong freeEnd)
            {
                ulong top = _carveOutBytes;
                var used = new List<(ulong Start, ulong End, string What)>
                {
                    (_scanout.FirmwareSurface - _fbBase, _scanout.FirmwareSurface - _fbBase + _scanout.SurfaceBytes, $"the firmware framebuffer (pipe {_scanout.Pipe})"),
                    (top - IpDiscoveryTable.OffsetFromTop, top, "the discovery table's reservation (DISCOVERY_TMR_OFFSET)"),
                };
                for (int pipe = 0; pipe < _dcn.HUBP_DCHUBP_CNTL_Count; pipe++)
                {
                    if (pipe == _scanout.Pipe || Get(Read(_dcn.DOMAIN_PG_STATUS(pipe)), DcnRegisters.DOMAIN_PG_STATUS__DOMAIN_PGFSM_PWR_STATUS_MASK, DcnRegisters.DOMAIN_PG_STATUS__DOMAIN_PGFSM_PWR_STATUS__SHIFT) != 0)
                        continue;
                    ulong address = (ulong)Read(_dcn.HUBPREQ_DCSURF_PRIMARY_SURFACE_ADDRESS_HIGH(pipe)) << 32 | Read(_dcn.HUBPREQ_DCSURF_PRIMARY_SURFACE_ADDRESS(pipe));
                    if (address >= _fbBase && address - _fbBase < top)
                        used.Add((address - _fbBase, address - _fbBase + 4096, $"pipe {pipe}'s surface (its first page; the pipe is blanked)"));
                }
                uint dmcub = Read(_dcn.DMCUB_CNTL);
                bool dmcubOn = Get(dmcub, DcnRegisters.DMCUB_CNTL__DMCUB_ENABLE_MASK, DcnRegisters.DMCUB_CNTL__DMCUB_ENABLE__SHIFT) != 0;
                output.WriteLine($"census: DMCUB_CNTL 0x{dmcub:x8} (the display microcontroller {(dmcubOn ? "enabled" : "not enabled")})");
                for (int w = 0; w < _dcn.DMCUB_REGION3_CW_OFFSET_Count; w++)
                {
                    uint topRegister = Read(_dcn.DMCUB_REGION3_CW_TOP_ADDRESS(w)), baseRegister = Read(_dcn.DMCUB_REGION3_CW_BASE_ADDRESS(w));
                    ulong address = (ulong)Read(_dcn.DMCUB_REGION3_CW_OFFSET_HIGH(w)) << 32 | Read(_dcn.DMCUB_REGION3_CW_OFFSET(w));
                    // Every window's TOP_ADDRESS has CW0's layout: the enable in bit 31, the top in bits 0-28.
                    bool enabled = Get(topRegister, DcnRegisters.DMCUB_REGION3_CW0_TOP_ADDRESS__DMCUB_REGION3_CW0_ENABLE_MASK, DcnRegisters.DMCUB_REGION3_CW0_TOP_ADDRESS__DMCUB_REGION3_CW0_ENABLE__SHIFT) != 0;
                    uint windowTop = Get(topRegister, DcnRegisters.DMCUB_REGION3_CW0_TOP_ADDRESS__DMCUB_REGION3_CW0_TOP_ADDRESS_MASK, DcnRegisters.DMCUB_REGION3_CW0_TOP_ADDRESS__DMCUB_REGION3_CW0_TOP_ADDRESS__SHIFT);
                    if (!enabled && address == 0)
                        continue;
                    ulong bytes = windowTop >= baseRegister ? (ulong)(windowTop - baseRegister) + 1 : 0;
                    string where = Place(address, enabled ? bytes : 0, $"DMCUB window CW{w}", used);
                    output.WriteLine($"  DMCUB CW{w}: {(enabled ? "enabled" : "off")}, DMCUB 0x{baseRegister:x}..0x{windowTop:x} ({bytes} bytes) at 0x{address:x}: {where}");
                }
                (Register Low, Register High, Register Top, string Name)[] regions =
                [
                    (_dcn.DMCUB_REGION4_OFFSET, _dcn.DMCUB_REGION4_OFFSET_HIGH, _dcn.DMCUB_REGION4_TOP_ADDRESS, "REGION4"),
                    (_dcn.DMCUB_REGION5_OFFSET, _dcn.DMCUB_REGION5_OFFSET_HIGH, _dcn.DMCUB_REGION5_TOP_ADDRESS, "REGION5"),
                    (_dcn.DMCUB_REGION6_OFFSET, _dcn.DMCUB_REGION6_OFFSET_HIGH, _dcn.DMCUB_REGION6_TOP_ADDRESS, "REGION6"),
                ];
                foreach ((Register low, Register high, Register topRegister, string name) in regions)
                {
                    uint topValue = Read(topRegister);
                    ulong address = (ulong)Read(high) << 32 | Read(low);
                    if (address == 0 && topValue == 0)
                        continue;
                    // dmub_dcn31_setup_windows(): TOP holds the size less one, the enable in bit 31.
                    ulong bytes = (ulong)(topValue & 0x1FFFFFFF) + 1;
                    bool enabled = topValue >> 31 != 0;
                    output.WriteLine($"  DMCUB {name}: {(enabled ? "enabled" : "off")}, TOP 0x{topValue:x8} at 0x{address:x}: {Place(address, enabled ? bytes : 0, $"DMCUB {name}", used)}");
                }

                Scan();
                used.Sort((a, b) => a.Start.CompareTo(b.Start));
                foreach ((ulong start, ulong end, string what) in used)
                    output.WriteLine($"  in use: [0x{start:x}, 0x{end:x}) {Size(end - start)}: {what}");
                // The free range: from the end of the framebuffer's region up to the first use above it.
                freeStart = 0;
                freeEnd = top;
                foreach ((ulong start, ulong end, _) in used)
                {
                    if (start <= freeStart)
                        freeStart = Math.Max(freeStart, end);
                    else
                    {
                        freeEnd = start;
                        break;
                    }
                }
                freeStart = AlignUp(freeStart, BufferAlignment);
                output.WriteLine($"  free by the registers: [0x{freeStart:x}, 0x{freeEnd:x}), {Size(freeEnd - freeStart)}");
            }

            /// <summary>An address a DMCUB window holds, as a carve-out range: the GPU's or the CPU's address for it (amdgpu writes both kinds).</summary>
            private string Place(ulong address, ulong bytes, string what, List<(ulong, ulong, string)> used)
            {
                ulong? offset = address >= _fbBase && address - _fbBase < _carveOutBytes ? address - _fbBase
                              : address >= _fbOffset && address - _fbOffset < _carveOutBytes ? address - _fbOffset : null;
                if (offset is not { } o)
                    return "outside the carve-out";
                if (bytes != 0)
                    used.Add((o, o + bytes, what));
                return $"carve-out offset 0x{o:x}";
            }

            private void Scan()
            {
                DeviceMemory all = pci.MapReservedMemory(_fbOffset, _carveOutBytes, MemoryCaching.WriteCombining);
                if (all == null)
                {
                    output.WriteLine("  the carve-out through the CPU: the mapping was refused");
                    return;
                }
                Span<uint> chunk = stackalloc uint[1024];
                var watch = Stopwatch.StartNew();
                string run = null;
                ulong runStart = 0;
                for (ulong at = 0; at < _carveOutBytes; at += ScanGrain)
                {
                    bool zero = true, ones = true;
                    for (ulong page = 0; page < ScanGrain && (zero || ones); page += 4096)
                    {
                        ScanoutRead.CopyStreaming((uint*)all.At(at + page, 4096), chunk);
                        zero &= chunk.IndexOfAnyExcept(0u) < 0;
                        ones &= chunk.IndexOfAnyExcept(uint.MaxValue) < 0;
                    }
                    string kind = zero ? "zero" : ones ? "all-ones" : "data";
                    if (kind != run)
                    {
                        if (run != null)
                            output.WriteLine($"  CPU reads [0x{runStart:x}, 0x{at:x}) {Size(at - runStart)}: {run}");
                        run = kind;
                        runStart = at;
                    }
                }
                output.WriteLine($"  CPU reads [0x{runStart:x}, 0x{_carveOutBytes:x}) {Size(_carveOutBytes - runStart)}: {run}");
                output.WriteLine($"  (the carve-out read 64 KiB at a time, its pages until one has data, in {watch.Elapsed.TotalMilliseconds:F0} ms)");
            }

            /// <summary>
            /// The frame counter and the vertical blank, polled as fast as the registers answer for <paramref name="frames"/>
            /// frames: each counter change's time and line, the blank's start and end, and the lines where
            /// <c>OTG_V_UPDATE</c> (the window in which a flip at the vertical update latches) is seen.
            /// </summary>
            private void VerticalBlank(int frames)
            {
                Register status = _dcn.OTG_OTG_STATUS(_scanout.TimingGenerator);
                var change = new long[frames + 1];
                var changeLine = new int[frames + 1];
                var blankStart = new long[frames + 1];
                var blankEnd = new long[frames + 1];
                int updateFirst = int.MaxValue, updateLast = int.MinValue;
                int riseFirst = int.MaxValue, riseLast = int.MinValue, fallFirst = int.MaxValue, fallLast = int.MinValue;
                int changes = 0, starts = 0, ends = 0;
                long reads = 0;
                uint frame = _scanout.FrameCount;
                bool inBlank = _scanout.InVerticalBlank;
                long deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * (frames / 30 + 2);
                while (changes <= frames && Stopwatch.GetTimestamp() < deadline)
                {
                    uint now = _scanout.FrameCount;
                    uint s = Read(status);
                    long t = Stopwatch.GetTimestamp();
                    int line = _scanout.Line;
                    reads += 3;
                    if (now != frame)
                    {
                        change[changes] = t;
                        changeLine[changes++] = line;
                        frame = now;
                    }
                    bool blank = (s & DcnRegisters.OTG_OTG_STATUS__OTG_V_BLANK_MASK) != 0;
                    if (blank && !inBlank && starts <= frames)
                    {
                        blankStart[starts++] = t;
                        riseFirst = Math.Min(riseFirst, line);
                        riseLast = Math.Max(riseLast, line);
                    }
                    if (!blank && inBlank && ends <= frames)
                    {
                        blankEnd[ends++] = t;
                        fallFirst = Math.Min(fallFirst, line);
                        fallLast = Math.Max(fallLast, line);
                    }
                    if ((s & DcnRegisters.OTG_OTG_STATUS__OTG_V_UPDATE_MASK) != 0)
                    {
                        updateFirst = Math.Min(updateFirst, line);
                        updateLast = Math.Max(updateLast, line);
                    }
                    inBlank = blank;
                }
                if (changes < 2)
                {
                    output.WriteLine($"vblank: the frame counter moved {changes} times; the timing generator is not counting");
                    return;
                }
                double[] intervals = Intervals(change, changes);
                double elapsed = Ms(change[changes - 1] - change[0]);
                output.WriteLine($"vblank: {changes - 1} frames polled over {elapsed:F1} ms ({reads / elapsed / 1000:F2} register reads per µs): " +
                                 $"{(changes - 1) * 1000 / elapsed:F3} frames/s; frame to frame {Stats(intervals)}");
                Array.Sort(changeLine, 0, changes);
                output.WriteLine($"  the counter moves at line {changeLine[0]}..{changeLine[changes - 1]} (median {changeLine[changes / 2]}) of {_scanout.VerticalTotal}; " +
                                 $"OTG_V_BLANK seen rising at lines {riseFirst}..{riseLast}, falling at {fallFirst}..{fallLast} (V_BLANK_START_END says {_scanout.VerticalBlankStart}..{_scanout.VerticalBlankEnd}); " +
                                 $"OTG_V_UPDATE seen at lines {(updateFirst == int.MaxValue ? "none" : $"{updateFirst}..{updateLast}")}");
                int pairs = Math.Min(starts, ends);
                if (pairs >= 2)
                {
                    int shift = blankEnd[0] < blankStart[0] ? 1 : 0;
                    var lengths = new List<double>();
                    for (int i = 0; i + shift < ends && i < starts; i++)
                        lengths.Add(Ms(blankEnd[i + shift] - blankStart[i]));
                    output.WriteLine($"  vertical blank start to start {Stats(Intervals(blankStart, starts))}; blank lasts {Stats([.. lengths])}");
                }
            }

            /// <summary>The second buffer: colour bars over the top three quarters, a grey ramp below; written, read back by the CPU, and sampled as the GPU sees it.</summary>
            private bool Fill(DeviceMemory buffer, ulong offset)
            {
                int width = _scanout.Width, height = _scanout.Height, pitch = _scanout.PitchPixels;
                var watch = Stopwatch.StartNew();
                for (int y = 0; y < height; y++)
                {
                    var row = new Span<uint>(buffer.At((ulong)y * (ulong)pitch * 4, (ulong)pitch * 4), pitch);
                    for (int x = 0; x < pitch; x++)
                        row[x] = Expected(x, y, width, height);
                }
                Interlocked.MemoryBarrier();            // drains the write-combining buffers before the GPU reads
                double written = watch.Elapsed.TotalMilliseconds;
                watch.Restart();
                Span<uint> row2 = new uint[pitch];
                long wrong = 0;
                for (int y = 0; y < height; y++)
                {
                    ScanoutRead.CopyStreaming((uint*)buffer.At((ulong)y * (ulong)pitch * 4, (ulong)pitch * 4), row2);
                    for (int x = 0; x < pitch; x++)
                        wrong += row2[x] == Expected(x, y, width, height) ? 0 : 1;
                }
                double readBack = watch.Elapsed.TotalMilliseconds;
                int gpuWrong = 0, samples = 0;
                Span<uint> one = stackalloc uint[1];
                for (int y = 0; y < height; y += height / 7)
                {
                    for (int x = 0; x < width; x += width / 9, samples++)
                    {
                        _window.Read(offset + ((ulong)y * (ulong)pitch + (ulong)x) * 4, one);
                        gpuWrong += one[0] == Expected(x, y, width, height) ? 0 : 1;
                    }
                }
                output.WriteLine($"buffer: carve-out offset 0x{offset:x} (GPU 0x{_fbBase + offset:x}, CPU 0x{_fbOffset + offset:x}), {Size(_scanout.SurfaceBytes)}: " +
                                 $"written in {written:F1} ms, read back in {readBack:F1} ms with {wrong} pixels wrong; {samples - gpuWrong} of {samples} pixels the same through the GPU (MM_INDEX)");
                if (wrong != 0 || gpuWrong != 0)
                {
                    output.WriteLine("gpu flip: the buffer does not hold what was written; no flip");
                    return false;
                }
                return true;
            }

            private static uint Expected(int x, int y, int width, int height)
            {
                if (x >= width)
                    return 0;
                if (y < height * 3 / 4)
                    return Bars[x * Bars.Length / width];
                uint grey = (uint)(x * 255 / Math.Max(width - 1, 1));
                return 0xFF000000 | grey << 16 | grey << 8 | grey;
            }

            /// <summary>
            /// <paramref name="rounds"/> flips to <paramref name="second"/> and back, each written at another line of the
            /// frame: when its pending bit cleared and when the pipe fetched the new surface, at which line, and in which
            /// frame. A flip at the vertical update that takes outside the blank, or two frames on, is reported.
            /// </summary>
            private void Flips(ulong second, bool immediate, int rounds)
            {
                string type = immediate ? "immediate" : "at vertical update";
                var latencies = new List<double>();
                var pendingLatencies = new List<double>();
                var lines = new List<int>();
                int outsideBlank = 0, laterFrames = 0, failures = 0, notHeld = 0;
                for (int round = 0; round < rounds * 2; round++)
                {
                    ulong target = round % 2 == 0 ? second : _scanout.FirmwareSurface;
                    int at = (int)((long)(round / 2) * _scanout.VerticalTotal / Math.Max(rounds, 1));
                    WaitForLine(at);
                    uint frame0 = _scanout.FrameCount;
                    long t0 = Stopwatch.GetTimestamp();
                    int line0 = _scanout.Line;
                    if (!Show(target, immediate))
                    {
                        output.WriteLine("  the host is stopping: no more flips");
                        break;
                    }
                    long pendingClear = 0, taken = 0;
                    int takenLine = 0;
                    uint takenFrame = 0;
                    long deadline = t0 + Stopwatch.Frequency / 10;
                    while (Stopwatch.GetTimestamp() < deadline)
                    {
                        bool pending = Get(Read(_dcn.HUBPREQ_DCSURF_FLIP_CONTROL(_scanout.Pipe)), DcnRegisters.HUBPREQ_DCSURF_FLIP_CONTROL__SURFACE_FLIP_PENDING_MASK, DcnRegisters.HUBPREQ_DCSURF_FLIP_CONTROL__SURFACE_FLIP_PENDING__SHIFT) != 0;
                        long t = Stopwatch.GetTimestamp();
                        if (!pending && pendingClear == 0)
                            pendingClear = t;
                        if (taken == 0 && _scanout.ScanningSurface == target)
                        {
                            taken = t;
                            takenLine = _scanout.Line;
                            takenFrame = _scanout.FrameCount;
                        }
                        if (pendingClear != 0 && taken != 0)
                            break;
                    }
                    if (taken == 0 || pendingClear == 0)
                    {
                        failures++;
                        output.WriteLine($"  flip {round} ({type}) to 0x{target:x} written at line {line0}: {(taken == 0 ? "the pipe never fetched it" : "the pending bit never cleared")} within 100 ms");
                        continue;
                    }
                    latencies.Add(Ms(taken - t0));
                    pendingLatencies.Add(Ms(pendingClear - t0));
                    lines.Add(takenLine);
                    bool inBlank = InBlank(takenLine);
                    outsideBlank += inBlank ? 0 : 1;
                    uint framesOn = (takenFrame - frame0) & DcnRegisters.OTG_OTG_STATUS_FRAME_COUNT__OTG_FRAME_COUNT_MASK;
                    laterFrames += framesOn > 1 ? 1 : 0;
                    if (round < 4 || (!immediate && (!inBlank || framesOn > 1)))
                        output.WriteLine($"  flip {round} ({type}) to 0x{target:x} written at line {line0} of frame {frame0}: pending clear after {Ms(pendingClear - t0):F3} ms, " +
                                         $"fetched after {Ms(taken - t0):F3} ms, seen at line {takenLine} of frame {takenFrame}{(inBlank ? " (in the blank)" : " (OUTSIDE the blank)")}");
                    // Two more frames on it, the pipe still fetching it: a surface that takes stays.
                    uint frame = _scanout.FrameCount;
                    for (int i = 0; i < 2; i++)
                        frame = _scanout.WaitForVerticalBlank(frame, FlipTimeout);
                    notHeld += _scanout.ScanningSurface == target ? 0 : 1;
                }
                output.WriteLine($"flips ({type}): {latencies.Count} of {rounds * 2} taken; write to fetch {Stats([.. latencies])}; write to pending clear {Stats([.. pendingLatencies])}; " +
                                 $"taken at lines {(lines.Count == 0 ? "none" : $"{Min(lines)}..{Max(lines)}")}, {outsideBlank} outside the blank, {laterFrames} more than a frame on, " +
                                 $"{notHeld} not held two frames later, {failures} failed");
            }

            private bool InBlank(int line)
                => _scanout.VerticalBlankStart > _scanout.VerticalBlankEnd
                    ? line >= _scanout.VerticalBlankStart || line < _scanout.VerticalBlankEnd
                    : line >= _scanout.VerticalBlankStart && line < _scanout.VerticalBlankEnd;

            /// <summary>Spins until the timing generator is at <paramref name="line"/> or a little past it (up to a frame).</summary>
            private void WaitForLine(int line)
            {
                long deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 20;
                int previous = _scanout.Line;
                while (Stopwatch.GetTimestamp() < deadline)
                {
                    int now = _scanout.Line;
                    bool crossed = previous <= now ? previous <= line && line <= now : line >= previous || line <= now;
                    if (crossed && now - line < 32)
                        return;
                    previous = now;
                }
            }

            /// <summary>The second buffer shown for <paramref name="hold"/>, its frame counter and fetched address once a second, unless the host stops.</summary>
            private void Hold(ulong second, TimeSpan hold, CancellationToken stopping)
            {
                if (!Show(second, immediate: false))
                    return;
                bool took = _scanout.WaitForFlip(FlipTimeout);
                output.WriteLine($"hold: the second buffer {(took ? "shown" : "written, NOT TAKEN")} for {hold.TotalSeconds:F0} s (a /screen capture now shows the console's framebuffer, which the pipe does not)");
                output.Flush();
                var watch = Stopwatch.StartNew();
                // Rounded up: a wait of under a millisecond would be none, and the hold's last moment a loop of lines.
                for (TimeSpan left; (left = hold - watch.Elapsed) > TimeSpan.Zero
                                    && !stopping.WaitHandle.WaitOne((int)Math.Ceiling(Math.Min(1000, left.TotalMilliseconds)));)
                {
                    output.WriteLine($"  hold: {watch.Elapsed.TotalSeconds:F1} s, frame {_scanout.FrameCount}, the pipe fetches 0x{_scanout.ScanningSurface:x}");
                    output.Flush();
                }
            }

            private uint Read(Register register) => _mmio.Read32((uint)register.ByteOffset);

            private static ulong Address24(RegisterReader reader, Register register, uint mask)
                => (ulong)((reader.Read(register, out _) ?? 0) & mask) << 24;

            private static uint Get(uint value, uint mask, int shift) => Field.Get(value, mask, shift);

            private static ulong AlignUp(ulong value, ulong alignment) => (value + alignment - 1) / alignment * alignment;

            private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

            private static double[] Intervals(long[] times, int count)
            {
                var result = new double[Math.Max(count - 1, 0)];
                for (int i = 1; i < count; i++)
                    result[i - 1] = Ms(times[i] - times[i - 1]);
                return result;
            }

            /// <summary>Mean, standard deviation, minimum, median, 99th percentile and maximum, in ms.</summary>
            private static string Stats(double[] values)
            {
                if (values.Length == 0)
                    return "(none)";
                Array.Sort(values);
                double sum = 0, squares = 0;
                foreach (double v in values)
                {
                    sum += v;
                    squares += v * v;
                }
                double mean = sum / values.Length, deviation = Math.Sqrt(Math.Max(squares / values.Length - mean * mean, 0));
                return $"mean {mean:F4} ms, sd {deviation * 1000:F1} µs, min {values[0]:F4}, median {values[values.Length / 2]:F4}, " +
                       $"p99 {values[Math.Min(values.Length - 1, values.Length * 99 / 100)]:F4}, max {values[^1]:F4} (n {values.Length})";
            }

            private static int Min(List<int> values)
            {
                int min = int.MaxValue;
                foreach (int v in values)
                    min = Math.Min(min, v);
                return min;
            }

            private static int Max(List<int> values)
            {
                int max = int.MinValue;
                foreach (int v in values)
                    max = Math.Max(max, v);
                return max;
            }

            private static string Size(ulong bytes)
                => bytes >= MiB && bytes % MiB == 0 ? $"{bytes >> 20} MiB" : bytes >= 1024 && bytes % 1024 == 0 ? $"{bytes >> 10} KiB" : $"{bytes} B";
        }
    }
}
