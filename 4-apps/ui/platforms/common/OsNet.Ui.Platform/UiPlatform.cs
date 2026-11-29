using System.Runtime.InteropServices;
using OsNet.Ui.Css;
using OsNet.Ui.Vulkan;

namespace OsNet.Ui.Platform;

/// <summary>The pointer images a page can ask for: CSS <c>cursor</c>'s keywords the engine knows (CSS UI 4 §5.1), <c>auto</c> resolved.</summary>
public enum UiCursor
{
    Default,
    None,
    Pointer,
    Text,
    Move,
    NotAllowed,
    Grab,
    Grabbing,
    Wait,
    Progress,
    Crosshair,
    Help,
    EwResize,
    NsResize,
    NeswResize,
    NwseResize,
}

public static class UiCursors
{
    /// <summary>The cursor for a resolved <c>cursor</c> keyword (<see cref="Interaction.Cursor"/>); the default one for any other.</summary>
    public static UiCursor FromCss(int keyword) => keyword switch
    {
        CssKeywords.None => UiCursor.None,
        CssKeywords.Pointer => UiCursor.Pointer,
        CssKeywords.Text => UiCursor.Text,
        CssKeywords.Move => UiCursor.Move,
        CssKeywords.NotAllowed => UiCursor.NotAllowed,
        CssKeywords.Grab => UiCursor.Grab,
        CssKeywords.Grabbing => UiCursor.Grabbing,
        CssKeywords.Wait => UiCursor.Wait,
        CssKeywords.Progress => UiCursor.Progress,
        CssKeywords.Crosshair => UiCursor.Crosshair,
        CssKeywords.Help => UiCursor.Help,
        CssKeywords.EwResize => UiCursor.EwResize,
        CssKeywords.NsResize => UiCursor.NsResize,
        CssKeywords.NeswResize => UiCursor.NeswResize,
        CssKeywords.NwseResize => UiCursor.NwseResize,
        _ => UiCursor.Default,
    };
}

/// <summary>A window's state, as the system last configured it.</summary>
[Flags]
public enum UiWindowState
{
    None = 0,
    Maximized = 1,
    Fullscreen = 2,
    /// <summary>Snapped to a side of the screen: drawn without a shadow or rounded corners, as maximised.</summary>
    Tiled = 4,
    /// <summary>The window has the keyboard focus: its title bar is drawn as the focused one.</summary>
    Active = 8,
}

/// <summary>The edges a resize drags, as flags; a corner is two (xdg-shell's resize_edge values are the same).</summary>
[Flags]
public enum UiEdges
{
    None = 0,
    Top = 1,
    Bottom = 2,
    Left = 4,
    Right = 8,
}

/// <summary>
/// Input as a platform delivers it during <see cref="UiPlatform.Wait"/>, on the UI thread, in the window's pixels (the
/// screen's on os.net). Buttons are numbered as the DOM numbers them: 0 primary, 1 middle, 2 secondary, 3 back, 4 forward.
/// </summary>
public interface IUiInputSink
{
    /// <summary>When the input delivered next was taken, in <see cref="System.Diagnostics.Stopwatch"/> ticks: its latency's start.</summary>
    void Taken(long timestamp);

    void PointerMove(int x, int y);

    /// <summary>A button went down or up; <paramref name="click"/> false for a release that is no click (a dragged touch).</summary>
    void PointerButton(int button, bool down, int x, int y, bool click = true);

    /// <summary>The pointer events that follow come from a finger (<paramref name="touch"/>) or from a mouse.</summary>
    void PointerTouch(bool touch);

    /// <summary>Whether a touch at (x, y) moving that way may pan the content (CSS touch-action); else it drags as a pointer.</summary>
    bool TouchPans(int x, int y, bool horizontally);

    /// <summary>The pointer left the window.</summary>
    void PointerLeave();

    /// <summary>The system took the pointer (a touch became a scroll): what it pressed is released without a click.</summary>
    void PointerCancel();

    /// <summary>Wheel notches; positive is down and right.</summary>
    void Wheel(int notchesX, int notchesY, int x, int y);

    /// <summary>A finger dragged the content by pixels; positive scrolls down and right (the finger moved up and left).</summary>
    void Pan(int pixelsX, int pixelsY, int x, int y);

    /// <summary>A key went down (or repeats) or up; <paramref name="text"/> is the UTF-32 character it types without Control's mapping, 0 for none.</summary>
    void Key(UiKey key, UiModifiers modifiers, int text, bool down);
}

/// <summary>
/// The platform an app's UI is shown on (Cross-Platform-Plan.md §4): the surface it presents to, the window's size, a
/// timed wait that delivers input, the cursor and the stop request. One per process, used on the UI thread only. The UI
/// host chooses it at startup: os.net, else Windows, else Wayland. Each lives in an assembly of its own, so an image
/// carries only its own (OS-Plan.md §3.14: the os.net one is the only one that knows os.net).
/// </summary>
public abstract class UiPlatform : IDisposable
{
    /// <summary>The AppContext data os.net sets for every app (its kernel's AppContext): present only there.</summary>
    public const string OsNetSystemData = "OsNet.System";

    private readonly CancellationTokenSource _stop = new CancellationTokenSource();
    private PosixSignalRegistration[] _signals = [];

    public abstract string Name { get; }

    public abstract UiSurface Surface { get; }

    /// <summary>The window's size in pixels; ignored for a surface sized by itself (<see cref="UiSurface.SizedBySurface"/>).</summary>
    public virtual (int Width, int Height) Size => (0, 0);

    /// <summary>Whether to present without waiting for the display (MAILBOX), so a hidden window never blocks the UI thread.</summary>
    public virtual bool PrefersMailbox => false;

    /// <summary>The app is asked to stop: its window was closed, or it was signalled.</summary>
    public virtual CancellationToken Stopping => _stop.Token;

    /// <summary>
    /// Waits up to <paramref name="milliseconds"/> for input or window events, delivering what came to
    /// <paramref name="input"/>; false when there is nothing to wait on (the host waits for the stop request instead).
    /// </summary>
    public abstract bool Wait(int milliseconds, IUiInputSink input);

    /// <summary>The pointer's image from now on.</summary>
    public virtual void SetCursor(UiCursor cursor)
    {
    }

    /// <summary>
    /// Whether a text control has the focus: a platform with an on-screen keyboard shows it while one has, and again on
    /// <paramref name="reshow"/> (the control was tapped after the person put the keyboard away).
    /// </summary>
    public virtual void SetTextInput(bool active, bool reshow = false)
    {
    }

    /// <summary>Opens the platform's window for <paramref name="app"/> at about <paramref name="width"/> by <paramref name="height"/>; the reason it cannot, else null.</summary>
    public abstract string Open(string app, int width, int height);

    /// <summary>What the platform needs from the machine before <see cref="Open"/> (its libraries, a session), as found now.</summary>
    public virtual IReadOnlyList<UiRequirement> Check() => [];

    /// <summary>The window's title.</summary>
    public string Title { get; protected set; } = "";

    /// <summary>
    /// The system draws no frame around the window (GNOME's Wayland): the app draws its title bar and borders, and moves,
    /// resizes and minimises the window through the calls below. Its <see cref="Size"/> is then the frame's outside, and
    /// the surface may be larger by a shadow (<see cref="SetWindowGeometry"/>).
    /// </summary>
    public virtual bool DrawsNoFrame => false;

    public virtual UiWindowState State => UiWindowState.Active;

    /// <summary>
    /// The window's rectangle in its surface, from the next frame presented on: what lies outside it is shadow, which the
    /// system does not snap. Only <paramref name="grab"/> pixels of the shadow around the window take the pointer (to resize
    /// it); beyond them it reaches the windows behind.
    /// </summary>
    public virtual void SetWindowGeometry(int x, int y, int width, int height, int grab)
    {
    }

    /// <summary>The smallest size the window may be resized to.</summary>
    public virtual void SetMinimumSize(int width, int height)
    {
    }

    /// <summary>The system moves the window with the pointer, from the press being delivered.</summary>
    public virtual void BeginMove()
    {
    }

    /// <summary>The system resizes the window by <paramref name="edges"/> with the pointer, from the press being delivered.</summary>
    public virtual void BeginResize(UiEdges edges)
    {
    }

    public virtual void Minimize()
    {
    }

    public virtual void SetMaximized(bool maximized)
    {
    }

    /// <summary>The system's menu for the window, at a point in the surface.</summary>
    public virtual void ShowWindowMenu(int x, int y)
    {
    }

    /// <summary>The app is asked to stop, as by the window's close.</summary>
    public void Close() => RequestStop();

    protected void RequestStop() => _stop.Cancel();

    /// <summary>SIGINT and SIGTERM (on Windows, Ctrl+C and the console's close) stop the app as the window's close does.</summary>
    protected void StopOnSignals()
    {
        void Stop(PosixSignalContext context)
        {
            context.Cancel = true;
            _stop.Cancel();
        }
        _signals = [PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop), PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop)];
    }

    public virtual void Dispose()
    {
        foreach (PosixSignalRegistration signal in _signals)
            signal.Dispose();
        _stop.Dispose();
    }
}
