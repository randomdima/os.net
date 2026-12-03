using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using OsNet.Devices;
using OsNet.Drivers.Amd.Display;
using OsNet.Drivers.Virtio;

namespace OsNet.Host
{
    /// <summary>
    /// The pointer on the screen (Input-Plan.md §4, I5): the display's cursor plane, its image that of whoever has the
    /// input (<see cref="InputService.Cursor"/>, the arrow by default; <see cref="PointerCursor.Hidden"/> hides it) and its
    /// position the pointer's. It appears with the first pointer event. The plane is virtio-gpu's cursor, or the AMD
    /// driver's DCN cursor (<see cref="DcnCursor"/>, Tech-Debt S129) while that driver runs. A thread of its own makes the
    /// updates, coalescing moves: virtio-gpu's cursor queue is small and drops a command when full, and the last position
    /// must never be the one dropped.
    /// </summary>
    /// <remarks>
    /// Both are planes over the scanout, so neither is in a capture: QEMU's VNC server sends the image to clients that ask
    /// for it but never the position, its screendump leaves it out, and <c>/screen</c> reads the surface the AMD pipe
    /// fetches. Tests read the position here (<see cref="Describe"/>) and, on the AMD display, from the cursor's registers
    /// (<c>gpu amd status</c>).
    /// </remarks>
    internal sealed class PointerCursorService(InputService input, IServiceProvider services) : IHostedService
    {
        private const int CachedImages = 8;

        /// <summary>How often the thread looks for a display that came or went (the AMD driver starts and stops at run time).</summary>
        private const int DisplayCheckMilliseconds = 500;

        private readonly AutoResetEvent _changed = new AutoResetEvent(false);
        private readonly Dictionary<PointerCursor, VirtioGpuResource> _images = new Dictionary<PointerCursor, VirtioGpuResource>();
        private readonly Queue<PointerCursor> _imageOrder = new Queue<PointerCursor>();
        private Thread _thread;
        private volatile bool _stopping;
        private volatile bool _seen;
        private int _x, _y;                          // the pointer's latest position, under Volatile
        private PointerCursor _shown;                // the cursor thread's, on the device below
        private object _shownOn;                     // the VirtioGpu or DcnCursor _shown is on
        private int _shownX = -1, _shownY = -1;
        private long _moves, _updates, _retries, _failures;

        /// <summary>The system's arrow: black outline, white inside, the hot spot at its tip.</summary>
        public static PointerCursor Arrow { get; } = Draw(
        [
            "X",
            "XX",
            "X.X",
            "X..X",
            "X...X",
            "X....X",
            "X.....X",
            "X......X",
            "X.......X",
            "X........X",
            "X.........X",
            "X......XXXXX",
            "X...X..X",
            "X..XX..X",
            "X.X  X..X",
            "XX   X..X",
            "X     X..X",
            "      X..X",
            "       XX",
        ]);

        private VirtioGpu Gpu => services.GetService(typeof(VirtioGpu)) as VirtioGpu;

        /// <summary>The AMD driver's cursor while the driver runs with a display; null otherwise.</summary>
        private DcnCursor AmdCursor
            => (services.GetService(typeof(AmdGpuService)) as AmdGpuService)?.Gpu?.Display is { IsDisposed: false, Cursor: { } cursor } ? cursor : null;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            input.PointerMoved += OnPointerMoved;
            input.CursorChanged += OnCursorChanged;
            _thread = new Thread(Run) { IsBackground = true, Name = "pointer cursor" };
            _thread.Start();
            return Task.CompletedTask;
        }

        private void OnPointerMoved(int x, int y)
        {
            Volatile.Write(ref _x, x);
            Volatile.Write(ref _y, y);
            _seen = true;
            _changed.Set();
        }

        private void OnCursorChanged() => _changed.Set();

        private DisplaySettingsService Settings => services.GetService(typeof(DisplaySettingsService)) as DisplaySettingsService;

        /// <summary>The ratio the system's shapes are drawn for (<see cref="IDisplaySettings.Ratio"/>), read when the scale changes and every few seconds (auto follows the display).</summary>
        private float _ratio = 1;
        private long _ratioVersion = -1;
        private int _sinceRatio;
        private const int RatioCheckTimeouts = 10;

        private PointerCursor _scaledSource, _scaled;
        private float _scaledRatio;

        /// <summary>
        /// The image to show: whoever has the input's, else the arrow, drawn for the display's ratio. An app's image drawn for
        /// that ratio is shown as it is; one drawn for another (set before a scale change), and the 1× arrow, are resampled
        /// (<see cref="PointerCursor.ScaledTo"/>), once per change.
        /// </summary>
        private PointerCursor Wanted()
        {
            PointerCursor source = input.Cursor ?? Arrow;
            if (source == PointerCursor.Hidden)
                return source;
            if (source != _scaledSource || _ratio != _scaledRatio)
                (_scaledSource, _scaledRatio, _scaled) = (source, _ratio, source.ScaledTo(_ratio));
            return _scaled;
        }

        /// <summary>Reads the ratio again; true when it changed.</summary>
        private bool RefreshRatio(bool timedOut)
        {
            DisplaySettingsService settings = Settings;
            if (settings == null || (settings.Version == _ratioVersion && !(timedOut && ++_sinceRatio >= RatioCheckTimeouts)))
                return false;
            (_ratioVersion, _sinceRatio) = (settings.Version, 0);
            float ratio = settings.Ratio;
            bool changed = ratio != _ratio;
            _ratio = ratio;
            return changed;
        }

        private void Run()
        {
            while (!_stopping)
            {
                bool signalled = _changed.WaitOne(DisplayCheckMilliseconds);
                if (_stopping || !_seen)
                    continue;
                try
                {
                    signalled |= RefreshRatio(timedOut: !signalled);
                    if (Gpu is { } gpu)
                    {
                        if (!ShowOnVirtio(gpu))
                        {
                            Interlocked.Increment(ref _retries);
                            Thread.Sleep(1);                // the device has not taken the queued commands yet
                            _changed.Set();
                        }
                    }
                    else if (AmdCursor is { } cursor && (signalled || cursor != _shownOn))
                        ShowOnAmd(cursor);
                }
                catch (Exception e) when (e is VirtioGpuException or ObjectDisposedException)
                {
                    // The device failed a resource command, or the AMD driver stopped under us: the next change tries again.
                    Interlocked.Increment(ref _failures);
                }
            }
        }

        /// <summary>Brings virtio-gpu's cursor to the latest image and position; false when its queue was full.</summary>
        private bool ShowOnVirtio(VirtioGpu gpu)
        {
            PointerCursor wanted = Wanted();
            int x = Volatile.Read(ref _x), y = Volatile.Read(ref _y);
            int scanout = gpu.Scanout?.Index ?? 0;
            if (wanted != _shown || _shownOn != gpu)
            {
                VirtioGpuResource image = wanted == PointerCursor.Hidden ? null : ImageOf(gpu, wanted);
                if (!gpu.UpdateCursor(scanout, image, wanted.HotX, wanted.HotY, x, y))
                    return false;
                (_shown, _shownOn, _shownX, _shownY) = (wanted, gpu, x, y);
                Interlocked.Increment(ref _updates);
                return true;
            }
            if (x == _shownX && y == _shownY || wanted == PointerCursor.Hidden)
                return true;
            if (!gpu.MoveCursor(scanout, x, y))
                return false;
            (_shownX, _shownY) = (x, y);
            Interlocked.Increment(ref _moves);
            return true;
        }

        /// <summary>Brings the AMD display's cursor to the latest image and position: register writes, never refused.</summary>
        private void ShowOnAmd(DcnCursor cursor)
        {
            PointerCursor wanted = Wanted();
            int x = Volatile.Read(ref _x), y = Volatile.Read(ref _y);
            if (wanted != _shown || _shownOn != cursor)
            {
                if (wanted == PointerCursor.Hidden)
                    cursor.Hide();
                else
                    cursor.Show(wanted.Pixels, wanted.Width, wanted.Height, wanted.HotX, wanted.HotY, x, y);
                (_shown, _shownOn, _shownX, _shownY) = (wanted, cursor, x, y);
                Interlocked.Increment(ref _updates);
                return;
            }
            if (x == _shownX && y == _shownY || wanted == PointerCursor.Hidden)
                return;
            cursor.Move(x, y);
            (_shownX, _shownY) = (x, y);
            Interlocked.Increment(ref _moves);
        }

        /// <summary>The cursor's 64×64 resource on the device, made on first use; a few are kept, the oldest destroyed.</summary>
        private VirtioGpuResource ImageOf(VirtioGpu gpu, PointerCursor cursor)
        {
            if (_images.TryGetValue(cursor, out VirtioGpuResource image))
                return image;
            if (_imageOrder.Count >= CachedImages)
            {
                PointerCursor oldest = _imageOrder.Dequeue();
                if (oldest == _shown)
                    _imageOrder.Enqueue(oldest);
                else if (_images.Remove(oldest, out VirtioGpuResource evicted))
                    gpu.Destroy(evicted);                   // QEMU copied the image when it took the update that showed it
            }
            image = gpu.CreateResource(VirtioGpu.CursorSize, VirtioGpu.CursorSize, VirtioGpuFormat.B8G8R8A8);
            Draw(cursor, image);
            gpu.Transfer(image.Id, 0, 0, image.Width, image.Height, image.Stride);
            _images[cursor] = image;
            _imageOrder.Enqueue(cursor);
            return image;
        }

        /// <summary>Copies <paramref name="cursor"/> into the top left of a cursor resource, the rest transparent.</summary>
        public static void Draw(PointerCursor cursor, VirtioGpuResource image)
        {
            ReadOnlySpan<uint> pixels = cursor.Pixels;
            for (int y = 0; y < image.Height; y++)
            {
                Span<uint> row = image.Row(y);
                row.Clear();
                if (y < cursor.Height)
                    pixels.Slice(y * cursor.Width, cursor.Width).CopyTo(row);
            }
        }

        private static PointerCursor Draw(string[] rows)
        {
            int width = 0;
            foreach (string row in rows)
                width = Math.Max(width, row.Length);
            var pixels = new uint[width * rows.Length];
            for (int y = 0; y < rows.Length; y++)
                for (int x = 0; x < rows[y].Length; x++)
                    pixels[y * width + x] = rows[y][x] switch { 'X' => 0xFF000000, '.' => 0xFFFFFFFF, _ => 0 };
            return new PointerCursor(width, rows.Length, 0, 0, pixels);
        }

        /// <summary>One line for the shell's <c>input</c>.</summary>
        public string Describe()
        {
            string plane = Gpu != null ? "virtio-gpu's cursor" : AmdCursor is { } cursor ? $"the AMD display's cursor (pipe {cursor.Pipe})" : null;
            if (plane == null)
                return "  cursor: no display with a cursor\n";
            if (!_seen)
                return $"  cursor: {plane}, not shown (no pointer event yet)\n";
            PointerCursor shown = _shown;
            string image = shown == null ? "none yet" : shown == PointerCursor.Hidden ? "hidden" : _scaledSource == Arrow && shown == _scaled ? "arrow" : "image";
            string size = shown == null || shown == PointerCursor.Hidden ? "" : $", {shown.Width}x{shown.Height} for ratio {shown.Scale:0.##} (hot spot {shown.HotX},{shown.HotY})";
            return $"  cursor: {image} at {_shownX},{_shownY}, {Interlocked.Read(ref _updates)} images and {Interlocked.Read(ref _moves)} moves sent, " +
                   $"{Interlocked.Read(ref _retries)} waits for a full queue, {Interlocked.Read(ref _failures)} failures; {plane}{size}\n";
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            input.PointerMoved -= OnPointerMoved;
            input.CursorChanged -= OnCursorChanged;
            _stopping = true;
            _changed.Set();
            _thread?.Join();
            return Task.CompletedTask;
        }
    }
}
