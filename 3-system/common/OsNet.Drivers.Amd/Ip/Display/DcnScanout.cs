using System;
using System.Diagnostics;
using System.Threading;
using OsNet.Drivers.Amd.Registers;
using OsNet.Drivers.Hardware;

namespace OsNet.Drivers.Amd.Display
{
    /// <summary>
    /// The display pipe the firmware lit, inherited as it is (GPU-Device-Plan.md §3.4): its mode, timing and surface
    /// format stay, and only the surface it scans out changes, by writing the pipe's surface address as amdgpu's DC does
    /// for a flip (<c>dcn30_hubp.c</c> <c>hubp3_program_surface_flip_and_addr()</c>). The vertical blank is seen by
    /// polling the pipe's timing generator (<c>dcn10_optc.c</c>).
    /// </summary>
    /// <remarks>
    /// <para>What R11's presentation port (<see cref="AmdDisplay"/>) needs from the display, and no more: <see cref="Show"/>
    /// and <see cref="WaitForFlip"/> are its <c>IPresentationPort.Show</c> (show a frame, return once the frame before is
    /// free), <see cref="FrameCount"/>, <see cref="Line"/> and <see cref="WaitForVerticalBlank"/> its pacing
    /// (<see cref="RefreshClock"/>). With <see cref="Wake"/> set, the two waits sleep until the timing generator's VSTARTUP
    /// interrupt instead of polling.</para>
    /// <para>Registers written: the pipe's <c>DCSURF_PRIMARY_SURFACE_ADDRESS_HIGH</c>, then
    /// <c>DCSURF_PRIMARY_SURFACE_ADDRESS</c>, and <c>DCSURF_FLIP_CONTROL</c>'s <c>SURFACE_FLIP_TYPE</c>; nothing else. No
    /// update lock is taken: the hardware latches the whole address on the write of its low half
    /// (<c>hubp3_program_surface_flip_and_addr()</c>'s comment), and a flip that changes nothing but the address has
    /// nothing else to group with it. DC's master update lock (<c>optc1_lock()</c>) groups multi-register plane updates,
    /// which an inherited mode never makes, and a lock left held would freeze the pipe's updates.</para>
    /// <para>One instance per pipe: its methods serialise on one lock, so two presenters cannot interleave an
    /// address's halves.</para>
    /// </remarks>
    public sealed class DcnScanout
    {
        private readonly IRegisterSpace _mmio;
        private readonly DcnRegisters _dcn;
        private readonly Lock _lock = new Lock();
        private readonly uint _firmwareFlipControl;

        private DcnScanout(IRegisterSpace mmio, DcnRegisters dcn, int pipe, int otg)
        {
            _mmio = mmio;
            _dcn = dcn;
            Pipe = pipe;
            TimingGenerator = otg;
            FirmwareSurface = RequestedSurface;
            _firmwareFlipControl = Read(dcn.HUBPREQ_DCSURF_FLIP_CONTROL(pipe));
            FirmwareFlipImmediate = Field(_firmwareFlipControl, DcnRegisters.HUBPREQ_DCSURF_FLIP_CONTROL__SURFACE_FLIP_TYPE_MASK, DcnRegisters.HUBPREQ_DCSURF_FLIP_CONTROL__SURFACE_FLIP_TYPE__SHIFT) != 0;
            uint size = Read(dcn.HUBP_DCSURF_PRI_VIEWPORT_DIMENSION(pipe));
            Width = (int)Field(size, DcnRegisters.HUBP_DCSURF_PRI_VIEWPORT_DIMENSION__PRI_VIEWPORT_WIDTH_MASK, DcnRegisters.HUBP_DCSURF_PRI_VIEWPORT_DIMENSION__PRI_VIEWPORT_WIDTH__SHIFT);
            Height = (int)Field(size, DcnRegisters.HUBP_DCSURF_PRI_VIEWPORT_DIMENSION__PRI_VIEWPORT_HEIGHT_MASK, DcnRegisters.HUBP_DCSURF_PRI_VIEWPORT_DIMENSION__PRI_VIEWPORT_HEIGHT__SHIFT);
            // DC writes the pitch less one (dcn20_hubp.c hubp2_program_size()).
            PitchPixels = (int)Field(Read(dcn.HUBPREQ_DCSURF_SURFACE_PITCH(pipe)), DcnRegisters.HUBPREQ_DCSURF_SURFACE_PITCH__PITCH_MASK, DcnRegisters.HUBPREQ_DCSURF_SURFACE_PITCH__PITCH__SHIFT) + 1;
            PixelFormat = Field(Read(dcn.HUBP_DCSURF_SURFACE_CONFIG(pipe)), DcnRegisters.HUBP_DCSURF_SURFACE_CONFIG__SURFACE_PIXEL_FORMAT_MASK, DcnRegisters.HUBP_DCSURF_SURFACE_CONFIG__SURFACE_PIXEL_FORMAT__SHIFT);
            HorizontalTotal = (int)Field(Read(dcn.OTG_OTG_H_TOTAL(otg)), DcnRegisters.OTG_OTG_H_TOTAL__OTG_H_TOTAL_MASK, DcnRegisters.OTG_OTG_H_TOTAL__OTG_H_TOTAL__SHIFT) + 1;
            uint vBlank = Read(dcn.OTG_OTG_V_BLANK_START_END(otg));
            VerticalTotal = (int)Field(Read(dcn.OTG_OTG_V_TOTAL(otg)), DcnRegisters.OTG_OTG_V_TOTAL__OTG_V_TOTAL_MASK, DcnRegisters.OTG_OTG_V_TOTAL__OTG_V_TOTAL__SHIFT) + 1;
            VerticalBlankStart = (int)Field(vBlank, DcnRegisters.OTG_OTG_V_BLANK_START_END__OTG_V_BLANK_START_MASK, DcnRegisters.OTG_OTG_V_BLANK_START_END__OTG_V_BLANK_START__SHIFT);
            VerticalBlankEnd = (int)Field(vBlank, DcnRegisters.OTG_OTG_V_BLANK_START_END__OTG_V_BLANK_END_MASK, DcnRegisters.OTG_OTG_V_BLANK_START_END__OTG_V_BLANK_END__SHIFT);
            int vstartup = (int)Field(Read(dcn.OTG_OTG_VSTARTUP_PARAM(otg)), DcnRegisters.OTG_OTG_VSTARTUP_PARAM__VSTARTUP_START_MASK, DcnRegisters.OTG_OTG_VSTARTUP_PARAM__VSTARTUP_START__SHIFT);
            VerticalUpdateLine = ((VerticalBlankEnd - vstartup) % VerticalTotal + VerticalTotal) % VerticalTotal;
        }

        /// <summary>The surface format register's value the firmware chose for ARGB8888 (<c>SURFACE_PIXEL_FORMAT</c>).</summary>
        public const uint PixelFormatArgb8888 = 8;

        /// <summary>The pipe (HUBP) scanning out.</summary>
        public int Pipe { get; }

        /// <summary>The timing generator (OTG) the pipe follows.</summary>
        public int TimingGenerator { get; }

        /// <summary>The GPU address the firmware left the pipe scanning, which the console draws into.</summary>
        public ulong FirmwareSurface { get; }

        /// <summary>The firmware left the pipe's flips immediate rather than at the vertical update.</summary>
        public bool FirmwareFlipImmediate { get; }

        /// <summary>The surface's size in pixels (the pipe's viewport) and its row pitch in pixels.</summary>
        public int Width { get; }
        public int Height { get; }
        public int PitchPixels { get; }

        /// <summary><c>SURFACE_PIXEL_FORMAT</c>; <see cref="PixelFormatArgb8888"/> on the device.</summary>
        public uint PixelFormat { get; }

        /// <summary>Pixels per line, blanking included (DC writes the total less one, <c>optc1_program_timing()</c>).</summary>
        public int HorizontalTotal { get; }

        /// <summary>Lines per frame, and the lines where the vertical blank starts and ends (it wraps through line 0).</summary>
        public int VerticalTotal { get; }
        public int VerticalBlankStart { get; }
        public int VerticalBlankEnd { get; }

        /// <summary>
        /// The line where a flip at the vertical update latches: VSTARTUP's, the blank's end less <c>VSTARTUP_START</c>
        /// (line 25 of 1481 on the device, where R4 saw every flip latch; DC's <c>dcn10_get_vupdate_offset_from_vsync()</c>).
        /// </summary>
        public int VerticalUpdateLine { get; }

        /// <summary>
        /// Wakes <see cref="WaitForFlip"/> and <see cref="WaitForVerticalBlank"/> at each VSTARTUP instead of their polling
        /// (<see cref="VerticalStartupInterrupt"/>); null polls. Setting it trusts it again (<see cref="MissedWakes"/>).
        /// </summary>
        public IVerticalBlankWake Wake
        {
            get => _wake;
            set
            {
                _wake = value;
                _missedWakes = 0;
            }
        }

        private volatile IVerticalBlankWake _wake;

        /// <summary>
        /// Whole <see cref="WakeSlice"/>s slept without a wake, though a running timing generator has a VSTARTUP every frame.
        /// From <see cref="TrustedMisses"/> on the waits poll, so an interrupt that does not arrive costs a few slices, not
        /// every present.
        /// </summary>
        public int MissedWakes => _missedWakes;

        private volatile int _missedWakes;

        private const int TrustedMisses = 3;

        /// <summary>The surface a surface of the inherited mode needs: <see cref="PitchPixels"/> × <see cref="Height"/> × 4 bytes.</summary>
        public ulong SurfaceBytes => (ulong)PitchPixels * (ulong)Height * 4;

        /// <summary>
        /// The pipe the firmware lit: powered, not blanked, following a running timing generator, with a surface; null
        /// with <paramref name="why"/> when there is none.
        /// </summary>
        public static DcnScanout Inherit(IRegisterSpace mmio, DcnRegisters dcn, out string why)
        {
            for (int pipe = 0; pipe < dcn.HUBP_DCHUBP_CNTL_Count; pipe++)
            {
                // Power domains 0-3 are the four pipes' (dcn31_enable_power_gating_plane()).
                if (pipe >= dcn.DOMAIN_PG_STATUS_Count || !dcn.DOMAIN_PG_STATUS(pipe).IsPresent
                    || Field(mmio.Read32((uint)dcn.DOMAIN_PG_STATUS(pipe).ByteOffset), DcnRegisters.DOMAIN_PG_STATUS__DOMAIN_PGFSM_PWR_STATUS_MASK, DcnRegisters.DOMAIN_PG_STATUS__DOMAIN_PGFSM_PWR_STATUS__SHIFT) != 0)
                    continue;
                uint control = mmio.Read32((uint)dcn.HUBP_DCHUBP_CNTL(pipe).ByteOffset);
                if (Field(control, DcnRegisters.HUBP_DCHUBP_CNTL__HUBP_BLANK_EN_MASK, DcnRegisters.HUBP_DCHUBP_CNTL__HUBP_BLANK_EN__SHIFT) != 0)
                    continue;
                int otg = (int)Field(control, DcnRegisters.HUBP_DCHUBP_CNTL__HUBP_VTG_SEL_MASK, DcnRegisters.HUBP_DCHUBP_CNTL__HUBP_VTG_SEL__SHIFT);
                if (otg >= dcn.OTG_OTG_CONTROL_Count
                    || Field(mmio.Read32((uint)dcn.OTG_OTG_CONTROL(otg).ByteOffset), DcnRegisters.OTG_OTG_CONTROL__OTG_MASTER_EN_MASK, DcnRegisters.OTG_OTG_CONTROL__OTG_MASTER_EN__SHIFT) == 0)
                    continue;
                var scanout = new DcnScanout(mmio, dcn, pipe, otg);
                if (scanout.FirmwareSurface == 0)
                    continue;
                why = null;
                return scanout;
            }
            why = "no pipe is powered, unblanked and following a running timing generator with a surface";
            return null;
        }

        /// <summary>The address the pipe was last told to show (its surface-address registers).</summary>
        public ulong RequestedSurface
            => (ulong)Field(Read(_dcn.HUBPREQ_DCSURF_PRIMARY_SURFACE_ADDRESS_HIGH(Pipe)), DcnRegisters.HUBPREQ_DCSURF_PRIMARY_SURFACE_ADDRESS_HIGH__PRIMARY_SURFACE_ADDRESS_HIGH_MASK,
                   DcnRegisters.HUBPREQ_DCSURF_PRIMARY_SURFACE_ADDRESS_HIGH__PRIMARY_SURFACE_ADDRESS_HIGH__SHIFT) << 32
               | Read(_dcn.HUBPREQ_DCSURF_PRIMARY_SURFACE_ADDRESS(Pipe));

        /// <summary>The address the pipe fetches from now (<c>DCSURF_SURFACE_EARLIEST_INUSE</c>).</summary>
        public ulong ScanningSurface
            => (ulong)Field(Read(_dcn.HUBPREQ_DCSURF_SURFACE_EARLIEST_INUSE_HIGH(Pipe)), DcnRegisters.HUBPREQ_DCSURF_SURFACE_EARLIEST_INUSE_HIGH__SURFACE_EARLIEST_INUSE_ADDRESS_HIGH_MASK,
                   DcnRegisters.HUBPREQ_DCSURF_SURFACE_EARLIEST_INUSE_HIGH__SURFACE_EARLIEST_INUSE_ADDRESS_HIGH__SHIFT) << 32
               | Read(_dcn.HUBPREQ_DCSURF_SURFACE_EARLIEST_INUSE(Pipe));

        /// <summary>
        /// A flip has not taken yet: its pending bit is set, or the pipe still fetches another surface than the one
        /// requested (<c>dcn20_hubp.c</c> <c>hubp2_is_flip_pending()</c>).
        /// </summary>
        public bool IsFlipPending
            => Field(Read(_dcn.HUBPREQ_DCSURF_FLIP_CONTROL(Pipe)), DcnRegisters.HUBPREQ_DCSURF_FLIP_CONTROL__SURFACE_FLIP_PENDING_MASK, DcnRegisters.HUBPREQ_DCSURF_FLIP_CONTROL__SURFACE_FLIP_PENDING__SHIFT) != 0
               || ScanningSurface != RequestedSurface;

        /// <summary>The timing generator's frame counter (24 bits, wrapping): one per vertical blank (<c>optc1_get_vblank_counter()</c>).</summary>
        public uint FrameCount
            => Field(Read(_dcn.OTG_OTG_STATUS_FRAME_COUNT(TimingGenerator)), DcnRegisters.OTG_OTG_STATUS_FRAME_COUNT__OTG_FRAME_COUNT_MASK, DcnRegisters.OTG_OTG_STATUS_FRAME_COUNT__OTG_FRAME_COUNT__SHIFT);

        /// <summary>The line the timing generator is on now (<c>optc1_get_position()</c>).</summary>
        public int Line
            => (int)Field(Read(_dcn.OTG_OTG_STATUS_POSITION(TimingGenerator)), DcnRegisters.OTG_OTG_STATUS_POSITION__OTG_VERT_COUNT_MASK, DcnRegisters.OTG_OTG_STATUS_POSITION__OTG_VERT_COUNT__SHIFT);

        /// <summary>The timing generator is in its vertical blank now (<c>OTG_STATUS.OTG_V_BLANK</c>, <c>optc1_wait_for_state()</c>).</summary>
        public bool InVerticalBlank
            => Field(Read(_dcn.OTG_OTG_STATUS(TimingGenerator)), DcnRegisters.OTG_OTG_STATUS__OTG_V_BLANK_MASK, DcnRegisters.OTG_OTG_STATUS__OTG_V_BLANK__SHIFT) != 0;

        /// <summary>
        /// Shows the surface at GPU address <paramref name="surface"/> (the inherited mode's size, pitch and format) from
        /// the next vertical update on, or from the pipe's next request when <paramref name="immediate"/> (which tears).
        /// Returns once written; <see cref="WaitForFlip"/> says when it took.
        /// </summary>
        /// <exception cref="ArgumentException"><paramref name="surface"/> is 0 or not 256-byte aligned.</exception>
        public void Show(ulong surface, bool immediate = false)
        {
            // The address registers drop the low 8 bits (PRIMARY_SURFACE_ADDRESS_HIGH holds bits 32-47).
            if (surface == 0 || surface % 256 != 0 || surface >> 48 != 0)
                throw new ArgumentException($"0x{surface:x} is not a surface address the pipe takes", nameof(surface));
            lock (_lock)
            {
                SetFlipType(immediate);
                // High first, then low: the low write latches both (hubp3_program_surface_flip_and_addr()).
                Write(_dcn.HUBPREQ_DCSURF_PRIMARY_SURFACE_ADDRESS_HIGH(Pipe), (uint)(surface >> 32));
                Write(_dcn.HUBPREQ_DCSURF_PRIMARY_SURFACE_ADDRESS(Pipe), (uint)surface);
            }
        }

        /// <summary>Shows <see cref="FirmwareSurface"/> again, with the firmware's flip type, and waits for it to take.</summary>
        /// <returns>False if it had not taken after <paramref name="timeout"/>.</returns>
        public bool ShowFirmwareSurface(TimeSpan timeout)
        {
            if (RequestedSurface != FirmwareSurface)
                Show(FirmwareSurface, FirmwareFlipImmediate);
            lock (_lock)
                SetFlipType(FirmwareFlipImmediate);
            return WaitForFlip(timeout);
        }

        /// <summary>
        /// Waits until the last <see cref="Show"/> has taken, so the surface shown before is free again. A flip is at most a
        /// frame away (16.7 ms at 60 Hz) and a register read costs about a microsecond: without <see cref="Wake"/> it polls,
        /// yielding between reads so others on its CPU still run; with it, it sleeps until VSTARTUP. Allocates nothing.
        /// </summary>
        /// <returns>False if it had not taken after <paramref name="timeout"/>.</returns>
        public bool WaitForFlip(TimeSpan timeout)
        {
            long deadline = Deadline(timeout), woke = 0;
            while (true)
            {
                long seen = Wake?.Count ?? 0;
                if (!IsFlipPending)
                    return true;
                if (Stopwatch.GetTimestamp() >= deadline)
                    return !IsFlipPending;
                Pause(seen, deadline, ref woke);
            }
        }

        /// <summary>Waits until the frame counter has moved past <paramref name="frame"/>: the next vertical blank after it. Waits as <see cref="WaitForFlip"/>.</summary>
        /// <returns>The frame count reached.</returns>
        /// <exception cref="TimeoutException">The counter did not move within <paramref name="timeout"/>: the timing generator stopped.</exception>
        public uint WaitForVerticalBlank(uint frame, TimeSpan timeout)
        {
            long deadline = Deadline(timeout), woke = 0;
            while (true)
            {
                long seen = Wake?.Count ?? 0;
                uint now = FrameCount;
                if (now != frame)
                    return now;
                if (Stopwatch.GetTimestamp() >= deadline)
                    throw new TimeoutException($"OTG{TimingGenerator}'s frame counter stayed at {frame} for {timeout.TotalMilliseconds:F0} ms");
                Pause(seen, deadline, ref woke);
            }
        }

        /// <summary>
        /// How long the waits poll after a wake before they sleep again: VSTARTUP comes a fraction of a line before the
        /// vertical update latches (R4: VUPDATE is 680 pixels later), and the handler may run in between.
        /// </summary>
        private static readonly long PollAfterWake = Stopwatch.Frequency / 1000;

        /// <summary>The longest sleep on <see cref="Wake"/>: a lost interrupt costs a look at the registers every frame or so, not a hang.</summary>
        private static readonly TimeSpan WakeSlice = TimeSpan.FromMilliseconds(20);

        /// <summary>Between two looks at the registers: a yield, or a sleep until the VSTARTUP after <paramref name="seen"/>.</summary>
        private void Pause(long seen, long deadline, ref long woke)
        {
            IVerticalBlankWake wake = _wake;
            long now = Stopwatch.GetTimestamp();
            if (wake == null || _missedWakes >= TrustedMisses || now - woke < PollAfterWake)
            {
                Thread.Yield();
                return;
            }
            TimeSpan left = Stopwatch.GetElapsedTime(now, deadline);
            bool whole = left >= WakeSlice;
            if (!wake.WaitForNext(seen, whole ? WakeSlice : left) && whole)
                _missedWakes++;
            woke = Stopwatch.GetTimestamp();
        }

        private static long Deadline(TimeSpan timeout) => Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency);

        private void SetFlipType(bool immediate)
        {
            Register flipControl = _dcn.HUBPREQ_DCSURF_FLIP_CONTROL(Pipe);
            uint value = Read(flipControl);
            uint wanted = immediate ? 1u : 0u;
            if (Field(value, DcnRegisters.HUBPREQ_DCSURF_FLIP_CONTROL__SURFACE_FLIP_TYPE_MASK, DcnRegisters.HUBPREQ_DCSURF_FLIP_CONTROL__SURFACE_FLIP_TYPE__SHIFT) != wanted)
                Write(flipControl, Registers.Field.Set(value, DcnRegisters.HUBPREQ_DCSURF_FLIP_CONTROL__SURFACE_FLIP_TYPE_MASK, DcnRegisters.HUBPREQ_DCSURF_FLIP_CONTROL__SURFACE_FLIP_TYPE__SHIFT, wanted));
        }

        private uint Read(Register register) => _mmio.Read32((uint)register.ByteOffset);

        private void Write(Register register, uint value) => _mmio.Write32((uint)register.ByteOffset, value);

        private static uint Field(uint value, uint mask, int shift) => Registers.Field.Get(value, mask, shift);
    }
}
