using System.Diagnostics;
using Android.Content;
using Android.Runtime;
using Android.Views;

namespace OsNet.Ui.Platform.Android;

/// <summary>
/// The view an activity shows an app's UI in, for <see cref="AndroidPlatform"/>. Its surface's buffer is in CSS pixels
/// (density-independent ones), which the compositor scales to the screen: blurry text, but the right size until the engine
/// draws at the screen's scale (Tech-Debt W4). Its callbacks come on the main thread; the app reads it from its own.
/// </summary>
public sealed class UiSurfaceView : SurfaceView, ISurfaceHolderCallback
{
    internal enum TouchKind
    {
        Down,
        Move,
        Up,
        Cancel,
    }

    internal readonly record struct TouchPoint(TouchKind Kind, int X, int Y, long Timestamp);

    private readonly object _lock = new object();
    private readonly Queue<TouchPoint> _touches = new Queue<TouchPoint>();
    private readonly SemaphoreSlim _signal = new SemaphoreSlim(0);
    private readonly float _density;
    private nint _window;
    private int _width, _height;
    private float _toBuffer = 1;

    public UiSurfaceView(Context context) : base(context)
    {
        _density = context.Resources?.DisplayMetrics?.Density ?? 1;
        Holder?.AddCallback(this);
        Focusable = true;
        FocusableInTouchMode = true;
    }

    /// <summary>
    /// Called on the main thread when the surface goes (the app left the screen), before it is released: whoever presents to
    /// it must stop first.
    /// </summary>
    internal Action Lost { get; set; }

    /// <summary>
    /// Android's touch figures (ViewConfiguration), turned into the buffer's pixels; the frame's time at the rate the view asks
    /// for (<see cref="SurfaceCreated"/>).
    /// </summary>
    internal TouchSettings TouchFigures
    {
        get
        {
            ViewConfiguration configuration = ViewConfiguration.Get(Context!)!;
            float fastest = FastestRefresh();
            return new TouchSettings(
                Slop: (int)MathF.Ceiling(configuration.ScaledTouchSlop / _density),
                TapTimeoutMilliseconds: ViewConfiguration.TapTimeout,
                MinimumFlingVelocity: configuration.ScaledMinimumFlingVelocity / _density,
                MaximumFlingVelocity: configuration.ScaledMaximumFlingVelocity / _density,
                FlingFriction: ViewConfiguration.ScrollFriction,
                PixelsPerInch: (Resources?.DisplayMetrics?.Ydpi ?? 160 * _density) / _density,
                FrameMilliseconds: fastest > 0 ? 1000 / fastest : 1000 / 60.0);
        }
    }

    private float FastestRefresh() => Display?.GetSupportedModes()?.Max(m => m.RefreshRate) ?? 0;

    /// <summary>The surface's buffer in pixels; (0, 0) while there is none.</summary>
    internal (int Width, int Height) BufferSize
    {
        get
        {
            lock (_lock)
                return (_width, _height);
        }
    }

    /// <summary>The native window, once there is one within <paramref name="timeout"/>; else 0.</summary>
    internal nint WaitForWindow(TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            lock (_lock)
            {
                if (_window != 0)
                    return _window;
            }
            if (clock.Elapsed > timeout)
                return 0;
            _signal.Wait(50);
        }
    }

    /// <summary>Waits up to <paramref name="milliseconds"/> for touches, and hands over all that came.</summary>
    internal List<TouchPoint> TakeTouches(int milliseconds)
    {
        _signal.Wait(milliseconds);
        lock (_lock)
        {
            var touches = new List<TouchPoint>(_touches);
            _touches.Clear();
            return touches;
        }
    }

    protected override void OnSizeChanged(int w, int h, int oldw, int oldh)
    {
        base.OnSizeChanged(w, h, oldw, oldh);
        int width = Math.Max(1, (int)MathF.Round(w / _density)), height = Math.Max(1, (int)MathF.Round(h / _density));
        lock (_lock)
            _toBuffer = (float)width / w;
        Holder?.SetFixedSize(width, height);
    }

    /// <summary>A third finger came down: the APK's own gesture (sharing its log), so the app's touch is cancelled. Main thread.</summary>
    public event Action ThreeFingers;

    public override bool OnTouchEvent(MotionEvent e)
    {
        if (e.ActionMasked == MotionEventActions.PointerDown && e.PointerCount == 3)
        {
            lock (_lock)
                _touches.Enqueue(new TouchPoint(TouchKind.Cancel, 0, 0, Stopwatch.GetTimestamp()));
            _signal.Release();
            ThreeFingers?.Invoke();
            return true;
        }
        TouchKind? kind = e.ActionMasked switch
        {
            MotionEventActions.Down => TouchKind.Down,
            MotionEventActions.Move => TouchKind.Move,
            MotionEventActions.Up => TouchKind.Up,
            MotionEventActions.Cancel => TouchKind.Cancel,
            _ => null,                                          // other fingers: one finger is the pointer
        };
        if (kind == null)
            return true;
        lock (_lock)
            _touches.Enqueue(new TouchPoint(kind.Value, (int)(e.GetX() * _toBuffer), (int)(e.GetY() * _toBuffer), Stopwatch.GetTimestamp()));
        _signal.Release();
        return true;
    }

    /// <summary>Asks for the display's fastest refresh: an unmarked surface is left at the system's default (60 Hz on a 120 Hz phone).</summary>
    public void SurfaceCreated(ISurfaceHolder holder)
    {
        float fastest = FastestRefresh();
        if (fastest > 0)
            holder.Surface?.SetFrameRate(fastest, (int)SurfaceFrameRateCompatibility.Default);
    }

    public void SurfaceChanged(ISurfaceHolder holder, [GeneratedEnum] global::Android.Graphics.Format format, int width, int height)
    {
        lock (_lock)
        {
            if (_window == 0 && holder.Surface is { } surface)
                _window = Native.ANativeWindow_fromSurface(JNIEnv.Handle, surface.Handle);
            (_width, _height) = (width, height);
        }
        _signal.Release();
    }

    public void SurfaceDestroyed(ISurfaceHolder holder)
    {
        Lost?.Invoke();
        lock (_lock)
        {
            if (_window != 0)
                Native.ANativeWindow_release(_window);
            (_window, _width, _height) = (0, 0, 0);
        }
    }
}
