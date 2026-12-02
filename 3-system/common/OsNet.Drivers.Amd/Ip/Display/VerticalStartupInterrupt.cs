using System;
using System.Threading;
using OsNet.Drivers.Amd.Interrupts;
using OsNet.Drivers.Amd.Registers;

namespace OsNet.Drivers.Amd.Display
{
    /// <summary>What <see cref="DcnScanout"/>'s waits sleep on instead of polling: a count of vertical blanks and a wait for the next.</summary>
    public interface IVerticalBlankWake
    {
        /// <summary>Vertical blanks seen so far.</summary>
        long Count { get; }

        /// <summary>Returns once <see cref="Count"/> has moved past <paramref name="seen"/>, or after <paramref name="timeout"/>.</summary>
        /// <returns>False if it had not moved.</returns>
        bool WaitForNext(long seen, TimeSpan timeout);
    }

    /// <summary>
    /// DC's vertical blank interrupt on DCN 3.1.4: the timing generator's VSTARTUP event, through the IH as client DCN
    /// (<c>irq_service_dcn314.c</c> <c>vblank_int_entry()</c>: <c>OTG_GLOBAL_SYNC_STATUS.VSTARTUP_INT_EN</c>, acknowledged
    /// by its <c>VSTARTUP_EVENT_CLEAR</c>; source <c>DC_D1_OTG_VSTARTUP</c> for timing generator 0). Enabled and acknowledged
    /// as <c>dal_irq_service_set()</c> and <c>dal_irq_service_ack_generic()</c> do.
    /// </summary>
    /// <remarks>
    /// <para>On the device VSTARTUP is line 25, where a flip at the vertical update latches (R4), so it wakes a presenter
    /// whose flip has just taken. It only wakes: when to show the next frame is <see cref="RefreshClock"/>'s, predicted
    /// from the frame counter's phase, so a late handler delays nothing but the wake.</para>
    /// <para>The handler runs on the IH dispatcher's thread: one register read and write, and a pulse; nothing is
    /// allocated.</para>
    /// </remarks>
    public sealed class VerticalStartupInterrupt : IVerticalBlankWake, IDisposable
    {
        /// <summary>The IH source ID of each timing generator's VSTARTUP (DC_Dn is timing generator n - 1).</summary>
        public static readonly uint[] Sources = [DcnSources.DC_D1_OTG_VSTARTUP, DcnSources.DC_D2_OTG_VSTARTUP, DcnSources.DC_D3_OTG_VSTARTUP, DcnSources.DC_D4_OTG_VSTARTUP];

        private readonly AmdMmio _mmio;
        private readonly Register _status;
        private readonly object _gate = new object();
        private IDisposable _registration;
        private long _count;
        private int _disposed;

        private VerticalStartupInterrupt(AmdMmio mmio, Register status)
        {
            _mmio = mmio;
            _status = status;
        }

        /// <summary>Timing generator <paramref name="otg"/>'s VSTARTUP raised through <paramref name="dispatcher"/> until disposed.</summary>
        /// <exception cref="BringUpStoppedException">The enable bit did not take.</exception>
        public static VerticalStartupInterrupt Enable(RegisterLog log, DcnRegisters dcn, InterruptDispatcher dispatcher, int otg)
        {
            var interrupt = new VerticalStartupInterrupt(log.Mmio, dcn.OTG_OTG_GLOBAL_SYNC_STATUS(otg));
            interrupt._registration = dispatcher.Register(IhClient.Dcn, Sources[otg], interrupt.OnVerticalStartup);
            try
            {
                log.Line($"dcn: timing generator {otg}'s VSTARTUP interrupt on");
                interrupt.Acknowledge();
                log.Modify(interrupt._status, DcnRegisters.OTG_OTG_GLOBAL_SYNC_STATUS__VSTARTUP_INT_EN_MASK, DcnRegisters.OTG_OTG_GLOBAL_SYNC_STATUS__VSTARTUP_INT_EN_MASK);
            }
            catch
            {
                interrupt.Dispose();
                throw;
            }
            return interrupt;
        }

        public long Count => Interlocked.Read(ref _count);

        public bool WaitForNext(long seen, TimeSpan timeout)
        {
            lock (_gate)
            {
                if (Interlocked.Read(ref _count) == seen && Volatile.Read(ref _disposed) == 0)
                    Monitor.Wait(_gate, timeout);
                return Interlocked.Read(ref _count) != seen;
            }
        }

        private void Acknowledge() => _mmio.Write(_status, _mmio.Read(_status) | DcnRegisters.OTG_OTG_GLOBAL_SYNC_STATUS__VSTARTUP_EVENT_CLEAR_MASK);

        private void OnVerticalStartup(in IvEntry entry)
        {
            Acknowledge();
            lock (_gate)
            {
                Interlocked.Increment(ref _count);
                Monitor.PulseAll(_gate);
            }
        }

        /// <summary>The enable bit off, the event acknowledged, waiters woken (they poll from then on).</summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            _registration?.Dispose();
            _mmio.Write(_status, (_mmio.Read(_status) & ~DcnRegisters.OTG_OTG_GLOBAL_SYNC_STATUS__VSTARTUP_INT_EN_MASK)
                                 | DcnRegisters.OTG_OTG_GLOBAL_SYNC_STATUS__VSTARTUP_EVENT_CLEAR_MASK);
            lock (_gate)
                Monitor.PulseAll(_gate);
        }
    }
}
