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

        public void Pan(int pixelsX, int pixelsY, int x, int y) => Calls.Add($"pan {pixelsX},{pixelsY}");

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
        touch.Move(100, 395, sink);                             // within the slop: nothing yet
        touch.Move(100, 390, sink);                             // past it: the content follows from where the finger was
        touch.Move(97, 300, sink);
        touch.Move(97, 300, sink);                              // no movement, no pan
        touch.Move(97, 400, sink);
        touch.Up(97, 400, sink);
        Assert.Equal(["move 100,400", "pan 0,10", "pan 3,90", "pan 0,-100", "leave"], sink.Calls);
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
