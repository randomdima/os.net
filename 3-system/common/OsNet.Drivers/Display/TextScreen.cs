using System;
using System.Threading;
using OsNet.Devices;

namespace OsNet.Drivers.Display
{
    /// <summary>
    /// A text screen on a pixel surface (Tech-Debt R12): a grid of character cells, drawn with a PSF console font. A
    /// write changes the grid and marks the rows it touched; once it is done, only those rows are drawn and presented,
    /// so scrolling costs one redraw per write instead of one copy of the screen per line, and a GPU flushes only the
    /// damaged band. When the display asks for another mode, the grid is laid out again for it, keeping the cursor's row.
    /// </summary>
    public sealed class TextScreen : ITextScreen, IDisposable
    {
        public const uint Foreground = 0xD0D0D0;
        public const uint Background = 0x101418;
        private const int TabWidth = 8;

        private readonly IDisplaySurface _surface;
        private readonly PsfFont _font;
        private readonly uint _foreground;
        private readonly uint _background;
        private readonly Lock _lock = new Lock();
        private char[] _cells;
        private bool[] _dirty;
        private uint[] _line;
        private int _columns;
        private int _rows;
        private int _column;
        private int _row;
        private bool _released;
        /// <summary>Another owner draws on the surface for now (<see cref="Pause"/>): writes change the grid only.</summary>
        private bool _paused;
        private int _scale;
        private int _cellWidth;
        private int _cellHeight;
        /// <summary>Odd while the surface is drawn on: a capture without the lock checks it did not change (<see cref="Capture"/>).</summary>
        private int _drawSequence;

        /// <summary>
        /// Surface lines per whole-pixel step of the font's scale: 2× from 1440 lines, so the grid keeps 45–89 rows in any
        /// mode, as the nucleus's console does (1-boot's FramebufferConsole).
        /// </summary>
        public const int LinesPerScale = 720;

        private TextScreen(IDisplaySurface surface, PsfFont font)
        {
            _surface = surface;
            _font = font;
            _foreground = surface.Pack(Foreground);
            _background = surface.Pack(Background);
            lock (_lock)
                Layout();
            surface.ModeRequested += OnModeRequested;
        }

        /// <summary>A screen drawing on <paramref name="surface"/>; null if the font is unusable.</summary>
        /// <param name="font">A PSF1 or PSF2 font file.</param>
        public static TextScreen Create(IDisplaySurface surface, ReadOnlySpan<byte> font)
        {
            PsfFont parsed = PsfFont.Parse(font);
            return parsed == null ? null : new TextScreen(surface, parsed);
        }

        public int Columns => Volatile.Read(ref _columns);
        public int Rows => Volatile.Read(ref _rows);
        public int PixelWidth => _surface.Width;
        public int PixelHeight => _surface.Height;

        /// <summary>Times the grid was laid out again for a new mode.</summary>
        public int ModeChanges { get; private set; }

        public void Write(ReadOnlySpan<char> text)
        {
            lock (_lock)
            {
                if (_released)
                    return;
                foreach (char c in text)
                    Put(c);
                if (_paused)
                    return;
                BeginDraw();
                Flush();
                EndDraw();
            }
        }

        private void OnModeRequested()
        {
            lock (_lock)
            {
                if (_released)
                    return;
                BeginDraw();
                if (_surface.ApplyRequestedMode())
                {
                    ModeChanges++;
                    Layout();
                }
                EndDraw();
            }
        }

        /// <summary>
        /// Sizes the grid for the surface's mode, keeping the cells that still fit (the rows up to the cursor's, scrolled
        /// up if the cursor's row would fall off), then draws all of it.
        /// </summary>
        private void Layout()
        {
            _scale = Math.Max(1, _surface.Height / LinesPerScale);
            _cellWidth = _font.Width * _scale;
            _cellHeight = _font.Height * _scale;
            int columns = Math.Max(1, _surface.Width / _cellWidth);
            int rows = Math.Max(1, _surface.Height / _cellHeight);
            var cells = new char[columns * rows];
            cells.AsSpan().Fill(' ');
            if (_cells != null)
            {
                int skipped = Math.Max(0, _row + 1 - rows);
                int kept = Math.Min(rows, _rows - skipped);
                int width = Math.Min(columns, _columns);
                for (int row = 0; row < kept; row++)
                    _cells.AsSpan((row + skipped) * _columns, width).CopyTo(cells.AsSpan(row * columns));
                _row -= skipped;
                _column = Math.Min(_column, columns);
            }
            _cells = cells;
            _dirty = new bool[rows];
            _dirty.AsSpan().Fill(true);
            _line = new uint[_surface.Width];
            Volatile.Write(ref _columns, columns);
            Volatile.Write(ref _rows, rows);
            for (int y = rows * _cellHeight; y < _surface.Height; y++)
                _surface.Row(y).Fill(_background);
            Flush(presentAll: true);
        }

        /// <summary>
        /// Interlocked, so a write-combining surface's buffered stores are out before a capture can see the count even
        /// again (a locked instruction drains the CPU's write-combining buffers).
        /// </summary>
        private void BeginDraw() => Interlocked.Increment(ref _drawSequence);

        private void EndDraw() => Interlocked.Increment(ref _drawSequence);

        /// <summary>
        /// Copies what the surface shows into <paramref name="pixels"/> (0x00RRGGBB, rows without padding), never
        /// halfway through a draw. With <paramref name="unlockedAttempts"/>, the copy first runs without the screen's
        /// lock, so writers are not held up by a slow read, and counts only when no draw began or ended meanwhile; after
        /// that many tries it runs under the lock, which holds drawing back for as long as the copy takes.
        /// </summary>
        /// <param name="readRow">The surface's row as shown, e.g. <see cref="FirmwareFramebuffer.ReadRow"/>.</param>
        /// <param name="unlockedAttempts">0 for a surface whose memory a mode change may free (a GPU resource).</param>
        /// <param name="source">What the result calls the screen.</param>
        public ScreenCaptureResult Capture(Span<uint> pixels, SurfaceRowReader readRow, int unlockedAttempts, string source)
        {
            int width = _surface.Width, height = _surface.Height;
            if ((long)width * height > pixels.Length)
                return new ScreenCaptureResult(ScreenCaptureStatus.BufferTooSmall, width, height, source);
            for (int attempt = 0; attempt < unlockedAttempts; attempt++)
            {
                int before = Volatile.Read(ref _drawSequence);
                if ((before & 1) != 0 || Volatile.Read(ref _released))
                {
                    Thread.Yield();
                    continue;
                }
                ScanoutRead.Fence();
                if (width != _surface.Width || height != _surface.Height)
                    break;
                for (int y = 0; y < height; y++)
                    readRow(y, pixels.Slice(y * width, width));
                ScanoutRead.Fence();
                if (Volatile.Read(ref _drawSequence) == before)
                    return new ScreenCaptureResult(ScreenCaptureStatus.Captured, width, height, source);
            }
            lock (_lock)
            {
                if (_released)
                    return new ScreenCaptureResult(ScreenCaptureStatus.NoScreen, 0, 0, source);
                width = _surface.Width;
                height = _surface.Height;
                if ((long)width * height > pixels.Length)
                    return new ScreenCaptureResult(ScreenCaptureStatus.BufferTooSmall, width, height, source);
                for (int y = 0; y < height; y++)
                    readRow(y, pixels.Slice(y * width, width));
                return new ScreenCaptureResult(ScreenCaptureStatus.Captured, width, height, source);
            }
        }

        private void Put(char c)
        {
            switch (c)
            {
                case '\n':
                    _column = 0;
                    NextRow();
                    return;
                case '\r':
                    _column = 0;
                    return;
                case '\b':
                    if (_column > 0)
                        _column--;
                    return;
                case '\t':
                    do
                        Put(' ');
                    while (_column % TabWidth != 0 && _column < _columns);
                    return;
            }
            if (c < ' ')
                return;
            if (_column == _columns)
            {
                _column = 0;
                NextRow();
            }
            _cells[_row * _columns + _column++] = c;
            _dirty[_row] = true;
        }

        private void NextRow()
        {
            if (_row + 1 < _rows)
            {
                _row++;
                return;
            }
            _cells.AsSpan(_columns).CopyTo(_cells);
            _cells.AsSpan((_rows - 1) * _columns).Fill(' ');
            _dirty.AsSpan().Fill(true);
        }

        /// <summary>
        /// Draws the dirty rows, each pixel line built in memory and copied to the surface in one go, then presents the
        /// band from the first to the last of them.
        /// </summary>
        private void Flush(bool presentAll = false)
        {
            int first = -1, last = -1;
            for (int row = 0; row < _rows; row++)
            {
                if (!_dirty[row])
                    continue;
                _dirty[row] = false;
                if (first < 0)
                    first = row;
                last = row;
                DrawRow(row);
            }
            if (presentAll)
                _surface.Present(0, 0, _surface.Width, _surface.Height);
            else if (first >= 0)
                _surface.Present(0, first * _cellHeight, _surface.Width, (last - first + 1) * _cellHeight);
        }

        private void DrawRow(int row)
        {
            ReadOnlySpan<char> cells = _cells.AsSpan(row * _columns, _columns);
            Span<uint> line = _line;
            for (int y = 0; y < _cellHeight; y++)
            {
                for (int column = 0; column < cells.Length; column++)
                {
                    ReadOnlySpan<byte> bits = _font.GlyphRow(cells[column], y / _scale);
                    Span<uint> cell = line.Slice(column * _cellWidth, _cellWidth);
                    for (int x = 0; x < cell.Length; x++)
                    {
                        int fontX = x / _scale;
                        cell[x] = (bits[fontX >> 3] & (0x80 >> (fontX & 7))) != 0 ? _foreground : _background;
                    }
                }
                line.Slice(cells.Length * _cellWidth).Fill(_background);
                line.CopyTo(_surface.Row(row * _cellHeight + y));
            }
        }

        /// <summary>
        /// Stops drawing until <see cref="Resume"/>, keeping the grid up to date: another owner draws on the surface
        /// meanwhile (GPU-Device-Plan.md R11's copy path, an app's frames copied into the firmware framebuffer).
        /// </summary>
        public void Pause()
        {
            lock (_lock)
                _paused = true;
        }

        /// <summary>Draws again, all of it, since the other owner drew over every row.</summary>
        public void Resume()
        {
            lock (_lock)
            {
                if (!_paused || _released)
                    return;
                _paused = false;
                BeginDraw();
                for (int y = _rows * _cellHeight; y < _surface.Height; y++)
                    _surface.Row(y).Fill(_background);
                _dirty.AsSpan().Fill(true);
                Flush(presentAll: true);
                EndDraw();
            }
        }

        /// <summary>Stops drawing; the surface stays its owner's to release.</summary>
        public void Dispose()
        {
            _surface.ModeRequested -= OnModeRequested;
            lock (_lock)
                _released = true;
        }
    }
}
