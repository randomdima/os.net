using System;
using OsNet.Devices;
using OsNet.Drivers.Hardware;

namespace OsNet.Drivers.Display
{
    /// <summary>
    /// The boot framebuffer the firmware set up, claimed from the nucleus: drawing is presenting, and the mode never
    /// changes. While it is claimed the nucleus log stays on serial; disposing gives it back (OS-Plan.md D22).
    /// </summary>
    /// <remarks>The nucleus maps it write-combining, so rows are only ever written.</remarks>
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

        public int Width { get; }
        public int Height { get; }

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
