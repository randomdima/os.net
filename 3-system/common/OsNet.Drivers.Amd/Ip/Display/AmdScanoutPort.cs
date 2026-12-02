using System;
using System.Collections.Generic;
using System.Threading;
using OsNet.Devices;
using OsNet.Drivers.Amd.Memory;
using OsNet.Drivers.Display;

namespace OsNet.Drivers.Amd.Display
{
    /// <summary>
    /// GPU-Plan.md §4.0's presentation port on the 780M's inherited display (GPU-Device-Plan.md R11): a swapchain's image
    /// in the carve-out is shown by writing the pipe's surface address, which latches at the vertical update, and
    /// <see cref="Show"/> returns once the pipe fetches it, so the image shown before is free again. Frames that cannot be
    /// shown in place (another size or pitch), and frames drawn into the port's rows, are copied.
    /// </summary>
    /// <remarks>
    /// <para><b>Pacing.</b> One flip latches per frame, at the vertical update, so a presenter that shows a frame at each
    /// <see cref="NextRefresh"/> is paced by the display: FIFO waits for each refresh; MAILBOX keeps the newest, both in the
    /// front end's swapchain. <see cref="Show"/> blocks until the latch, on VSTARTUP's interrupt when the display has it.</para>
    /// <para><b>Rows</b> (<see cref="Row"/>, the copy path) are a copy in system memory, so a presenter still writing after
    /// the port was lost writes nowhere that matters. <see cref="Present"/> copies what changed into the surface not
    /// shown (two in the carve-out, one shown while the other is written) and flips to it, so a copied frame does not
    /// tear; with <see cref="PresentPath.Copy"/> it copies into the console's framebuffer, which tears.</para>
    /// <para><b>Ending.</b> <see cref="End"/> stops every flip (under the port's lock, which every flip takes), the owner
    /// shows what comes next (the console's framebuffer, <see cref="AmdDisplay.ShowConsole"/>, or a lease that was under
    /// it), then <see cref="Release"/> frees the surfaces once the pipe is off them. <see cref="Dispose"/> does all three
    /// for a port used alone.</para>
    /// <para>Nothing is allocated per present once the rows and surfaces exist.</para>
    /// </remarks>
    public sealed unsafe class AmdScanoutPort : IPresentationPort
    {
        private readonly AmdDisplay _display;
        private readonly Lock _lock = new Lock();
        private uint[] _rows;
        private GpuMemory[] _surfaces;
        /// <summary>The surface the next copied frame goes to; the other may be shown.</summary>
        private int _back;
        /// <summary>What each surface lacks of <see cref="_rows"/>: what was presented into the other since it was last written.</summary>
        private readonly Band[] _stale = new Band[2];
        private ScanoutBuffer _newest;
        /// <summary>The newest frame came through <see cref="Show"/> (else through the rows).</summary>
        private bool _newestShown;
        /// <summary>The address this port last had the pipe show; 0 before it showed anything.</summary>
        private ulong _requested;
        private bool _suspended;
        private int _lost, _released, _errors;
        private long _flips, _copies;

        internal AmdScanoutPort(AmdDisplay display) => _display = display;

        public int Width => _display.Width;
        public int Height => _display.Height;
        public bool CanScanOut => _display.Path == PresentPath.Flip;
        public int RefreshMillihertz => _display.Clock.RefreshMillihertz;
        public long NextRefresh(long timestamp) => _display.Clock.NextRefresh(timestamp);

        /// <summary>The inherited mode: no mode is ever set.</summary>
        public int RequestedWidth => Width;
        public int RequestedHeight => Height;

        public bool IsLost => Volatile.Read(ref _lost) != 0;
        public int Errors => Volatile.Read(ref _errors);

        /// <summary>Flips this port wrote, and frames it copied (a buffer it could not show in place, or the rows).</summary>
        public long Flips => Interlocked.Read(ref _flips);
        public long Copies => Interlocked.Read(ref _copies);

        public uint Pack(uint rgb) => rgb & 0xFFFFFF;

        public Span<uint> Row(int y)
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)y, (uint)Height, nameof(y));
            uint[] rows = Volatile.Read(ref _rows) ?? Rows();
            return rows.AsSpan(y * Width, Width);
        }

        private uint[] Rows()
        {
            lock (_lock)
                return _rows ??= new uint[Width * Height];
        }

        public void Present(int x, int y, int width, int height)
        {
            Band band = Band.Of(x, y, width, height, Width, Height);
            if (band.IsEmpty)
                return;
            lock (_lock)
            {
                _newestShown = false;
                if (IsLost || _suspended)
                    return;
                if (_rows == null)
                {
                    // Nothing drawn into the rows (a swapchain that showed in place is going): off its image, to the console's.
                    if (_requested != 0 && _display.Scanout.RequestedSurface == _requested && !_display.ShowConsole())
                        Interlocked.Increment(ref _errors);
                    _requested = 0;
                    return;
                }
                try
                {
                    if (!PresentLocked(band))
                        return;
                }
                catch (OutOfMemoryException)
                {
                    Interlocked.Increment(ref _errors);
                    return;
                }
            }
            if (!_display.Scanout.WaitForFlip(AmdDisplay.FlipTimeout))
                Interlocked.Increment(ref _errors);
        }

        /// <summary>The rows' <paramref name="band"/> into the console's framebuffer, or into the back surface then flipped to; true when a flip waits.</summary>
        private bool PresentLocked(Band band)
        {
            Interlocked.Increment(ref _copies);
            if (_display.Path == PresentPath.Copy)
            {
                CopyRows(_display.Scanout.FirmwareSurface, band);
                return false;
            }
            GpuMemory back = Surfaces()[_back];
            CopyRows(back.GpuAddress, band.Union(_stale[_back]));
            _stale[_back] = default;
            _stale[1 - _back] = _stale[1 - _back].Union(band);
            Flip(back.GpuAddress);
            _back = 1 - _back;
            return true;
        }

        private void CopyRows(ulong surface, Band band)
        {
            for (int y = band.Top; y < band.Bottom; y++)
                _rows.AsSpan(y * Width + band.Left, band.Right - band.Left).CopyTo(_display.Row(surface, y)[band.Left..]);
        }

        private GpuMemory[] Surfaces() => _surfaces ??= [_display.AllocateSurface(), _display.AllocateSurface()];

        /// <exception cref="ArgumentException"><paramref name="buffer"/> is neither shown in place nor in the carve-out to copy.</exception>
        /// <exception cref="ObjectDisposedException">The port was lost.</exception>
        /// <exception cref="TimeoutException">The pipe did not take it within <see cref="AmdDisplay.FlipTimeout"/>.</exception>
        public void Show(ScanoutBuffer buffer, int x, int y, int width, int height)
        {
            if (buffer.Format != ScanoutFormat.B8G8R8X8 || buffer.Width <= 0 || buffer.Height <= 0 || buffer.Stride < buffer.Width * 4)
                throw new ArgumentException("amd: not a buffer the display can show", nameof(buffer));
            lock (_lock)
            {
                if (IsLost)
                    throw new ObjectDisposedException(nameof(IPresentationPort), "the screen's lease ended");
                _newest = buffer;
                _newestShown = true;
                if (_suspended || !ShowLocked(buffer))
                    return;
            }
            if (!_display.Scanout.WaitForFlip(AmdDisplay.FlipTimeout))
            {
                Interlocked.Increment(ref _errors);
                throw new TimeoutException($"amd: the display did not take 0x{_display.Scanout.RequestedSurface:x} within {AmdDisplay.FlipTimeout.TotalMilliseconds} ms");
            }
        }

        /// <summary>The buffer flipped to, or copied (into the back surface, then flipped to, or into the console's framebuffer); true when a flip waits.</summary>
        private bool ShowLocked(in ScanoutBuffer buffer)
        {
            if (_display.CanShowInPlace(buffer))
            {
                Flip(buffer.Resource);
                return true;
            }
            byte* source = _display.CarveOut(buffer.Resource, (ulong)buffer.Stride * (ulong)buffer.Height);
            if (source == null)
                throw new ArgumentException($"amd: 0x{buffer.Resource:x} is not in the carve-out: neither shown nor copied", nameof(buffer));
            Interlocked.Increment(ref _copies);
            bool flip = _display.Path == PresentPath.Flip;
            ulong target = flip ? Surfaces()[_back].GpuAddress : _display.Scanout.FirmwareSurface;
            int width = Math.Min(buffer.Width, Width);
            for (int y = 0; y < Height; y++)
            {
                Span<uint> row = _display.Row(target, y);
                if (y < buffer.Height)
                {
                    ScanoutRead.CopyStreaming((uint*)(source + (long)y * buffer.Stride), row[..width]);
                    row[width..].Clear();
                }
                else
                    row.Clear();
            }
            if (!flip)
                return false;
            // The surface no longer holds the rows: both must be written whole by the next copied frame.
            _stale[0] = _stale[1] = Band.Of(0, 0, Width, Height, Width, Height);
            Flip(target);
            _back = 1 - _back;
            return true;
        }

        private void Flip(ulong address)
        {
            _display.Scanout.Show(address);
            _requested = address;
            Interlocked.Increment(ref _flips);
        }

        /// <summary>Another lease has the screen: frames are kept, not shown, until <see cref="Resume"/>.</summary>
        public void Suspend()
        {
            lock (_lock)
                _suspended = true;
        }

        /// <summary>Shown again: the newest frame given while suspended or before, or nothing new if there was none.</summary>
        public void Resume()
        {
            lock (_lock)
            {
                _suspended = false;
                if (IsLost)
                    return;
                try
                {
                    bool wait = _newestShown ? ShowLocked(_newest) : _rows != null && PresentLocked(Band.Of(0, 0, Width, Height, Width, Height));
                    if (!wait)
                        return;
                }
                catch (Exception e) when (e is ArgumentException or OutOfMemoryException)
                {
                    Interlocked.Increment(ref _errors);
                    return;
                }
            }
            if (!_display.Scanout.WaitForFlip(AmdDisplay.FlipTimeout))
                Interlocked.Increment(ref _errors);
        }

        /// <summary>
        /// What the display shows, read in place (Tech-Debt S100): a flip still pending is waited for first, and the port's
        /// lock is held throughout, so no flip starts and the frame read stays shown; the presenter waits meanwhile. Null
        /// once the port is lost.
        /// </summary>
        public ScreenCaptureResult? Capture(Span<uint> pixels, string source)
        {
            lock (_lock)
            {
                if (IsLost)
                    return null;
                if (_display.Path == PresentPath.Flip)
                    _display.Scanout.WaitForFlip(AmdDisplay.FlipTimeout);
                return _display.Capture(pixels, source);
            }
        }

        /// <summary>The port is lost: no flip follows. False if it was already.</summary>
        public bool End()
        {
            lock (_lock)
                return Interlocked.Exchange(ref _lost, 1) == 0;
        }

        /// <summary>Whether the pipe was last told to show something of this port's, and it was not suspended.</summary>
        public bool IsShown
        {
            get
            {
                lock (_lock)
                    return !_suspended && _requested != 0 && _display.Scanout.RequestedSurface == _requested;
            }
        }

        /// <summary>
        /// After <see cref="End"/> and once the screen moved off the port: its surfaces back to the carve-out, unless the
        /// pipe still fetches one (the console's framebuffer did not take), which is then kept for the rest of the boot.
        /// </summary>
        public void Release()
        {
            GpuMemory[] surfaces;
            lock (_lock)
            {
                if (Interlocked.Exchange(ref _released, 1) != 0)
                    return;
                surfaces = _surfaces;
                _surfaces = null;
            }
            if (surfaces != null)
            {
                ulong requested = _display.Scanout.RequestedSurface, scanning = _display.Scanout.ScanningSurface;
                foreach (GpuMemory surface in surfaces)
                {
                    if (Within(surface, requested) || Within(surface, scanning))
                    {
                        lock (s_kept)
                            s_kept.Add(surface);
                    }
                    else
                        surface.Dispose();
                }
            }
            _display.Closed(this);

            static bool Within(GpuMemory surface, ulong address) => address >= surface.GpuAddress && address - surface.GpuAddress < surface.Length;
        }

        /// <summary>Surfaces the pipe still fetched when their port ended: never handed out again.</summary>
        private static readonly List<GpuMemory> s_kept = [];

        /// <summary>Ends the port; the console's framebuffer comes back if the pipe showed this port's frame; then <see cref="Release"/>.</summary>
        public void Dispose()
        {
            bool shown = IsShown;
            if (!End())
                return;
            if (shown && !_display.IsDisposed)
                _display.ShowConsole();
            Release();
        }

        public event Action ModeRequested
        {
            add { }
            remove { }
        }

        public bool ApplyRequestedMode() => false;

        /// <summary>A rectangle of rows as [Left, Right) × [Top, Bottom).</summary>
        private readonly record struct Band(int Left, int Top, int Right, int Bottom)
        {
            public bool IsEmpty => Right <= Left || Bottom <= Top;

            public static Band Of(int x, int y, int width, int height, int boundsWidth, int boundsHeight)
            {
                int left = Math.Clamp(x, 0, boundsWidth), top = Math.Clamp(y, 0, boundsHeight);
                return new Band(left, top, Math.Clamp(x + Math.Max(width, 0), left, boundsWidth), Math.Clamp(y + Math.Max(height, 0), top, boundsHeight));
            }

            public Band Union(Band other)
                => IsEmpty ? other : other.IsEmpty ? this
                    : new Band(Math.Min(Left, other.Left), Math.Min(Top, other.Top), Math.Max(Right, other.Right), Math.Max(Bottom, other.Bottom));
        }
    }
}
