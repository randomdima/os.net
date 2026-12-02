using System;
using System.Threading;
using Microsoft.Extensions.Logging;
using OsNet.Devices;

namespace OsNet.Drivers.Realtek
{
    /// <summary>
    /// An RTL8125 as a network interface, over its chip and rings but apart from the PCI function, the DMA memory and the
    /// service thread (<see cref="Rtl8125"/>), so unit tests drive it against a model of the chip. One service round is what
    /// an interrupt asks for (<c>rge_intr</c> without timer moderation, and <c>rge_tick</c>'s link poll).
    /// </summary>
    public sealed class Rtl8125Port
    {
        /// <summary>How long frames may wait in the transmit ring without progress before the chip is restarted (rge's watchdog).</summary>
        public const int TransmitTimeoutMilliseconds = 5000;
        /// <summary>The link is read at least this often, as rge's tick does: link-change interrupts are not trusted alone.</summary>
        public const int LinkPollMilliseconds = 1000;

        private readonly Rtl8125Chip _chip;
        private readonly Rtl8125ReceiveRing _receive;
        private readonly Rtl8125TransmitRing _transmit;
        private readonly IPciConfiguration _configuration;
        private readonly ILogger _logger;
        private readonly Lock _lock = new Lock();
        private byte[] _mac = new byte[6];
        private volatile bool _linkUp;
        private LinkStatus _link;
        private long _linkReadAt = long.MinValue / 2;
        private long _transmitStalledSince = -1;
        private long _sent, _droppedNoLink, _droppedRingFull, _restarts, _interrupts;
        private long _rxUnavailable, _rxFifoOverflows, _rxErrorInterrupts, _mostDrained;
        private int _resetRequested;

        public Rtl8125Port(Rtl8125Chip chip, Rtl8125ReceiveRing receive, Rtl8125TransmitRing transmit, IPciConfiguration configuration,
            string name, ILogger logger)
        {
            _chip = chip;
            _receive = receive;
            _transmit = transmit;
            _configuration = configuration;
            Name = name;
            _logger = logger;
        }

        public string Name { get; }
        public Rtl8125Chip Chip => _chip;
        public ReadOnlySpan<byte> MacAddress => _mac;
        public bool LinkUp => _linkUp;
        public LinkStatus Link => _link;
        public long FramesSent => Interlocked.Read(ref _sent);
        public long FramesReceived => _receive.Frames;
        public long DroppedNoLink => Interlocked.Read(ref _droppedNoLink);
        public long DroppedRingFull => Interlocked.Read(ref _droppedRingFull);
        public long Restarts => Interlocked.Read(ref _restarts);
        /// <summary>Service rounds that found an interrupt status.</summary>
        public long Interrupts => Interlocked.Read(ref _interrupts);
        /// <summary>Rounds whose status said the chip found no free receive descriptor: frames were lost for want of one.</summary>
        public long RxUnavailable => Interlocked.Read(ref _rxUnavailable);
        public long RxFifoOverflows => Interlocked.Read(ref _rxFifoOverflows);
        public long RxErrorInterrupts => Interlocked.Read(ref _rxErrorInterrupts);
        /// <summary>The most receive descriptors one round took: how close the ring came to full.</summary>
        public long MostDrained => Interlocked.Read(ref _mostDrained);
        public Rtl8125ReceiveRing Receive => _receive;
        public Rtl8125TransmitRing Transmit => _transmit;

        /// <summary>Fills the rings and brings the chip up with <paramref name="macAddress"/>; the link then negotiates.</summary>
        /// <returns>Null when up; else what failed.</returns>
        public string Start(ReadOnlySpan<byte> macAddress)
        {
            _mac = macAddress.ToArray();
            lock (_lock)
                return StartLocked();
        }

        private string StartLocked()
        {
            _receive.Reset();
            _transmit.Reset();
            _transmitStalledSince = -1;
            SetLink(default, log: false);
            return _chip.Start(_mac, _receive.DescriptorsPhysical, _transmit.DescriptorsPhysical, _configuration);
        }

        /// <summary>Queues one frame; never blocks beyond the ring's lock.</summary>
        /// <returns>False if dropped: no link (as rge purges its queue), the ring is full, or it is longer than a slot.</returns>
        public bool Send(ReadOnlySpan<byte> frame)
        {
            lock (_lock)
            {
                if (!_linkUp)
                {
                    _droppedNoLink++;
                    return false;
                }
                _transmit.Reclaim();
                int length = Rtl8125Padding.PaddedLength(frame, _chip.Variant);
                if (length > _transmit.BufferBytes || !_transmit.TryEnqueue(frame, length))
                {
                    _droppedRingFull++;
                    return false;
                }
                _chip.StartTransmit();
                _sent++;
                return true;
            }
        }

        /// <summary>
        /// One round: takes and acknowledges the interrupt status, hands received frames to <paramref name="receiver"/>,
        /// reclaims sent ones, reads the link when it changed or is due, restarts the chip after a system error or a
        /// stalled transmitter, and enables interrupts again.
        /// </summary>
        /// <param name="nowMilliseconds">A monotonic clock, for the link poll and the transmit watchdog.</param>
        /// <returns>Descriptors handled.</returns>
        public int Service(IFrameReceiver receiver, long nowMilliseconds)
        {
            if (Interlocked.Exchange(ref _resetRequested, 0) != 0)
            {
                _logger.LogWarning("{Name}: reset requested; restarting", Name);
                Restart();
                _chip.EnableInterrupts();
                return 0;
            }
            uint status = _chip.TakeInterrupts();
            if (status != 0)
            {
                Interlocked.Increment(ref _interrupts);
                if ((status & Rtl8125Chip.InterruptRxUnavailable) != 0)
                    Interlocked.Increment(ref _rxUnavailable);
                if ((status & Rtl8125Chip.InterruptRxFifoOverflow) != 0)
                    Interlocked.Increment(ref _rxFifoOverflows);
                if ((status & Rtl8125Chip.InterruptRxError) != 0)
                    Interlocked.Increment(ref _rxErrorInterrupts);
            }
            int received = _receive.Drain(receiver);
            if (received > _mostDrained)
                Interlocked.Exchange(ref _mostDrained, received);
            if (received != 0)
                receiver?.Flush();
            int reclaimed;
            bool restart = false;
            lock (_lock)
            {
                reclaimed = _transmit.Reclaim();
                if (_transmit.InFlight == 0 || reclaimed != 0)
                    _transmitStalledSince = -1;
                else if (_transmitStalledSince < 0)
                    _transmitStalledSince = nowMilliseconds;
                else if (nowMilliseconds - _transmitStalledSince >= TransmitTimeoutMilliseconds)
                {
                    _logger.LogWarning("{Name}: transmit timeout, {Frames} frames stuck; restarting", Name, _transmit.InFlight);
                    restart = true;
                }
            }
            if ((status & Rtl8125Chip.InterruptSystemError) != 0)
            {
                _logger.LogWarning("{Name}: system error (interrupt status 0x{Status:x4}); restarting", Name, status);
                restart = true;
            }
            if (restart)
            {
                Restart();
                return received + reclaimed;
            }
            if ((status & Rtl8125Chip.InterruptLinkChange) != 0 || nowMilliseconds - _linkReadAt >= LinkPollMilliseconds)
            {
                _linkReadAt = nowMilliseconds;
                SetLink(_chip.Link, log: true);
            }
            _chip.EnableInterrupts();
            return received + reclaimed;
        }

        /// <summary>
        /// The chip restarted by the next <see cref="Service"/> round, on the service thread, as a stalled transmitter is:
        /// a reset from another thread would race the round's use of the rings.
        /// </summary>
        public void RequestReset() => Volatile.Write(ref _resetRequested, 1);

        /// <summary>The chip's tally counters, dumped to <paramref name="dump"/> (64-byte aligned, at bus address <paramref name="physical"/>); null if it did not answer.</summary>
        public unsafe Rtl8125Tally? ReadTally(byte* dump, ulong physical)
        {
            lock (_lock)
                return _chip.DumpTally(physical) ? Rtl8125Tally.Parse(new ReadOnlySpan<byte>(dump, Rtl8125Tally.Bytes)) : null;
        }

        private void Restart()
        {
            lock (_lock)
            {
                Interlocked.Increment(ref _restarts);
                string failure = StartLocked();
                if (failure != null)
                    _logger.LogError("{Name}: restart failed: {Failure}", Name, failure);
            }
        }

        private void SetLink(LinkStatus link, bool log)
        {
            if (link == _link)
                return;
            _link = link;
            _linkUp = link.Up;
            if (log)
                _logger.LogInformation("{Name}: {Link}", Name, link);
        }

        /// <summary>Quiets the chip: nothing is received or sent after this, and its DMA memory may be freed.</summary>
        public void Stop()
        {
            lock (_lock)
            {
                _linkUp = false;
                _chip.Stop();
            }
        }
    }
}
