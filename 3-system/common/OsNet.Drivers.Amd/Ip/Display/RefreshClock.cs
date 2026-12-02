using System;
using System.Diagnostics;
using System.Threading;

namespace OsNet.Drivers.Amd.Display
{
    /// <summary>
    /// The inherited display's refreshes in <see cref="Stopwatch"/> time (<c>IPresentationPort.NextRefresh</c>): the
    /// moments a flip at the vertical update latches (<see cref="DcnScanout.VerticalUpdateLine"/>), on a grid placed by the
    /// timing generator's own frame counter and line.
    /// </summary>
    /// <remarks>
    /// <para>One reading of the counter and the line places the frame's start to within a register read, however late the
    /// reader ran, so the phase never depends on when a thread or an interrupt handler was scheduled. The period is the
    /// counter's, measured over the clock's life against <see cref="Stopwatch"/>: R4 saw 60.064 frames/s by the machine's
    /// clock where the timing implies 59.951 Hz, so neither the mode's nominal rate nor the pixel clock is trusted.</para>
    /// <para>The grid is placed again at most every <see cref="ReplaceEvery"/>, on a <see cref="NextRefresh"/> call; nothing
    /// is allocated after <see cref="Measure"/>.</para>
    /// </remarks>
    public sealed class RefreshClock
    {
        /// <summary>The frame counter's width (<c>OTG_FRAME_COUNT</c>, 24 bits).</summary>
        private const uint CounterMask = 0xFFFFFF;

        /// <summary>How often <see cref="NextRefresh"/> reads the timing generator again to place the grid.</summary>
        public static readonly TimeSpan ReplaceEvery = TimeSpan.FromMilliseconds(250);

        private readonly DcnScanout _scanout;
        private readonly Lock _lock = new Lock();
        private readonly long _replaceTicks = (long)(ReplaceEvery.TotalSeconds * Stopwatch.Frequency);
        private long _firstStart;
        private uint _firstFrame;
        private long _start;
        private uint _frame;
        private long _period;
        private long _placedAt;

        private RefreshClock(DcnScanout scanout) => _scanout = scanout;

        /// <summary>
        /// The clock of <paramref name="scanout"/>'s timing generator: the counter and the line read, read again two frame
        /// steps later (at most three frames' wait), the frames between them timed; then the grid placed.
        /// </summary>
        /// <exception cref="TimeoutException">The counter did not move within <paramref name="timeout"/>.</exception>
        public static RefreshClock Measure(DcnScanout scanout, TimeSpan timeout)
        {
            var clock = new RefreshClock(scanout);
            (uint frame, int line, long at) = clock.Sample();
            scanout.WaitForVerticalBlank(scanout.WaitForVerticalBlank(frame, timeout), timeout);
            (uint laterFrame, int laterLine, long laterAt) = clock.Sample();
            double frames = ((laterFrame - frame) & CounterMask) + (laterLine - line) / (double)scanout.VerticalTotal;
            clock._period = Math.Max(1, (long)((laterAt - at) / frames));
            clock.Place(Stopwatch.GetTimestamp());
            clock._firstStart = clock._start;
            clock._firstFrame = clock._frame;
            return clock;
        }

        /// <summary>A reading's longest span: one taken across a preemption is taken again.</summary>
        private static readonly long SampleSpan = Stopwatch.Frequency / 20_000;

        /// <summary>Readings tried for one within <see cref="SampleSpan"/> before a slower one is taken.</summary>
        private const int MaxSampleAttempts = 100;

        /// <summary>
        /// The frame and the line, and when they were read: with no counter step between the reads, and the reads within
        /// <see cref="SampleSpan"/> (50 µs; three register reads take about 2 µs on the device), so a reader preempted
        /// between them does not misplace the frame.
        /// </summary>
        private (uint Frame, int Line, long At) Sample()
        {
            for (int attempt = 0; ; attempt++)
            {
                long before = Stopwatch.GetTimestamp();
                uint frame = _scanout.FrameCount;
                int line = _scanout.Line;
                uint after = _scanout.FrameCount;
                long done = Stopwatch.GetTimestamp();
                if (frame == after && (done - before <= SampleSpan || attempt >= MaxSampleAttempts))
                    return (frame, line, before + (done - before) / 2);
            }
        }

        /// <summary>Stopwatch ticks per frame.</summary>
        public long PeriodTicks
        {
            get
            {
                lock (_lock)
                    return _period;
            }
        }

        public int RefreshMillihertz => (int)Math.Round(Stopwatch.Frequency * 1000.0 / PeriodTicks);

        /// <summary>The first latch of a flip at or after <paramref name="timestamp"/>.</summary>
        public long NextRefresh(long timestamp)
        {
            lock (_lock)
            {
                long now = Stopwatch.GetTimestamp();
                if (now - _placedAt >= _replaceTicks)
                    Place(now);
                long update = _start + _scanout.VerticalUpdateLine * _period / _scanout.VerticalTotal;
                long frames = timestamp <= update ? -((update - timestamp) / _period) : (timestamp - update + _period - 1) / _period;
                return update + frames * _period;
            }
        }

        /// <summary>The counter's frame and when it started (line 0); the period from the first placing on.</summary>
        private void Place(long now)
        {
            (uint frame, int line, long at) = Sample();
            _start = at - line * _period / _scanout.VerticalTotal;
            _frame = frame;
            _placedAt = now;
            uint frames = (frame - _firstFrame) & CounterMask;
            if (_firstStart != 0 && frames > 0)
                _period = (_start - _firstStart) / frames;
            // Hours on, well before the counter wraps: the period stays as measured and the span starts again.
            if (frames >= RebaseFrames)
            {
                _firstStart = _start;
                _firstFrame = frame;
            }
        }

        private const uint RebaseFrames = 1u << 20;
    }
}
