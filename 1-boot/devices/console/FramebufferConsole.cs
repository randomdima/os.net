using OsNet.Kernel.Boot;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Console
{
    /// <summary>
    /// The nucleus's minimal text console on the boot framebuffer, for boot, panics and the recovery shell: a grid of
    /// font cells with a cursor, scrolling, and a minimal control set (<c>\n</c>, <c>\r</c>, <c>\b</c>, <c>\t</c>).
    /// While the host's terminal holds the framebuffer (<see cref="Claim"/>), the nucleus log is serial-only, or, without
    /// serial, the terminal's to show (<see cref="Diagnostics.Log.ReadHistory"/>).
    /// </summary>
    /// <remarks>
    /// <para>Pixels are drawn into a RAM shadow buffer and mirrored to the framebuffer, which is mapped
    /// write-combining: reading video memory back (to scroll) would be very slow, so the framebuffer is only
    /// ever written. Allocation-free after <see cref="Initialize"/>, so panics and interrupt handlers can print.</para>
    /// <para>On a machine without a serial port the screen is the only log, so it starts as early as Limine's answers are
    /// read (<see cref="InitializeEarly"/>): drawn straight through Limine's mapping, wrapping to the top instead of
    /// scrolling, and the text kept to be drawn again once <see cref="Initialize"/> has the shadow buffer.</para>
    /// <para>The font is scaled by whole pixels so the grid keeps 45–89 rows whatever the mode (2× at 2560×1440), and
    /// the full grid scrolls a quarter of it at a time: one copy of the screen per quarter instead of per line.</para>
    /// </remarks>
    internal static unsafe class FramebufferConsole
    {
        private const uint Foreground = 0xD0D0D0;
        private const uint Background = 0x101418;
        private const int TabWidth = 8;
        /// <summary>Font pixels of screen height per scale step: 2× from 1440 lines, 3× from 2160.</summary>
        private const uint LinesPerScale = 720;
        private const int EarlyTextChars = 4096;

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct EarlyText { public fixed char Chars[EarlyTextChars]; }

        private static byte* s_screen;
        private static byte* s_shadow;
        private static ulong s_pitch;
        private static ulong s_width;
        private static ulong s_height;
        private static uint s_foreground;
        private static uint s_background;
        private static uint s_scale;
        private static uint s_cellWidth;
        private static uint s_cellHeight;
        private static int s_columns;
        private static int s_rows;
        private static int s_scrollRows;
        private static int s_column;
        private static int s_row;
        private static LimineFramebuffer* s_framebuffer;
        private static bool s_claimed;
        private static bool s_early;
#pragma warning disable CS0169, CS0649 // accessed through `fixed`
        private static EarlyText s_earlyText;
#pragma warning restore CS0169, CS0649
        private static int s_earlyLength;

        public static bool IsAvailable => s_screen != null;
        public static int Columns => s_columns;
        public static int Rows => s_rows;
        public static ulong PixelWidth => s_width;
        public static ulong PixelHeight => s_height;
        public static uint FontScale => s_scale;

        /// <summary>
        /// The console through Limine's own mapping of the framebuffer, which the kernel's HHDM keeps: before memory is
        /// set up, so the first lines and an early panic show on a machine without serial.
        /// </summary>
        public static void InitializeEarly(BootRequests* boot)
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
            s_scale = (uint)System.Math.Max(1UL, s_height / LinesPerScale);
            s_cellWidth = PsfFont.Width * s_scale;
            s_cellHeight = PsfFont.Height * s_scale;
            s_columns = (int)(s_width / s_cellWidth);
            s_rows = (int)(s_height / s_cellHeight);
            s_scrollRows = System.Math.Max(1, s_rows / 4);
            s_screen = fb->Address;
            s_early = true;
            Clear();
        }

        /// <summary>The write-combining mapping and the shadow buffer, once memory is set up; the early text drawn again.</summary>
        public static void Initialize()
        {
            if (s_framebuffer == null)
                return;
            ulong bytes = s_pitch * s_height;
            ulong physical = PhysicalMemory.FromVirtual((ulong)s_framebuffer->Address);
            s_shadow = (byte*)KernelAddressSpace.AllocateZeroed(bytes);
            s_screen = (byte*)KernelAddressSpace.MapMmio(physical, bytes, CacheMode.WriteCombining);
            s_early = false;
            Clear();
            fixed (char* text = s_earlyText.Chars)
            {
                for (int i = 0; i < s_earlyLength; i++)
                    Write(text[i]);
            }
        }

        /// <remarks>Callers serialise through the log's lock (<see cref="Diagnostics.Log.ClearScreen"/>), not the kernel lock: logging happens under the kernel lock too.</remarks>
        public static void Clear()
        {
            if (s_screen == null || s_claimed)
                return;
            if (s_shadow != null)
            {
                Fill32((uint*)s_shadow, s_background, s_pitch * s_height / 4);
                Copy64((ulong*)s_screen, (ulong*)s_shadow, s_pitch * s_height / 8);
            }
            else
                Fill32((uint*)s_screen, s_background, s_pitch * s_height / 4);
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
            info->Physical = PhysicalMemory.FromVirtual((ulong)s_framebuffer->Address);
            return true;
        }

        /// <summary>
        /// Copies up to <paramref name="capacity"/> bytes of the framebuffer's EDID into <paramref name="destination"/>;
        /// its whole size, 0 when the firmware gave none. Limine's copy stays: the nucleus never reclaims bootloader
        /// memory, and a reload carries it over (<see cref="Reload.HandoverResponses"/>).
        /// </summary>
        public static int CopyEdid(byte* destination, int capacity)
        {
            if (s_framebuffer == null || s_framebuffer->Edid == null || s_framebuffer->EdidSize == 0 || s_framebuffer->EdidSize > int.MaxValue)
                return 0;
            int size = (int)s_framebuffer->EdidSize;
            for (int i = 0; i < size && i < capacity; i++)
                destination[i] = s_framebuffer->Edid[i];
            return size;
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
            if (s_early && s_earlyLength < EarlyTextChars)
            {
                fixed (char* text = s_earlyText.Chars)
                    text[s_earlyLength++] = c;
            }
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
                s_row++;
            else if (s_shadow == null)
                s_row = 0;                                      // early: no shadow to scroll from, so wrap
            else
            {
                Scroll();
                return;
            }
            if (s_shadow == null)
                Fill32((uint*)(s_screen + (ulong)s_row * s_cellHeight * s_pitch), s_background, s_pitch * s_cellHeight / 4);
        }

        /// <summary>Moves the grid up by <see cref="s_scrollRows"/> rows; the cursor goes to the first one freed.</summary>
        private static void Scroll()
        {
            ulong rowBytes = s_pitch * s_cellHeight;
            ulong shiftBytes = rowBytes * (ulong)s_scrollRows;
            ulong gridBytes = rowBytes * (ulong)s_rows;
            Copy64((ulong*)s_shadow, (ulong*)(s_shadow + shiftBytes), (gridBytes - shiftBytes) / 8);
            Fill32((uint*)(s_shadow + gridBytes - shiftBytes), s_background, shiftBytes / 4);
            Copy64((ulong*)s_screen, (ulong*)s_shadow, gridBytes / 8);
            s_row = s_rows - s_scrollRows;
        }

        private static void DrawCell(int column, int row, char c)
        {
            byte* glyph = PsfFont.Glyph(c);
            ulong x0 = (ulong)column * s_cellWidth;
            ulong y0 = (ulong)row * s_cellHeight;
            for (uint y = 0; y < s_cellHeight; y++)
            {
                byte* bits = glyph + y / s_scale * PsfFont.BytesPerRow;
                ulong offset = (y0 + y) * s_pitch + x0 * 4;
                uint* screen = (uint*)(s_screen + offset);
                uint* shadow = s_shadow != null ? (uint*)(s_shadow + offset) : screen;
                for (uint x = 0; x < s_cellWidth; x++)
                {
                    uint fontX = x / s_scale;
                    bool on = (bits[fontX / 8] & (0x80 >> (int)(fontX % 8))) != 0;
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
        /// <summary>Where the firmware placed it: the display engine's scanout memory, as the CPU addresses it.</summary>
        public ulong Physical;
    }
}
