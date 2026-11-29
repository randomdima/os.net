using System;

namespace OsNet.Devices
{
    /// <summary>
    /// A screen of 32-bit pixels that one consumer draws into and presents: the firmware framebuffer, or a GPU's scanout.
    /// The seed of GPU-Plan.md §4.0's presentation port.
    /// </summary>
    public interface IDisplaySurface
    {
        int Width { get; }
        int Height { get; }

        /// <summary>A colour given as 0xRRGGBB, as a pixel of this surface.</summary>
        uint Pack(uint rgb);

        /// <summary>Row <paramref name="y"/>'s pixels; valid until the mode changes (<see cref="ApplyRequestedMode"/>).</summary>
        /// <remarks>The memory may be write-combining: draw a row elsewhere and copy it in, rather than read it back.</remarks>
        Span<uint> Row(int y);

        /// <summary>Shows what was drawn in the rectangle. A device failure is counted by the surface, not thrown.</summary>
        void Present(int x, int y, int width, int height);

        /// <summary>Raised, on a driver thread, when the display asks for another mode (its window was resized).</summary>
        event Action ModeRequested;

        /// <summary>Switches to the mode the display asks for, if it differs from the current one.</summary>
        /// <returns>True when the size changed: the surface is blank, and every row must be drawn and presented again.</returns>
        bool ApplyRequestedMode();
    }
}
