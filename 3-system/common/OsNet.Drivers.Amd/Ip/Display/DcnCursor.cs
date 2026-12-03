using System;
using System.Collections.Generic;
using System.Threading;
using OsNet.Drivers.Amd.Memory;
using OsNet.Drivers.Amd.Registers;
using OsNet.Drivers.Hardware;

namespace OsNet.Drivers.Amd.Display
{
    /// <summary>
    /// The inherited pipe's hardware cursor (Tech-Debt S129): a 64×64 ARGB image in the carve-out that DCN draws over
    /// whatever surface the pipe scans out, the console's or a lease's, programmed as amdgpu's DC programs a DRM cursor
    /// plane (<c>amdgpu_dm_plane_handle_cursor_update()</c>, <c>program_cursor_attributes()</c>,
    /// <c>program_cursor_position()</c> in <c>dc_stream.c</c>).
    /// </summary>
    /// <remarks>
    /// <para>The image: <c>hubp2_cursor_set_attributes()</c> (HUBP's <c>CURSOR_SURFACE_ADDRESS[_HIGH]</c>,
    /// <c>CURSOR_SIZE</c>, <c>CURSOR_CONTROL</c>'s mode, pitch and lines per chunk, <c>CURSOR_SETTINGS</c>),
    /// <c>dpp3_set_cursor_attributes()</c> (the DPP's <c>CURSOR0_CONTROL</c> mode, no degamma ROM) and
    /// <c>dcn10_set_cursor_sdr_white_level()</c> (<c>CURSOR0_FP_SCALE_BIAS</c> at 1.0). Pixels are premultiplied, as
    /// DRM's ARGB8888 cursors are (<c>CURSOR_MODE_COLOR_PRE_MULTIPLIED_ALPHA</c>). Two images alternate, so an image
    /// change never rewrites the one the pipe is fetching.</para>
    /// <para>The position: <c>hubp2_cursor_set_position()</c> and <c>dpp1_set_cursor_position()</c> on a full-screen,
    /// unscaled, unrotated plane: <c>CURSOR_POSITION</c> is the hot spot's pixel, <c>CURSOR_HOT_SPOT</c> its place in
    /// the image, <c>CURSOR_DST_OFFSET</c> the image's left edge in reference clocks (the pixel's times
    /// <c>REF_FREQ_TO_PIX_FREQ</c>, which the firmware programmed for the mode), and both blocks' enables.</para>
    /// <para>Each update is made under the MPC tree's cursor lock (<c>dcn10_cursor_lock()</c>, <c>mpc1_cursor_lock()</c>)
    /// so its registers latch together at one vertical update. No interrupt and no flip: a move is a few register writes.
    /// Every register written is read first and put back on <see cref="Dispose"/>, which leaves the cursor as the firmware
    /// left it (off).</para>
    /// </remarks>
    public sealed unsafe class DcnCursor : IDisposable
    {
        /// <summary>The image's side in pixels, and its pitch (<c>CURSOR_PITCH_64_PIXELS</c>): the largest a pointer image is (<c>PointerCursor.MaxSize</c>).</summary>
        public const int Size = 64;

        public const ulong ImageBytes = Size * Size * 4;

        /// <summary><c>CURSOR_MODE_COLOR_PRE_MULTIPLIED_ALPHA</c> (<c>dc_hw_types.h</c>), both blocks' mode field.</summary>
        private const uint ModePremultiplied = 2;

        private const uint PitchSixtyFour = 0;

        /// <summary><c>CURSOR_LINE_PER_CHUNK_8</c>, <c>hubp2_get_lines_per_chunk()</c>'s for a 33–64 px colour cursor.</summary>
        private const uint LinesPerChunkEight = 3;

        /// <summary><c>CURSOR0_CHUNK_HDL_ADJUST</c> as <c>hubp2_cursor_set_attributes()</c> sets it.</summary>
        private const uint ChunkDeadlineAdjust = 3;

        /// <summary>1.0 in the DPP's half float (<c>dcn10_set_cursor_sdr_white_level()</c>'s default).</summary>
        private const uint ScaleOne = 0x3c00;

        /// <summary><c>REF_FREQ_TO_PIX_FREQ</c>'s fraction bits (<c>display_rq_dlg_calc_31.c</c>: the ratio times 2^19).</summary>
        private const int RatioFractionBits = 19;

        /// <summary><c>MPCC_OPP_ID</c> of an MPCC in no tree.</summary>
        private const uint NoOpp = 0xf;

        private readonly IRegisterSpace _mmio;
        private readonly DcnRegisters _dcn;
        private readonly GpuMemory _images;
        private readonly Lock _lock = new Lock();
        private readonly List<(Register Register, uint Found)> _found = [];
        private readonly uint _referenceToPixel;
        private int _next;
        private int _hotX, _hotY;
        private bool _disposed;

        private DcnCursor(IRegisterSpace mmio, DcnRegisters dcn, int pipe, int opp, GpuMemory images)
        {
            _mmio = mmio;
            _dcn = dcn;
            Pipe = pipe;
            Opp = opp;
            _images = images;
            _referenceToPixel = Field.Get(Read(dcn.HUBPREQ_REF_FREQ_TO_PIX_FREQ(pipe)), DcnRegisters.HUBPREQ_REF_FREQ_TO_PIX_FREQ__REF_FREQ_TO_PIX_FREQ_MASK,
                DcnRegisters.HUBPREQ_REF_FREQ_TO_PIX_FREQ__REF_FREQ_TO_PIX_FREQ__SHIFT);
            foreach (Register register in Written)
                _found.Add((register, Read(register)));
        }

        /// <summary>
        /// The cursor of <paramref name="pipe"/>, its two images in <paramref name="images"/> (2 × <see cref="ImageBytes"/>
        /// of the carve-out, which the caller frees after <see cref="Dispose"/> and a frame); null, with
        /// <paramref name="why"/>, when this DCN's definitions lack a register it needs. Reads registers only.
        /// </summary>
        public static DcnCursor Open(IRegisterSpace mmio, DcnRegisters dcn, int pipe, GpuMemory images, out string why)
        {
            why = null;
            if (images.Length < 2 * ImageBytes || images.GpuAddress % 2048 != 0)
                why = "the images' memory is too small or not 2 KiB aligned";
            else if (pipe >= dcn.CURSOR0__CURSOR_CONTROL_Count || pipe >= dcn.CNVC_CUR_CURSOR0_CONTROL_Count || pipe >= dcn.MPCC_MPCC_OPP_ID_Count)
                why = $"no cursor registers for pipe {pipe}";
            if (why != null)
                return null;
            uint opp = Field.Get(mmio.Read32((uint)dcn.MPCC_MPCC_OPP_ID(pipe).ByteOffset), DcnRegisters.MPCC_MPCC_OPP_ID__MPCC_OPP_ID_MASK, DcnRegisters.MPCC_MPCC_OPP_ID__MPCC_OPP_ID__SHIFT);
            return new DcnCursor(mmio, dcn, pipe, opp != NoOpp && opp < dcn.CUR_VUPDATE_LOCK_SET_Count ? (int)opp : -1, images);
        }

        public int Pipe { get; }

        /// <summary>The OPP the pipe's MPC tree feeds, whose cursor lock groups an update; -1 when the MPCC is in no tree (no lock taken).</summary>
        public int Opp { get; }

        /// <summary>
        /// The firmware's reference-to-pixel clock ratio, 19 fraction bits; 0 if it left none, as the 780M's firmware does
        /// (the x offset is then 0: HUBP asks for the cursor's lines from the line's start, early rather than late).
        /// </summary>
        public uint ReferenceToPixel => _referenceToPixel;

        public bool Visible { get; private set; }
        public int X { get; private set; }
        public int Y { get; private set; }
        public long Images { get; private set; }
        public long Moves { get; private set; }

        /// <summary>The GPU address of the image shown, 0 before the first.</summary>
        public ulong ImageAddress { get; private set; }

        private IEnumerable<Register> Written
        {
            get
            {
                yield return _dcn.CURSOR0__CURSOR_SURFACE_ADDRESS_HIGH(Pipe);
                yield return _dcn.CURSOR0__CURSOR_SURFACE_ADDRESS(Pipe);
                yield return _dcn.CURSOR0__CURSOR_SIZE(Pipe);
                yield return _dcn.CURSOR0__CURSOR_CONTROL(Pipe);
                yield return _dcn.CURSOR0__CURSOR_POSITION(Pipe);
                yield return _dcn.CURSOR0__CURSOR_HOT_SPOT(Pipe);
                yield return _dcn.CURSOR0__CURSOR_DST_OFFSET(Pipe);
                yield return _dcn.HUBPREQ_CURSOR_SETTINGS(Pipe);
                yield return _dcn.CNVC_CUR_CURSOR0_CONTROL(Pipe);
                yield return _dcn.CNVC_CUR_CURSOR0_FP_SCALE_BIAS(Pipe);
            }
        }

        /// <summary>
        /// Shows <paramref name="pixels"/> (<paramref name="width"/> × <paramref name="height"/>, 0xAARRGGBB with straight
        /// alpha, rows top down) with its hot spot at (<paramref name="x"/>, <paramref name="y"/>) from the next vertical
        /// update on.
        /// </summary>
        public void Show(ReadOnlySpan<uint> pixels, int width, int height, int hotX, int hotY, int x, int y)
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)width, (uint)Size, nameof(width));
            ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)height, (uint)Size, nameof(height));
            if ((uint)hotX >= (uint)Math.Max(width, 1) || (uint)hotY >= (uint)Math.Max(height, 1) || pixels.Length < width * height)
                throw new ArgumentException("the hot spot or the pixels do not fit the image");
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                ulong offset = (ulong)_next * ImageBytes;
                _next ^= 1;
                Fill((uint*)_images.At(offset, ImageBytes), pixels, width, height);
                Interlocked.MemoryBarrier();                // the write-combined image reaches memory before the pipe is told of it
                ulong address = _images.GpuAddress + offset;
                LockUpdates(true);
                try
                {
                    Write(_dcn.CURSOR0__CURSOR_SURFACE_ADDRESS_HIGH(Pipe), (uint)(address >> 32) & DcnRegisters.CURSOR0__CURSOR_SURFACE_ADDRESS_HIGH__CURSOR_SURFACE_ADDRESS_HIGH_MASK);
                    Write(_dcn.CURSOR0__CURSOR_SURFACE_ADDRESS(Pipe), (uint)address);
                    Write(_dcn.CURSOR0__CURSOR_SIZE(Pipe), (uint)Size << DcnRegisters.CURSOR0__CURSOR_SIZE__CURSOR_WIDTH__SHIFT | (uint)Size << DcnRegisters.CURSOR0__CURSOR_SIZE__CURSOR_HEIGHT__SHIFT);
                    uint control = Read(_dcn.CURSOR0__CURSOR_CONTROL(Pipe));
                    control = Field.Set(control, DcnRegisters.CURSOR0__CURSOR_CONTROL__CURSOR_MODE_MASK, DcnRegisters.CURSOR0__CURSOR_CONTROL__CURSOR_MODE__SHIFT, ModePremultiplied);
                    control = Field.Set(control, DcnRegisters.CURSOR0__CURSOR_CONTROL__CURSOR_2X_MAGNIFY_MASK, DcnRegisters.CURSOR0__CURSOR_CONTROL__CURSOR_2X_MAGNIFY__SHIFT, 0);
                    control = Field.Set(control, DcnRegisters.CURSOR0__CURSOR_CONTROL__CURSOR_PITCH_MASK, DcnRegisters.CURSOR0__CURSOR_CONTROL__CURSOR_PITCH__SHIFT, PitchSixtyFour);
                    control = Field.Set(control, DcnRegisters.CURSOR0__CURSOR_CONTROL__CURSOR_LINES_PER_CHUNK_MASK, DcnRegisters.CURSOR0__CURSOR_CONTROL__CURSOR_LINES_PER_CHUNK__SHIFT, LinesPerChunkEight);
                    Write(_dcn.CURSOR0__CURSOR_CONTROL(Pipe), control);
                    Write(_dcn.HUBPREQ_CURSOR_SETTINGS(Pipe), ChunkDeadlineAdjust << DcnRegisters.HUBPREQ_CURSOR_SETTINGS__CURSOR0_CHUNK_HDL_ADJUST__SHIFT);
                    uint dpp = Read(_dcn.CNVC_CUR_CURSOR0_CONTROL(Pipe));
                    dpp = Field.Set(dpp, DcnRegisters.CNVC_CUR_CURSOR0_CONTROL__CUR0_MODE_MASK, DcnRegisters.CNVC_CUR_CURSOR0_CONTROL__CUR0_MODE__SHIFT, ModePremultiplied);
                    dpp = Field.Set(dpp, DcnRegisters.CNVC_CUR_CURSOR0_CONTROL__CUR0_EXPANSION_MODE_MASK, DcnRegisters.CNVC_CUR_CURSOR0_CONTROL__CUR0_EXPANSION_MODE__SHIFT, 0);
                    dpp = Field.Set(dpp, DcnRegisters.CNVC_CUR_CURSOR0_CONTROL__CUR0_ROM_EN_MASK, DcnRegisters.CNVC_CUR_CURSOR0_CONTROL__CUR0_ROM_EN__SHIFT, 0);
                    Write(_dcn.CNVC_CUR_CURSOR0_CONTROL(Pipe), dpp);
                    Write(_dcn.CNVC_CUR_CURSOR0_FP_SCALE_BIAS(Pipe), ScaleOne << DcnRegisters.CNVC_CUR_CURSOR0_FP_SCALE_BIAS__CUR0_FP_SCALE__SHIFT);
                    (_hotX, _hotY) = (hotX, hotY);
                    Position(x, y, enable: true);
                }
                finally
                {
                    LockUpdates(false);
                }
                ImageAddress = address;
                Images++;
            }
        }

        /// <summary>Moves the shown image's hot spot to (<paramref name="x"/>, <paramref name="y"/>); nothing while it is hidden.</summary>
        public void Move(int x, int y)
        {
            lock (_lock)
            {
                if (_disposed || !Visible)
                    return;
                Update(x, y, enable: true);
                Moves++;
            }
        }

        /// <summary>Hides the cursor from the next vertical update; <see cref="Show"/> shows it again.</summary>
        public void Hide()
        {
            lock (_lock)
            {
                if (_disposed || !Visible)
                    return;
                Update(X, Y, enable: false);
            }
        }

        private void Update(int x, int y, bool enable)
        {
            LockUpdates(true);
            try
            {
                Position(x, y, enable);
            }
            finally
            {
                LockUpdates(false);
            }
        }

        private void Position(int x, int y, bool enable)
        {
            x = Math.Clamp(x, 0, (int)(DcnRegisters.CURSOR0__CURSOR_POSITION__CURSOR_X_POSITION_MASK >> DcnRegisters.CURSOR0__CURSOR_POSITION__CURSOR_X_POSITION__SHIFT));
            y = Math.Clamp(y, 0, (int)(DcnRegisters.CURSOR0__CURSOR_POSITION__CURSOR_Y_POSITION_MASK >> DcnRegisters.CURSOR0__CURSOR_POSITION__CURSOR_Y_POSITION__SHIFT));
            uint on = enable ? 1u : 0u;
            Write(_dcn.CURSOR0__CURSOR_CONTROL(Pipe), Field.Set(Read(_dcn.CURSOR0__CURSOR_CONTROL(Pipe)), DcnRegisters.CURSOR0__CURSOR_CONTROL__CURSOR_ENABLE_MASK,
                DcnRegisters.CURSOR0__CURSOR_CONTROL__CURSOR_ENABLE__SHIFT, on));
            Write(_dcn.CURSOR0__CURSOR_POSITION(Pipe), (uint)x << DcnRegisters.CURSOR0__CURSOR_POSITION__CURSOR_X_POSITION__SHIFT | (uint)y << DcnRegisters.CURSOR0__CURSOR_POSITION__CURSOR_Y_POSITION__SHIFT);
            Write(_dcn.CURSOR0__CURSOR_HOT_SPOT(Pipe), (uint)_hotX << DcnRegisters.CURSOR0__CURSOR_HOT_SPOT__CURSOR_HOT_SPOT_X__SHIFT | (uint)_hotY << DcnRegisters.CURSOR0__CURSOR_HOT_SPOT__CURSOR_HOT_SPOT_Y__SHIFT);
            Write(_dcn.CURSOR0__CURSOR_DST_OFFSET(Pipe), DestinationOffset(x - _hotX, _referenceToPixel));
            Write(_dcn.CNVC_CUR_CURSOR0_CONTROL(Pipe), Field.Set(Read(_dcn.CNVC_CUR_CURSOR0_CONTROL(Pipe)), DcnRegisters.CNVC_CUR_CURSOR0_CONTROL__CUR0_ENABLE_MASK,
                DcnRegisters.CNVC_CUR_CURSOR0_CONTROL__CUR0_ENABLE__SHIFT, on));
            (X, Y, Visible) = (x, y, enable);
        }

        /// <summary>
        /// <c>CURSOR_DST_X_OFFSET</c> for an image whose left edge is at <paramref name="left"/>: the edge in reference clocks
        /// (<c>hubp2_cursor_set_position()</c>: pixels times the reference clock over the pixel clock, 0 left of the screen).
        /// </summary>
        public static uint DestinationOffset(int left, uint referenceToPixel)
            => (uint)Math.Min((ulong)Math.Max(left, 0) * referenceToPixel >> RatioFractionBits, DcnRegisters.CURSOR0__CURSOR_DST_OFFSET__CURSOR_DST_X_OFFSET_MASK);

        /// <summary>The image premultiplied into the top left of a <see cref="Size"/>-square surface, the rest transparent.</summary>
        private static void Fill(uint* image, ReadOnlySpan<uint> pixels, int width, int height)
        {
            for (int y = 0; y < Size; y++)
            {
                for (int x = 0; x < Size; x++)
                    image[y * Size + x] = x < width && y < height ? Premultiply(pixels[y * width + x]) : 0;
            }
        }

        public static uint Premultiply(uint argb)
        {
            uint a = argb >> 24;
            if (a == 0xFF)
                return argb;
            uint r = ((argb >> 16) & 0xFF) * a / 255, g = ((argb >> 8) & 0xFF) * a / 255, b = (argb & 0xFF) * a / 255;
            return a << 24 | r << 16 | g << 8 | b;
        }

        /// <summary>Takes or releases the MPC tree's cursor lock: the writes between latch together at the vertical update after the release.</summary>
        private void LockUpdates(bool locked)
        {
            if (Opp >= 0)
                Write(_dcn.CUR_VUPDATE_LOCK_SET(Opp), locked ? 1u : 0u);
        }

        /// <summary>The cursor's registers, a line, for <c>gpu amd status</c>: what the hardware holds now, not what was asked.</summary>
        public string Describe()
        {
            uint control = Read(_dcn.CURSOR0__CURSOR_CONTROL(Pipe)), position = Read(_dcn.CURSOR0__CURSOR_POSITION(Pipe));
            uint dpp = Read(_dcn.CNVC_CUR_CURSOR0_CONTROL(Pipe)), hot = Read(_dcn.CURSOR0__CURSOR_HOT_SPOT(Pipe));
            ulong address = (ulong)Read(_dcn.CURSOR0__CURSOR_SURFACE_ADDRESS_HIGH(Pipe)) << 32 | Read(_dcn.CURSOR0__CURSOR_SURFACE_ADDRESS(Pipe));
            return $"cursor: pipe {Pipe}, HUBP {(Get(control, DcnRegisters.CURSOR0__CURSOR_CONTROL__CURSOR_ENABLE_MASK, DcnRegisters.CURSOR0__CURSOR_CONTROL__CURSOR_ENABLE__SHIFT) != 0 ? "on" : "off")} " +
                   $"(mode {Get(control, DcnRegisters.CURSOR0__CURSOR_CONTROL__CURSOR_MODE_MASK, DcnRegisters.CURSOR0__CURSOR_CONTROL__CURSOR_MODE__SHIFT)}), " +
                   $"DPP {(Get(dpp, DcnRegisters.CNVC_CUR_CURSOR0_CONTROL__CUR0_ENABLE_MASK, DcnRegisters.CNVC_CUR_CURSOR0_CONTROL__CUR0_ENABLE__SHIFT) != 0 ? "on" : "off")}" +
                   $"{(Get(dpp, DcnRegisters.CNVC_CUR_CURSOR0_CONTROL__CUR0_UPDATE_PENDING_MASK, DcnRegisters.CNVC_CUR_CURSOR0_CONTROL__CUR0_UPDATE_PENDING__SHIFT) != 0 ? ", update pending" : "")}; " +
                   $"at {Get(position, DcnRegisters.CURSOR0__CURSOR_POSITION__CURSOR_X_POSITION_MASK, DcnRegisters.CURSOR0__CURSOR_POSITION__CURSOR_X_POSITION__SHIFT)}," +
                   $"{Get(position, DcnRegisters.CURSOR0__CURSOR_POSITION__CURSOR_Y_POSITION_MASK, DcnRegisters.CURSOR0__CURSOR_POSITION__CURSOR_Y_POSITION__SHIFT)} " +
                   $"hot spot {Get(hot, DcnRegisters.CURSOR0__CURSOR_HOT_SPOT__CURSOR_HOT_SPOT_X_MASK, DcnRegisters.CURSOR0__CURSOR_HOT_SPOT__CURSOR_HOT_SPOT_X__SHIFT)}," +
                   $"{Get(hot, DcnRegisters.CURSOR0__CURSOR_HOT_SPOT__CURSOR_HOT_SPOT_Y_MASK, DcnRegisters.CURSOR0__CURSOR_HOT_SPOT__CURSOR_HOT_SPOT_Y__SHIFT)}, " +
                   $"image 0x{address:x}; {Images} images and {Moves} moves written; lock {(Opp >= 0 ? $"OPP {Opp}" : "none (no MPC tree)")}, " +
                   $"reference/pixel clock {(_referenceToPixel == 0 ? "not set by the firmware (x offset 0)" : (_referenceToPixel / (double)(1 << RatioFractionBits)).ToString("F4"))}; " +
                   $"the pipe's underflow status {Get(Read(_dcn.HUBP_DCHUBP_CNTL(Pipe)), DcnRegisters.HUBP_DCHUBP_CNTL__HUBP_UNDERFLOW_STATUS_MASK, DcnRegisters.HUBP_DCHUBP_CNTL__HUBP_UNDERFLOW_STATUS__SHIFT)}";

            static uint Get(uint value, uint mask, int shift) => Field.Get(value, mask, shift);
        }

        /// <summary>Hides the cursor and puts back every register it wrote, as found: the firmware's cursor (off) from the next vertical update.</summary>
        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed)
                    return;
                _disposed = true;
                LockUpdates(true);
                try
                {
                    Position(X, Y, enable: false);
                    foreach ((Register register, uint found) in _found)
                        Write(register, found);
                }
                finally
                {
                    LockUpdates(false);
                }
            }
        }

        private uint Read(Register register) => _mmio.Read32((uint)register.ByteOffset);

        private void Write(Register register, uint value) => _mmio.Write32((uint)register.ByteOffset, value);
    }
}
