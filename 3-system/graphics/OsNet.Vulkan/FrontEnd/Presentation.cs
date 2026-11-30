using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using OsNet.Devices;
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
    /// fence of the presenting queue; a presenter loop (one per swapchain, its awaits pooled) waits for the display's next
    /// refresh, takes the image, waits for its fence, then shows it, which frees the one shown before it. A present to an
    /// idle swapchain is shown as soon as its rendering is done; the refresh rate only caps how often (Tech-Debt.md S41).
    /// FIFO queues every present; MAILBOX keeps one, a newer present replacing it, so the app is never paced. Acquiring
    /// takes an image that is neither queued nor shown (nor replaced and still rendering), so the image is free at once and
    /// its semaphore and fence need no GPU work; in FIFO it blocks when every image is queued or shown, which paces the app
    /// at the refresh rate.
    /// </summary>
    /// <remarks>Presenting and acquiring allocate nothing, but for an acquire stalled over a second, which logs; the loop's continuations run on the thread pool.</remarks>
    internal sealed class Swapchain(Device device, Surface surface, IPresentationPort port, VkExtent2D extent, VkFormat format, bool scanout, bool mailbox)
        : DeviceChild(device)
    {
        private readonly object _lock = new object();
        private readonly AsyncSignal _wake = new AsyncSignal();
        private Pacer _pacer;
        private Task _loop;
        private int[] _queue;
        private int _head, _count, _shown = -1;
        /// <summary>Where the presenter loop is, and the image it took (-1 none), for <see cref="DescribeLocked"/>.</summary>
        private volatile string _presenterStep = "idle";
        private volatile int _taken = -1;
        private ValueTask _show;
        private long[] _presentedAt;
        private bool _closed, _lost;
        private long _nextDue;
        private int _errors;
        private string _lastError;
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
        }

        public void Start()
        {
            PrepareWaitEvent(_lock);
            _pacer = new Pacer(_wake);
            _loop = Task.Run(Present);
        }

        /// <summary>
        /// Makes <paramref name="gate"/>'s wait event now: <c>System.Threading.Lock</c> makes it on its first contended wait,
        /// 120 B on the waiting thread, and the app and the presenter take the swapchain's lock thousands of times a second
        /// with MAILBOX, so an allocation-free frame would count it (Tech-Debt T21's pattern). Another thread tries the gate
        /// for a millisecond while this one holds it.
        /// </summary>
        private static void PrepareWaitEvent(object gate)
        {
            lock (gate)
            {
                var contender = new Thread(() =>
                {
                    if (Monitor.TryEnter(gate, 1))
                        Monitor.Exit(gate);
                }) { IsBackground = true, Name = "vulkan lock warm-up" };
                contender.Start();
                contender.Join();
            }
        }

        /// <summary>The presenter; if it fails, the swapchain is lost rather than leaving its app waiting for images forever.</summary>
        private async Task Present()
        {
            try
            {
                await PresentLoop();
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
                        _wake.Set();        // every image is busy: make sure the presenter is looking (it re-checks and waits again)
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

        /// <summary>Under the lock: each image's state (a replaced one's fence too), the one shown and the queue.</summary>
        private string DescribeLocked()
        {
            var text = new System.Text.StringBuilder(Mailbox ? "mailbox" : "fifo");
            for (int i = 0; i < States.Length; i++)
            {
                text.Append(i == 0 ? "; images " : ", ").Append(i).Append(' ').Append(States[i]);
                if (States[i] == SwapchainImageState.Replaced)
                    text.Append(" (rendering ").Append(Fences[i].Signal.Status).Append(')');
            }
            return text.Append("; shown ").Append(_shown).Append(", queued ").Append(_count).Append("; presenter: ").Append(_presenterStep)
                .Append(_taken >= 0 ? $" (image {_taken}, rendering {Fences[_taken].Signal.Status})" : "").Append("; show ").Append(ShowState())
                .Append("; pool: ").Append(ThreadPool.PendingWorkItemCount).Append(" items pending, ").Append(ThreadPool.ThreadCount).Append(" threads")
                .Append("; status ").Append(Status()).ToString();
        }

        /// <summary>The awaited show's state: completed with its continuation not run is the thread pool's matter, not the device's.</summary>
        private string ShowState()
        {
            try
            {
                return _show.IsCompleted ? "completed" : "pending";
            }
            catch (InvalidOperationException)
            {
                return "consumed";
            }
        }

        public bool IsAcquired(uint index)
        {
            lock (_lock)
                return index < States.Length && States[index] == SwapchainImageState.Acquired;
        }

        /// <summary>
        /// Queues an acquired image, whose fence the presenting queue signals once its rendering is done. In MAILBOX it
        /// replaces the image queued before it, if the presenter has not taken that one yet.
        /// </summary>
        public void Queue(uint index)
        {
            lock (_lock)
            {
                if (Mailbox && _count > 0)
                {
                    States[_queue[_head]] = SwapchainImageState.Replaced;
                    _head = (_head + 1) % _queue.Length;
                    _count--;
                    _replaced++;
                    Monitor.PulseAll(_lock);
                }
                States[index] = SwapchainImageState.Queued;
                _presentedAt[index] = Stopwatch.GetTimestamp();
                _queue[(_head + _count) % _queue.Length] = (int)index;
                _count++;
            }
            _wake.Set();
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

        private async Task PresentLoop()
        {
            long interval = Stopwatch.Frequency * 1000 / Math.Max(Port.RefreshMillihertz, 1000);
            while (true)
            {
                bool queued;
                lock (_lock)
                {
                    if (_closed)
                        return;
                    queued = _count > 0;
                }
                if (!queued)
                {
                    _presenterStep = "waiting for a present";
                    await _wake.WaitAsync();
                    continue;
                }
                // Paced before the image is taken, so in MAILBOX the newest present at the refresh is the one shown.
                long now = Stopwatch.GetTimestamp();
                if (_nextDue != 0 && now < _nextDue - Stopwatch.Frequency / 1000)
                {
                    _pacer.WakeAt(_nextDue);
                    _presenterStep = "pacing";
                    await _wake.WaitAsync();
                    continue;
                }
                int index;
                lock (_lock)
                {
                    if (_count == 0)
                        continue;
                    index = _queue[_head];
                    _head = (_head + 1) % _queue.Length;
                    _count--;
                    _taken = index;
                }
                IGpuFence fence = Fences[index].Signal;
                if (fence.Status == GpuWait.Timeout)
                {
                    try
                    {
                        _presenterStep = "waiting for the taken image's rendering";
                        await fence.WaitAsync();
                    }
                    catch (Exception)
                    {
                        // Device loss: the status says so below.
                    }
                }
                if (fence.Status == GpuWait.Lost)
                {
                    lock (_lock)
                    {
                        _lost = true;
                        Monitor.PulseAll(_lock);
                        return;
                    }
                }
                now = Stopwatch.GetTimestamp();
                // A timeline at the refresh rate: late frames start it again rather than bunch up.
                _nextDue = _nextDue == 0 || now - _nextDue > interval ? now + interval : _nextDue + interval;
                try
                {
                    _presenterStep = "showing the taken image";
                    if (Scanout)
                    {
                        _show = Port.ShowAsync(Buffers[index]);
                        await _show;
                    }
                    else
                        Copy(index);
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

        private unsafe void Copy(int index)
        {
            int width = Math.Min((int)Extent.width, Port.Width), height = Math.Min((int)Extent.height, Port.Height);
            byte* pixels = (byte*)Pixels[index];
            long start = Stopwatch.GetTimestamp();
            for (int y = 0; y < height; y++)
                new ReadOnlySpan<uint>(pixels + (long)y * RowPitch, width).CopyTo(Port.Row(y));
            _copyTicks += Stopwatch.GetTimestamp() - start;
            Port.Present(0, 0, width, height);
        }

        private void Shown(int index, long at)
        {
            lock (_lock)
            {
                if (_shown >= 0 && _shown != index)
                    States[_shown] = SwapchainImageState.Available;
                States[index] = SwapchainImageState.Shown;
                _shown = index;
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

        /// <summary>Tells the presenter to stop; images queued and not shown are dropped.</summary>
        public void Stop()
        {
            lock (_lock)
            {
                _closed = true;
                Monitor.PulseAll(_lock);
            }
            _wake.Set();
        }

        /// <summary>Stops the presenter and waits up to <paramref name="timeout"/> for it (a fence it awaits ends with the device).</summary>
        public void Close(TimeSpan timeout)
        {
            Stop();
            if (_loop != null && !_loop.Wait(timeout))
                Console.WriteLine("vulkan: a swapchain's presenter did not stop within " + timeout.TotalSeconds + " s");
            _pacer?.Dispose();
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
                       $"{(Scanout ? "" : $" (copying rows {_copyTicks / (double)frames * 1000 / frequency:F2} ms)")}, " +
                       $"present to shown {_latencyTicks / (double)frames * 1000 / frequency:F2} ms (max {_maxLatency * 1000.0 / frequency:F2}), " +
                       $"{_errors} errors{(_lastError != null ? " (" + _lastError + ")" : "")}";
            }
        }
    }

    /// <summary>
    /// Sets a signal at a given time, from a thread of its own that sleeps until then: the kernel's sleep, not a
    /// System.Threading.Timer, whose one lost firing would leave the presenter, and the app acquiring, waiting forever
    /// (seen once in GPU-Plan V4's testing). Allocates nothing per request.
    /// </summary>
    internal sealed class Pacer : IDisposable
    {
        private readonly object _lock = new object();
        private readonly AsyncSignal _signal;
        private long _due;
        private bool _stopped;

        public Pacer(AsyncSignal signal)
        {
            _signal = signal;
            new Thread(Run) { IsBackground = true, Name = "swapchain pacer" }.Start();
        }

        /// <summary>Sets the signal at <paramref name="timestamp"/> (<see cref="Stopwatch"/> ticks), replacing an earlier request.</summary>
        public void WakeAt(long timestamp)
        {
            lock (_lock)
            {
                _due = timestamp;
                Monitor.Pulse(_lock);
            }
        }

        private void Run()
        {
            while (true)
            {
                long due;
                lock (_lock)
                {
                    while (_due == 0 && !_stopped)
                        Monitor.Wait(_lock);
                    if (_stopped)
                        return;
                    due = _due;
                    _due = 0;
                }
                long milliseconds = (due - Stopwatch.GetTimestamp()) * 1000 / Stopwatch.Frequency;
                if (milliseconds > 0)
                    Thread.Sleep((int)milliseconds);
                _signal.Set();
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                _stopped = true;
                Monitor.Pulse(_lock);
            }
        }
    }

    /// <summary>An auto-reset signal one consumer awaits; reused, so awaiting it allocates nothing.</summary>
    internal sealed class AsyncSignal : IValueTaskSource
    {
        private readonly Lock _lock = new Lock();
        private ManualResetValueTaskSourceCore<bool> _core = new ManualResetValueTaskSourceCore<bool> { RunContinuationsAsynchronously = true };
        private bool _set, _waiting;

        public ValueTask WaitAsync()
        {
            lock (_lock)
            {
                if (_set)
                {
                    _set = false;
                    return default;
                }
                _waiting = true;
                return new ValueTask(this, _core.Version);
            }
        }

        public void Set()
        {
            lock (_lock)
            {
                if (!_waiting)
                {
                    _set = true;
                    return;
                }
                _waiting = false;
                _core.SetResult(true);
            }
        }

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object> continuation, object state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);

        public void GetResult(short token)
        {
            _core.GetResult(token);
            lock (_lock)
                _core.Reset();
        }
    }
}
