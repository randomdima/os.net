using System.Diagnostics;
using Android.Content;
using Android.Runtime;
using Android.Text;
using Android.Views;
using Android.Views.InputMethods;

namespace OsNet.Ui.Platform.Android;

/// <summary>
/// The view an activity shows an app's UI in, for <see cref="AndroidPlatform"/>. Its surface's buffer is in CSS pixels
/// (density-independent ones), which the compositor scales to the screen: blurry text, but the right size until the engine
/// draws at the screen's scale (Tech-Debt W4). It is a text editor for the on-screen keyboard while a text control has the
/// focus (<see cref="TextConnection"/>). Its callbacks come on the main thread; the app reads it from its own.
/// </summary>
public sealed class UiSurfaceView : SurfaceView, ISurfaceHolderCallback
{
    internal enum InputKind
    {
        Down,
        Move,
        Up,
        Cancel,
        KeyDown,
        KeyUp,
    }

    /// <summary>A touch at (X, Y), or a key with the UTF-32 character it types (0 for none).</summary>
    internal readonly record struct InputItem(InputKind Kind, int X, int Y, long Timestamp, UiKey Key = UiKey.Other, UiModifiers Modifiers = UiModifiers.None, int Text = 0);

    private readonly object _lock = new object();
    private readonly Queue<InputItem> _input = new Queue<InputItem>();
    private readonly SemaphoreSlim _signal = new SemaphoreSlim(0);
    private readonly float _density;
    private nint _window;
    private int _width, _height;
    private float _toBuffer = 1;
    private bool _textInput;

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

    /// <summary>Waits up to <paramref name="milliseconds"/> for input, and hands over all that came.</summary>
    internal List<InputItem> TakeInput(int milliseconds)
    {
        _signal.Wait(milliseconds);
        lock (_lock)
        {
            var input = new List<InputItem>(_input);
            _input.Clear();
            return input;
        }
    }

    private void Enqueue(InputItem item)
    {
        lock (_lock)
            _input.Enqueue(item);
        _signal.Release();
    }

    /// <summary>A key pressed and released, as the on-screen keyboard's text and edits arrive.</summary>
    internal void Press(UiKey key, int text = 0)
    {
        long now = Stopwatch.GetTimestamp();
        Enqueue(new InputItem(InputKind.KeyDown, 0, 0, now, key, UiModifiers.None, text));
        Enqueue(new InputItem(InputKind.KeyUp, 0, 0, now, key, UiModifiers.None, text));
    }

    /// <summary>
    /// Shows the on-screen keyboard while a text control has the focus (again on <paramref name="reshow"/>), and hides it
    /// when none has. From any thread.
    /// </summary>
    internal void ShowKeyboard(bool active, bool reshow)
    {
        Post(() =>
        {
            var keyboard = (InputMethodManager)Context!.GetSystemService(Context.InputMethodService)!;
            if (active != _textInput)
            {
                _textInput = active;
                keyboard.RestartInput(this);                    // the keyboard asks for a connection anew, or drops it
            }
            if (active)
            {
                RequestFocus();
                keyboard.ShowSoftInput(this, ShowFlags.Implicit);
            }
            else if (!reshow)
                keyboard.HideSoftInputFromWindow(WindowToken, HideSoftInputFlags.None);
        });
    }

    public override bool OnCheckIsTextEditor() => _textInput;

    public override IInputConnection OnCreateInputConnection(EditorInfo outAttrs)
    {
        if (!_textInput)
            return null;
        // No suggestions: the engine has no composition, so a keyboard that rewrites words already typed could not; the word
        // being composed is typed as it changes (TextConnection). No full-screen editor in landscape: the page is the editor.
        outAttrs.InputType = InputTypes.ClassText | InputTypes.TextFlagNoSuggestions;
        outAttrs.ImeOptions = (ImeFlags)ImeAction.Done | ImeFlags.NoExtractUi | ImeFlags.NoFullscreen;
        return new TextConnection(this);
    }

    /// <summary>A hardware key, or one the on-screen keyboard sends as a key (Backspace, Enter).</summary>
    public override bool OnKeyDown([GeneratedEnum] Keycode keyCode, KeyEvent e) => Key(e, down: true) || base.OnKeyDown(keyCode, e);

    public override bool OnKeyUp([GeneratedEnum] Keycode keyCode, KeyEvent e) => Key(e, down: false) || base.OnKeyUp(keyCode, e);

    /// <summary>Queues a key the engine knows, or one that types a character; false for the system's (Back, volume).</summary>
    internal bool Key(KeyEvent e, bool down)
    {
        UiKey key = AndroidKeys.KeyOf(e.KeyCode);
        int text = e.GetUnicodeChar(e.MetaState & ~MetaKeyStates.CtrlMask);
        if (key == UiKey.Other && text == 0)
            return false;
        Enqueue(new InputItem(down ? InputKind.KeyDown : InputKind.KeyUp, 0, 0, Stopwatch.GetTimestamp(), key, AndroidKeys.ModifiersOf(e.MetaState), text));
        return true;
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
            Enqueue(new InputItem(InputKind.Cancel, 0, 0, Stopwatch.GetTimestamp()));
            ThreeFingers?.Invoke();
            return true;
        }
        InputKind? kind = e.ActionMasked switch
        {
            MotionEventActions.Down => InputKind.Down,
            MotionEventActions.Move => InputKind.Move,
            MotionEventActions.Up => InputKind.Up,
            MotionEventActions.Cancel => InputKind.Cancel,
            _ => null,                                          // other fingers: one finger is the pointer
        };
        if (kind != null)
            Enqueue(new InputItem(kind.Value, (int)(e.GetX() * _toBuffer), (int)(e.GetY() * _toBuffer), Stopwatch.GetTimestamp()));
        return true;
    }

    /// <summary>
    /// Asks for the display's fastest refresh: an unmarked surface is left at the system's default (60 Hz on a 120 Hz phone).
    /// Android 10 has no asking: the system's choice stays.
    /// </summary>
    public void SurfaceCreated(ISurfaceHolder holder)
    {
        float fastest = FastestRefresh();
        if (fastest > 0 && OperatingSystem.IsAndroidVersionAtLeast(30))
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
