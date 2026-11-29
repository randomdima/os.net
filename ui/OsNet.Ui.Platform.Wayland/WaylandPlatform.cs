using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using OsNet.Ui.Vulkan;

namespace OsNet.Ui.Platform.Wayland;

/// <summary>
/// A Wayland window (Cross-Platform-Plan.md X1): an xdg-shell toplevel whose <c>wl_surface</c> Vulkan presents to, sized by
/// the compositor's configures; the first seat's pointer and keyboard (keymaps through xkbcommon, repeat done here from
/// <c>repeat_info</c>); cursor shapes where cursor-shape-v1 is offered; server-side decorations where xdg-decoration is,
/// else <see cref="DrawsNoFrame"/> and the app draws them, moving and resizing through xdg_toplevel.
/// Every event is dispatched on the UI thread, inside <see cref="Wait"/> (or <see cref="Open"/>'s round trips); listeners
/// reach the one platform of the process through a static.
/// </summary>
public sealed unsafe class WaylandPlatform : UiPlatform
{
    private static WaylandPlatform s_current;

    private static readonly byte* s_shift = Wl.Utf8("Shift"), s_control = Wl.Utf8("Control"), s_alt = Wl.Utf8("Mod1"), s_meta = Wl.Utf8("Mod4");

    private void* _display, _registry, _compositor, _wmBase, _seat, _shapeManager, _decorationManager;
    private void* _surface, _xdgSurface, _toplevel, _decoration, _pointer, _keyboard, _shapeDevice;
    private int _fd;
    private UiSurface _uiSurface;
    private (int Width, int Height) _size, _pending;
    private bool _configured, _lost, _serverFrame;
    private UiWindowState _state = UiWindowState.Active, _pendingState;
    private (int X, int Y, int Width, int Height, int Grab) _geometry;
    private (int Width, int Height) _minimum;
    private uint _pressSerial;
    private IUiInputSink _sink;

    private int _pointerX, _pointerY;
    private bool _inside;
    private uint _enterSerial;
    private UiCursor _cursor;
    private int _discreteX, _discreteY;
    private bool _hasDiscrete;
    private double _axisX, _axisY;

    private void* _xkbContext, _keymap, _xkbState;
    private int _repeatRate, _repeatDelay;
    private uint _repeatKey;
    private long _repeatNext;

    public override string Name => "Wayland";

    public override UiSurface Surface => _uiSurface;

    public override (int Width, int Height) Size => _size;

    /// <summary>Mesa's FIFO waits for the compositor's frame callbacks, which a hidden window never gets: MAILBOX does not block.</summary>
    public override bool PrefersMailbox => true;

    public override bool DrawsNoFrame => !_serverFrame;

    public override UiWindowState State => _state;

    public override IReadOnlyList<UiRequirement> Check()
    {
        LinuxPackages.Family family = LinuxPackages.Current;
        string display = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") ?? "";
        string socket = Path.IsPathRooted(display) ? display : Path.Combine(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") ?? "/run/user", display);
        return
        [
            File.Exists(socket) ? UiRequirement.Met("a Wayland session", display)
                : new UiRequirement("a Wayland session", UiRequirementState.Missing, $"WAYLAND_DISPLAY is {display}, but {socket} is not there",
                    "run the app from a terminal of the desktop session"),
            LinuxPackages.Loads("libwayland-client.so.0") ? UiRequirement.Met("libwayland-client", "libwayland-client.so.0")
                : new UiRequirement("libwayland-client", UiRequirementState.Missing, "libwayland-client.so.0 is not installed", LinuxPackages.Install("wayland-client", family)),
            LinuxPackages.Loads("libxkbcommon.so.0") ? UiRequirement.Met("libxkbcommon", "libxkbcommon.so.0")
                : new UiRequirement("libxkbcommon", UiRequirementState.Missing, "libxkbcommon.so.0 is not installed (it reads the keyboard layout)", LinuxPackages.Install("xkbcommon", family)),
        ];
    }

    public override string Open(string app, int width, int height)
    {
        _display = Wl.DisplayConnect(null);
        if (_display == null)
            return $"no display: cannot connect to the Wayland display {Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")}";
        s_current = this;
        _fd = Wl.DisplayGetFd(_display);
        _size = (width, height);
        _registry = Wl.Request(_display, 1, Wl.Core("wl_registry"), [0]);
        Listen(_registry, s_registryListener);
        Wl.DisplayRoundtrip(_display);
        if (_compositor == null || _wmBase == null)
            return "no display: the Wayland compositor offers no wl_compositor or xdg_wm_base";
        Listen(_wmBase, s_wmBaseListener);
        _surface = Wl.Request(_compositor, 0, Wl.Core("wl_surface"), [0]);
        _xdgSurface = Wl.Request(_wmBase, 2, Protocols.XdgSurface, [0, (long)_surface]);
        Listen(_xdgSurface, s_xdgSurfaceListener);
        _toplevel = Wl.Request(_xdgSurface, 1, Protocols.XdgToplevel, [0]);
        Listen(_toplevel, s_toplevelListener);
        Title = app;
        RequestString(_toplevel, 2, app);                   // set_title
        RequestString(_toplevel, 3, app);                   // set_app_id
        if (_decorationManager != null)
        {
            _decoration = Wl.Request(_decorationManager, 1, Protocols.ToplevelDecoration, [0, (long)_toplevel]);
            Listen(_decoration, s_decorationListener);
            Wl.Request(_decoration, 1, null, [2]);          // set_mode(server_side)
            _serverFrame = true;                            // until its configure says otherwise
        }
        Wl.Request(_surface, 6, null, []);                  // commit, without a buffer: asks for the first configure
        for (int i = 0; i < 8 && !_configured && Wl.DisplayGetError(_display) == 0; i++)
            Wl.DisplayRoundtrip(_display);
        if (!_configured)
            return "no display: the Wayland compositor did not configure the window";
        _uiSurface = UiSurface.Wayland((nint)_display, (nint)_surface);
        StopOnSignals();
        return null;
    }

    public override bool Wait(int milliseconds, IUiInputSink input)
    {
        _sink = input;
        int timeout = milliseconds;
        if (_repeatKey != 0)
            timeout = (int)Math.Clamp(_repeatNext - Environment.TickCount64, 0, timeout);
        bool dispatched = false;
        while (Wl.DisplayPrepareRead(_display) != 0)
            dispatched |= Wl.DisplayDispatchPending(_display) > 0;
        Wl.DisplayFlush(_display);
        var poll = new Libc.PollFd { Fd = _fd, Events = Libc.PollIn };
        if (Libc.Poll(&poll, 1, dispatched ? 0 : timeout) > 0)
            Wl.DisplayReadEvents(_display);
        else
            Wl.DisplayCancelRead(_display);
        Wl.DisplayDispatchPending(_display);
        Repeat();
        if (!_lost && Wl.DisplayGetError(_display) != 0)
        {
            _lost = true;
            Console.WriteLine($"wayland: the connection to the compositor failed (error {Wl.DisplayGetError(_display)}): stopping");
            RequestStop();
        }
        _sink = null;
        return true;
    }

    public override void SetWindowGeometry(int x, int y, int width, int height, int grab)
    {
        if (_geometry == (x, y, width, height, grab) || width <= 0 || height <= 0)
            return;
        _geometry = (x, y, width, height, grab);
        Wl.Request(_xdgSurface, 3, null, [x, y, width, height]);
        void* region = Wl.Request(_compositor, 1, Wl.Core("wl_region"), [0]);    // create_region
        Wl.Request(region, 1, null, [x - grab, y - grab, width + 2 * grab, height + 2 * grab]);    // add
        Wl.Request(_surface, 5, null, [(long)region]);                            // set_input_region
        Wl.Destroy(region, 0);
    }

    public override void SetMinimumSize(int width, int height)
    {
        if (_minimum == (width, height))
            return;
        _minimum = (width, height);
        Wl.Request(_toplevel, 8, null, [width, height]);
    }

    public override void BeginMove() => Wl.Request(_toplevel, 5, null, [(long)_seat, _pressSerial]);

    public override void BeginResize(UiEdges edges) => Wl.Request(_toplevel, 6, null, [(long)_seat, _pressSerial, (long)edges]);

    public override void Minimize() => Wl.Request(_toplevel, 13, null, []);

    public override void SetMaximized(bool maximized) => Wl.Request(_toplevel, maximized ? 9u : 10u, null, []);

    public override void ShowWindowMenu(int x, int y) => Wl.Request(_toplevel, 4, null, [(long)_seat, _pressSerial, x, y]);

    public override void SetCursor(UiCursor cursor)
    {
        _cursor = cursor;
        ApplyCursor();
    }

    private void ApplyCursor()
    {
        if (!_inside || _pointer == null)
            return;
        uint shape = WaylandKeys.ShapeOf(_cursor);
        if (shape == 0)
            Wl.Request(_pointer, 0, null, [_enterSerial, 0, 0, 0]);     // set_cursor(serial, no surface): hidden
        else if (_shapeDevice != null)
            Wl.Request(_shapeDevice, 1, null, [_enterSerial, shape]);
    }

    public override void Dispose()
    {
        if (_display != null)
        {
            Wl.Destroy(_shapeDevice, 0);
            Wl.Destroy(_decoration, 0);
            Wl.Destroy(_toplevel, 0);
            Wl.Destroy(_xdgSurface, 0);
            Wl.Destroy(_surface, 0);
            Wl.DisplayFlush(_display);
            Wl.DisplayDisconnect(_display);
            _display = null;
        }
        if (_xkbState != null)
            Xkb.StateUnref(_xkbState);
        if (_keymap != null)
            Xkb.KeymapUnref(_keymap);
        if (_xkbContext != null)
            Xkb.ContextUnref(_xkbContext);
        _xkbState = _keymap = _xkbContext = null;
        if (s_current == this)
            s_current = null;
        base.Dispose();
    }

    private static void RequestString(void* proxy, uint opcode, string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text + "\0");
        fixed (byte* chars = bytes)
            Wl.Request(proxy, opcode, null, [(long)chars]);
    }

    private static void Listen(void* proxy, void** listener) => Wl.ProxyAddListener(proxy, listener, null);

    private static void** Listener(params void*[] functions)
    {
        var table = (void**)NativeMemory.Alloc((nuint)(sizeof(void*) * functions.Length));
        for (int i = 0; i < functions.Length; i++)
            table[i] = functions[i];
        return table;
    }

    private static void* Bind(void* registry, uint name, WlInterface* type, uint version)
        => Wl.Request(registry, 0, type, [name, (long)type->Name, version, 0], version);

    private void Global(uint name, string type, uint version)
    {
        switch (type)
        {
            case "wl_compositor":
                _compositor = Bind(_registry, name, Wl.Core("wl_compositor"), Math.Min(version, 4));
                break;
            case "xdg_wm_base":
                _wmBase = Bind(_registry, name, Protocols.XdgWmBase, Math.Min(version, 2));     // 2: the tiled states
                break;
            case "wl_seat" when _seat == null:
                _seat = Bind(_registry, name, Wl.Core("wl_seat"), Math.Min(version, 5));
                Listen(_seat, s_seatListener);
                break;
            case "wp_cursor_shape_manager_v1":
                _shapeManager = Bind(_registry, name, Protocols.CursorShapeManager, 1);
                break;
            case "zxdg_decoration_manager_v1":
                _decorationManager = Bind(_registry, name, Protocols.DecorationManager, 1);
                break;
        }
    }

    private void Capabilities(uint capabilities)
    {
        if ((capabilities & 1) != 0 && _pointer == null)
        {
            _pointer = Wl.Request(_seat, 0, Wl.Core("wl_pointer"), [0]);
            Listen(_pointer, s_pointerListener);
            if (_shapeManager != null)
                _shapeDevice = Wl.Request(_shapeManager, 1, Protocols.CursorShapeDevice, [0, (long)_pointer]);
        }
        if ((capabilities & 2) != 0 && _keyboard == null)
        {
            _keyboard = Wl.Request(_seat, 1, Wl.Core("wl_keyboard"), [0]);
            Listen(_keyboard, s_keyboardListener);
        }
    }

    private void Keymap(uint format, int fd, uint size)
    {
        try
        {
            if (format != Xkb.KeymapFormatTextV1)
                return;
            void* text = Libc.Mmap(null, size, Libc.ProtRead, Libc.MapPrivate, fd, 0);
            if (text == (void*)-1)
                return;
            _xkbContext = _xkbContext != null ? _xkbContext : Xkb.ContextNew(0);
            void* keymap = Xkb.KeymapNewFromString(_xkbContext, (byte*)text, Xkb.KeymapFormatTextV1, 0);
            Libc.Munmap(text, size);
            if (keymap == null)
                return;
            if (_xkbState != null)
                Xkb.StateUnref(_xkbState);
            if (_keymap != null)
                Xkb.KeymapUnref(_keymap);
            _keymap = keymap;
            _xkbState = Xkb.StateNew(keymap);
        }
        finally
        {
            Libc.Close(fd);
        }
    }

    private UiModifiers Modifiers()
        => (Xkb.StateModNameIsActive(_xkbState, s_shift, Xkb.StateModsEffective) > 0 ? UiModifiers.Shift : 0)
           | (Xkb.StateModNameIsActive(_xkbState, s_control, Xkb.StateModsEffective) > 0 ? UiModifiers.Control : 0)
           | (Xkb.StateModNameIsActive(_xkbState, s_alt, Xkb.StateModsEffective) > 0 ? UiModifiers.Alt : 0)
           | (Xkb.StateModNameIsActive(_xkbState, s_meta, Xkb.StateModsEffective) > 0 ? UiModifiers.Meta : 0);

    /// <summary>A key by its XKB keycode (evdev's plus 8), as the keymap's current state reads it.</summary>
    private void DeliverKey(uint keycode, bool down)
    {
        if (_sink == null)
            return;
        uint keysym = Xkb.StateKeyGetOneSym(_xkbState, keycode);
        _sink.Taken(Stopwatch.GetTimestamp());
        _sink.Key(WaylandKeys.KeyOf(keysym), Modifiers(), WaylandKeys.TextOf(Xkb.KeysymToUtf32(keysym)), down);
    }

    private void Key(uint key, bool pressed)
    {
        if (_xkbState == null)
            return;
        uint keycode = key + 8;
        DeliverKey(keycode, pressed);
        if (pressed && _repeatRate > 0 && Xkb.KeymapKeyRepeats(_keymap, keycode) != 0)
            (_repeatKey, _repeatNext) = (keycode, Environment.TickCount64 + _repeatDelay);
        else if (!pressed && keycode == _repeatKey)
            _repeatKey = 0;
    }

    private void Repeat()
    {
        if (_repeatKey == 0 || Environment.TickCount64 < _repeatNext)
            return;
        DeliverKey(_repeatKey, down: true);
        _repeatNext = Environment.TickCount64 + 1000 / _repeatRate;
    }

    private void PointerFrame()
    {
        int notchesX, notchesY;
        if (_hasDiscrete)
            (notchesX, notchesY) = (_discreteX, _discreteY);
        else
        {
            notchesX = (int)(_axisX / WaylandKeys.AxisPerNotch);
            notchesY = (int)(_axisY / WaylandKeys.AxisPerNotch);
        }
        if (notchesX != 0 || notchesY != 0)
        {
            _sink?.Taken(Stopwatch.GetTimestamp());
            _sink?.Wheel(notchesX, notchesY, _pointerX, _pointerY);
            // Smooth scrolling keeps what is short of a notch for the next frame; a wheel's notches are whole.
            _axisX = _hasDiscrete ? 0 : _axisX - notchesX * WaylandKeys.AxisPerNotch;
            _axisY = _hasDiscrete ? 0 : _axisY - notchesY * WaylandKeys.AxisPerNotch;
        }
        (_discreteX, _discreteY, _hasDiscrete) = (0, 0, false);
    }

    private static readonly void** s_registryListener = Listener(
        (delegate* unmanaged<void*, void*, uint, byte*, uint, void>)&OnGlobal,
        (delegate* unmanaged<void*, void*, uint, void>)&OnGlobalRemove);

    private static readonly void** s_wmBaseListener = Listener((delegate* unmanaged<void*, void*, uint, void>)&OnPing);

    private static readonly void** s_xdgSurfaceListener = Listener((delegate* unmanaged<void*, void*, uint, void>)&OnSurfaceConfigure);

    private static readonly void** s_toplevelListener = Listener(
        (delegate* unmanaged<void*, void*, int, int, WlArray*, void>)&OnToplevelConfigure,
        (delegate* unmanaged<void*, void*, void>)&OnClose);

    private static readonly void** s_decorationListener = Listener((delegate* unmanaged<void*, void*, uint, void>)&OnDecorationConfigure);

    private static readonly void** s_seatListener = Listener(
        (delegate* unmanaged<void*, void*, uint, void>)&OnCapabilities,
        (delegate* unmanaged<void*, void*, byte*, void>)&OnSeatName);

    private static readonly void** s_pointerListener = Listener(
        (delegate* unmanaged<void*, void*, uint, void*, int, int, void>)&OnPointerEnter,
        (delegate* unmanaged<void*, void*, uint, void*, void>)&OnPointerLeave,
        (delegate* unmanaged<void*, void*, uint, int, int, void>)&OnPointerMotion,
        (delegate* unmanaged<void*, void*, uint, uint, uint, uint, void>)&OnPointerButton,
        (delegate* unmanaged<void*, void*, uint, uint, int, void>)&OnPointerAxis,
        (delegate* unmanaged<void*, void*, void>)&OnPointerFrame,
        (delegate* unmanaged<void*, void*, uint, void>)&OnPointerAxisSource,
        (delegate* unmanaged<void*, void*, uint, uint, void>)&OnPointerAxisStop,
        (delegate* unmanaged<void*, void*, uint, int, void>)&OnPointerAxisDiscrete);

    private static readonly void** s_keyboardListener = Listener(
        (delegate* unmanaged<void*, void*, uint, int, uint, void>)&OnKeymap,
        (delegate* unmanaged<void*, void*, uint, void*, WlArray*, void>)&OnKeyboardEnter,
        (delegate* unmanaged<void*, void*, uint, void*, void>)&OnKeyboardLeave,
        (delegate* unmanaged<void*, void*, uint, uint, uint, uint, void>)&OnKey,
        (delegate* unmanaged<void*, void*, uint, uint, uint, uint, uint, void>)&OnModifiers,
        (delegate* unmanaged<void*, void*, int, int, void>)&OnRepeatInfo);

    [UnmanagedCallersOnly]
    private static void OnGlobal(void* data, void* registry, uint name, byte* type, uint version)
        => s_current?.Global(name, Marshal.PtrToStringUTF8((nint)type), version);

    [UnmanagedCallersOnly]
    private static void OnGlobalRemove(void* data, void* registry, uint name)
    {
    }

    [UnmanagedCallersOnly]
    private static void OnPing(void* data, void* wmBase, uint serial) => Wl.Request(wmBase, 3, null, [serial]);

    [UnmanagedCallersOnly]
    private static void OnSurfaceConfigure(void* data, void* xdgSurface, uint serial)
    {
        Wl.Request(xdgSurface, 4, null, [serial]);          // ack_configure
        if (s_current is not { } platform)
            return;
        if (platform._pending.Width > 0 && platform._pending.Height > 0)
            platform._size = platform._pending;
        platform._state = platform._pendingState;
        platform._configured = true;
    }

    [UnmanagedCallersOnly]
    private static void OnToplevelConfigure(void* data, void* toplevel, int width, int height, WlArray* states)
    {
        if (s_current is not { } platform)
            return;
        platform._pending = (width, height);                // 0×0: the client chooses (it keeps its size)
        UiWindowState state = UiWindowState.None;
        for (uint* value = (uint*)states->Data, end = (uint*)((byte*)states->Data + states->Size); value < end; value++)
        {
            state |= *value switch
            {
                1 => UiWindowState.Maximized,
                2 => UiWindowState.Fullscreen,
                4 => UiWindowState.Active,
                >= 5 and <= 8 => UiWindowState.Tiled,
                _ => UiWindowState.None,
            };
        }
        platform._pendingState = state;
    }

    [UnmanagedCallersOnly]
    private static void OnClose(void* data, void* toplevel) => s_current?.RequestStop();

    [UnmanagedCallersOnly]
    private static void OnDecorationConfigure(void* data, void* decoration, uint mode)
    {
        if (s_current != null)
            s_current._serverFrame = mode == 2;
    }

    [UnmanagedCallersOnly]
    private static void OnCapabilities(void* data, void* seat, uint capabilities) => s_current?.Capabilities(capabilities);

    [UnmanagedCallersOnly]
    private static void OnSeatName(void* data, void* seat, byte* name)
    {
    }

    [UnmanagedCallersOnly]
    private static void OnPointerEnter(void* data, void* pointer, uint serial, void* surface, int x, int y)
    {
        if (s_current is not { } platform)
            return;
        (platform._inside, platform._enterSerial, platform._pointerX, platform._pointerY) = (true, serial, x >> 8, y >> 8);
        platform.ApplyCursor();
        platform._sink?.Taken(Stopwatch.GetTimestamp());
        platform._sink?.PointerMove(x >> 8, y >> 8);
    }

    [UnmanagedCallersOnly]
    private static void OnPointerLeave(void* data, void* pointer, uint serial, void* surface)
    {
        if (s_current is not { } platform)
            return;
        platform._inside = false;
        platform._sink?.PointerLeave();
    }

    [UnmanagedCallersOnly]
    private static void OnPointerMotion(void* data, void* pointer, uint time, int x, int y)
    {
        if (s_current is not { } platform)
            return;
        (platform._pointerX, platform._pointerY) = (x >> 8, y >> 8);
        platform._sink?.Taken(Stopwatch.GetTimestamp());
        platform._sink?.PointerMove(x >> 8, y >> 8);
    }

    [UnmanagedCallersOnly]
    private static void OnPointerButton(void* data, void* pointer, uint serial, uint time, uint button, uint state)
    {
        int dom = WaylandKeys.ButtonOf(button);
        if (s_current is not { } platform || dom < 0)
            return;
        if (state == 1)
            platform._pressSerial = serial;                 // a move or resize the press starts names it
        platform._sink?.Taken(Stopwatch.GetTimestamp());
        platform._sink?.PointerButton(dom, state == 1, platform._pointerX, platform._pointerY);
    }

    [UnmanagedCallersOnly]
    private static void OnPointerAxis(void* data, void* pointer, uint time, uint axis, int value)
    {
        if (s_current is not { } platform)
            return;
        if (axis == 0)
            platform._axisY += value / 256.0;
        else
            platform._axisX += value / 256.0;
        if (Wl.ProxyGetVersion(pointer) < 5)
            platform.PointerFrame();                        // no frames before version 5: each axis event stands alone
    }

    [UnmanagedCallersOnly]
    private static void OnPointerFrame(void* data, void* pointer) => s_current?.PointerFrame();

    [UnmanagedCallersOnly]
    private static void OnPointerAxisSource(void* data, void* pointer, uint source)
    {
    }

    [UnmanagedCallersOnly]
    private static void OnPointerAxisStop(void* data, void* pointer, uint time, uint axis)
    {
    }

    [UnmanagedCallersOnly]
    private static void OnPointerAxisDiscrete(void* data, void* pointer, uint axis, int discrete)
    {
        if (s_current is not { } platform)
            return;
        platform._hasDiscrete = true;
        if (axis == 0)
            platform._discreteY += discrete;
        else
            platform._discreteX += discrete;
    }

    [UnmanagedCallersOnly]
    private static void OnKeymap(void* data, void* keyboard, uint format, int fd, uint size)
    {
        if (s_current != null)
            s_current.Keymap(format, fd, size);
        else
            Libc.Close(fd);
    }

    [UnmanagedCallersOnly]
    private static void OnKeyboardEnter(void* data, void* keyboard, uint serial, void* surface, WlArray* keys)
    {
    }

    [UnmanagedCallersOnly]
    private static void OnKeyboardLeave(void* data, void* keyboard, uint serial, void* surface)
    {
        if (s_current != null)
            s_current._repeatKey = 0;
    }

    [UnmanagedCallersOnly]
    private static void OnKey(void* data, void* keyboard, uint serial, uint time, uint key, uint state) => s_current?.Key(key, state == 1);

    [UnmanagedCallersOnly]
    private static void OnModifiers(void* data, void* keyboard, uint serial, uint depressed, uint latched, uint locked, uint group)
    {
        if (s_current != null && s_current._xkbState != null)
            Xkb.StateUpdateMask(s_current._xkbState, depressed, latched, locked, 0, 0, group);
    }

    [UnmanagedCallersOnly]
    private static void OnRepeatInfo(void* data, void* keyboard, int rate, int delay)
    {
        if (s_current != null)
            (s_current._repeatRate, s_current._repeatDelay) = (rate, delay);
    }
}
