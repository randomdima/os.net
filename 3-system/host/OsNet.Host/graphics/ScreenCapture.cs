using System;
using OsNet.Devices;

namespace OsNet.Host
{
    /// <summary>
    /// <see cref="IScreenCapture"/> over what the display shows (GPU-Device-Plan.md R0): an app's lease of the GPU scanout
    /// while one is shown (<see cref="ScreenService"/>), else the console's surface (<see cref="TerminalService"/>).
    /// </summary>
    internal sealed class ScreenCapture(ScreenService screen, TerminalService terminal) : IScreenCapture
    {
        public ScreenCaptureResult Capture(Span<uint> pixels) => screen.CaptureLease(pixels) ?? terminal.Capture(pixels);
    }
}
