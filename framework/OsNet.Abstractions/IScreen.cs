using System;

namespace OsNet.Devices
{
    /// <summary>
    /// Lends the screen to one app at a time: what it presents on the lent surface is shown instead of the console until
    /// it gives the screen back, or stops. The smallest presentation plumbing an app can reach (GPU-Plan.md V3); V4's
    /// swapchain goes through the presentation port instead (§4.0).
    /// </summary>
    public interface IScreen
    {
        /// <summary>The screen for the caller alone, or null when another app has it or there is no GPU scanout.</summary>
        IScreenLease TryAcquire();
    }

    /// <summary>The lent screen: a surface of the scanout's size when lent; disposing it shows the console again.</summary>
    public interface IScreenLease : IDisplaySurface, IDisposable
    {
        /// <summary>Presents that failed on the device (counted, not thrown).</summary>
        int Errors { get; }
    }
}
