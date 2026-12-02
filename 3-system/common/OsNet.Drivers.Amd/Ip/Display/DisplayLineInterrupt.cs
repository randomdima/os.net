using System;
using System.Diagnostics;
using System.Threading;
using OsNet.Drivers.Amd.Interrupts;
using OsNet.Drivers.Amd.Registers;

namespace OsNet.Drivers.Amd.Display
{
    /// <summary>What <see cref="DisplayLineInterrupt.Run"/> saw.</summary>
    /// <param name="Interrupts">Entries the IH delivered for the line interrupt.</param>
    /// <param name="Line">The line it was set to raise at.</param>
    /// <param name="MedianPeriodMicroseconds">The median time between two of them: the frame period, if one came per frame.</param>
    /// <param name="MedianLateLines">How many lines past <paramref name="Line"/> the timing generator was when the handler ran, the median.</param>
    /// <param name="WorstLateLines">The worst of those.</param>
    /// <param name="LineMicroseconds">One line's time, from the measured period and the vertical total.</param>
    public readonly record struct LineInterruptResult(int Interrupts, int Line, double MedianPeriodMicroseconds, int MedianLateLines, int WorstLateLines,
        double LineMicroseconds, long MsiDelivered);

    /// <summary>
    /// The IH's first source on this APU: a timing generator's line interrupt (<c>OTG_VERTICAL_INTERRUPT0</c>, DC's
    /// <c>DC_IRQ_SOURCE_DCx_VLINE0</c>), which the display engine raises once a frame with no firmware and no engine
    /// running (GPU-Device-Plan.md R5). Enabled for a while, measured, then put back as found.
    /// </summary>
    /// <remarks>
    /// <para>The only display registers R5 writes: the timing generator's interrupt-0 position and control, as amdgpu's DC
    /// sets and acknowledges the source (<c>irq_service_dcn314.c</c> <c>vline0_int_entry()</c>,
    /// <c>irq_service.c</c> <c>dal_irq_service_set_generic()</c> and <c>dal_irq_service_ack_generic()</c>,
    /// <c>dcn10_optc.c</c> <c>optc1_setup_vertical_interrupt0()</c>). They raise an interrupt and change nothing the pipe
    /// scans out; the flip and vertical-blank registers R4 uses (surface address, flip control, the global sync status)
    /// are not touched.</para>
    /// <para>Why a display source: amdgpu raises nothing through the IH before firmware runs except the display's
    /// interrupts and the memory hubs' faults. A fault needs a client to make a bad access, and the only client running
    /// without firmware is the IH itself, writing its own ring. The SMU of this APU raises none
    /// (<c>smu_v13_0_4_ppt.c</c> registers no interrupt handler), and the PSP's mailbox is polled.</para>
    /// </remarks>
    public static class DisplayLineInterrupt
    {
        private const int MaxSamples = 512;

        /// <summary>The IH source ID of each timing generator's line interrupt (OTGn is timing generator n - 1).</summary>
        public static readonly uint[] Sources =
        [
            DcnSources.OTG1_VERTICAL_INTERRUPT0_CONTROL, DcnSources.OTG2_VERTICAL_INTERRUPT0_CONTROL,
            DcnSources.OTG3_VERTICAL_INTERRUPT0_CONTROL, DcnSources.OTG4_VERTICAL_INTERRUPT0_CONTROL,
        ];

        /// <summary>Raises timing generator <paramref name="otg"/>'s line interrupt at its vertical blank's first line for <paramref name="duration"/>.</summary>
        /// <exception cref="BringUpStoppedException">The timing generator is off, or a register did not take its value.</exception>
        public static LineInterruptResult Run(RegisterLog log, DcnRegisters dcn, InterruptDispatcher dispatcher, int otg, TimeSpan duration)
        {
            AmdMmio mmio = log.Mmio;
            if ((log.Inspect(dcn.OTG_OTG_CONTROL(otg)) & DcnRegisters.OTG_OTG_CONTROL__OTG_MASTER_EN_MASK) == 0)
                throw new BringUpStoppedException($"timing generator {otg} is off: no line interrupt to raise");
            int verticalTotal = (int)Field.Get(log.Read(dcn.OTG_OTG_V_TOTAL(otg)), DcnRegisters.OTG_OTG_V_TOTAL__OTG_V_TOTAL_MASK, DcnRegisters.OTG_OTG_V_TOTAL__OTG_V_TOTAL__SHIFT) + 1;
            int line = (int)Field.Get(log.Read(dcn.OTG_OTG_V_BLANK_START_END(otg)), DcnRegisters.OTG_OTG_V_BLANK_START_END__OTG_V_BLANK_START_MASK,
                DcnRegisters.OTG_OTG_V_BLANK_START_END__OTG_V_BLANK_START__SHIFT);
            Register control = dcn.OTG_OTG_VERTICAL_INTERRUPT0_CONTROL(otg);
            Register position = dcn.OTG_OTG_VERTICAL_INTERRUPT0_POSITION(otg);
            Register status = dcn.OTG_OTG_STATUS_POSITION(otg);
            uint controlFound = log.Inspect(control), positionFound = log.Inspect(position);

            long[] times = new long[MaxSamples];
            int[] lates = new int[MaxSamples];
            int count = 0;
            long msiBefore = dispatcher.Delivered;
            IvHandler handler = (in IvEntry entry) =>
            {
                long now = Stopwatch.GetTimestamp();
                int at = (int)Field.Get(mmio.Read(status), DcnRegisters.OTG_OTG_STATUS_POSITION__OTG_VERT_COUNT_MASK, DcnRegisters.OTG_OTG_STATUS_POSITION__OTG_VERT_COUNT__SHIFT);
                mmio.Write(control, mmio.Read(control) | DcnRegisters.OTG_OTG_VERTICAL_INTERRUPT0_CONTROL__OTG_VERTICAL_INTERRUPT0_CLEAR_MASK);
                int n = Interlocked.Increment(ref count) - 1;
                if (n < MaxSamples)
                {
                    times[n] = now;
                    lates[n] = (at - line + verticalTotal) % verticalTotal;
                }
            };
            log.Line($"dcn: timing generator {otg}'s line interrupt at line {line} of {verticalTotal}, for {duration.TotalMilliseconds} ms");
            using (dispatcher.Register(IhClient.Dcn, Sources[otg], handler))
            {
                try
                {
                    log.Request(control, controlFound | DcnRegisters.OTG_OTG_VERTICAL_INTERRUPT0_CONTROL__OTG_VERTICAL_INTERRUPT0_CLEAR_MASK);
                    log.Write(position, (uint)line << DcnRegisters.OTG_OTG_VERTICAL_INTERRUPT0_POSITION__OTG_VERTICAL_INTERRUPT0_LINE_START__SHIFT
                        | (uint)(line + 1) << DcnRegisters.OTG_OTG_VERTICAL_INTERRUPT0_POSITION__OTG_VERTICAL_INTERRUPT0_LINE_END__SHIFT);
                    log.Modify(control, DcnRegisters.OTG_OTG_VERTICAL_INTERRUPT0_CONTROL__OTG_VERTICAL_INTERRUPT0_INT_ENABLE_MASK,
                        DcnRegisters.OTG_OTG_VERTICAL_INTERRUPT0_CONTROL__OTG_VERTICAL_INTERRUPT0_INT_ENABLE_MASK);
                    Thread.Sleep(duration);
                }
                finally
                {
                    log.Line("dcn: the line interrupt off, its registers put back");
                    mmio.Write(control, (controlFound & ~DcnRegisters.OTG_OTG_VERTICAL_INTERRUPT0_CONTROL__OTG_VERTICAL_INTERRUPT0_INT_ENABLE_MASK)
                        | DcnRegisters.OTG_OTG_VERTICAL_INTERRUPT0_CONTROL__OTG_VERTICAL_INTERRUPT0_CLEAR_MASK);
                    mmio.Write(position, positionFound);
                    mmio.Write(control, controlFound);
                    log.Inspect(control);
                }
                Thread.Sleep(DisplayInterruptDrain);
            }
            int samples = Math.Min(count, MaxSamples);
            double[] periods = new double[Math.Max(0, samples - 1)];
            for (int i = 1; i < samples; i++)
                periods[i - 1] = Stopwatch.GetElapsedTime(times[i - 1], times[i]).TotalMicroseconds;
            Array.Sort(periods);
            Array.Sort(lates, 0, samples);
            double period = periods.Length == 0 ? 0 : periods[periods.Length / 2];
            return new LineInterruptResult(count, line, period, samples == 0 ? 0 : lates[samples / 2], samples == 0 ? 0 : lates[samples - 1],
                period / verticalTotal, dispatcher.Delivered - msiBefore);
        }

        /// <summary>Long enough for an entry the IH wrote just before the source went off to be taken.</summary>
        private static readonly TimeSpan DisplayInterruptDrain = TimeSpan.FromMilliseconds(50);
    }
}
