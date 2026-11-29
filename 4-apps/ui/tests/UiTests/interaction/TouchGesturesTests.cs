using System.Diagnostics;
using OsNet.Ui.Platform;

namespace OsNet.Ui.Tests;

public sealed class TouchGesturesTests
{
    /// <summary>A phone's figures in CSS pixels: Android's defaults at 160 dpi, a 120 Hz frame.</summary>
    private static readonly TouchSettings s_phone = new TouchSettings(Slop: 8, TapTimeoutMilliseconds: 100, MinimumFlingVelocity: 50,
        MaximumFlingVelocity: 8000, FlingFriction: 0.015, PixelsPerInch: 160, FrameMilliseconds: 1000 / 120.0);

    private sealed class Recorder : IUiInputSink
    {
        public readonly List<string> Calls = [];
        public bool Pans = true, Touch;

        public void Taken(long timestamp)
        {
        }

        public void PointerMove(int x, int y) => Calls.Add($"move {x},{y}");

        public void PointerButton(int button, bool down, int x, int y, bool click) => Calls.Add($"{(down ? "down" : "up")} {button} {x},{y}{(click ? "" : " noclick")}");

        public void PointerTouch(bool touch) => Touch = touch;

        public bool TouchPans(int x, int y, bool horizontally) => Pans;

        public void PointerLeave() => Calls.Add("leave");

        public void PointerCancel() => Calls.Add("cancel");

        public void Wheel(int notchesX, int notchesY, int x, int y) => Calls.Add($"wheel {notchesX},{notchesY}");

        public void Pan(int pixelsX, int pixelsY, int x, int y) => Calls.Add($"pan {pixelsX},{pixelsY}");

        public void Key(UiKey key, UiModifiers modifiers, int text, bool down) => Calls.Add("key");
    }

    private static long At(double milliseconds) => (long)(milliseconds * Stopwatch.Frequency / 1000);

    [Fact]
    public void AQuickTapIsAClickWhereItEnded()
    {
        var sink = new Recorder();
        var touch = new TouchGestures(s_phone);
        touch.Down(100, 200, At(0), sink);
        touch.Move(104, 203, At(20), sink);
        touch.Tick(At(30), sink);
        touch.Up(105, 204, At(40), sink);
        Assert.Equal(["move 100,200", "move 105,204", "down 0 105,204", "up 0 105,204", "leave"], sink.Calls);
    }

    [Fact]
    public void ARestingTouchShowsPressedThenClicksWhenLifted()
    {
        var sink = new Recorder();
        var touch = new TouchGestures(s_phone);
        touch.Down(100, 200, At(0), sink);
        Assert.Equal(100, touch.MillisecondsToNext(At(0)));
        touch.Tick(At(100), sink);
        Assert.Equal(["move 100,200", "down 0 100,200"], sink.Calls);
        touch.Up(101, 200, At(300), sink);
        Assert.Equal(["move 100,200", "down 0 100,200", "up 0 101,200", "leave"], sink.Calls);
    }

    [Fact]
    public void APressThatBecomesAScrollIsCancelledAndPansAfterTheSlop()
    {
        var sink = new Recorder();
        var touch = new TouchGestures(s_phone);
        touch.Down(100, 400, At(0), sink);
        touch.Tick(At(120), sink);
        touch.Move(100, 395, At(130), sink);                    // within the slop
        touch.Move(100, 390, At(140), sink);                    // past it: cancelled; the content waits out the slop
        touch.Move(97, 300, At(150), sink);
        touch.Move(97, 300, At(160), sink);                     // no movement, no pan
        touch.Move(97, 400, At(170), sink);
        touch.Move(97, 400, At(300), sink);
        touch.Up(97, 400, At(300), sink);                       // still for 130 ms: no fling
        Assert.Equal(["move 100,400", "down 0 100,400", "cancel", "pan 3,90", "pan 0,-100", "leave"], sink.Calls);
        Assert.Equal(int.MaxValue, touch.MillisecondsToNext(At(300)));
    }

    [Fact]
    public void AFastReleaseFlingsOnSlowingDownAndANewTouchStopsItWithoutAClick()
    {
        var sink = new Recorder();
        var touch = new TouchGestures(s_phone);
        touch.Down(100, 600, At(0), sink);
        for (int i = 1; i <= 10; i++)
            touch.Move(100, 600 - 30 * i, At(i * 8), sink);    // upward at 3750 px/s
        touch.Up(100, 300, At(80), sink);
        int start = sink.Calls.Count;
        var steps = new List<int>();
        for (int frame = 1; frame <= 30; frame++)
        {
            touch.Tick(At(80 + frame * 1000 / 120.0), sink);
            steps.Add(sink.Calls.Skip(start).Where(c => c.StartsWith("pan ")).Sum(c => int.Parse(c.Split(',')[1])));
        }
        Assert.True(steps[0] > 0, "the content glides on the way the finger pushed it");
        Assert.True(steps[^1] - steps[^2] < steps[1] - steps[0], "and slows down");
        Assert.InRange(touch.MillisecondsToNext(At(80 + 31 * 1000 / 120.0)), 0, 9);  // still gliding: the next frame

        sink.Calls.Clear();
        touch.Down(50, 50, At(400), sink);
        touch.Tick(At(600), sink);
        touch.Up(50, 50, At(620), sink);
        Assert.Equal(["move 50,50", "leave"], sink.Calls);
        Assert.Equal(int.MaxValue, touch.MillisecondsToNext(At(620)));
    }

    [Fact]
    public void ADragTheContentMayNotPanIsAPointerDragReleasedWithoutAClick()
    {
        var sink = new Recorder { Pans = false };
        var touch = new TouchGestures(s_phone);
        touch.Down(100, 200, At(0), sink);
        touch.Move(104, 201, At(10), sink);                     // within the slop
        touch.Move(130, 202, At(20), sink);
        touch.Move(160, 205, At(40), sink);
        touch.Up(160, 205, At(60), sink);
        Assert.True(sink.Touch);
        Assert.Equal(["move 100,200", "down 0 100,200", "move 130,202", "move 160,205", "up 0 160,205 noclick", "leave"], sink.Calls);
    }

    [Fact]
    public void ACancelledTouchClicksNothing()
    {
        var sink = new Recorder();
        var touch = new TouchGestures(s_phone);
        touch.Down(10, 10, At(0), sink);
        touch.Tick(At(150), sink);
        touch.Cancel(sink);
        touch.Up(10, 10, At(200), sink);
        Assert.Equal(["move 10,10", "down 0 10,10", "cancel", "leave"], sink.Calls);
    }
}
