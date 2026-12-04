using System;
using System.Collections.Generic;
using System.Threading;
using OsNet.Devices;
using OsNet.Drivers.Input;

namespace OsNet.Host
{
    /// <summary>
    /// The input port's host side (Input-Plan.md §3.3): drivers post events here, and they go to the newest open queue
    /// while the screen is lent; otherwise keys type into the console (characters, and ANSI sequences for the editing
    /// keys, which the line editor reads as a serial terminal's) and pointer events are dropped. A key's
    /// release goes where its press went, and only there; a queue that loses the events while keys it got are down gets
    /// their releases then.
    /// </summary>
    /// <remarks>
    /// While the screen is lent, events go to the newest queue of the app that holds the screen (<see cref="ScreenOwner"/>,
    /// System-UI-Plan.md U5.3), and to none if it opened none: a system UI the screen was handed over from gets no keys.
    /// Without an owner known (0), the newest queue takes them, as in U2. Ctrl+Alt+Backspace is the host's own: it goes
    /// to <see cref="ReturnRequested"/>, never to a queue.
    /// </remarks>
    /// <param name="isLent">Whether an app has the screen now (ScreenService.IsLent).</param>
    /// <param name="mode">The screen's size, which absolute pointers span and relative ones are kept within.</param>
    /// <param name="console">Types a character into the console; null drops what no queue takes (tests).</param>
    internal sealed class InputService(Func<bool> isLent, Func<(int Width, int Height)> mode, Action<char> console = null) : IInputSink
    {
        private const int Keys = 256;

        private readonly object _lock = new object();
        private readonly List<InputQueue> _queues = new List<InputQueue>();
        private readonly InputQueue[] _pressedBy = new InputQueue[Keys];
        private readonly KeyModifiers[] _pressedModifiers = new KeyModifiers[Keys];

        private KeyModifiers _modifiers;
        private int _x, _y;
        private KeyboardLayout _layout = KeyboardLayout.Load("us") ?? KeyboardLayout.None;
        private int _dead;                                          // a dead key's character, waiting for the next key
        private bool _returnHeld;                                   // the return chord's Backspace is down

        public string Layout => _layout.Name;

        /// <summary>The layout keys type through now (the virtual HID finds a character's key in it).</summary>
        internal KeyboardLayout KeyboardLayout => _layout;

        /// <summary>The screen's size in pixels, which absolute pointers span.</summary>
        internal (int Width, int Height) ScreenSize => mode();

        /// <summary>The app holding the screen (ScreenService.Owner); 0 when unknown.</summary>
        public Func<int> ScreenOwner { get; init; } = () => 0;

        /// <summary>The app on whose behalf a queue is opened (OsNet.Runtime.App.CurrentId in the host).</summary>
        public Func<int> CurrentApp { get; init; } = () => 0;

        /// <summary>Ctrl+Alt+Backspace was pressed: the screen goes back to whatever held it before, or to the console.</summary>
        public Action ReturnRequested { get; set; }

        /// <summary>Caps Lock or Num Lock changed (keyboards show them on their LEDs); raised under the service's lock.</summary>
        public event Action<KeyModifiers> LocksChanged;

        /// <summary>The pointer moved to this position in screen pixels (the cursor follows it); raised under the service's lock.</summary>
        public event Action<int, int> PointerMoved;

        /// <summary>The image <see cref="Cursor"/> gives may have changed: where events go, or its holder's image; raised under the service's lock.</summary>
        public event Action CursorChanged;

        /// <summary>
        /// The pointer's image: that of the queue events go to while the screen is lent, null (the system's arrow) otherwise.
        /// The screen's lending is not watched: a lease taken or returned shows on the next move, or when a queue opens or closes.
        /// </summary>
        public PointerCursor Cursor
        {
            get
            {
                lock (_lock)
                    return Target()?.Cursor;
            }
        }

        /// <summary>The layout to start with (configuration Input:Layout, e.g. input.layout=de on the kernel command line); US when unset or unknown.</summary>
        public string InitialLayout
        {
            init
            {
                if (value != null)
                    SetLayout(value);
            }
        }

        /// <summary>The host's: called after each switch to another layout, with its name (the settings store's bridge, <c>input.layout</c>).</summary>
        public Action<string> LayoutSet { get; set; }

        /// <summary>Switches the layout keys type through; false when there is no layout of that name.</summary>
        public bool SetLayout(string name)
        {
            KeyboardLayout layout = KeyboardLayout.Load(name);
            if (layout == null)
                return false;
            bool changed;
            lock (_lock)
            {
                changed = _layout.Name != layout.Name;
                _layout = layout;
                _dead = 0;
            }
            if (changed)
                LayoutSet?.Invoke(layout.Name);
            return true;
        }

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
                KeyModifiers lockBefore = _modifiers & (KeyModifiers.CapsLock | KeyModifiers.NumLock);
                if (down && usage == 0x39)
                    _modifiers ^= KeyModifiers.CapsLock;
                if (down && usage == 0x53)
                    _modifiers ^= KeyModifiers.NumLock;
                if ((_modifiers & (KeyModifiers.CapsLock | KeyModifiers.NumLock)) != lockBefore)
                    LocksChanged?.Invoke(_modifiers);
                NamedKey key = KeyUsages.Name(usage);
                int text = 0;
                if (down && key == NamedKey.Character && (_modifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) == 0)
                {
                    text = _layout.Text(usage, (_modifiers & KeyModifiers.Shift) != 0, (_modifiers & KeyModifiers.AltGraph) != 0,
                        (_modifiers & KeyModifiers.CapsLock) != 0);
                    if (text < 0)
                    {
                        (_dead, key, text) = (-text, NamedKey.Dead, 0);
                    }
                    else if (_dead != 0 && text != 0)
                    {
                        text = KeyboardLayout.Compose(_dead, text);
                        _dead = 0;
                    }
                }
                else if (down && key == NamedKey.Character)
                {
                    // A chord (Ctrl+W): the character the key names on the layout, as a browser's KeyboardEvent.key, so an
                    // app matches its shortcuts by layout; a dead key's names nothing, and no sequence starts or ends.
                    text = Math.Max(0, _layout.Text(usage, (_modifiers & KeyModifiers.Shift) != 0, altGraph: false, capsLock: false));
                }
                var inputEvent = new InputEvent(down ? InputEventKind.KeyDown : InputEventKind.KeyUp, System.Diagnostics.Stopwatch.GetTimestamp())
                {
                    Code = usage,
                    Key = key,
                    Text = text,
                    Modifiers = _modifiers,
                };
                Post(inputEvent);
                Repeat(inputEvent, modifier != KeyModifiers.None || usage is 0x39 or 0x53 or 0x47 || key == NamedKey.Dead);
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
                PointerMoved?.Invoke(_x, _y);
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
                InputQueue target = Target();
                if (inputEvent.IsKey && inputEvent.Code < Keys && (IsReturnChord(inputEvent) || (_returnHeld && inputEvent.Key == NamedKey.Backspace)))
                {
                    // Once per press: the key's repeats and its release are the chord's too.
                    bool down = inputEvent.Kind == InputEventKind.KeyDown;
                    if (down && !_returnHeld)
                        ReturnRequested?.Invoke();
                    _returnHeld = down;
                    return;
                }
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
                    if (console != null && inputEvent.Kind == InputEventKind.KeyDown)
                        Type(inputEvent);
                    return;
                }
                target.Enqueue(inputEvent);
                Delivered++;
            }
        }

        /// <summary>Where events go now: the screen owner's newest queue while the screen is lent (any newest without a known owner); null otherwise.</summary>
        private InputQueue Target()
        {
            if (!isLent() || _queues.Count == 0)
                return null;
            int owner = ScreenOwner();
            if (owner == 0)
                return _queues[^1];
            for (int i = _queues.Count - 1; i >= 0; i--)
            {
                if (_queues[i].Owner == owner)
                    return _queues[i];
            }
            return null;
        }

        private static bool IsReturnChord(in InputEvent e)
            => e.Key == NamedKey.Backspace && (e.Modifiers & (KeyModifiers.Control | KeyModifiers.Alt)) == (KeyModifiers.Control | KeyModifiers.Alt);

        /// <summary>A key no app takes, typed into the console: its text, a control character, or an editing key's ANSI sequence.</summary>
        private void Type(in InputEvent e)
        {
            if ((e.Modifiers & KeyModifiers.Control) != 0 && e.Key == NamedKey.Character)
            {
                int plain = _layout.Text(e.Code, shift: false, altGraph: false, capsLock: false);
                if (plain is >= 'a' and <= 'z')
                    console((char)(plain - 'a' + 1));           // Ctrl+C is 0x03
                else if (plain == '\\')
                    console('\x1C');                            // the nucleus's thread dump
                return;
            }
            string sequence = e.Key switch
            {
                NamedKey.ArrowUp => "\x1b[A",
                NamedKey.ArrowDown => "\x1b[B",
                NamedKey.ArrowRight => "\x1b[C",
                NamedKey.ArrowLeft => "\x1b[D",
                NamedKey.Home => "\x1b[H",
                NamedKey.End => "\x1b[F",
                NamedKey.Delete => "\x1b[3~",
                NamedKey.Enter => "\n",
                NamedKey.Backspace => "\b",
                NamedKey.Tab => "\t",
                _ => null,
            };
            if (sequence != null)
            {
                foreach (char c in sequence)
                    console(c);
            }
            else if (e.Text is > 0 and < 0x10000 && (e.Modifiers & (KeyModifiers.Alt | KeyModifiers.Meta)) == 0)
                console((char)e.Text);
        }

        // ---- repeat (Input-Plan.md §4): the host's, the same for every device ----

        /// <summary>Delay before a held key repeats, and the interval between repeats.</summary>
        public int RepeatDelayMilliseconds { get; set; } = 500;
        public int RepeatIntervalMilliseconds { get; set; } = 33;

        private InputEvent _repeating;
        private long _repeatDue;
        private Thread _repeater;

        /// <summary>A key pressed starts repeating (unless <paramref name="never"/>: modifiers, lock keys, dead keys); its release, or another key, stops it.</summary>
        private void Repeat(in InputEvent inputEvent, bool never)
        {
            if (inputEvent.Kind == InputEventKind.KeyUp)
            {
                if (_repeating.Code == inputEvent.Code)
                    _repeating = default;
                return;
            }
            if (never)
                return;
            _repeating = inputEvent with { Repeat = true };
            _repeatDue = Environment.TickCount64 + RepeatDelayMilliseconds;
            if (_repeater == null)
            {
                _repeater = new Thread(RepeatLoop) { IsBackground = true, Name = "key repeat" };
                _repeater.Start();
            }
            Monitor.PulseAll(_lock);
        }

        private void RepeatLoop()
        {
            lock (_lock)
            {
                while (true)
                {
                    if (_repeating.Code == 0)
                    {
                        Monitor.Wait(_lock);
                        continue;
                    }
                    long wait = _repeatDue - Environment.TickCount64;
                    if (wait > 0)
                    {
                        Monitor.Wait(_lock, (int)wait);
                        continue;
                    }
                    Post(_repeating with { Timestamp = System.Diagnostics.Stopwatch.GetTimestamp() });
                    _repeatDue += RepeatIntervalMilliseconds;
                }
            }
        }

        /// <summary>Releases every key down, where its press went (a device lost releases); the modifiers go up with them.</summary>
        public void ReleaseAllKeys()
        {
            lock (_lock)
            {
                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                for (int code = 0; code < Keys; code++)
                {
                    if (_pressedBy[code] is { } queue)
                    {
                        _pressedBy[code] = null;
                        queue.Enqueue(new InputEvent(InputEventKind.KeyUp, now) { Code = (ushort)code });
                    }
                }
                _modifiers &= KeyModifiers.CapsLock | KeyModifiers.NumLock;
                _repeating = default;
            }
        }

        public IInputQueue Open()
        {
            var queue = new InputQueue(this) { Owner = CurrentApp() };
            lock (_lock)
            {
                if (_queues.Count > 0)
                    Release(_queues[^1]);
                _queues.Add(queue);
                CursorChanged?.Invoke();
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
                CursorChanged?.Invoke();
            }
        }

        internal void SetCursor(InputQueue queue, PointerCursor cursor)
        {
            lock (_lock)
            {
                queue.Cursor = cursor;
                if (Target() == queue)
                    CursorChanged?.Invoke();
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

        /// <summary>Set under the service's lock.</summary>
        internal PointerCursor Cursor;

        /// <summary>The app that opened it (0: the host's own, or unknown).</summary>
        internal int Owner { get; init; }

        public void SetCursor(PointerCursor cursor) => service.SetCursor(this, cursor);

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

        public string Layout => service.Layout;

        public IReadOnlyList<string> Layouts => OsNet.Drivers.Input.KeyboardLayout.Available;

        public bool SetLayout(string name) => service.SetLayout(name);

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
