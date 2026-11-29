using OsNet.Ui.Platform;

namespace OsNet.Ui.Tests;

public sealed class TouchGesturesTests
{
    private sealed class Recorder : IUiInputSink
    {
        public readonly List<string> Calls = [];

        public void Taken(long timestamp)
        {
        }

        public void PointerMove(int x, int y) => Calls.Add($"move {x},{y}");

        public void PointerButton(int button, bool down, int x, int y) => Calls.Add($"{(down ? "down" : "up")} {button} {x},{y}");

        public void PointerLeave() => Calls.Add("leave");

        public void Wheel(int notchesX, int notchesY, int x, int y) => Calls.Add($"wheel {notchesX},{notchesY}");

        public void Key(UiKey key, UiModifiers modifiers, int text, bool down) => Calls.Add("key");
    }

    [Fact]
    public void TapIsAClickWhereItEnded()
    {
        var sink = new Recorder();
        var touch = new TouchGestures(slop: 8);
        touch.Down(100, 200, sink);
        touch.Move(104, 203, sink);
        touch.Up(105, 204, sink);
        Assert.Equal(["move 100,200", "move 105,204", "down 0 105,204", "up 0 105,204", "leave"], sink.Calls);
    }

    [Fact]
    public void DragScrollsWithTheFingerAndClicksNothing()
    {
        var sink = new Recorder();
        var touch = new TouchGestures(slop: 8);
        touch.Down(100, 400, sink);
        touch.Move(100, 390, sink);                             // past the slop: scrolling, 10 px carried
        touch.Move(100, 300, sink);                             // 100 px up: one notch down, 40 px carried
        touch.Move(100, 280, sink);                             // 60 px: another
        touch.Move(100, 400, sink);                             // 120 px back down: two notches up
        touch.Up(100, 400, sink);
        Assert.Equal(["move 100,400", "wheel 0,1", "wheel 0,1", "wheel 0,-2", "leave"], sink.Calls);
    }

    [Fact]
    public void CancelledTouchClicksNothing()
    {
        var sink = new Recorder();
        var touch = new TouchGestures(slop: 8);
        touch.Down(10, 10, sink);
        touch.Cancel(sink);
        touch.Up(10, 10, sink);
        Assert.Equal(["move 10,10", "leave"], sink.Calls);
    }
}
