using System;
using OsNet.Devices;
using OsNet.Drivers.Hardware;

namespace OsNet.Drivers.Display
{
    /// <summary>
    /// The boot framebuffer the firmware set up, claimed from the nucleus: drawing is presenting, and the mode never
    /// changes. While it is claimed the nucleus log stays on serial; disposing gives it back (OS-Plan.md D22).
    /// </summary>
    /// <remarks>
    /// The nucleus maps it write-combining, so drawing only ever writes rows; reading them back is for screen captures
    /// (<see cref="ReadRow"/>).
    /// </remarks>
    public sealed unsafe class FirmwareFramebuffer : IDisplaySurface, IDisposable
    {
        private readonly byte* _pixels;
        private readonly int _pitch;
        private readonly FramebufferInfo _info;
        private bool _released;

        private FirmwareFramebuffer(FramebufferInfo info)
        {
            _info = info;
            _pixels = (byte*)info.Address;
            _pitch = (int)info.Pitch;
            Width = (int)info.Width;
            Height = (int)info.Height;
        }

        /// <summary>Takes the framebuffer from the nucleus; null if there is none, it is held, or its pixels are not 32-bit.</summary>
        public static FirmwareFramebuffer Claim()
        {
            FramebufferInfo info;
            if (Nucleus.FramebufferClaim(&info) != 0)
                return null;
            if (info.BitsPerPixel != 32)
            {
                Nucleus.FramebufferRelease();
                return null;
            }
            return new FirmwareFramebuffer(info);
        }

        /// <summary>
        /// The EDID the firmware read from the framebuffer's display (<see cref="Edid.Parse"/> reads it), claimed or not;
        /// empty when it gave none. The device's firmware, whose display a GPU driver inherits, says here what that display is.
        /// </summary>
        public static byte[] ReadEdid()
        {
            int size = Nucleus.FramebufferEdid(null, 0);
            if (size <= 0)
                return [];
            var edid = new byte[size];
            fixed (byte* destination = edid)
                return Nucleus.FramebufferEdid(destination, size) == size ? edid : [];
        }

        public int Width { get; }
        public int Height { get; }

        /// <summary>Where the firmware placed the pixels in physical memory: what the display engine scans out.</summary>
        public ulong PhysicalAddress => _info.Physical;

        /// <summary>Bytes from one row to the next.</summary>
        public int Pitch => _pitch;

        public uint Pack(uint rgb)
        {
            uint r = (rgb >> 16) & 0xFF, g = (rgb >> 8) & 0xFF, b = rgb & 0xFF;
            return Scale(r, _info.RedSize) << _info.RedShift | Scale(g, _info.GreenSize) << _info.GreenShift | Scale(b, _info.BlueSize) << _info.BlueShift;

            static uint Scale(uint value, byte bits) => bits >= 8 ? value << (bits - 8) : value >> (8 - bits);
        }

        public Span<uint> Row(int y)
        {
            ObjectDisposedException.ThrowIf(_released, this);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)y, (uint)Height, nameof(y));
            return new Span<uint>(_pixels + (long)y * _pitch, Width);
        }

        /// <summary>The pixel layout the firmware chose.</summary>
        public PixelLayout Layout => new PixelLayout(_info.RedShift, _info.RedSize, _info.GreenShift, _info.GreenSize, _info.BlueShift, _info.BlueSize);

        /// <summary>
        /// Row <paramref name="y"/> as the display shows it, as 0x00RRGGBB: read from the framebuffer with streaming
        /// loads (<see cref="ScanoutRead"/>).
        /// </summary>
        public void ReadRow(int y, Span<uint> destination)
        {
            ObjectDisposedException.ThrowIf(_released, this);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)y, (uint)Height, nameof(y));
            Span<uint> row = destination[..Width];
            ScanoutRead.CopyStreaming((uint*)(_pixels + (long)y * _pitch), row);
            ScanoutRead.ToRgb(row, Layout);
        }

        public void Present(int x, int y, int width, int height)
        {
        }

        public event Action ModeRequested
        {
            add { }
            remove { }
        }

        public bool ApplyRequestedMode() => false;

        /// <summary>Gives the framebuffer back to the nucleus, which clears it and draws its log there again.</summary>
        public void Dispose()
        {
            if (_released)
                return;
            _released = true;
            Nucleus.FramebufferRelease();
        }
    }
}
