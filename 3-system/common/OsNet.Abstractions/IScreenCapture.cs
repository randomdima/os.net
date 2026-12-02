using System;

namespace OsNet.Devices
{
    /// <summary>
    /// Reads back what the display shows (GPU-Device-Plan.md R0): the memory being scanned out, not a copy kept beside it,
    /// so a screen that went wrong shows wrong. For diagnostics, such as the admin service's <c>/screen</c>.
    /// </summary>
    public interface IScreenCapture
    {
        /// <summary>
        /// Copies what the display shows now into <paramref name="pixels"/>: 0x00RRGGBB, row after row, no padding. A
        /// buffer smaller than the screen is left alone and the result says the size needed
        /// (<see cref="ScreenCaptureStatus.BufferTooSmall"/>): an empty span asks for the size.
        /// </summary>
        /// <remarks>
        /// The frame is whole: the console is never caught halfway through drawing. A screen another app draws on is
        /// read as it is, which may be between two of its frames.
        /// </remarks>
        ScreenCaptureResult Capture(Span<uint> pixels);
    }

    public enum ScreenCaptureStatus
    {
        Captured,
        /// <summary>The buffer holds fewer than Width × Height pixels; nothing was read.</summary>
        BufferTooSmall,
        /// <summary>Something is shown that cannot be read back; <see cref="ScreenCaptureResult.Source"/> says what.</summary>
        Unreadable,
        /// <summary>Nothing is shown: no framebuffer and no GPU scanout, or the host does not hold the screen.</summary>
        NoScreen,
    }

    /// <summary>A capture's outcome: the screen's size and what was shown (the console on the framebuffer, an app's lease…).</summary>
    public readonly record struct ScreenCaptureResult(ScreenCaptureStatus Status, int Width, int Height, string Source);
}
