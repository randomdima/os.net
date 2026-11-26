using OsNet.Kernel.Boot;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Console
{
    /// <summary>
    /// The nucleus's minimal text console on the boot framebuffer, for boot, panics and the recovery shell: a grid of
    /// font cells with a cursor, scrolling, and a minimal control set (<c>\n</c>, <c>\r</c>, <c>\b</c>, <c>\t</c>).
    /// While the host's terminal holds the framebuffer (<see cref="Claim"/>), the nucleus log is serial-only.
    /// </summary>
    /// <remarks>
    /// Pixels are drawn into a RAM shadow buffer and mirrored to the framebuffer, which is mapped
    /// write-combining: reading video memory back (to scroll) would be very slow, so the framebuffer is only
    /// ever written. Allocation-free after <see cref="Initialize"/>, so panics and interrupt handlers can print.
    /// </remarks>
    internal static unsafe class FramebufferConsole
    {
        private const uint Foreground = 0xD0D0D0;
        private const uint Background = 0x101418;
        private const int TabWidth = 8;

        private static byte* s_screen;
        private static byte* s_shadow;
        private static ulong s_pitch;
        private static ulong s_width;
        private static ulong s_height;
        private static uint s_foreground;
        private static uint s_background;
        private static int s_columns;
        private static int s_rows;
        private static int s_column;
        private static int s_row;
        private static LimineFramebuffer* s_framebuffer;
        private static bool s_claimed;

        public static bool IsAvailable => s_screen != null;
        public static int Columns => s_columns;
        public static int Rows => s_rows;
        public static ulong PixelWidth => s_width;
        public static ulong PixelHeight => s_height;

        public static void Initialize(BootRequests* boot)
        {
            var response = (FramebufferResponse*)boot->Framebuffer.Response;
            if (response == null || response->FramebufferCount == 0 || !PsfFont.Initialize())
                return;
            LimineFramebuffer* fb = response->Framebuffers[0];
            if (fb->BitsPerPixel != 32)
                return;                                         // every UEFI GOP and QEMU mode in use is 32 bpp

            s_framebuffer = fb;
            s_width = fb->Width;
            s_height = fb->Height;
            s_pitch = fb->Pitch;
            s_foreground = Pack(fb, Foreground);
            s_background = Pack(fb, Background);
            s_columns = (int)(s_width / PsfFont.Width);
            s_rows = (int)(s_height / PsfFont.Height);

            ulong bytes = s_pitch * s_height;
            ulong physical = PhysicalMemory.FromVirtual((ulong)fb->Address);
            s_shadow = (byte*)KernelAddressSpace.AllocateZeroed(bytes);
            s_screen = (byte*)KernelAddressSpace.MapMmio(physical, bytes, CacheMode.WriteCombining);
            Clear();
        }

        /// <remarks>Callers serialise through the log's lock (<see cref="Diagnostics.Log.ClearScreen"/>), not the kernel lock: logging happens under the kernel lock too.</remarks>
        public static void Clear()
        {
            if (s_screen == null || s_claimed)
                return;
            Fill32((uint*)s_shadow, s_background, s_pitch * s_height / 4);
            Copy64((ulong*)s_screen, (ulong*)s_shadow, s_pitch * s_height / 8);
            s_column = 0;
            s_row = 0;
        }

        /// <summary>The framebuffer, for the host's terminal (OsNetCap_FramebufferClaim); the nucleus stops drawing until <see cref="Release"/>.</summary>
        /// <returns>False if there is none, or it is claimed already.</returns>
        /// <remarks>Callers serialise through the log's lock (<see cref="Diagnostics.Log.ClaimScreen"/>).</remarks>
        public static bool Claim(FramebufferInfo* info)
        {
            if (s_screen == null || s_claimed)
                return false;
            s_claimed = true;
            info->Address = (ulong)s_screen;
            info->Width = s_width;
            info->Height = s_height;
            info->Pitch = s_pitch;
            info->BitsPerPixel = s_framebuffer->BitsPerPixel;
            info->RedSize = s_framebuffer->RedMaskSize;
            info->RedShift = s_framebuffer->RedMaskShift;
            info->GreenSize = s_framebuffer->GreenMaskSize;
            info->GreenShift = s_framebuffer->GreenMaskShift;
            info->BlueSize = s_framebuffer->BlueMaskSize;
            info->BlueShift = s_framebuffer->BlueMaskShift;
            return true;
        }

        /// <summary>The nucleus draws again, on a cleared screen. Callers serialise as for <see cref="Claim"/>.</summary>
        public static void Release()
        {
            if (!s_claimed)
                return;
            s_claimed = false;
            Clear();
        }

        /// <summary>Draws even while the host holds the framebuffer: the last words of a panic.</summary>
        public static void TakeBackForPanic() => s_claimed = false;

        /// <remarks>Only <see cref="Diagnostics.Log"/> calls this, inside its lock.</remarks>
        public static void Write(char c)
        {
            if (s_screen == null || s_claimed)
                return;
            switch (c)
            {
                case '\n':
                    s_column = 0;
                    NextRow();
                    break;
                case '\r':
                    s_column = 0;
                    break;
                case '\b':
                    if (s_column > 0)
                    {
                        s_column--;
                        DrawCell(s_column, s_row, ' ');
                    }
                    break;
                case '\t':
                    do
                        Put(' ');
                    while (s_column % TabWidth != 0);
                    break;
                default:
                    if (c >= ' ')
                        Put(c);
                    break;
            }
        }

        private static void Put(char c)
        {
            if (s_column == s_columns)
            {
                s_column = 0;
                NextRow();
            }
            DrawCell(s_column, s_row, c);
            s_column++;
        }

        private static void NextRow()
        {
            if (s_row + 1 < s_rows)
            {
                s_row++;
                return;
            }
            Scroll();
        }

        private static void Scroll()
        {
            ulong rowBytes = s_pitch * PsfFont.Height;
            ulong keptBytes = rowBytes * (ulong)(s_rows - 1);
            Copy64((ulong*)s_shadow, (ulong*)(s_shadow + rowBytes), keptBytes / 8);
            Fill32((uint*)(s_shadow + keptBytes), s_background, rowBytes / 4);
            Copy64((ulong*)s_screen, (ulong*)s_shadow, (keptBytes + rowBytes) / 8);
        }

        private static void DrawCell(int column, int row, char c)
        {
            byte* glyph = PsfFont.Glyph(c);
            ulong x0 = (ulong)column * PsfFont.Width;
            ulong y0 = (ulong)row * PsfFont.Height;
            for (uint y = 0; y < PsfFont.Height; y++)
            {
                byte* bits = glyph + y * PsfFont.BytesPerRow;
                ulong offset = (y0 + y) * s_pitch + x0 * 4;
                uint* shadow = (uint*)(s_shadow + offset);
                uint* screen = (uint*)(s_screen + offset);
                for (uint x = 0; x < PsfFont.Width; x++)
                {
                    bool on = (bits[x / 8] & (0x80 >> (int)(x % 8))) != 0;
                    uint pixel = on ? s_foreground : s_background;
                    shadow[x] = pixel;
                    screen[x] = pixel;
                }
            }
        }

        private static uint Pack(LimineFramebuffer* fb, uint rgb)
        {
            uint r = (rgb >> 16) & 0xFF, g = (rgb >> 8) & 0xFF, b = rgb & 0xFF;
            return (Scale(r, fb->RedMaskSize) << fb->RedMaskShift)
                 | (Scale(g, fb->GreenMaskSize) << fb->GreenMaskShift)
                 | (Scale(b, fb->BlueMaskSize) << fb->BlueMaskShift);
        }

        private static uint Scale(uint value, byte bits) => bits >= 8 ? value << (bits - 8) : value >> (8 - bits);

        private static void Copy64(ulong* destination, ulong* source, ulong count)
        {
            for (ulong i = 0; i < count; i++)
                destination[i] = source[i];
        }

        private static void Fill32(uint* destination, uint value, ulong count)
        {
            for (ulong i = 0; i < count; i++)
                destination[i] = value;
        }
    }

    /// <summary>The framebuffer as the host's terminal gets it (OsNetCap_FramebufferClaim); the layout is part of the os.net ABI.</summary>
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    internal struct FramebufferInfo
    {
        public ulong Address;           // mapped write-combining
        public ulong Width;
        public ulong Height;
        public ulong Pitch;
        public ushort BitsPerPixel;
        public byte RedSize;
        public byte RedShift;
        public byte GreenSize;
        public byte GreenShift;
        public byte BlueSize;
        public byte BlueShift;
    }
}
