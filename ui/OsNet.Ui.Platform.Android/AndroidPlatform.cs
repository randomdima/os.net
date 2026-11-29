using System.Diagnostics;
using OsNet.Ui.Vulkan;

namespace OsNet.Ui.Platform.Android;

/// <summary>
/// The Android platform: the host activity's <see cref="UiSurfaceView"/>, full screen, presented through VK_KHR_android_surface;
/// one finger as the pointer (<see cref="TouchGestures"/>). The UI host makes it by name, so the activity hands it the view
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
            return "no view: an Android app runs in its APK's activity (apps/AndroidHost)";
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
        foreach (UiSurfaceView.TouchPoint touch in _view.TakeTouches(Math.Min(milliseconds, _gestures.MillisecondsToNext(Stopwatch.GetTimestamp()))))
        {
            input.Taken(touch.Timestamp);
            switch (touch.Kind)
            {
                case UiSurfaceView.TouchKind.Down:
                    _gestures.Down(touch.X, touch.Y, touch.Timestamp, input);
                    break;
                case UiSurfaceView.TouchKind.Move:
                    _gestures.Move(touch.X, touch.Y, touch.Timestamp, input);
                    break;
                case UiSurfaceView.TouchKind.Up:
                    _gestures.Up(touch.X, touch.Y, touch.Timestamp, input);
                    break;
                default:
                    _gestures.Cancel(input);
                    break;
            }
        }
        _gestures.Tick(Stopwatch.GetTimestamp(), input);
        return true;
    }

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
