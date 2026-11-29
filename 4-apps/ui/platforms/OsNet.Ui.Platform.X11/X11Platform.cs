using System.Diagnostics;
using System.Text;
using OsNet.Ui.Vulkan;

namespace OsNet.Ui.Platform.X11;

/// <summary>
/// An X11 window (Cross-Platform-Plan.md §9) through libxcb: Vulkan presents to it through VK_KHR_xcb_surface, the window
/// manager draws its frame, and its close comes as WM_DELETE_WINDOW. Input is the core protocol's. Keys are read through the
/// core keyboard mapping, so no XKB extension is needed, and the server's auto-repeat is folded into repeated presses.
/// Cursors come from the core cursor font. Everything runs on the UI thread, inside <see cref="Wait"/>.
/// </summary>
public sealed unsafe class X11Platform : UiPlatform
{
    private void* _connection;
    private uint _window, _root, _font;
    private uint _wmProtocols, _wmDeleteWindow;
    private int _fd;
    private UiSurface _surface;
    private (int Width, int Height) _size;
    private bool _mapped = true, _focused = true, _lost;
    private IUiInputSink _sink;
    private int _pointerX, _pointerY;
    private byte _minKeycode;
    private int _keysymsPerKeycode;
    private uint[] _keymap = [];
    private readonly Dictionary<UiCursor, uint> _cursors = new Dictionary<UiCursor, uint>();
    private byte* _pending;

    public override string Name => "X11";

    public override UiSurface Surface => _surface;

    /// <summary>The window's size; 0×0 while it is minimised (unmapped), when nothing is drawn.</summary>
    public override (int Width, int Height) Size => _mapped ? _size : (0, 0);

    public override UiWindowState State => _focused ? UiWindowState.Active : UiWindowState.None;

    public override IReadOnlyList<UiRequirement> Check()
    {
        LinuxPackages.Family family = LinuxPackages.Current;
        bool xcb = LinuxPackages.Loads(Xcb.Library);
        return
        [
            xcb ? UiRequirement.Met("libxcb", Xcb.Library)
                : new UiRequirement("libxcb", UiRequirementState.Missing, $"{Xcb.Library} is not installed", LinuxPackages.Install("xcb", family)),
            !xcb || Reachable() ? UiRequirement.Met("an X server", Environment.GetEnvironmentVariable("DISPLAY"))
                : new UiRequirement("an X server", UiRequirementState.Missing, $"cannot connect to the X server {Environment.GetEnvironmentVariable("DISPLAY")}",
                    "run the app from a terminal of the desktop session, whose DISPLAY is right"),
            LinuxPackages.Loads("libxkbcommon.so.0") ? UiRequirement.Met("libxkbcommon", "libxkbcommon.so.0")
                : new UiRequirement("libxkbcommon", UiRequirementState.Missing, "libxkbcommon.so.0 is not installed (it turns keys into text)", LinuxPackages.Install("xkbcommon", family)),
        ];
    }

    private static bool Reachable()
    {
        void* connection = Xcb.Connect(null, null);
        bool reached = Xcb.ConnectionHasError(connection) == 0;
        Xcb.Disconnect(connection);
        return reached;
    }

    public override string Open(string app, int width, int height)
    {
        int screenNumber;
        _connection = Xcb.Connect(null, &screenNumber);
        if (Xcb.ConnectionHasError(_connection) != 0)
            return $"no display: cannot connect to the X server {Environment.GetEnvironmentVariable("DISPLAY")}";
        byte* setup = Xcb.GetSetup(_connection);
        Xcb.ScreenIterator screens = Xcb.SetupRootsIterator(setup);
        for (int i = 0; i < screenNumber && screens.Rem > 0; i++)
            Xcb.ScreenNext(&screens);
        _root = *(uint*)screens.Data;                       // xcb_screen_t.root
        _minKeycode = setup[34];                            // xcb_setup_t.min_keycode, max_keycode
        LoadKeymap(setup[34], setup[35]);

        _window = Xcb.GenerateId(_connection);
        uint events = Xcb.EventMaskKeys | Xcb.EventMaskButtons | Xcb.EventMaskEnterLeave | Xcb.EventMaskMotion | Xcb.EventMaskStructure | Xcb.EventMaskFocus;
        Xcb.CreateWindow(_connection, 0, _window, _root, 0, 0, (ushort)width, (ushort)height, 0, 1, 0, Xcb.CwEventMask, &events);
        _size = (width, height);
        Title = app;
        uint utf8 = Atom("UTF8_STRING");
        SetProperty(Atom("_NET_WM_NAME"), utf8, Encoding.UTF8.GetBytes(app));
        SetProperty(39, 31, Encoding.UTF8.GetBytes(app));                         // WM_NAME, STRING
        SetProperty(67, 31, Encoding.UTF8.GetBytes(app + "\0" + app + "\0"));     // WM_CLASS: instance, class
        _wmProtocols = Atom("WM_PROTOCOLS");
        _wmDeleteWindow = Atom("WM_DELETE_WINDOW");
        uint delete = _wmDeleteWindow;
        Xcb.ChangeProperty(_connection, 0, _window, _wmProtocols, 4, 32, 1, &delete);   // ATOM
        Xcb.MapWindow(_connection, _window);
        Xcb.Flush(_connection);
        _fd = Xcb.GetFileDescriptor(_connection);
        _surface = UiSurface.Xcb((nint)_connection, _window);
        StopOnSignals();
        return null;
    }

    public override bool Wait(int milliseconds, IUiInputSink input)
    {
        _sink = input;
        Xcb.Flush(_connection);
        if (!Drain())
        {
            var poll = new Libc.PollFd { Fd = _fd, Events = Libc.PollIn };
            Libc.Poll(&poll, 1, milliseconds);
            Drain();
        }
        if (!_lost && Xcb.ConnectionHasError(_connection) != 0)
        {
            _lost = true;
            Console.WriteLine("x11: the connection to the X server failed: stopping");
            RequestStop();
        }
        _sink = null;
        return true;
    }

    /// <summary>Handles every event that came; whether there was one.</summary>
    private bool Drain()
    {
        bool any = false;
        while (Next() is var e && e != null)
        {
            any = true;
            try
            {
                Handle(e);
            }
            finally
            {
                Libc.Free(e);
            }
        }
        return any;
    }

    private byte* Next()
    {
        byte* e = _pending;
        _pending = null;
        return e != null ? e : Xcb.PollForEvent(_connection);
    }

    private void Handle(byte* e)
    {
        switch (e[0] & 0x7f)
        {
            case Xcb.KeyPress:
                Key(e[1], *(ushort*)(e + 28), down: true);
                break;
            case Xcb.KeyRelease:
            {
                // The server's auto-repeat is a release and a press at the same time: a repeat, not a release.
                byte* next = Xcb.PollForEvent(_connection);
                if (next != null && (next[0] & 0x7f) == Xcb.KeyPress && next[1] == e[1] && *(uint*)(next + 4) == *(uint*)(e + 4))
                {
                    Libc.Free(next);
                    Key(e[1], *(ushort*)(e + 28), down: true);
                    break;
                }
                _pending = next;
                Key(e[1], *(ushort*)(e + 28), down: false);
                break;
            }
            case Xcb.ButtonPress:
            case Xcb.ButtonRelease:
                Button(e[1], (e[0] & 0x7f) == Xcb.ButtonPress, *(short*)(e + 24), *(short*)(e + 26));
                break;
            case Xcb.MotionNotify:
            case Xcb.EnterNotify:
                (_pointerX, _pointerY) = (*(short*)(e + 24), *(short*)(e + 26));
                _sink?.Taken(Stopwatch.GetTimestamp());
                _sink?.PointerMove(_pointerX, _pointerY);
                break;
            case Xcb.LeaveNotify:
                _sink?.PointerLeave();
                break;
            case Xcb.FocusIn:
                _focused = true;
                break;
            case Xcb.FocusOut:
                _focused = false;
                break;
            case Xcb.ConfigureNotify when *(uint*)(e + 8) == _window:
                _size = (*(ushort*)(e + 20), *(ushort*)(e + 22));
                break;
            case Xcb.MapNotify:
                _mapped = true;
                break;
            case Xcb.UnmapNotify:
                _mapped = false;
                break;
            case Xcb.ClientMessage when *(uint*)(e + 8) == _wmProtocols && *(uint*)(e + 12) == _wmDeleteWindow:
                RequestStop();
                break;
            case Xcb.MappingNotify when e[4] == 1:          // MappingKeyboard
                LoadKeymap(_minKeycode, Xcb.GetSetup(_connection)[35]);
                break;
        }
    }

    private void Key(byte keycode, uint state, bool down)
    {
        int row = (keycode - _minKeycode) * _keysymsPerKeycode;
        if (_sink == null || row < 0 || row + _keysymsPerKeycode > _keymap.Length)
            return;
        uint keysym = X11Keys.KeysymFor(_keymap.AsSpan(row, _keysymsPerKeycode), state);
        _sink.Taken(Stopwatch.GetTimestamp());
        _sink.Key(Keysyms.KeyOf(keysym), X11Keys.ModifiersOf(state), Keysyms.TextOf(Xkb.KeysymToUtf32(keysym)), down);
    }

    private void Button(int button, bool down, int x, int y)
    {
        (_pointerX, _pointerY) = (x, y);
        _sink?.Taken(Stopwatch.GetTimestamp());
        if (button is >= X11Keys.WheelUp and <= X11Keys.WheelRight)
        {
            if (down)
            {
                _sink?.Wheel(button == X11Keys.WheelLeft ? -1 : button == X11Keys.WheelRight ? 1 : 0,
                    button == X11Keys.WheelUp ? -1 : button == X11Keys.WheelDown ? 1 : 0, x, y);
            }
            return;
        }
        int dom = X11Keys.ButtonOf(button);
        if (dom >= 0)
            _sink?.PointerButton(dom, down, x, y);
    }

    private void LoadKeymap(byte min, byte max)
    {
        byte* reply = Xcb.GetKeyboardMappingReply(_connection, Xcb.GetKeyboardMapping(_connection, min, (byte)(max - min + 1)), null);
        if (reply == null)
            return;
        _keysymsPerKeycode = reply[1];
        _keymap = new ReadOnlySpan<uint>(Xcb.GetKeyboardMappingKeysyms(reply), Xcb.GetKeyboardMappingKeysymsLength(reply)).ToArray();
        Libc.Free(reply);
    }

    public override void SetCursor(UiCursor cursor)
    {
        if (!_cursors.TryGetValue(cursor, out uint id))
            _cursors[cursor] = id = CreateCursor(X11Keys.GlyphOf(cursor));
        Xcb.ChangeWindowAttributes(_connection, _window, Xcb.CwCursor, &id);
        Xcb.Flush(_connection);
    }

    /// <summary>A cursor of the cursor font's glyph (its mask is the next glyph), or for -1 an empty one: the pointer hidden.</summary>
    private uint CreateCursor(int glyph)
    {
        uint cursor = Xcb.GenerateId(_connection);
        if (glyph < 0)
        {
            uint pixmap = Xcb.GenerateId(_connection);
            Xcb.CreatePixmap(_connection, 1, pixmap, _root, 1, 1);
            Xcb.CreateCursor(_connection, cursor, pixmap, pixmap, 0, 0, 0, 0, 0, 0, 0, 0);
            return cursor;
        }
        if (_font == 0)
        {
            _font = Xcb.GenerateId(_connection);
            fixed (byte* name = "cursor"u8)
                Xcb.OpenFont(_connection, _font, 6, name);
        }
        Xcb.CreateGlyphCursor(_connection, cursor, _font, _font, (ushort)glyph, (ushort)(glyph + 1), 0, 0, 0, 0xffff, 0xffff, 0xffff);
        return cursor;
    }

    private uint Atom(string name)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(name);
        byte* reply;
        fixed (byte* chars = bytes)
            reply = Xcb.InternAtomReply(_connection, Xcb.InternAtom(_connection, 0, (ushort)bytes.Length, chars), null);
        if (reply == null)
            return 0;
        uint atom = *(uint*)(reply + 8);
        Libc.Free(reply);
        return atom;
    }

    private void SetProperty(uint property, uint type, byte[] data)
    {
        fixed (byte* bytes = data)
            Xcb.ChangeProperty(_connection, 0, _window, property, type, 8, (uint)data.Length, bytes);
    }

    public override void Dispose()
    {
        if (_connection != null)
        {
            if (_pending != null)
                Libc.Free(_pending);
            if (_window != 0)
                Xcb.DestroyWindow(_connection, _window);
            Xcb.Flush(_connection);
            Xcb.Disconnect(_connection);
            _connection = null;
        }
        base.Dispose();
    }
}
