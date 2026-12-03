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

        /// <summary>
        /// The display's refresh rate in millihertz, as the display runs it: the EDID's timing for the scanned-out mode where
        /// the display lists it, else the rate the driver measured, else 60 Hz. Not a pacing period: a port's
        /// <see cref="IPresentationPort.RefreshMillihertz"/> is, in the machine's own clock.
        /// </summary>
        int RefreshMillihertz { get; }

        /// <summary>What the display says about itself (its EDID); null when it says nothing (no EDID, or no screen).</summary>
        DisplayIdentity Display { get; }
    }

    /// <summary>
    /// What a display says about itself, from its EDID: what the Vulkan front end reports for it
    /// (<c>VkDisplayPropertiesKHR</c>) and the UI's density follows.
    /// </summary>
    /// <param name="Name">The EDID's product name; the maker's PNP ID when it gives none.</param>
    /// <param name="WidthMillimetres">The visible area (the preferred timing's image size, else the basic block's centimetres); 0 when the display gives no size.</param>
    /// <param name="NativeWidth">The preferred mode's size and rate: the panel's own resolution; 0 when the EDID has no detailed timing.</param>
    public sealed record DisplayIdentity(string Name, int WidthMillimetres, int HeightMillimetres, int NativeWidth, int NativeHeight, int NativeRefreshMillihertz);

    /// <summary>The lent screen: a port of the scanout's size when lent; disposing it shows the console again.</summary>
    public interface IScreenLease : IPresentationPort
    {
    }
}
