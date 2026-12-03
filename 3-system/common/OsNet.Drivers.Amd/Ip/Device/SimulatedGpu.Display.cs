using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using OsNet.Drivers.Amd.Interrupts;
using OsNet.Drivers.Amd.Registers;
using OsNet.Drivers.Hardware;

namespace OsNet.Drivers.Amd
{
    /// <summary>
    /// The model's display: pipe 0 scanning the carve-out's first bytes on timing generator 0, as R1 and R4 read the device.
    /// A write of the surface address's low half sets the flip pending (or latches it, for an immediate flip); the vertical
    /// update latches it, steps nothing else, and raises VSTARTUP's interrupt when enabled. The frame counter and the line
    /// are the model's clock's (<see cref="StartDisplay"/>), or move only when a test says (<see cref="NextFrame"/>).
    /// </summary>
    public unsafe partial class SimulatedGpu
    {
        /// <summary>The device's frame counter when R4 read it, where a test's frames start.</summary>
        public const uint FirstFrame = 40627;

        /// <summary><c>VSTARTUP_START</c> on the device (R4): VSTARTUP, and the vertical update, at line 38 - 13 = 25.</summary>
        public const uint VerticalStartup = 13;

        /// <summary>Pipe 0's <c>REF_FREQ_TO_PIX_FREQ</c> as the device's firmware leaves it: unset (the cursor's x offset scales by it).</summary>
        public const uint ReferenceToPixel = 0;

        private readonly Lock _display = new Lock();
        private ulong _requested, _scanning;
        private uint _requestedHigh, _flipControl, _syncStatus, _frame = FirstFrame;
        private bool _pending;
        private int _line;
        private long _origin, _period;
        private Thread _clock;
        private volatile bool _clockRunning;
        private int _verticalTotal, _updateLine;

        /// <summary>Every surface address the pipe latched, in order.</summary>
        public List<ulong> Latched { get; } = [];

        /// <summary>VSTARTUP interrupts raised through the IH.</summary>
        public int VerticalStartups { get; private set; }

        /// <summary>The writes the driver gave for a panic (<see cref="IAmdGpuHardware.SetPanicWrites"/>); empty when cleared.</summary>
        public PanicWrite[] PanicWrites { get; private set; } = [];

        /// <summary>False: the model refuses the panic's writes, as a nucleus without the capability would.</summary>
        public bool AcceptPanicWrites { get; set; } = true;

        public bool SetPanicWrites(ReadOnlySpan<PanicWrite> writes)
        {
            if (!AcceptPanicWrites)
                return false;
            PanicWrites = writes.ToArray();
            return true;
        }

        /// <summary>What the nucleus does on a panic: the writes, in order, into BAR 5.</summary>
        public void Panic()
        {
            foreach (PanicWrite write in PanicWrites)
                Write(write.Offset / 4, write.Value);
        }

        /// <summary>The pipe asks for this address now.</summary>
        public ulong RequestedSurface
        {
            get
            {
                lock (_display)
                    return _requested;
            }
        }

        /// <summary>The pipe fetches this address now.</summary>
        public ulong ScanningSurface
        {
            get
            {
                lock (_display)
                    return _scanning;
            }
        }

        private void InitDisplay()
        {
            DcnRegisters dcn = Regs.Dcn;
            _requested = _scanning = CarveOutGpu;
            _requestedHigh = (uint)(CarveOutGpu >> 32);
            _verticalTotal = 1481;
            _updateLine = 38 - (int)VerticalStartup;
            Set(dcn.HUBPREQ_DCSURF_PRIMARY_SURFACE_ADDRESS_HIGH(0).Address, (uint)(CarveOutGpu >> 32));
            Set(dcn.HUBPREQ_DCSURF_PRIMARY_SURFACE_ADDRESS(0).Address, unchecked((uint)CarveOutGpu));
            Set(dcn.HUBPREQ_DCSURF_FLIP_CONTROL(0).Address, 0x04100000);
            Set(dcn.HUBP_DCSURF_SURFACE_CONFIG(0).Address, 8);
            Set(dcn.OTG_OTG_VSTARTUP_PARAM(0).Address, VerticalStartup);
            Set(dcn.OTG_OTG_GLOBAL_SYNC_STATUS(0).Address, 0);
            _flipControl = 0x04100000;
        }

        /// <summary>A display register's value as the device would answer it now; false for the rest.</summary>
        private bool DisplayRead(uint address, out uint value)
        {
            DcnRegisters dcn = Regs.Dcn;
            lock (_display)
            {
                if (address == dcn.HUBPREQ_DCSURF_PRIMARY_SURFACE_ADDRESS_HIGH(0).Address)
                    value = (uint)(_requested >> 32);
                else if (address == dcn.HUBPREQ_DCSURF_PRIMARY_SURFACE_ADDRESS(0).Address)
                    value = (uint)_requested;
                else if (address == dcn.HUBPREQ_DCSURF_SURFACE_EARLIEST_INUSE_HIGH(0).Address)
                    value = (uint)(_scanning >> 32);
                else if (address == dcn.HUBPREQ_DCSURF_SURFACE_EARLIEST_INUSE(0).Address)
                    value = (uint)_scanning;
                else if (address == dcn.HUBPREQ_DCSURF_FLIP_CONTROL(0).Address)
                    value = _flipControl | (_pending ? DcnRegisters.HUBPREQ_DCSURF_FLIP_CONTROL__SURFACE_FLIP_PENDING_MASK : 0);
                else if (address == dcn.OTG_OTG_STATUS_FRAME_COUNT(0).Address)
                    value = Now().Frame & DcnRegisters.OTG_OTG_STATUS_FRAME_COUNT__OTG_FRAME_COUNT_MASK;
                else if (address == dcn.OTG_OTG_STATUS_POSITION(0).Address)
                    value = (uint)Now().Line;
                else if (address == dcn.OTG_OTG_STATUS(0).Address)
                    value = Now().Line >= 1478 || Now().Line < 38 ? DcnRegisters.OTG_OTG_STATUS__OTG_V_BLANK_MASK : 0;
                else if (address == dcn.OTG_OTG_GLOBAL_SYNC_STATUS(0).Address)
                    value = _syncStatus;
                else
                {
                    value = 0;
                    return false;
                }
                return true;
            }
        }

        private void DisplayWritten(uint address, uint value)
        {
            DcnRegisters dcn = Regs.Dcn;
            lock (_display)
            {
                if (address == dcn.HUBPREQ_DCSURF_PRIMARY_SURFACE_ADDRESS_HIGH(0).Address)
                    _requestedHigh = value;
                else if (address == dcn.HUBPREQ_DCSURF_PRIMARY_SURFACE_ADDRESS(0).Address)
                {
                    _requested = (ulong)_requestedHigh << 32 | value;
                    _pending = true;
                    if ((_flipControl & DcnRegisters.HUBPREQ_DCSURF_FLIP_CONTROL__SURFACE_FLIP_TYPE_MASK) != 0)
                        LatchLocked();
                }
                else if (address == dcn.HUBPREQ_DCSURF_FLIP_CONTROL(0).Address)
                    _flipControl = value & ~DcnRegisters.HUBPREQ_DCSURF_FLIP_CONTROL__SURFACE_FLIP_PENDING_MASK;
                else if (address == dcn.OTG_OTG_GLOBAL_SYNC_STATUS(0).Address)
                {
                    _syncStatus = (_syncStatus & ~DcnRegisters.OTG_OTG_GLOBAL_SYNC_STATUS__VSTARTUP_INT_EN_MASK)
                                  | (value & DcnRegisters.OTG_OTG_GLOBAL_SYNC_STATUS__VSTARTUP_INT_EN_MASK);
                    if ((value & DcnRegisters.OTG_OTG_GLOBAL_SYNC_STATUS__VSTARTUP_EVENT_CLEAR_MASK) != 0)
                        _syncStatus &= ~DcnRegisters.OTG_OTG_GLOBAL_SYNC_STATUS__VSTARTUP_EVENT_OCCURRED_MASK;
                }
            }
        }

        private void LatchLocked()
        {
            if (!_pending)
                return;
            _pending = false;
            _scanning = _requested;
            Latched.Add(_scanning);
        }

        /// <summary>The frame and line now: the clock's when it runs, else the test's.</summary>
        private (uint Frame, int Line) Now()
        {
            if (!_clockRunning)
                return (_frame, _line);
            long elapsed = Stopwatch.GetTimestamp() - _origin;
            return (_frame + (uint)(elapsed / _period), (int)(elapsed % _period * _verticalTotal / _period));
        }

        /// <summary>The vertical update: a pending flip latches, VSTARTUP is raised if enabled.</summary>
        public void VerticalUpdate()
        {
            bool raise;
            lock (_display)
            {
                LatchLocked();
                _syncStatus |= DcnRegisters.OTG_OTG_GLOBAL_SYNC_STATUS__VSTARTUP_EVENT_OCCURRED_MASK;
                raise = (_syncStatus & DcnRegisters.OTG_OTG_GLOBAL_SYNC_STATUS__VSTARTUP_INT_EN_MASK) != 0;
            }
            if (raise)
            {
                VerticalStartups++;
                Raise(IhClient.Dcn, DcnSources.DC_D1_OTG_VSTARTUP, 0, 0);
            }
        }

        /// <summary>Without the clock: the counter steps (line 0), then the vertical update.</summary>
        public void NextFrame()
        {
            lock (_display)
                _frame++;
            VerticalUpdate();
        }

        /// <summary>Without the clock: the line the timing generator reads.</summary>
        public int Line
        {
            set
            {
                lock (_display)
                    _line = value;
            }
        }

        /// <summary>
        /// The display's clock: a frame every <paramref name="period"/>, the counter stepping at line 0 and the vertical
        /// update at line 25, on a thread of its own until <see cref="StopDisplay"/>.
        /// </summary>
        public void StartDisplay(TimeSpan period)
        {
            lock (_display)
            {
                _period = (long)(period.TotalSeconds * Stopwatch.Frequency);
                _origin = Stopwatch.GetTimestamp();
                _clockRunning = true;
            }
            _clock = new Thread(RunDisplay) { IsBackground = true, Name = "model display" };
            _clock.Start();
        }

        public void StopDisplay()
        {
            if (!_clockRunning)
                return;
            lock (_display)
            {
                _frame = Now().Frame;
                _clockRunning = false;
            }
            _clock?.Join();
        }

        private void RunDisplay()
        {
            for (long frame = 0; _clockRunning; frame++)
            {
                long due = _origin + frame * _period + _updateLine * _period / _verticalTotal;
                long wait;
                while (_clockRunning && (wait = due - Stopwatch.GetTimestamp()) > 0)
                {
                    if (wait > Stopwatch.Frequency / 500)
                        Thread.Sleep(1);
                    else
                        Thread.Yield();
                }
                if (_clockRunning)
                    VerticalUpdate();
            }
        }
    }
}
