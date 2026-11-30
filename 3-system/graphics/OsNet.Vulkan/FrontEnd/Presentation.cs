using System;
using System.Diagnostics;
using System.Threading;
using OsNet.Devices;
using OsNet.Drivers.Hardware;
using OsNet.Vulkan.Backend;

namespace OsNet.Vulkan.FrontEnd
{
    /// <summary>A VkDisplayKHR: the screen the host lends (<see cref="IScreen"/>), as its physical device's one display with one plane.</summary>
    internal sealed class Display(PhysicalDevice device) : VkObject(device.Instance)
    {
        public override ObjectKind Kind => ObjectKind.Display;
        public PhysicalDevice PhysicalDevice { get; } = device;

        /// <summary>Its one mode: whatever size the display asks for now.</summary>
        public DisplayMode Mode { get; set; }
    }

    internal sealed class DisplayMode(Display display) : VkObject(display.Instance)
    {
        public override ObjectKind Kind => ObjectKind.DisplayMode;
        public Display Display { get; } = display;
    }

    /// <summary>A display plane surface: the screen, leased (a presentation port) once a swapchain is made on it.</summary>
    internal sealed class Surface(Instance instance, Display display) : VkObject(instance)
    {
        public override ObjectKind Kind => ObjectKind.Surface;
        public Display Display { get; } = display;

        /// <summary>The lease, held from the first swapchain until the surface is destroyed; guarded by the instance's lock.</summary>
        public IPresentationPort Port { get; set; }

        /// <summary>The swapchain whose image the port shows now, if any.</summary>
        public Swapchain Showing;
    }

    /// <summary>
    /// What changed in a present against the one before it (VK_KHR_incremental_present, GPU-Perf-Plan.md F4): one
    /// rectangle bounding the app's, or the whole image.
    /// </summary>
    internal readonly record struct PresentDamage(int X, int Y, int Width, int Height)
    {
        public static PresentDamage Whole(VkExtent2D extent) => new PresentDamage(0, 0, (int)extent.width, (int)extent.height);

        public bool IsEmpty => Width <= 0 || Height <= 0;

        public PresentDamage Union(PresentDamage other)
        {
            if (IsEmpty)
                return other;
            if (other.IsEmpty)
                return this;
            int left = Math.Min(X, other.X), top = Math.Min(Y, other.Y);
            return new PresentDamage(left, top, Math.Max(X + Width, other.X + other.Width) - left, Math.Max(Y + Height, other.Y + other.Height) - top);
        }
    }

    internal enum SwapchainImageState
    {
        Available,
        Acquired,

        /// <summary>Presented: waiting for its rendering, then for its turn on the display.</summary>
        Queued,

        /// <summary>On the screen: free again once the next image is shown.</summary>
        Shown,

        /// <summary>A newer present replaced it in the mailbox: free again once its rendering is done (its fence signalled).</summary>
        Replaced,
    }

    /// <summary>
    /// A swapchain over a presentation port (GPU-Plan.md §4.0, OS-Plan.md D52): linear images whose memory the port shows
    /// in place (blob scanout), or, when it cannot, copies into the port's surface. A present queues the image behind a
    /// fence of the presenting queue; the presenter, a thread of the swapchain's own that blocks (GPU-Perf-Plan.md F1),
    /// waits for the display's next refresh (the port's clock, one per display), takes the image, waits for its fence, then shows it, which frees the one shown
    /// before it. A present to an idle swapchain is shown as soon as its rendering is done; the refresh rate only caps how
    /// often (Tech-Debt.md S41). FIFO queues every present; MAILBOX keeps one, a newer present replacing it, so the app is
    /// never paced. Acquiring takes an image that is neither queued nor shown (nor replaced and still rendering), so the
    /// image is free at once and its semaphore and fence need no GPU work; in FIFO it blocks when every image is queued or
    /// shown, which paces the app at the refresh rate.
    /// </summary>
    /// <remarks>
    /// Presenting and acquiring allocate nothing, but for an acquire stalled over a second, which logs. The presenter needs
    /// no thread-pool worker, so a busy pool delays no frame (GPU-Plan V5 saw one starve it).
    /// </remarks>
    internal sealed class Swapchain(Device device, Surface surface, IPresentationPort port, VkExtent2D extent, VkFormat format, bool scanout, bool mailbox)
        : DeviceChild(device)
    {
        /// <summary>How long a presenter's wait for a rendering fence lasts before it looks whether it was stopped.</summary>
        private const ulong FenceSliceNanoseconds = 100_000_000;

        private readonly object _lock = new object();
        private Thread _presenter;
        private int[] _queue;
        private int _head, _count, _shown = -1;
        /// <summary>Where the presenter is, and the image it took (-1 none), for <see cref="DescribeLocked"/>.</summary>
        private volatile string _presenterStep = "idle";
        private volatile int _taken = -1;
        private long[] _presentedAt;
        /// <summary>VK_KHR_present_id: each queued image's id (0 for none), the last id presented, and the highest id shown.</summary>
        private long[] _presentIds;
        /// <summary>What each queued image changed against the present before it.</summary>
        private PresentDamage[] _damage;
        private long _lastPresentId, _shownPresentId;
        private bool _closed, _lost;
        /// <summary>The port's refresh the next show may come at (a millisecond early at most); 0 before the first show.</summary>
        private long _nextDue;
        private int _errors;
        private string _lastError;
        private long _copiedPixels;
        private long _replaced, _frames, _intervalTicks, _intervalSquares, _latencyTicks, _maxLatency, _lastShownAt, _showTicks, _copyTicks;
        private double _minInterval = double.MaxValue, _maxInterval;

        public override ObjectKind Kind => ObjectKind.Swapchain;
        public Surface Surface { get; } = surface;
        public IPresentationPort Port { get; } = port;
        public VkExtent2D Extent { get; } = extent;
        public VkFormat Format { get; } = format;

        /// <summary>Images are shown in place (blob scanout); otherwise copied into the port's surface.</summary>
        public bool Scanout { get; } = scanout;

        /// <summary>VK_PRESENT_MODE_MAILBOX_KHR: one queued present, replaced by a newer one; else FIFO.</summary>
        public bool Mailbox { get; } = mailbox;
        public Image[] Images { get; private set; } = [];
        public DeviceMemory[] Memories { get; private set; } = [];
        public Fence[] Fences { get; private set; } = [];
        public ScanoutBuffer[] Buffers { get; private set; } = [];

        /// <summary>For copying: each image's pixels as the CPU maps them, and the bytes per row.</summary>
        public nint[] Pixels { get; private set; } = [];
        public int RowPitch { get; private set; }
        public SwapchainImageState[] States { get; private set; } = [];

        /// <summary>A newer swapchain replaced it (oldSwapchain): it presents no more.</summary>
        public bool Retired { get; set; }

        public int Errors => Volatile.Read(ref _errors);
        public long FramesShown => Interlocked.Read(ref _frames);

        public void SetImages(Image[] images, DeviceMemory[] memories, Fence[] fences, ScanoutBuffer[] buffers, nint[] pixels, int rowPitch)
        {
            Images = images;
            Memories = memories;
            Fences = fences;
            Buffers = buffers;
            Pixels = pixels;
            RowPitch = rowPitch;
            States = new SwapchainImageState[images.Length];
            _queue = new int[images.Length];
            _presentedAt = new long[images.Length];
            _presentIds = new long[images.Length];
            _damage = new PresentDamage[images.Length];
        }

        public void Start()
        {
            LockWaitEvents.Prepare(_lock);                  // the app and the presenter take it thousands of times a second with MAILBOX
            _presenter = new Thread(Present) { IsBackground = true, Name = "swapchain presenter" };
            _presenter.Start();
        }

        /// <summary>The presenter; if it fails, the swapchain is lost rather than leaving its app waiting for images forever.</summary>
        private void Present()
        {
            try
            {
                PresentLoop();
            }
            catch (Exception e)
            {
                Console.WriteLine("vulkan: a swapchain's presenter failed: " + e);
                lock (_lock)
                {
                    _lost = true;
                    Monitor.PulseAll(_lock);
                }
            }
        }

        /// <summary>What presenting or acquiring reports besides its own result: the swapchain's or the port's state.</summary>
        public VkResult Status()
        {
            if (Retired)
                return VkResult.VK_ERROR_OUT_OF_DATE_KHR;
            if (Port.IsLost)
                return VkResult.VK_ERROR_SURFACE_LOST_KHR;
            if (Volatile.Read(ref _lost) || Instance.IsLost)
                return VkResult.VK_ERROR_DEVICE_LOST;
            return Port.RequestedWidth != Extent.width || Port.RequestedHeight != Extent.height ? VkResult.VK_SUBOPTIMAL_KHR : VkResult.VK_SUCCESS;
        }

        /// <summary>
        /// Takes an image that is neither queued nor shown, waiting up to <paramref name="timeoutNanoseconds"/> for one.
        /// VK_NOT_READY or VK_TIMEOUT when none came; an error when the swapchain cannot present.
        /// </summary>
        public VkResult Acquire(ulong timeoutNanoseconds, out uint index)
        {
            index = 0;
            long start = Stopwatch.GetTimestamp();
            long limit = timeoutNanoseconds == ulong.MaxValue ? long.MaxValue : (long)Math.Min(timeoutNanoseconds / 1_000_000, long.MaxValue);
            bool reported = false;
            while (true)
            {
                IGpuFence rendering = null;
                lock (_lock)
                {
                    VkResult status = Status();
                    if (status < 0)
                        return status;
                    for (int i = 0; i < States.Length; i++)
                    {
                        if (States[i] == SwapchainImageState.Replaced)
                        {
                            if (Fences[i].Signal.Status == GpuWait.Timeout)
                            {
                                rendering ??= Fences[i].Signal;
                                continue;
                            }
                            States[i] = SwapchainImageState.Available;
                        }
                        if (States[i] == SwapchainImageState.Available)
                        {
                            States[i] = SwapchainImageState.Acquired;
                            index = (uint)i;
                            return status;
                        }
                    }
                    if (timeoutNanoseconds == 0)
                        return VkResult.VK_NOT_READY;
                    long waited = (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    if (waited >= limit)
                        return VkResult.VK_TIMEOUT;
                    if (!reported && waited >= StalledAcquireMilliseconds)
                    {
                        reported = true;
                        Console.WriteLine($"vulkan: an acquire has waited {waited} ms: {DescribeLocked()}");
                    }
                    if (rendering == null)
                    {
                        // Bounded, so a lost port or device is noticed even if nothing pulses.
                        Monitor.Wait(_lock, (int)Math.Min(limit - waited, 100));
                        continue;
                    }
                }
                // A replaced image frees itself when its rendering ends, which pulses nothing: wait on its fence, bounded likewise.
                rendering.Wait((ulong)Math.Min(limit - (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds, 100) * 1_000_000);
            }
        }

        /// <summary>An acquire waiting this long logs the images' states once (Tech-Debt S44, S48: hangs not reproduced).</summary>
        private const long StalledAcquireMilliseconds = 1000;

        /// <summary>Under the lock: each image's state (a replaced one's fence too), the one shown, the queue and the presenter.</summary>
        private string DescribeLocked()
        {
            var text = new System.Text.StringBuilder(Mailbox ? "mailbox" : "fifo");
            for (int i = 0; i < States.Length; i++)
            {
                text.Append(i == 0 ? "; images " : ", ").Append(i).Append(' ').Append(States[i]);
                if (States[i] == SwapchainImageState.Replaced)
                    text.Append(" (rendering ").Append(Fences[i].Signal.Status).Append(')');
            }
            int taken = _taken;
            return text.Append("; shown ").Append(_shown).Append(", queued ").Append(_count).Append("; presenter: ").Append(_presenterStep)
                .Append(taken >= 0 ? $" (image {taken}, rendering {Fences[taken].Signal.Status})" : "")
                .Append(_presenter is { IsAlive: false } ? ", ended" : "").Append("; status ").Append(Status()).ToString();
        }

        public bool IsAcquired(uint index)
        {
            lock (_lock)
                return index < States.Length && States[index] == SwapchainImageState.Acquired;
        }

        /// <summary>Whether <paramref name="presentId"/> may label the next present: 0 (none), or above every id presented before (VK_KHR_present_id).</summary>
        public bool AcceptsPresentId(ulong presentId)
        {
            lock (_lock)
                return presentId == 0 || (long)presentId > _lastPresentId;
        }

        /// <summary>
        /// Queues an acquired image, whose fence the presenting queue signals once its rendering is done, labelled
        /// <paramref name="presentId"/> (0 for none; the caller checked <see cref="AcceptsPresentId"/>), having changed
        /// <paramref name="damage"/> (null: the whole image). In MAILBOX it replaces the image queued before it, if the
        /// presenter has not taken that one yet, and takes on what that one changed, since the display never saw it.
        /// </summary>
        public void Queue(uint index, ulong presentId = 0, PresentDamage? damage = null)
        {
            lock (_lock)
            {
                _presentIds[index] = (long)presentId;
                _damage[index] = damage ?? PresentDamage.Whole(Extent);
                if (presentId != 0)
                    _lastPresentId = (long)presentId;
                if (Mailbox && _count > 0)
                {
                    _damage[index] = _damage[index].Union(_damage[_queue[_head]]);
                    States[_queue[_head]] = SwapchainImageState.Replaced;
                    _head = (_head + 1) % _queue.Length;
                    _count--;
                    _replaced++;
                }
                States[index] = SwapchainImageState.Queued;
                _presentedAt[index] = Stopwatch.GetTimestamp();
                _queue[(_head + _count) % _queue.Length] = (int)index;
                _count++;
                Monitor.PulseAll(_lock);
            }
        }

        /// <summary>An acquired image given back unpresented (its present was refused).</summary>
        public void Release(uint index)
        {
            lock (_lock)
            {
                if (States[index] == SwapchainImageState.Acquired)
                    States[index] = SwapchainImageState.Available;
                Monitor.PulseAll(_lock);
            }
        }

        private void PresentLoop()
        {
            while (true)
            {
                int index;
                PresentDamage damage;
                lock (_lock)
                {
                    _presenterStep = "waiting for a present";
                    while (!_closed && _count == 0)
                        Monitor.Wait(_lock);
                    if (_closed)
                        return;
                    // Paced before the image is taken, so in MAILBOX the newest present at the refresh is the one shown.
                    long early = _nextDue - Stopwatch.Frequency / 1000 - Stopwatch.GetTimestamp();
                    if (_nextDue != 0 && early > 0)
                    {
                        _presenterStep = "pacing";
                        Monitor.Wait(_lock, (int)Math.Max(early * 1000 / Stopwatch.Frequency, 1));
                        continue;
                    }
                    index = _queue[_head];
                    _head = (_head + 1) % _queue.Length;
                    _count--;
                    _taken = index;
                    // The port's first frame from this swapchain replaces whatever it showed before.
                    damage = _frames == 0 ? PresentDamage.Whole(Extent) : _damage[index];
                    _presenterStep = "waiting for the taken image's rendering";
                }
                IGpuFence fence = Fences[index].Signal;
                while (fence.Status == GpuWait.Timeout && !Volatile.Read(ref _closed))
                    fence.Wait(FenceSliceNanoseconds);
                if (fence.Status == GpuWait.Lost)
                {
                    lock (_lock)
                    {
                        _lost = true;
                        Monitor.PulseAll(_lock);
                        return;
                    }
                }
                if (Volatile.Read(ref _closed))
                    return;
                long now = Stopwatch.GetTimestamp();
                // The port's refreshes: this show counts for the nearest one (so a show a little late for its refresh keeps
                // the cadence), and the next may come at the refresh after it.
                long period = Stopwatch.Frequency * 1000 / Math.Max(Port.RefreshMillihertz, 1000);
                _nextDue = Port.NextRefresh(Port.NextRefresh(now - period / 2) + 1);
                try
                {
                    _presenterStep = "showing the taken image";
                    if (Scanout)
                        Port.Show(Buffers[index], damage.X, damage.Y, damage.Width, damage.Height);
                    else
                        Copy(index, damage);
                }
                catch (Exception e)
                {
                    Interlocked.Increment(ref _errors);
                    Volatile.Write(ref _lastError, e.Message);
                }
                long shown = Stopwatch.GetTimestamp();
                _showTicks += shown - now;
                Shown(index, shown);
                _taken = -1;
            }
        }

        /// <summary>Copies what changed into the port's surface, which holds the frame shown before, and presents it.</summary>
        private unsafe void Copy(int index, PresentDamage damage)
        {
            int right = Math.Min(Math.Min((int)Extent.width, Port.Width), damage.X + damage.Width);
            int bottom = Math.Min(Math.Min((int)Extent.height, Port.Height), damage.Y + damage.Height);
            int left = Math.Max(damage.X, 0), top = Math.Max(damage.Y, 0);
            if (right <= left || bottom <= top)
                return;
            byte* pixels = (byte*)Pixels[index];
            long start = Stopwatch.GetTimestamp();
            for (int y = top; y < bottom; y++)
                new ReadOnlySpan<uint>(pixels + (long)y * RowPitch + left * 4L, right - left).CopyTo(Port.Row(y)[left..]);
            _copyTicks += Stopwatch.GetTimestamp() - start;
            _copiedPixels += (long)(right - left) * (bottom - top);
            Port.Present(left, top, right - left, bottom - top);
        }

        private void Shown(int index, long at)
        {
            lock (_lock)
            {
                if (_shown >= 0 && _shown != index)
                    States[_shown] = SwapchainImageState.Available;
                States[index] = SwapchainImageState.Shown;
                _shown = index;
                _shownPresentId = Math.Max(_shownPresentId, _presentIds[index]);
                Surface.Showing = this;
                long latency = at - _presentedAt[index];
                _latencyTicks += latency;
                _maxLatency = Math.Max(_maxLatency, latency);
                if (_lastShownAt != 0)
                {
                    long ticks = at - _lastShownAt;
                    _intervalTicks += ticks;
                    _intervalSquares += ticks * ticks / 1000;      // stays within a long for intervals under seconds
                    double milliseconds = ticks * 1000.0 / Stopwatch.Frequency;
                    _minInterval = Math.Min(_minInterval, milliseconds);
                    _maxInterval = Math.Max(_maxInterval, milliseconds);
                }
                _lastShownAt = at;
                _frames++;
                Monitor.PulseAll(_lock);
            }
        }

        /// <summary>
        /// vkWaitForPresentKHR: waits up to <paramref name="timeoutNanoseconds"/> until a present with an id of at least
        /// <paramref name="presentId"/> was shown, which a newer shown present also satisfies (MAILBOX replaces). VK_TIMEOUT
        /// when none came; the swapchain's or the port's state when it can present no more.
        /// </summary>
        public VkResult WaitForPresent(ulong presentId, ulong timeoutNanoseconds)
        {
            long start = Stopwatch.GetTimestamp();
            long limit = timeoutNanoseconds == ulong.MaxValue ? long.MaxValue : (long)Math.Min(timeoutNanoseconds / 1_000_000, long.MaxValue);
            lock (_lock)
            {
                while (true)
                {
                    if (_shownPresentId >= (long)presentId)
                        return VkResult.VK_SUCCESS;
                    VkResult status = Status();
                    if (status < 0)
                        return status;
                    long waited = (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    if (waited >= limit)
                        return VkResult.VK_TIMEOUT;
                    // Bounded, so a lost port or device is noticed even if nothing pulses.
                    Monitor.Wait(_lock, (int)Math.Min(limit - waited, 100));
                }
            }
        }

        /// <summary>Tells the presenter to stop; images queued and not shown are dropped.</summary>
        public void Stop()
        {
            lock (_lock)
            {
                _closed = true;
                Monitor.PulseAll(_lock);
            }
        }

        /// <summary>
        /// Stops the presenter and waits up to <paramref name="timeout"/> for it: a show in progress ends with the device's
        /// answer or the driver's timeout, a wait for rendering within a slice.
        /// </summary>
        public void Close(TimeSpan timeout)
        {
            Stop();
            if (_presenter != null && !_presenter.Join(timeout))
                Console.WriteLine("vulkan: a swapchain's presenter did not stop within " + timeout.TotalSeconds + " s");
        }

        /// <summary>The swapchain's frames as the display saw them: count, the interval between shows, the time from present to shown.</summary>
        public string Report()
        {
            lock (_lock)
            {
                double frequency = Stopwatch.Frequency;
                long intervals = Math.Max(_frames - 1, 1);
                double mean = _intervalTicks / (double)intervals / frequency * 1000;
                double meanSquare = _intervalSquares * 1000.0 / intervals / frequency / frequency * 1e6;
                double spread = Math.Sqrt(Math.Max(meanSquare - mean * mean, 0));
                long frames = Math.Max(_frames, 1);
                return $"{Extent.width}x{Extent.height} ({(Scanout ? "blob scanout" : "copy")}{(Mailbox ? ", mailbox" : "")}): {_frames} frames shown" +
                       $"{(Mailbox ? $", {_replaced} replaced" : "")}, interval {mean:F2} ms " +
                       $"(sd {spread:F2}, min {(_frames > 1 ? _minInterval : 0):F2}, max {_maxInterval:F2}), show {_showTicks / (double)frames * 1000 / frequency:F2} ms" +
                       $"{(Scanout ? "" : $" (copying rows {_copyTicks / (double)frames * 1000 / frequency:F2} ms, {_copiedPixels * 100.0 / frames / Math.Max((long)Extent.width * Extent.height, 1):F0}% of the image)")}, " +
                       $"present to shown {_latencyTicks / (double)frames * 1000 / frequency:F2} ms (max {_maxLatency * 1000.0 / frequency:F2}), " +
                       $"{_errors} errors{(_lastError != null ? " (" + _lastError + ")" : "")}";
            }
        }
    }
}
