using System;
using System.Threading;
using System.Threading.Tasks;

namespace OsNet.Devices
{
    /// <summary>The pixel layouts a scanout shows in place: 32-bit pixels, the top byte ignored.</summary>
    public enum ScanoutFormat
    {
        /// <summary>Blue, green, red, unused in memory order: 0xXXRRGGBB as a little-endian word (Vulkan's B8G8R8A8).</summary>
        B8G8R8X8,
    }

    /// <summary>
    /// A frame a display reads in place, without a copy: device memory its scanout engine can show.
    /// <paramref name="Resource"/> is the port's name for that memory: a virtio-gpu blob resource id (GPU-Plan.md V4), a
    /// VRAM address for a display engine's page flips (G9).
    /// </summary>
    public readonly record struct ScanoutBuffer(ulong Resource, int Width, int Height, int Stride, ScanoutFormat Format);

    /// <summary>
    /// GPU-Plan.md §4.0's presentation port: what a swapchain presents through. Frames are either shown in place
    /// (<see cref="ShowAsync"/>, when <see cref="CanScanOut"/>) or copied into the surface's rows and presented, as the
    /// console and V3's demos do (<see cref="IDisplaySurface"/>). One presenter at a time: the screen is lent.
    /// </summary>
    public interface IPresentationPort : IDisplaySurface, IDisposable
    {
        /// <summary>Frames in device memory can be shown in place; otherwise they are copied into the rows.</summary>
        bool CanScanOut { get; }

        /// <summary>The display's refresh rate in millihertz: the pace a FIFO presenter shows frames at.</summary>
        int RefreshMillihertz { get; }

        /// <summary>The size the display asks for now; it differs from Width × Height after a mode request until the presenter follows.</summary>
        int RequestedWidth { get; }
        int RequestedHeight { get; }

        /// <summary>The port was taken away (the lease ended): nothing shows any more.</summary>
        bool IsLost { get; }

        /// <summary>Presents and shows that failed on the device (counted, not thrown by <see cref="IDisplaySurface.Present"/>).</summary>
        int Errors { get; }

        /// <summary>
        /// Shows <paramref name="buffer"/> from now on, in place of whatever the port showed. Completes once the device has
        /// taken it, so the buffer shown before is free again; faults if the device refused it or the port is lost.
        /// Allocates nothing once warm.
        /// </summary>
        ValueTask ShowAsync(ScanoutBuffer buffer, CancellationToken cancellationToken = default);
    }
}
