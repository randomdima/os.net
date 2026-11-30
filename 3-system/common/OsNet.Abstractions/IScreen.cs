namespace OsNet.Devices
{
    /// <summary>
    /// Lends the screen to one app at a time: what it presents is shown instead of the console until it gives the screen
    /// back, or stops. V3's demos draw into the lent surface; a Vulkan swapchain presents through the same lease, which
    /// is a presentation port (GPU-Plan.md §4.0).
    /// </summary>
    public interface IScreen
    {
        /// <summary>The screen for the caller alone, or null when another app has it or there is no GPU scanout.</summary>
        IScreenLease TryAcquire();

        /// <summary>The size the display asks for now, lent or not; (0, 0) when there is no screen to lend.</summary>
        (int Width, int Height) Mode { get; }

        /// <summary>The display's refresh rate in millihertz: its EDID's where it says, else 60 Hz.</summary>
        int RefreshMillihertz { get; }
    }

    /// <summary>The lent screen: a port of the scanout's size when lent; disposing it shows the console again.</summary>
    public interface IScreenLease : IPresentationPort
    {
    }
}
