using System.Diagnostics;
using OsNet.Ui.Vulkan;

namespace OsNet.Ui.Platform.Android;

/// <summary>
/// The Android platform: the host activity's <see cref="UiSurfaceView"/>, full screen, presented through VK_KHR_android_surface;
/// one finger as the pointer (<see cref="TouchGestures"/>), the on-screen keyboard while a text control has the focus. The UI host makes it by name, so the activity hands it the view
/// through <see cref="View"/> before the app starts. When the surface goes, the app is asked to stop and the surface waits
/// for it (Tech-Debt W22: the activity starts it again on return).
/// </summary>
public sealed class AndroidPlatform : UiPlatform
{
    /// <summary>How long a lost surface waits for the app to let go of it; Android kills a main thread blocked for 5 s.</summary>
    private static readonly TimeSpan s_letGo = TimeSpan.FromSeconds(2);

    private readonly ManualResetEventSlim _released = new ManualResetEventSlim();
    private UiSurfaceView _view;
    private UiSurface _surface;
    private TouchGestures _gestures;

    /// <summary>The view the app shows in; the host activity's.</summary>
    public static UiSurfaceView View { get; set; }

    public override string Name => "Android";

    public override UiSurface Surface => _surface;

    public override (int Width, int Height) Size => _view?.BufferSize ?? (0, 0);

    public override string Open(string app, int width, int height)
    {
        _view = View;
        if (_view == null)
            return "no view: an Android app runs in its APK's activity (4-apps/ui/platforms/android/AndroidHost)";
        nint window = _view.WaitForWindow(TimeSpan.FromSeconds(10));
        if (window == 0)
            return "the activity has no surface";
        _surface = UiSurface.Android(window);
        _gestures = new TouchGestures(_view.TouchFigures);
        Title = app;
        _view.Lost = SurfaceLost;
        return null;
    }

    public override bool Wait(int milliseconds, IUiInputSink input)
    {
        foreach (UiSurfaceView.InputItem item in _view.TakeInput(Math.Min(milliseconds, _gestures.MillisecondsToNext(Stopwatch.GetTimestamp()))))
        {
            input.Taken(item.Timestamp);
            switch (item.Kind)
            {
                case UiSurfaceView.InputKind.Down:
                    _gestures.Down(item.X, item.Y, item.Timestamp, input);
                    break;
                case UiSurfaceView.InputKind.Move:
                    _gestures.Move(item.X, item.Y, item.Timestamp, input);
                    break;
                case UiSurfaceView.InputKind.Up:
                    _gestures.Up(item.X, item.Y, item.Timestamp, input);
                    break;
                case UiSurfaceView.InputKind.Cancel:
                    _gestures.Cancel(input);
                    break;
                default:
                    input.Key(item.Key, item.Modifiers, item.Text, item.Kind == UiSurfaceView.InputKind.KeyDown);
                    break;
            }
        }
        _gestures.Tick(Stopwatch.GetTimestamp(), input);
        return true;
    }

    public override void SetTextInput(bool active, bool reshow = false) => _view?.ShowKeyboard(active, reshow);

    private void SurfaceLost()
    {
        try
        {
            RequestStop();
        }
        catch (ObjectDisposedException)
        {
            return;                                             // already stopped
        }
        _released.Wait(s_letGo);
    }

    public override void Dispose()
    {
        if (_view != null)
            _view.Lost = null;
        _released.Set();
        base.Dispose();
    }
}
