using System;
using System.Collections.Generic;
using System.Threading;
using OsNet.Devices;
using OsNet.Drivers.Amd.Memory;
using OsNet.Drivers.Amd.Registers;
using OsNet.Drivers.Display;
using OsNet.Drivers.Hardware;

namespace OsNet.Drivers.Amd.Display
{
    /// <summary>How the display's ports show an app's frames (GPU-Device-Plan.md §3.4, R11).</summary>
    public enum PresentPath
    {
        /// <summary>In place: the pipe's surface address written, at the vertical update (R4).</summary>
        Flip,

        /// <summary>
        /// Copied by the CPU into the firmware framebuffer, the console's, which the pipe keeps scanning: no display
        /// register is written, so it is the fallback if flips misbehave, and R11's first step on the device.
        /// </summary>
        Copy,
    }

    /// <summary>
    /// The display pipe the firmware lit, as R11 lends it (GPU-Device-Plan.md §3.4): presentation ports
    /// (<see cref="AmdScanoutPort"/>) on the inherited mode, the refresh clock they share, the VSTARTUP interrupt that
    /// wakes their waits, the console's framebuffer shown again when they end, and the nucleus told how to show it on a
    /// panic.
    /// </summary>
    /// <remarks>
    /// <para><b>Scanout buffers are in the carve-out.</b> The pipe reaches it through DCHUBBUB's system aperture, as the
    /// firmware's framebuffer; scanning from system memory (amdgpu's S/G display, on by default for APUs) needs
    /// DCHUBBUB's VM contexts pointed at the GART (<c>hubbub31_init_dchub_sys_ctx()</c>, <c>dcn20_vmid_setup()</c>), which
    /// nothing here writes, and amdgpu allows a GTT scanout only for write-combined buffers
    /// (<c>amdgpu_display_supported_domains()</c>), which the driver's pinned block is not. 494 MiB of carve-out are free
    /// (R4); a 2560×1440 image takes 14,400 KiB. Tech-Debt S128 says what would change the choice.</para>
    /// <para>Opening reads registers only. A port's first opening measures the refresh (two frames) and, for
    /// <see cref="PresentPath.Flip"/>, enables VSTARTUP's interrupt (off again when the last port closes) and gives the
    /// nucleus the two writes that show the console's framebuffer on a panic (cleared at <see cref="Dispose"/>).</para>
    /// </remarks>
    public sealed unsafe class AmdDisplay : IDisposable
    {
        /// <summary>How long a flip may take: it latches within a frame (16.7 ms), so six frames is a display that stopped.</summary>
        public static readonly TimeSpan FlipTimeout = TimeSpan.FromMilliseconds(100);

        private static readonly TimeSpan ClockTimeout = TimeSpan.FromMilliseconds(500);

        /// <summary>A lease surface's alignment: DCN takes 256 bytes; 64 KiB keeps surfaces on whole large pages.</summary>
        private const ulong SurfaceAlignment = 64 << 10;

        private readonly AmdGpu _gpu;
        private readonly Action<string> _log;
        private readonly Lock _lock = new Lock();
        private readonly List<AmdScanoutPort> _ports = [];
        private RefreshClock _clock;
        private VerticalStartupInterrupt _vstartup;
        private bool _armed;
        private int _disposed;

        private AmdDisplay(AmdGpu gpu, DcnScanout scanout, PresentPath path, Action<string> log, EdidInfo monitor)
        {
            _gpu = gpu;
            _log = log;
            Scanout = scanout;
            Path = path;
            Monitor = monitor;
            MonitorTiming = monitor?.Find(scanout.Width, scanout.Height, scanout.HorizontalTotal, scanout.VerticalTotal);
            if (monitor != null)
                log($"amdgpu: display: the monitor: {monitor.Describe()}; " + (MonitorTiming != null
                    ? $"the pipe runs its {MonitorTiming.Width}x{MonitorTiming.Height} timing ({MonitorTiming.HorizontalTotal}x{MonitorTiming.VerticalTotal} total), {MonitorTiming.RefreshMillihertz / 1000.0:F3} Hz"
                    : $"none of its timings is the pipe's ({scanout.Width}x{scanout.Height}, {scanout.HorizontalTotal}x{scanout.VerticalTotal} total)"));
            else
                log("amdgpu: display: the firmware gave no EDID (or not a valid one): the monitor's size and exact rate are unknown");
            Cursor = OpenCursor();
        }

        /// <summary>
        /// The display of <paramref name="gpu"/>'s inherited pipe; null, logged, when there is none to lend.
        /// <paramref name="monitorEdid"/> is what the firmware read from the monitor (<see cref="Monitor"/>).
        /// </summary>
        public static AmdDisplay Open(AmdGpu gpu, PresentPath path, Action<string> log, byte[] monitorEdid = null)
        {
            string why = "no display registers";
            DcnScanout scanout = gpu.Ip.Registers.Dcn is { } dcn ? DcnScanout.Inherit(gpu.Registers, dcn, out why) : null;
            if (scanout != null && scanout.PixelFormat != DcnScanout.PixelFormatArgb8888)
                why = $"the pipe's format is {scanout.PixelFormat}, not ARGB8888";
            else if (scanout != null && !Inside(gpu.CarveOut, scanout.FirmwareSurface, scanout.SurfaceBytes))
                why = $"the console's framebuffer at 0x{scanout.FirmwareSurface:x} is not in the carve-out";
            else if (scanout != null)
            {
                log($"amdgpu: display: pipe {scanout.Pipe} on timing generator {scanout.TimingGenerator}, {scanout.Width}x{scanout.Height} ARGB8888, pitch {scanout.PitchPixels}, " +
                    $"the console's framebuffer at 0x{scanout.FirmwareSurface:x}; flips latch at line {scanout.VerticalUpdateLine} of {scanout.VerticalTotal}; " +
                    $"frames {(path == PresentPath.Flip ? "flipped in place" : "copied into the console's framebuffer")}");
                return new AmdDisplay(gpu, scanout, path, log, monitorEdid is { Length: > 0 } ? Edid.Parse(monitorEdid) : null);
            }
            log($"amdgpu: display: no screen to lend: {why}");
            return null;
        }

        public PresentPath Path { get; }
        public DcnScanout Scanout { get; }
        public int Width => Scanout.Width;
        public int Height => Scanout.Height;
        public int PitchBytes => Scanout.PitchPixels * 4;

        /// <summary>The refresh clock, once a port was opened; null before.</summary>
        public RefreshClock Clock
        {
            get
            {
                lock (_lock)
                    return _clock;
            }
        }

        /// <summary>The monitor, as its EDID says (through the firmware); null when the firmware gave none.</summary>
        public EdidInfo Monitor { get; }

        /// <summary>The monitor's detailed timing that the pipe runs (the same active size and totals); null when it lists none such.</summary>
        public EdidTiming MonitorTiming { get; }

        /// <summary>
        /// The rate the monitor runs at: <see cref="MonitorTiming"/>'s exact one, else the frame counter's (os.net's clock
        /// runs 0.188 % slow on the device, Tech-Debt S126, so that one reads high), else 0 before a port measured it. Not
        /// the pacing period, which <see cref="Clock"/> keeps in the machine's own clock.
        /// </summary>
        public int RefreshMillihertz => MonitorTiming?.RefreshMillihertz ?? Clock?.RefreshMillihertz ?? 0;

        /// <summary>The pipe's hardware cursor (S129); null when it could not be opened (logged).</summary>
        public DcnCursor Cursor { get; }

        private GpuMemory _cursorImages;

        private DcnCursor OpenCursor()
        {
            try
            {
                _cursorImages = _gpu.CarveOut.Allocate(2 * DcnCursor.ImageBytes, SurfaceAlignment, "the cursor's images");
            }
            catch (OutOfMemoryException)
            {
                _log("amdgpu: display: no carve-out for the cursor's images: no pointer");
                return null;
            }
            DcnCursor cursor = DcnCursor.Open(_gpu.Registers, _gpu.Ip.Registers.Dcn, Scanout.Pipe, _cursorImages, out string why);
            if (cursor == null)
            {
                _log($"amdgpu: display: no cursor: {why}");
                _cursorImages.Dispose();
                _cursorImages = null;
            }
            return cursor;
        }

        /// <summary>
        /// Frees the cursor's images once the pipe cannot fetch them: the cursor's disable latches at a vertical update, so
        /// after two frames; at once if it never showed one, or if the timing generator stopped.
        /// </summary>
        private void ReleaseCursorImages()
        {
            if (_cursorImages == null)
                return;
            if (Cursor is { Images: > 0 })
            {
                try
                {
                    Scanout.WaitForVerticalBlank(Scanout.WaitForVerticalBlank(Scanout.FrameCount, FlipTimeout), FlipTimeout);
                }
                catch (TimeoutException)
                {
                }
            }
            _cursorImages.Dispose();
            _cursorImages = null;
        }

        /// <summary>VSTARTUP's interrupt wakes the waits (else they poll).</summary>
        public bool Interrupt => Scanout.Wake != null;

        /// <summary>The nucleus holds the writes that show the console's framebuffer on a panic.</summary>
        public bool PanicArmed => _armed;

        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        /// <summary>A port on the pipe (a lease of the screen); shows nothing until it presents.</summary>
        /// <exception cref="TimeoutException">The timing generator's counter does not move.</exception>
        public AmdScanoutPort OpenPort()
        {
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(IsDisposed, this);
                _clock ??= MeasureClock();
                if (Path == PresentPath.Flip)
                {
                    EnableInterrupt();
                    ArmPanicWrites();
                }
                var port = new AmdScanoutPort(this);
                _ports.Add(port);
                return port;
            }
        }

        private RefreshClock MeasureClock()
        {
            RefreshClock clock = RefreshClock.Measure(Scanout, ClockTimeout);
            _log($"amdgpu: display: refresh {clock.RefreshMillihertz / 1000.0:F3} Hz by the frame counter");
            return clock;
        }

        private void EnableInterrupt()
        {
            if (_vstartup != null || _gpu.Interrupts == null)
                return;
            try
            {
                _vstartup = VerticalStartupInterrupt.Enable(_gpu.Exchanges, _gpu.Ip.Registers.Dcn, _gpu.Interrupts, Scanout.TimingGenerator);
                Scanout.Wake = _vstartup;
            }
            catch (BringUpStoppedException e)
            {
                _log($"amdgpu: display: no VSTARTUP interrupt ({e.Message}); the waits poll");
            }
        }

        private void DisableInterrupt()
        {
            Scanout.Wake = null;
            _vstartup?.Dispose();
            _vstartup = null;
        }

        /// <summary>The console's framebuffer address into the pipe's surface address, high half then low, as <see cref="DcnScanout.Show"/> writes it.</summary>
        private void ArmPanicWrites()
        {
            if (_armed)
                return;
            DcnRegisters dcn = _gpu.Ip.Registers.Dcn;
            ulong console = Scanout.FirmwareSurface;
            ReadOnlySpan<PanicWrite> writes =
            [
                new PanicWrite((uint)dcn.HUBPREQ_DCSURF_PRIMARY_SURFACE_ADDRESS_HIGH(Scanout.Pipe).ByteOffset, (uint)(console >> 32)),
                new PanicWrite((uint)dcn.HUBPREQ_DCSURF_PRIMARY_SURFACE_ADDRESS(Scanout.Pipe).ByteOffset, (uint)console),
            ];
            _armed = _gpu.Hardware.SetPanicWrites(writes);
            _log(_armed ? $"amdgpu: display: a panic shows the console's framebuffer (0x{console:x}) again"
                        : "amdgpu: display: the nucleus refused the panic's writes: a panic during a lease is not on the monitor");
        }

        /// <summary>A port ended and the screen moved off it.</summary>
        internal void Closed(AmdScanoutPort port)
        {
            lock (_lock)
            {
                _ports.Remove(port);
                if (_ports.Count == 0)
                    DisableInterrupt();
            }
        }

        /// <summary>Ports open now, suspended ones included.</summary>
        public int Ports
        {
            get
            {
                lock (_lock)
                    return _ports.Count;
            }
        }

        /// <summary>The console's framebuffer on the pipe again, with the firmware's flip type, waited for; false if it had not taken within <see cref="FlipTimeout"/>.</summary>
        public bool ShowConsole()
        {
            if (Path == PresentPath.Copy)
                return true;
            bool shown = Scanout.ShowFirmwareSurface(FlipTimeout);
            if (!shown)
                _log($"amdgpu: display: the console's framebuffer was not taken within {FlipTimeout.TotalMilliseconds} ms; the pipe asks for 0x{Scanout.RequestedSurface:x}, fetches 0x{Scanout.ScanningSurface:x}");
            return shown;
        }

        /// <summary>
        /// Whether the pipe can show <paramref name="buffer"/> by its address alone: the inherited mode's size, pitch and
        /// format, 256-byte aligned, in the carve-out.
        /// </summary>
        public bool CanShowInPlace(in ScanoutBuffer buffer)
            => Path == PresentPath.Flip && buffer.Format == ScanoutFormat.B8G8R8X8 && buffer.Width == Width && buffer.Height == Height
               && buffer.Stride == PitchBytes && buffer.Resource % 256 == 0 && Inside(_gpu.CarveOut, buffer.Resource, Scanout.SurfaceBytes);

        /// <summary>The CPU's view of <paramref name="bytes"/> of the carve-out at GPU address <paramref name="gpu"/>; null outside it.</summary>
        internal byte* CarveOut(ulong gpu, ulong bytes)
            => Inside(_gpu.CarveOut, gpu, bytes) ? _gpu.CarveOut.At(gpu - _gpu.CarveOut.GpuBase, bytes) : null;

        private static bool Inside(CarveOut carveOut, ulong gpu, ulong bytes)
            => gpu >= carveOut.GpuBase && gpu - carveOut.GpuBase <= carveOut.Size && bytes <= carveOut.Size - (gpu - carveOut.GpuBase);

        /// <summary>A surface of the mode for a lease's own rows, black.</summary>
        /// <exception cref="OutOfMemoryException">The carve-out has no room.</exception>
        internal GpuMemory AllocateSurface()
        {
            GpuMemory surface = _gpu.CarveOut.Allocate(Scanout.SurfaceBytes, SurfaceAlignment, "a screen lease's surface");
            new Span<byte>(surface.At(0, surface.Length), checked((int)surface.Length)).Clear();
            return surface;
        }

        /// <summary>Row <paramref name="y"/> of a surface of the mode at GPU address <paramref name="gpu"/> in the carve-out.</summary>
        internal Span<uint> Row(ulong gpu, int y)
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)y, (uint)Height, nameof(y));
            return new Span<uint>(CarveOut(gpu + (ulong)y * (ulong)PitchBytes, (ulong)Width * 4), Width);
        }

        /// <summary>
        /// What the pipe fetches now, read in place: 0x00RRGGBB, rows without padding. Write-combining memory is read with
        /// streaming loads (<see cref="ScanoutRead"/>); the caller keeps the shown buffer from changing meanwhile.
        /// </summary>
        public ScreenCaptureResult Capture(Span<uint> pixels, string source)
        {
            int width = Width, height = Height;
            if ((long)width * height > pixels.Length)
                return new ScreenCaptureResult(ScreenCaptureStatus.BufferTooSmall, width, height, source);
            ulong shown = Scanout.ScanningSurface;
            byte* memory = CarveOut(shown, Scanout.SurfaceBytes);
            if (memory == null)
                return new ScreenCaptureResult(ScreenCaptureStatus.Unreadable, width, height, $"{source}: the pipe fetches 0x{shown:x}, outside the carve-out");
            for (int y = 0; y < height; y++)
            {
                Span<uint> row = pixels.Slice(y * width, width);
                ScanoutRead.CopyStreaming((uint*)(memory + (long)y * PitchBytes), row);
                ScanoutRead.ToRgb(row, PixelLayout.Rgb);
            }
            string what = shown == Scanout.FirmwareSurface ? "the console's framebuffer" : $"0x{shown:x}";
            return new ScreenCaptureResult(ScreenCaptureStatus.Captured, width, height, $"{source}: {what}, as the pipe fetches it");
        }

        /// <summary>The display's state, a line each, for <c>gpu amd status</c>.</summary>
        public IEnumerable<string> Describe()
        {
            RefreshClock clock = Clock;
            yield return $"display: pipe {Scanout.Pipe}, {Width}x{Height}, {(Path == PresentPath.Flip ? "flips" : "copies into the console's framebuffer")}; " +
                         $"{Ports} ports; refresh {(clock == null ? "not measured yet" : $"{clock.RefreshMillihertz / 1000.0:F3} Hz")}; " +
                         $"VSTARTUP interrupt {(Interrupt ? $"on, {Scanout.MissedWakes} slices without one" : "off")}; panic restore {(_armed ? "armed" : "not armed")}; " +
                         $"the pipe asks for 0x{Scanout.RequestedSurface:x}, fetches 0x{Scanout.ScanningSurface:x}";
            yield return Monitor == null ? "monitor: no EDID from the firmware"
                : $"monitor: {Monitor.Describe()}; " + (MonitorTiming != null
                    ? $"the pipe runs its timing at {MonitorTiming.RefreshMillihertz / 1000.0:F3} Hz ({Scanout.HorizontalTotal}x{Scanout.VerticalTotal} total)"
                    : $"the pipe's timing ({Width}x{Height}, {Scanout.HorizontalTotal}x{Scanout.VerticalTotal} total) is none of its own");
            foreach (string line in DcnOutput.Describe(_gpu.Registers, _gpu.Ip.Registers.Dcn))
                yield return line;
            if (Cursor != null)
                yield return Cursor.Describe();
        }

        /// <summary>
        /// Every port lost (no flip after), the console's framebuffer shown, the ports' surfaces freed once the pipe is off
        /// them, the interrupt off and the panic's writes cleared: the driver's stop, before its carve-out and IH go.
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            AmdScanoutPort[] ports;
            lock (_lock)
                ports = _ports.ToArray();
            foreach (AmdScanoutPort port in ports)
                port.End();
            Cursor?.Dispose();
            ShowConsole();
            ReleaseCursorImages();
            foreach (AmdScanoutPort port in ports)
                port.Release();
            lock (_lock)
                DisableInterrupt();
            if (_armed)
            {
                _gpu.Hardware.SetPanicWrites([]);
                _armed = false;
            }
        }
    }
}
