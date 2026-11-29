using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using OsNet.Devices;
using OsNet.Drivers.Virtio;

namespace OsNet.Host
{
    /// <summary>
    /// The pointer on the screen (Input-Plan.md §4, I5): virtio-gpu's cursor, its image that of whoever has the input
    /// (<see cref="InputService.Cursor"/>, the arrow by default) and its position the pointer's. It appears with the first
    /// pointer event. A thread of its own sends the commands, coalescing moves: the cursor queue is small and drops a
    /// command when full, and the last position must never be the one dropped.
    /// </summary>
    /// <remarks>
    /// QEMU shows the cursor on its own plane: its VNC server sends the image to clients that ask for it but never the
    /// position, and screendump leaves it out, so tests read the position here (<see cref="Describe"/>).
    /// </remarks>
    internal sealed class PointerCursorService(InputService input, IServiceProvider services) : IHostedService
    {
        private const int CachedImages = 8;

        private readonly AutoResetEvent _changed = new AutoResetEvent(false);
        private readonly Dictionary<PointerCursor, VirtioGpuResource> _images = new Dictionary<PointerCursor, VirtioGpuResource>();
        private readonly Queue<PointerCursor> _imageOrder = new Queue<PointerCursor>();
        private Thread _thread;
        private volatile bool _stopping;
        private volatile bool _seen;
        private int _x, _y;                          // the pointer's latest position, under Volatile
        private PointerCursor _shown;                // the cursor thread's
        private int _shownX = -1, _shownY = -1;
        private long _moves, _updates, _retries;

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

        private void Run()
        {
            while (!_stopping)
            {
                _changed.WaitOne();
                if (_stopping || !_seen || Gpu is not { } gpu)
                    continue;
                try
                {
                    if (!Show(gpu))
                    {
                        Interlocked.Increment(ref _retries);
                        Thread.Sleep(1);                // the device has not taken the queued commands yet
                        _changed.Set();
                    }
                }
                catch (VirtioGpuException)
                {
                    // The device failed a resource command: the next change tries again.
                }
            }
        }

        /// <summary>Brings the device's cursor to the latest image and position; false when its queue was full.</summary>
        private bool Show(VirtioGpu gpu)
        {
            PointerCursor wanted = input.Cursor ?? Arrow;
            int x = Volatile.Read(ref _x), y = Volatile.Read(ref _y);
            int scanout = gpu.Scanout?.Index ?? 0;
            if (wanted != _shown)
            {
                VirtioGpuResource image = wanted == PointerCursor.Hidden ? null : ImageOf(gpu, wanted);
                if (!gpu.UpdateCursor(scanout, image, wanted.HotX, wanted.HotY, x, y))
                    return false;
                (_shown, _shownX, _shownY) = (wanted, x, y);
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
            if (Gpu == null)
                return "  cursor: no display with a cursor\n";
            if (!_seen)
                return "  cursor: not shown (no pointer event yet)\n";
            string image = _shown == null ? "none yet" : _shown == Arrow ? "arrow" : _shown == PointerCursor.Hidden ? "hidden" : $"{_shown.Width}x{_shown.Height} image";
            return $"  cursor: {image} at {_shownX},{_shownY}, {Interlocked.Read(ref _updates)} images and {Interlocked.Read(ref _moves)} moves sent, " +
                   $"{Interlocked.Read(ref _retries)} waits for a full queue\n";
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
