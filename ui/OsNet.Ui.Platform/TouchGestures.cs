namespace OsNet.Ui.Platform;

/// <summary>
/// One finger as the mouse the engine knows, until it takes touch input itself (Tech-Debt W22): a tap is a primary click
/// where it ended; a drag farther than <c>slop</c> pixels scrolls, a wheel notch per <see cref="Interaction.WheelStep"/>
/// pixels, so content follows the finger. Coordinates are the window's pixels.
/// </summary>
public sealed class TouchGestures(int slop)
{
    private int _startX, _startY, _lastX, _lastY, _carryX, _carryY;
    private bool _down, _scrolling;

    public void Down(int x, int y, IUiInputSink sink)
    {
        (_startX, _startY, _lastX, _lastY, _carryX, _carryY, _down, _scrolling) = (x, y, x, y, 0, 0, true, false);
        sink.PointerMove(x, y);
    }

    public void Move(int x, int y, IUiInputSink sink)
    {
        if (!_down)
            return;
        _scrolling |= Math.Abs(x - _startX) > slop || Math.Abs(y - _startY) > slop;
        if (!_scrolling)
            return;
        _carryX += _lastX - x;
        _carryY += _lastY - y;
        (_lastX, _lastY) = (x, y);
        int notchesX = _carryX / Interaction.WheelStep, notchesY = _carryY / Interaction.WheelStep;
        if (notchesX == 0 && notchesY == 0)
            return;
        _carryX -= notchesX * Interaction.WheelStep;
        _carryY -= notchesY * Interaction.WheelStep;
        sink.Wheel(notchesX, notchesY, x, y);
    }

    public void Up(int x, int y, IUiInputSink sink)
    {
        if (!_down)
            return;
        _down = false;
        if (!_scrolling)
        {
            sink.PointerMove(x, y);
            sink.PointerButton(Interaction.PrimaryButton, true, x, y);
            sink.PointerButton(Interaction.PrimaryButton, false, x, y);
        }
        sink.PointerLeave();                                    // no finger, no hover
    }

    /// <summary>The system took the gesture (a system swipe): nothing is clicked.</summary>
    public void Cancel(IUiInputSink sink)
    {
        if (!_down)
            return;
        _down = false;
        sink.PointerLeave();
    }
}
