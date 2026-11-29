using System;
using System.Text;
using System.Threading;
using OsNet.Devices;
using OsNet.Drivers.Hardware;
using OsNet.Drivers.Input;

namespace OsNet.Drivers.Virtio
{
    /// <summary>
    /// virtio-input (virtio 1.2 §5.8; Input-Plan.md I2): a keyboard, mouse or tablet reporting Linux input events. The
    /// device's name, event types and absolute ranges come from its configuration; its event queue is kept full of 8-byte
    /// buffers; a thread drains it and hands each report (up to EV_SYN) to the input sink: keys as HID usages, relative
    /// and absolute motion, buttons and the wheel. Motion is delivered before a button or key that follows it.
    /// </summary>
    public sealed unsafe class VirtioInput : IDisposable
    {
        public const ushort DeviceType = 18;

        private const byte ConfigSelect = 0, ConfigSubselect = 1, ConfigSize = 2, ConfigData = 8;
        private const byte SelectName = 0x01, SelectEventBits = 0x11, SelectAbsInfo = 0x12;
        private const ushort EvSyn = 0, EvKey = 1, EvRel = 2, EvAbs = 3;
        private const ushort RelX = 0, RelY = 1, RelHorizontalWheel = 6, RelWheel = 8;
        private const ushort AbsX = 0, AbsY = 1;
        private const ushort ButtonLeft = 0x110, ButtonExtra = 0x114;
        private const int EventBytes = 8, Buffers = 64, PollMilliseconds = 2;
        private const ushort EvLed = 0x11, LedNumLock = 0, LedCapsLock = 1;
        private const int StatusEvents = 3;

        private readonly PciFunction _pci;
        private readonly VirtioPciTransport _transport;
        private readonly Virtqueue _events;
        private readonly Virtqueue _status;
        private readonly DmaBuffer _memory;
        private readonly DmaBuffer _statusMemory;
        private readonly Lock _statusLock = new Lock();
        private long _ledReports;
        private static readonly object s_statusToken = new object();
        private readonly object[] _tokens = new object[Buffers];
        private readonly IInputSink _sink;
        private readonly Thread _reader;
        private readonly (uint Min, uint Max) _absX, _absY;
        private volatile bool _disposed;
        private long _eventCount, _reports;

        // A report's motion, delivered at its end (EV_SYN) or before a key or button in it.
        private int _relX, _relY, _wheelX, _wheelY;
        private uint _x, _y;
        private bool _absolute;

        public VirtioInput(PciFunction pci, IInputSink sink)
        {
            _pci = pci;
            _sink = sink;
            _transport = new VirtioPciTransport(pci);
            _transport.Negotiate(0);
            Name = ReadName();
            HasKeys = Supports(EvKey);
            HasRelative = Supports(EvRel);
            HasAbsolute = Supports(EvAbs);
            HasLeds = Supports(EvLed);
            if (HasAbsolute)
            {
                _absX = AbsRange(AbsX);
                _absY = AbsRange(AbsY);
            }
            _events = _transport.CreateQueue(0, Buffers);
            _status = _transport.CreateQueue(1, 8);
            _status.SuppressInterrupts();
            _memory = DmaBuffer.Allocate(_events.Size * EventBytes);
            _statusMemory = DmaBuffer.Allocate(StatusEvents * EventBytes);
            for (int i = 0; i < _events.Size; i++)
            {
                _tokens[i] = i;
                Post(i);
            }
            _transport.Start();
            _events.Notify();
            _reader = new Thread(ReadLoop) { IsBackground = true, Name = "virtio-input " + pci.Address };
            _reader.Start();
        }

        public string Name { get; }
        public bool HasKeys { get; }
        public bool HasRelative { get; }
        public bool HasAbsolute { get; }

        /// <summary>The device takes LED reports: a keyboard. Not <see cref="HasKeys"/>, which a mouse's buttons set too (QEMU aborts on LED events to a device without keys).</summary>
        public bool HasLeds { get; }
        public long Events => Interlocked.Read(ref _eventCount);
        public long Reports => Interlocked.Read(ref _reports);

        /// <summary>LED reports the device took back (it read them).</summary>
        public long LedReports => Interlocked.Read(ref _ledReports);

        /// <summary>
        /// Shows the lock state on the keyboard's LEDs: EV_LED events and a sync through the status queue. One report is
        /// in flight at a time; the previous one is reclaimed first.
        /// </summary>
        public void SetLeds(bool capsLock, bool numLock)
        {
            if (!HasLeds || _disposed)
                return;
            lock (_statusLock)
            {
                while (_status.TryTakeUsed(out _, out _))
                    Interlocked.Increment(ref _ledReports);
                byte* e = _statusMemory.Pointer;
                Write(e, EvLed, LedCapsLock, capsLock ? 1 : 0);
                Write(e + EventBytes, EvLed, LedNumLock, numLock ? 1 : 0);
                Write(e + 2 * EventBytes, EvSyn, 0, 0);
                Span<Virtqueue.Buffer> chain = stackalloc Virtqueue.Buffer[1];
                chain[0] = new Virtqueue.Buffer { Physical = _statusMemory.Physical, Length = StatusEvents * EventBytes };
                if (_status.Add(chain, s_statusToken))
                    _status.Notify();
            }

            static void Write(byte* at, ushort type, ushort code, int value)
            {
                *(ushort*)at = type;
                *(ushort*)(at + 2) = code;
                *(int*)(at + 4) = value;
            }
        }

        /// <summary>Reclaims a finished LED report, for <see cref="LedReports"/>.</summary>
        public void ReclaimStatus()
        {
            lock (_statusLock)
            {
                while (_status.TryTakeUsed(out _, out _))
                    Interlocked.Increment(ref _ledReports);
            }
        }

        public string Kind => HasAbsolute ? "tablet" : HasRelative ? "mouse" : HasKeys ? "keyboard" : "input";

        /// <summary>Selects a configuration item; returns its size in bytes (0: the device has none).</summary>
        private int Select(byte select, byte subselect)
        {
            MmioRegion config = _transport.DeviceConfig;
            config.Write8(ConfigSelect, select);
            config.Write8(ConfigSubselect, subselect);
            return config.Read8(ConfigSize);
        }

        private string ReadName()
        {
            int size = Select(SelectName, 0);
            var name = new StringBuilder(size);
            for (uint i = 0; i < size; i++)
                name.Append((char)_transport.DeviceConfig.Read8(ConfigData + i));
            return name.ToString().TrimEnd('\0');
        }

        private bool Supports(ushort eventType) => Select(SelectEventBits, (byte)eventType) > 0;

        private (uint Min, uint Max) AbsRange(ushort axis)
        {
            if (Select(SelectAbsInfo, (byte)axis) < 8)
                return (0, 0);
            return (_transport.DeviceConfig.Read32(ConfigData), _transport.DeviceConfig.Read32(ConfigData + 4));
        }

        private void Post(int index)
        {
            Span<Virtqueue.Buffer> chain = stackalloc Virtqueue.Buffer[1];
            chain[0] = new Virtqueue.Buffer { Physical = _memory.Physical + (ulong)(index * EventBytes), Length = EventBytes, DeviceWrites = true };
            _events.Add(chain, _tokens[index]);
        }

        private void ReadLoop()
        {
            Nucleus.SetThreadRole(Nucleus.DriverRole);
            InterruptLine line = _events.Interrupt;
            while (!_disposed)
            {
                int handled = 0;
                while (_events.TryTakeUsed(out object token, out uint written))
                {
                    int index = (int)token;
                    if (written >= EventBytes)
                    {
                        byte* e = _memory.Pointer + index * EventBytes;
                        try
                        {
                            Handle(*(ushort*)e, *(ushort*)(e + 2), *(int*)(e + 4));
                        }
                        catch (Exception)
                        {
                            // A sink's failure must not end the device's thread.
                        }
                    }
                    Post(index);
                    handled++;
                }
                if (handled != 0)
                {
                    Interlocked.Add(ref _eventCount, handled);
                    _events.Notify();
                    continue;
                }
                if (line == null)
                    Thread.Sleep(PollMilliseconds);
                else if (line.Wait() < 0)
                    break;
            }
        }

        private void Handle(ushort type, ushort code, int value)
        {
            switch (type)
            {
                case EvSyn:
                    FlushMotion();
                    Interlocked.Increment(ref _reports);
                    break;
                case EvRel:
                    if (code == RelX)
                        _relX += value;
                    else if (code == RelY)
                        _relY += value;
                    else if (code == RelWheel)
                        _wheelY -= value;                   // Linux's wheel is positive away from the user: up
                    else if (code == RelHorizontalWheel)
                        _wheelX += value;
                    break;
                case EvAbs:
                    if (code == AbsX)
                        (_x, _absolute) = ((uint)value, true);
                    else if (code == AbsY)
                        (_y, _absolute) = ((uint)value, true);
                    break;
                case EvKey:
                    if (value == 2)
                        break;                              // the device's own repeat: the host repeats (Input-Plan.md §4)
                    FlushMotion();
                    if (code >= ButtonLeft && code <= ButtonExtra)
                        _sink.Button(code switch { 0x110 => PointerButton.Left, 0x111 => PointerButton.Right, 0x112 => PointerButton.Middle, 0x113 => PointerButton.Back, _ => PointerButton.Forward }, value != 0);
                    else if (KeyUsages.FromLinux(code) is ushort usage and not 0)
                        _sink.Key(usage, value != 0);
                    break;
            }
        }

        private void FlushMotion()
        {
            if (_absolute)
            {
                _sink.PointerAbsolute(Fraction(_x, _absX), Fraction(_y, _absY));
                _absolute = false;
            }
            if (_relX != 0 || _relY != 0)
            {
                _sink.PointerRelative(_relX, _relY);
                _relX = _relY = 0;
            }
            if (_wheelX != 0 || _wheelY != 0)
            {
                _sink.Wheel(_wheelX, _wheelY);
                _wheelX = _wheelY = 0;
            }
        }

        private static float Fraction(uint value, (uint Min, uint Max) range)
            => range.Max > range.Min ? Math.Clamp((float)(value - range.Min) / (range.Max - range.Min), 0f, 1f) : 0f;

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _transport.Reset();
            _events.Interrupt?.Dispose();               // the thread's wait ends with -1
            _reader.Join();
            _status.Interrupt?.Dispose();
            _events.Dispose();
            _status.Dispose();
            _memory.Dispose();
            _statusMemory.Dispose();
            _pci.Dispose();
        }
    }
}
