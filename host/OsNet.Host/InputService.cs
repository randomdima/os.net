using System;
using System.Collections.Generic;
using System.Threading;
using OsNet.Devices;
using OsNet.Drivers.Input;

namespace OsNet.Host
{
    /// <summary>
    /// The input port's host side (Input-Plan.md §3.3): drivers post events here, and they go to the newest open queue
    /// while the screen is lent, else to the console (Input-Plan I3; until then they are counted and dropped). A key's
    /// release goes where its press went, and only there; a queue that loses the events while keys it got are down gets
    /// their releases then.
    /// </summary>
    /// <remarks>
    /// U2 routes by "newest open queue while lent", not by which app holds the lease: one app shows UI at a time, and a
    /// Vulkan swapchain's lease is the front end's, not the app's object. U5's app isolation ties them exactly.
    /// </remarks>
    /// <param name="isLent">Whether an app has the screen now (ScreenService.IsLent).</param>
    /// <param name="mode">The screen's size, which absolute pointers span and relative ones are kept within.</param>
    internal sealed class InputService(Func<bool> isLent, Func<(int Width, int Height)> mode) : IInputSink
    {
        private const int Keys = 256;

        private readonly object _lock = new object();
        private readonly List<InputQueue> _queues = new List<InputQueue>();
        private readonly InputQueue[] _pressedBy = new InputQueue[Keys];
        private readonly KeyModifiers[] _pressedModifiers = new KeyModifiers[Keys];

        private KeyModifiers _modifiers;
        private int _x, _y;

        public long Delivered { get; private set; }

        public KeyModifiers Modifiers => _modifiers;
        public (int X, int Y) Pointer => (_x, _y);

        // ---- from drivers (IInputSink): device-independent state, then events ----

        public void Key(ushort usage, bool down)
        {
            KeyModifiers modifier = KeyUsages.Modifier(usage);
            lock (_lock)
            {
                if (modifier != KeyModifiers.None)
                    _modifiers = down ? _modifiers | modifier : _modifiers & ~modifier;
                Post(new InputEvent(down ? InputEventKind.KeyDown : InputEventKind.KeyUp, System.Diagnostics.Stopwatch.GetTimestamp())
                {
                    Code = usage,
                    Key = KeyUsages.Name(usage),
                    Modifiers = _modifiers,
                });
            }
        }

        public void PointerAbsolute(float x, float y)
        {
            (int width, int height) = mode();
            lock (_lock)
                MoveTo((int)MathF.Round(x * Math.Max(width - 1, 0)), (int)MathF.Round(y * Math.Max(height - 1, 0)), width, height);
        }

        /// <summary>Devices report on threads of their own: the position a move starts from is read under the lock.</summary>
        public void PointerRelative(int dx, int dy)
        {
            (int width, int height) = mode();
            lock (_lock)
                MoveTo(_x + dx, _y + dy, width, height);
        }

        private void MoveTo(int x, int y, int width, int height)
        {
            {
                (_x, _y) = (Math.Clamp(x, 0, Math.Max(width - 1, 0)), Math.Clamp(y, 0, Math.Max(height - 1, 0)));
                Post(new InputEvent(InputEventKind.PointerMove, System.Diagnostics.Stopwatch.GetTimestamp()) { X = _x, Y = _y, Modifiers = _modifiers });
            }
        }

        public void Button(PointerButton button, bool down)
        {
            lock (_lock)
                Post(new InputEvent(down ? InputEventKind.ButtonDown : InputEventKind.ButtonUp, System.Diagnostics.Stopwatch.GetTimestamp())
                {
                    Button = button, X = _x, Y = _y, Modifiers = _modifiers,
                });
        }

        public void Wheel(int dx, int dy)
        {
            lock (_lock)
                Post(new InputEvent(InputEventKind.Wheel, System.Diagnostics.Stopwatch.GetTimestamp()) { DeltaX = dx, DeltaY = dy, X = _x, Y = _y, Modifiers = _modifiers });
        }

        /// <summary>Events with nowhere to go: no queue open, or the screen not lent (the console's, from I3).</summary>
        public long Unrouted { get; private set; }

        public int OpenQueues
        {
            get
            {
                lock (_lock)
                    return _queues.Count;
            }
        }

        /// <summary>Takes an event from a driver (any thread).</summary>
        public void Post(in InputEvent inputEvent)
        {
            lock (_lock)
            {
                InputQueue target = isLent() && _queues.Count > 0 ? _queues[^1] : null;
                if (inputEvent.IsKey && inputEvent.Code < Keys)
                {
                    if (inputEvent.Kind == InputEventKind.KeyUp)
                    {
                        // The release goes where the press did; with no press on record (released already when focus
                        // moved, or pressed while nothing listened) it goes nowhere, so no queue sees a stray release.
                        target = _pressedBy[inputEvent.Code];
                        _pressedBy[inputEvent.Code] = null;
                    }
                    else if (target != null)
                    {
                        _pressedBy[inputEvent.Code] = target;
                        _pressedModifiers[inputEvent.Code] = inputEvent.Modifiers;
                    }
                }
                if (target == null)
                {
                    Unrouted++;
                    return;
                }
                target.Enqueue(inputEvent);
                Delivered++;
            }
        }

        public IInputQueue Open()
        {
            var queue = new InputQueue(this);
            lock (_lock)
            {
                if (_queues.Count > 0)
                    Release(_queues[^1]);
                _queues.Add(queue);
            }
            return queue;
        }

        internal void Close(InputQueue queue)
        {
            lock (_lock)
            {
                _queues.Remove(queue);
                for (int code = 0; code < Keys; code++)
                {
                    if (_pressedBy[code] == queue)
                        _pressedBy[code] = null;
                }
            }
        }

        /// <summary>The keys <paramref name="queue"/> holds down are released to it: it is no longer where events go.</summary>
        private void Release(InputQueue queue)
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            for (int code = 0; code < Keys; code++)
            {
                if (_pressedBy[code] != queue)
                    continue;
                _pressedBy[code] = null;
                queue.Enqueue(new InputEvent(InputEventKind.KeyUp, now) { Code = (ushort)code, Modifiers = _pressedModifiers[code] });
            }
        }
    }

    /// <summary>A ring of events and a monitor to wait on; full, it drops the oldest.</summary>
    internal sealed class InputQueue(InputService service) : IInputQueue
    {
        private const int Capacity = 512;

        private readonly InputEvent[] _ring = new InputEvent[Capacity];
        private readonly object _lock = new object();
        private int _head, _count;
        private long _dropped;
        private bool _closed;

        public long Dropped => Interlocked.Read(ref _dropped);

        internal void Enqueue(in InputEvent inputEvent)
        {
            lock (_lock)
            {
                if (_closed)
                    return;
                if (_count == Capacity)
                {
                    _head = (_head + 1) % Capacity;
                    _count--;
                    Interlocked.Increment(ref _dropped);
                }
                _ring[(_head + _count) % Capacity] = inputEvent;
                _count++;
                Monitor.Pulse(_lock);
            }
        }

        public bool TryRead(out InputEvent inputEvent)
        {
            lock (_lock)
            {
                if (_count == 0)
                {
                    inputEvent = default;
                    return false;
                }
                inputEvent = _ring[_head];
                _head = (_head + 1) % Capacity;
                _count--;
                return true;
            }
        }

        public bool Wait(int milliseconds)
        {
            lock (_lock)
            {
                if (_count > 0 || _closed)
                    return _count > 0;
                Monitor.Wait(_lock, milliseconds);
                return _count > 0;
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_closed)
                    return;
                _closed = true;
                Monitor.PulseAll(_lock);
            }
            service.Close(this);
        }
    }

    /// <summary>An app's view of the input port: the queues it opened close with its scope.</summary>
    internal sealed class AppInput(InputService service) : IInput, IDisposable
    {
        private readonly List<IInputQueue> _queues = new List<IInputQueue>();

        public IInputQueue Open()
        {
            IInputQueue queue = service.Open();
            lock (_queues)
                _queues.Add(queue);
            return queue;
        }

        public void Dispose()
        {
            lock (_queues)
            {
                foreach (IInputQueue queue in _queues)
                    queue.Dispose();
                _queues.Clear();
            }
        }
    }
}
