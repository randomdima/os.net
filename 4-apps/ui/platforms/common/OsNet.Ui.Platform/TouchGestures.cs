using System.Diagnostics;

namespace OsNet.Ui.Platform;

/// <summary>
/// The system's touch figures, in the window's pixels: how far a finger moves before a touch scrolls, how long it rests
/// before what it touches shows pressed, the release speeds that fling, the friction that slows a fling, the screen's
/// pixels per inch (a fling's physics is in inches), and a frame's time (a fling's pace).
/// </summary>
public readonly record struct TouchSettings(int Slop, int TapTimeoutMilliseconds, double MinimumFlingVelocity, double MaximumFlingVelocity,
    double FlingFriction, double PixelsPerInch, double FrameMilliseconds);

/// <summary>
/// One finger as the engine's pointer, with a phone's gestures, until the engine takes touch input itself (Tech-Debt W22).
/// <list type="bullet">
/// <item>A touch that rests <see cref="TouchSettings.TapTimeoutMilliseconds"/> presses what it touches; lifted, it clicks.</item>
/// <item>One that moves farther than <see cref="TouchSettings.Slop"/> pans instead, pixel for pixel, and cancels its press.</item>
/// <item>Unless the content may not pan that way (CSS touch-action, <see cref="IUiInputSink.TouchPans"/>): then it drags as the
/// pointer, pressed where it began, and is released without a click (a swipe the page handles).</item>
/// <item>Released fast enough, a pan flings: the content glides on and slows as Android's OverScroller has it, and a new
/// touch stops it without clicking.</item>
/// </list>
/// Times are <see cref="Stopwatch"/> timestamps; <see cref="Tick"/> moves a press's timer and a fling on.
/// </summary>
public sealed class TouchGestures(TouchSettings settings)
{
    private enum State
    {
        Idle,
        Touching,
        Pressed,
        Panning,
        Dragging,
        Flinging,
    }

    /// <summary>Android's VelocityTracker: the release speed is the last 100 ms's; a finger still for 40 ms has none.</summary>
    private const double HorizonMilliseconds = 100, StoppedMilliseconds = 40;

    /// <summary>OverScroller's: ln(0.78) / ln(0.9), the deceleration's power law, and the inflexion of its spline.</summary>
    private static readonly double s_decelerationRate = Math.Log(0.78) / Math.Log(0.9);
    private const double Inflexion = 0.35;

    private readonly List<(long Time, int X, int Y)> _samples = [];
    private State _state;
    private bool _stoppedFling;
    private int _startX, _startY, _lastX, _lastY;
    private long _downTime;
    private long _flingStart, _lastFrame;
    private double _flingDistance, _flingDuration, _directionX, _directionY, _flungX, _flungY;

    public void Down(int x, int y, long time, IUiInputSink sink)
    {
        _stoppedFling = _state == State.Flinging;
        (_state, _startX, _startY, _lastX, _lastY, _downTime) = (State.Touching, x, y, x, y, time);
        _samples.Clear();
        _samples.Add((time, x, y));
        sink.PointerTouch(true);
        sink.PointerMove(x, y);
    }

    public void Move(int x, int y, long time, IUiInputSink sink)
    {
        if (_state == State.Dragging)
        {
            sink.PointerMove(x, y);
            return;
        }
        if (_state is not (State.Touching or State.Pressed or State.Panning))
            return;
        _samples.Add((time, x, y));
        if (_state != State.Panning)
        {
            if (Math.Abs(x - _startX) <= settings.Slop && Math.Abs(y - _startY) <= settings.Slop)
                return;
            if (!sink.TouchPans(_startX, _startY, horizontally: Math.Abs(x - _startX) > Math.Abs(y - _startY)))
            {
                if (_state == State.Touching)
                    sink.PointerButton(Interaction.PrimaryButton, true, _startX, _startY);
                _state = State.Dragging;
                sink.PointerMove(x, y);
                return;
            }
            if (_state == State.Pressed)
                sink.PointerCancel();
            (_state, _lastX, _lastY) = (State.Panning, x, y);    // as Android: the content waits out the slop, then follows
            return;
        }
        if (x == _lastX && y == _lastY)
            return;
        sink.Pan(_lastX - x, _lastY - y, x, y);
        (_lastX, _lastY) = (x, y);
    }

    public void Up(int x, int y, long time, IUiInputSink sink)
    {
        if (_state is State.Idle or State.Flinging)
            return;                                             // the touch was cancelled
        switch (_state)
        {
            case State.Touching when !_stoppedFling:
                sink.PointerMove(x, y);
                sink.PointerButton(Interaction.PrimaryButton, true, x, y);
                sink.PointerButton(Interaction.PrimaryButton, false, x, y);
                break;
            case State.Pressed:
                sink.PointerButton(Interaction.PrimaryButton, false, x, y);
                break;
            case State.Dragging:
                sink.PointerButton(Interaction.PrimaryButton, false, x, y, click: false);
                break;
            case State.Panning:
                _samples.Add((time, x, y));
                if (Fling(time))
                {
                    sink.PointerLeave();
                    return;
                }
                break;
        }
        _state = State.Idle;
        sink.PointerLeave();                                    // no finger, no hover
    }

    /// <summary>The system took the gesture (a system swipe): nothing is clicked.</summary>
    public void Cancel(IUiInputSink sink)
    {
        if (_state is State.Pressed or State.Dragging)
            sink.PointerCancel();
        if (_state != State.Idle)
            sink.PointerLeave();
        _state = State.Idle;
    }

    /// <summary>Presses a touch that rested long enough, and moves a fling to <paramref name="now"/>.</summary>
    public void Tick(long now, IUiInputSink sink)
    {
        if (_state == State.Touching && !_stoppedFling && Milliseconds(_downTime, now) >= settings.TapTimeoutMilliseconds)
        {
            sink.PointerButton(Interaction.PrimaryButton, true, _startX, _startY);
            _state = State.Pressed;
        }
        if (_state != State.Flinging)
            return;
        _lastFrame = now;
        double t = Math.Min(1, Milliseconds(_flingStart, now) / _flingDuration);
        double travelled = _flingDistance * (1 - Math.Pow(1 - t, s_decelerationRate));
        double dx = travelled * _directionX - _flungX, dy = travelled * _directionY - _flungY;
        (int px, int py) = ((int)dx, (int)dy);                  // the fraction is carried to the next frame
        _flungX += px;
        _flungY += py;
        if (px != 0 || py != 0)
            sink.Pan(px, py, _lastX, _lastY);
        if (t >= 1)
            _state = State.Idle;
    }

    /// <summary>How long a wait for input may last before <see cref="Tick"/> has work: a press's timer, a fling's next frame.</summary>
    public int MillisecondsToNext(long now) => _state switch
    {
        State.Touching when !_stoppedFling => Math.Max(0, (int)Math.Ceiling(settings.TapTimeoutMilliseconds - Milliseconds(_downTime, now))),
        State.Flinging => Math.Max(0, (int)Math.Ceiling(settings.FrameMilliseconds - Milliseconds(_lastFrame, now))),
        _ => int.MaxValue,
    };

    /// <summary>Starts a fling from the release's speed, if fast enough: OverScroller's distance and duration for it.</summary>
    private bool Fling(long time)
    {
        (long last, int lastX, int lastY) = _samples[^1];
        int first = _samples.FindIndex(s => Milliseconds(s.Time, last) <= HorizonMilliseconds);
        (long from, int fromX, int fromY) = _samples[first];
        int moving = _samples.FindLastIndex(s => s.X != lastX || s.Y != lastY);
        double seconds = Milliseconds(from, last) / 1000;
        if (seconds <= 0 || moving < 0 || Milliseconds(_samples[moving].Time, time) > StoppedMilliseconds)
            return false;
        double vx = (fromX - lastX) / seconds, vy = (fromY - lastY) / seconds;   // the content's way: against the finger
        double speed = Math.Sqrt(vx * vx + vy * vy);
        if (speed < settings.MinimumFlingVelocity)
            return false;
        double scale = Math.Min(speed, settings.MaximumFlingVelocity) / speed;
        (vx, vy, speed) = (vx * scale, vy * scale, speed * scale);
        double physical = 9.80665 * 39.37 * settings.PixelsPerInch * 0.84;      // gravity in pixels per s², as OverScroller
        double l = Math.Log(Inflexion * speed / (settings.FlingFriction * physical));
        _flingDuration = 1000 * Math.Exp(l / (s_decelerationRate - 1));
        _flingDistance = settings.FlingFriction * physical * Math.Exp(s_decelerationRate / (s_decelerationRate - 1) * l);
        (_directionX, _directionY, _flungX, _flungY) = (vx / speed, vy / speed, 0, 0);
        (_state, _flingStart, _lastFrame) = (State.Flinging, time, time);
        return true;
    }

    private static double Milliseconds(long from, long to) => (to - from) * 1000.0 / Stopwatch.Frequency;
}
