using System.Diagnostics;
using System.Runtime.InteropServices;
using OsNet.Ui.Vulkan;

namespace OsNet.Ui.Platform.Win32;

/// <summary>
/// A Win32 window (Cross-Platform-Plan.md X2) whose <c>HWND</c> Vulkan presents to. The wait is
/// <c>MsgWaitForMultipleObjectsEx</c> then the queued messages, dispatched to the window procedure on the UI thread; the
/// procedure reaches the one platform of the process through a static. The process is per-monitor DPI aware, so one
/// pixel is a device pixel. Keys that type nothing are delivered on <c>WM_KEYDOWN</c>; the rest with their
/// <c>WM_CHAR</c>, so a key arrives with its text, as the engine takes it.
/// </summary>
public sealed unsafe partial class Win32Platform : UiPlatform
{
    private const uint WsOverlappedWindow = 0x00CF0000, WsVisible = 0x10000000;
    private const int CwUseDefault = unchecked((int)0x80000000);

    private static Win32Platform s_current;

    private nint _instance, _window, _cursorHandle;
    private UiSurface _surface;
    private (int Width, int Height) _size;
    private UiCursor _cursor;
    private bool _tracking, _skipCharacter;
    private char _highSurrogate;
    private UiKey _pendingKey;
    private int _wheelX, _wheelY;
    private IUiInputSink _sink;

    public override string Name => "Win32";

    public override UiSurface Surface => _surface;

    public override (int Width, int Height) Size => _size;

    public override string Open(string app, int width, int height)
    {
        SetProcessDpiAwarenessContext(-4);                  // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2
        _instance = GetModuleHandleW(null);
        s_current = this;
        fixed (char* className = ClassName)
        {
            var windowClass = new WindowClass
            {
                Size = (uint)sizeof(WindowClass),
                Procedure = (nint)(delegate* unmanaged<nint, uint, nuint, nint, nint>)&WindowProcedure,
                Instance = _instance,
                Cursor = LoadCursorW(0, 32512),
                ClassName = className,
            };
            if (RegisterClassExW(&windowClass) == 0 && Marshal.GetLastPInvokeError() != 1410)   // ERROR_CLASS_ALREADY_EXISTS
                return $"no display: RegisterClassExW failed ({Marshal.GetLastPInvokeError()})";
            var outer = new Rect { Right = width, Bottom = height };
            AdjustWindowRectEx(&outer, WsOverlappedWindow, 0, 0);
            fixed (char* title = app)
                _window = CreateWindowExW(0, className, title, WsOverlappedWindow | WsVisible, CwUseDefault, CwUseDefault,
                    outer.Right - outer.Left, outer.Bottom - outer.Top, 0, 0, _instance, 0);
        }
        if (_window == 0)
            return $"no display: CreateWindowExW failed ({Marshal.GetLastPInvokeError()})";
        Rect client;
        GetClientRect(_window, &client);
        _size = (client.Right, client.Bottom);
        _surface = UiSurface.Win32(_instance, _window);
        StopOnSignals();
        return null;
    }

    private const string ClassName = "OsNet.Ui";

    public override bool Wait(int milliseconds, IUiInputSink input)
    {
        _sink = input;
        MsgWaitForMultipleObjectsEx(0, null, (uint)Math.Max(0, milliseconds), 0x04FF, 0x0004);    // QS_ALLINPUT, MWMO_INPUTAVAILABLE
        Message message;
        while (PeekMessageW(&message, 0, 0, 0, 1) != 0)                                         // PM_REMOVE
        {
            if (message.Id == 0x0012)                                                           // WM_QUIT
                RequestStop();
            TranslateMessage(&message);
            DispatchMessageW(&message);
        }
        _sink = null;
        return true;
    }

    public override void SetCursor(UiCursor cursor)
    {
        _cursor = cursor;
        int id = Win32Keys.CursorOf(cursor);
        _cursorHandle = id == 0 ? 0 : LoadCursorW(0, id);
        if (_tracking)
            SetCursorNative(_cursorHandle);
    }

    public override void Dispose()
    {
        if (_window != 0)
            DestroyWindow(_window);
        _window = 0;
        if (s_current == this)
            s_current = null;
        base.Dispose();
    }

    private static UiModifiers Modifiers()
        => (GetKeyState(0x10) < 0 ? UiModifiers.Shift : 0) | (GetKeyState(0x11) < 0 ? UiModifiers.Control : 0)
           | (GetKeyState(0x12) < 0 ? UiModifiers.Alt : 0) | (GetKeyState(0x5B) < 0 || GetKeyState(0x5C) < 0 ? UiModifiers.Meta : 0);

    private static (int X, int Y) PointOf(nint lParam) => ((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF));

    private nint Handle(nint window, uint message, nuint wParam, nint lParam)
    {
        switch (message)
        {
            case 0x0005:                                    // WM_SIZE; SIZE_MINIMIZED: nothing to present to
                _size = wParam == 1 ? (0, 0) : ((int)(lParam & 0xFFFF), (int)((lParam >> 16) & 0xFFFF));
                return 0;
            case 0x0010:                                    // WM_CLOSE: the app stops, and its Dispose destroys the window
                RequestStop();
                return 0;
            case 0x0014:                                    // WM_ERASEBKGND: Vulkan draws all of it
                return 1;
            case 0x0020 when (lParam & 0xFFFF) == 1:        // WM_SETCURSOR over the client area
                SetCursorNative(_cursorHandle);
                return 1;
            case 0x02E0:                                    // WM_DPICHANGED: the suggested rectangle keeps the window's physical size sensible
            {
                var suggested = (Rect*)lParam;
                SetWindowPos(window, 0, suggested->Left, suggested->Top, suggested->Right - suggested->Left, suggested->Bottom - suggested->Top, 0x0014);
                return 0;
            }
            case 0x0200:                                    // WM_MOUSEMOVE
            {
                if (!_tracking)
                {
                    var track = new TrackMouse { Size = (uint)sizeof(TrackMouse), Flags = 0x0002, Window = window };     // TME_LEAVE
                    _tracking = TrackMouseEvent(&track) != 0;
                }
                (int x, int y) = PointOf(lParam);
                _sink?.Taken(Stopwatch.GetTimestamp());
                _sink?.PointerMove(x, y);
                return 0;
            }
            case 0x02A3:                                    // WM_MOUSELEAVE
                _tracking = false;
                _sink?.PointerLeave();
                return 0;
            case 0x0201 or 0x0204 or 0x0207 or 0x020B:      // a button down
            case 0x0202 or 0x0205 or 0x0208 or 0x020C:      // a button up
            {
                bool down = message is 0x0201 or 0x0204 or 0x0207 or 0x020B;
                if (down)
                    SetCapture(window);                     // the up comes here even outside the window
                else if (((uint)wParam & 0x73) == 0)        // MK_LBUTTON | MK_RBUTTON | MK_MBUTTON | MK_XBUTTON1 | MK_XBUTTON2
                    ReleaseCapture();
                (int x, int y) = PointOf(lParam);
                _sink?.Taken(Stopwatch.GetTimestamp());
                _sink?.PointerButton(Win32Keys.ButtonOf(message, wParam), down, x, y);
                return message is 0x020B or 0x020C ? 1 : 0;
            }
            case 0x020A or 0x020E:                          // WM_MOUSEWHEEL, WM_MOUSEHWHEEL: in screen coordinates
            {
                int delta = (short)(((uint)wParam >> 16) & 0xFFFF);
                bool vertical = message == 0x020A;
                ref int accumulated = ref vertical ? ref _wheelY : ref _wheelX;
                accumulated += vertical ? -delta : delta;   // up is away from the user; the engine's positive is down
                int notches = accumulated / Win32Keys.WheelDelta;
                accumulated -= notches * Win32Keys.WheelDelta;
                if (notches != 0)
                {
                    (int sx, int sy) = PointOf(lParam);
                    var point = new Point { X = sx, Y = sy };
                    ScreenToClient(window, &point);
                    _sink?.Taken(Stopwatch.GetTimestamp());
                    _sink?.Wheel(vertical ? 0 : notches, vertical ? notches : 0, point.X, point.Y);
                }
                return 0;
            }
            case 0x0100 or 0x0104:                          // WM_KEYDOWN, WM_SYSKEYDOWN
            {
                uint vk = (uint)wParam;
                if (message == 0x0104 && vk == 0x73)        // Alt+F4 closes, as Windows does it
                    break;
                UiKey key = Win32Keys.KeyOf(vk);
                UiModifiers modifiers = Modifiers();
                _skipCharacter = false;
                if (Win32Keys.IsNamed(key))
                {
                    _sink?.Taken(Stopwatch.GetTimestamp());
                    _sink?.Key(key, modifiers, 0, down: true);
                }
                else if ((modifiers & UiModifiers.Control) != 0 && (modifiers & UiModifiers.Alt) == 0 && Win32Keys.ControlText(vk, (modifiers & UiModifiers.Shift) != 0) is var text && text != 0)
                {
                    _skipCharacter = true;                  // its WM_CHAR is a control character
                    _sink?.Taken(Stopwatch.GetTimestamp());
                    _sink?.Key(UiKey.Other, modifiers, text, down: true);
                }
                else
                    _pendingKey = key;                      // delivered with its WM_CHAR
                return 0;
            }
            case 0x0102:                                    // WM_CHAR: UTF-16
            {
                int character = Win32Keys.Character((char)wParam, ref _highSurrogate);
                if (character == 0 || _skipCharacter || character < 0x20 || character == 0x7F)
                    return 0;                               // control characters came as named keys
                _sink?.Taken(Stopwatch.GetTimestamp());
                _sink?.Key(character == ' ' ? UiKey.Space : _pendingKey, Win32Keys.TextModifiers(Modifiers()), character, down: true);
                return 0;
            }
            case 0x0106:                                    // WM_SYSCHAR: Alt+letter has no menu to open
                return 0;
            case 0x0101 or 0x0105:                          // WM_KEYUP, WM_SYSKEYUP
                _sink?.Taken(Stopwatch.GetTimestamp());
                _sink?.Key(Win32Keys.KeyOf((uint)wParam), Modifiers(), 0, down: false);
                return 0;
        }
        return DefWindowProcW(window, message, wParam, lParam);
    }

    [UnmanagedCallersOnly]
    private static nint WindowProcedure(nint window, uint message, nuint wParam, nint lParam)
        => s_current is { } platform ? platform.Handle(window, message, wParam, lParam) : DefWindowProcW(window, message, wParam, lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowClass
    {
        public uint Size, Style;
        public nint Procedure;
        public int ClassExtra, WindowExtra;
        public nint Instance, Icon, Cursor, Background;
        public char* MenuName, ClassName;
        public nint SmallIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public nint Window;
        public uint Id;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public Point Point;
        public uint Private;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrackMouse
    {
        public uint Size, Flags;
        public nint Window;
        public uint HoverTime;
    }

    [LibraryImport("kernel32.dll")]
    private static partial nint GetModuleHandleW(char* name);

    [LibraryImport("user32.dll")]
    private static partial int SetProcessDpiAwarenessContext(nint context);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial ushort RegisterClassExW(WindowClass* windowClass);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial nint CreateWindowExW(uint exStyle, char* className, char* title, uint style, int x, int y, int width, int height,
        nint parent, nint menu, nint instance, nint parameter);

    [LibraryImport("user32.dll")]
    private static partial int DestroyWindow(nint window);

    [LibraryImport("user32.dll")]
    private static partial nint DefWindowProcW(nint window, uint message, nuint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    private static partial int PeekMessageW(Message* message, nint window, uint first, uint last, uint remove);

    [LibraryImport("user32.dll")]
    private static partial int TranslateMessage(Message* message);

    [LibraryImport("user32.dll")]
    private static partial nint DispatchMessageW(Message* message);

    [LibraryImport("user32.dll")]
    private static partial uint MsgWaitForMultipleObjectsEx(uint count, nint* handles, uint milliseconds, uint wakeMask, uint flags);

    [LibraryImport("user32.dll")]
    private static partial nint LoadCursorW(nint instance, nint name);

    [LibraryImport("user32.dll", EntryPoint = "SetCursor")]
    private static partial nint SetCursorNative(nint cursor);

    [LibraryImport("user32.dll")]
    private static partial short GetKeyState(int key);

    [LibraryImport("user32.dll")]
    private static partial nint SetCapture(nint window);

    [LibraryImport("user32.dll")]
    private static partial int ReleaseCapture();

    [LibraryImport("user32.dll")]
    private static partial int TrackMouseEvent(TrackMouse* track);

    [LibraryImport("user32.dll")]
    private static partial int ScreenToClient(nint window, Point* point);

    [LibraryImport("user32.dll")]
    private static partial int AdjustWindowRectEx(Rect* rect, uint style, int menu, uint exStyle);

    [LibraryImport("user32.dll")]
    private static partial int GetClientRect(nint window, Rect* rect);

    [LibraryImport("user32.dll")]
    private static partial int SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
}
