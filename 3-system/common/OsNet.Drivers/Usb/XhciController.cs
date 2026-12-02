using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Microsoft.Extensions.Logging;
using OsNet.Drivers.Hardware;
using OsNet.Drivers.Input;

namespace OsNet.Drivers.Usb
{
    /// <summary>
    /// An xHCI host controller (xHCI 1.2; Hardware-Plan.md H2): taken from firmware, reset and started with one command
    /// ring, one event ring on interrupter 0 (its MSI-X vector, or polled), and the devices on its ports and behind
    /// their hubs enumerated (<c>XhciController.Devices.cs</c>). HID keyboards and mice deliver to the input sink, in
    /// report protocol through their report descriptors, or in boot protocol.
    /// </summary>
    /// <remarks>
    /// <para>Three threads: the event thread drains the event ring, completes commands and control transfers, and
    /// handles interrupt pipes' reports; the enumeration thread handles port changes and LED updates, one at a time, and
    /// is the only one that issues commands and control transfers, so neither needs more than the ring locks.</para>
    /// <para>Written from the specification, not ported. Runs on the device (Hardware-Plan.md §9, H2); what it has not
    /// done there yet is Tech-Debt S88.</para>
    /// </remarks>
    public sealed unsafe partial class XhciController : IDisposable
    {
        public const byte PciClass = 0x0C, PciSubclass = 0x03, PciProgIf = 0x30;

        private const int RingTrbs = 256;
        private const int CommandTimeoutMilliseconds = 2000;
        private const int EventPollMilliseconds = 100;
        private const int NoInterruptPollMilliseconds = 2;

        // Operational registers (§5.4), from CAPLENGTH.
        private const uint UsbCommand = 0x00, UsbStatus = 0x04, PageSize = 0x08, CommandRingControl = 0x18, ContextBaseArray = 0x30, Configure = 0x38;
        private const uint CommandRun = 1u << 0, CommandReset = 1u << 1, CommandInterrupts = 1u << 2;
        private const uint StatusHalted = 1u << 0, StatusEventInterrupt = 1u << 3, StatusNotReady = 1u << 11;
        private const uint PortRegisters = 0x400, PortStride = 0x10;

        // Interrupter 0 (§5.5.2), from RTSOFF.
        private const uint Interrupter0 = 0x20, InterrupterManagement = 0x00, InterrupterModeration = 0x04;
        private const uint EventRingTableSize = 0x08, EventRingTableBase = 0x10, EventRingDequeue = 0x18;
        private const uint InterruptPending = 1u << 0, InterruptEnable = 1u << 1, EventHandlerBusy = 1u << 3;
        /// <summary>40 µs between interrupts, in 250 ns units.</summary>
        private const uint ModerationInterval = 160;

        private readonly PciFunction _pci;
        private readonly MmioRegion _registers;
        private readonly IInputSink _sink;
        private readonly ILogger _logger;
        /// <summary>Boot keyboards and mice stay in the boot protocol even when their report descriptor would do (<c>Usb.HidProtocol=boot</c>).</summary>
        private readonly bool _hidBootProtocol;
        /// <summary>The lock LEDs asked for and those last sent: bit 0 Num Lock, 1 Caps Lock, 2 Scroll Lock, as the boot keyboard's output report.</summary>
        private volatile int _ledsWanted;
        private int _ledsShown;
        private readonly uint _operational, _runtime, _doorbells;
        private readonly int _contextBytes;
        private readonly int _maxSlots;
        private readonly DmaBuffer _contextBaseArray, _commandMemory, _eventMemory, _eventTable, _scratchpadArray;
        private readonly List<DmaBuffer> _scratchpads = [];
        private readonly TrbRing _commands;
        private readonly EventRing _events;
        private readonly Lock _commandLock = new Lock();
        private readonly Lock _pendingLock = new Lock();
        private readonly Dictionary<ulong, Completion> _pending = [];
        private readonly InterruptLine _line;
        private readonly Thread _eventThread;
        private volatile bool _disposed;
        private long _eventCount;

        /// <summary>
        /// Takes the controller from firmware, resets and starts it, and starts enumerating its ports.
        /// </summary>
        /// <exception cref="InvalidOperationException">It cannot be driven: no 64-bit addressing, or it does not come out of reset.</exception>
        public XhciController(PciFunction pci, IInputSink sink, ILogger logger, bool hidBootProtocol = false)
        {
            _pci = pci;
            _sink = sink;
            _logger = logger;
            _hidBootProtocol = hidBootProtocol;
            Name = "xhci " + pci.Address;
            pci.EnableMemory();
            PciBar bar = pci.Bar(0) ?? throw new InvalidOperationException($"{Name}: BAR 0 is not memory");
            _registers = pci.MapBar(0, 0, (uint)Math.Min(bar.Size, 1u << 20)) ?? throw new InvalidOperationException($"{Name}: BAR 0 cannot be mapped");

            uint lengthAndVersion = _registers.Read32(0);                      // dword reads only: QEMU answers 0 to a 16-bit read of HCIVERSION
            byte capLength = (byte)lengthAndVersion;
            Version = (int)(lengthAndVersion >> 16);
            uint structural1 = _registers.Read32(0x04), structural2 = _registers.Read32(0x08), capabilities1 = _registers.Read32(0x10);
            _operational = capLength;
            _doorbells = _registers.Read32(0x14) & ~3u;
            _runtime = _registers.Read32(0x18) & ~0x1Fu;
            _maxSlots = (int)(structural1 & 0xFF);
            Ports = (int)(structural1 >> 24);
            _contextBytes = (capabilities1 & (1u << 2)) != 0 ? 64 : 32;
            if ((capabilities1 & 1) == 0)
                throw new InvalidOperationException($"{Name}: no 64-bit addressing, and DMA memory may lie above 4 GiB");
            _portProtocols = new byte[Ports + 1];
            string handover = ReadExtendedCapabilities(capabilities1 >> 16);

            if (!Halt())
                _logger.LogWarning("{Name}: did not halt within 100 ms; resetting it anyway", Name);
            Write(_operational + UsbCommand, CommandReset);
            if (!WaitFor(() => (Read(_operational + UsbCommand) & CommandReset) == 0 && (Read(_operational + UsbStatus) & StatusNotReady) == 0, 1000))
                throw new InvalidOperationException($"{Name}: did not come out of reset");
            pci.EnableBusMaster();                  // only now: a controller a previous nucleus left running has stopped
            Write(_operational + Configure, (uint)_maxSlots);

            _contextBaseArray = DmaBuffer.Allocate((_maxSlots + 1) * 8);
            int scratchpads = (int)((structural2 >> 27) & 0x1F | ((structural2 >> 21) & 0x1F) << 5);
            if (scratchpads != 0)
            {
                int pageBytes = 4096 << System.Numerics.BitOperations.TrailingZeroCount(Read(_operational + PageSize) & 0xFFFF);
                _scratchpadArray = DmaBuffer.Allocate(scratchpads * 8);
                for (int i = 0; i < scratchpads; i++)
                {
                    DmaBuffer page = DmaBuffer.Allocate(pageBytes);
                    _scratchpads.Add(page);
                    ((ulong*)_scratchpadArray.Pointer)[i] = page.Physical;
                }
                ((ulong*)_contextBaseArray.Pointer)[0] = _scratchpadArray.Physical;
            }
            _registers.Write64(_operational + ContextBaseArray, _contextBaseArray.Physical);

            _commandMemory = DmaBuffer.Allocate(RingTrbs * Trb.Bytes);
            _commands = new TrbRing(_commandMemory.Pointer, _commandMemory.Physical, RingTrbs);
            _registers.Write64(_operational + CommandRingControl, _commands.Physical | 1);

            _eventMemory = DmaBuffer.Allocate(RingTrbs * Trb.Bytes);
            _events = new EventRing(_eventMemory.Pointer, _eventMemory.Physical, RingTrbs);
            _eventTable = DmaBuffer.Allocate(64);
            *(ulong*)_eventTable.Pointer = _eventMemory.Physical;
            *(uint*)(_eventTable.Pointer + 8) = RingTrbs;
            uint interrupter = _runtime + Interrupter0;
            Write(interrupter + EventRingTableSize, 1);
            _registers.Write64(interrupter + EventRingDequeue, _events.Physical);
            _registers.Write64(interrupter + EventRingTableBase, _eventTable.Physical);
            Write(interrupter + InterrupterModeration, ModerationInterval);
            Write(interrupter + InterrupterManagement, InterruptPending | InterruptEnable);

            _line = pci.OpenMsiX(0);
            Write(_operational + UsbCommand, CommandRun | CommandInterrupts);
            if (!WaitFor(() => (Read(_operational + UsbStatus) & StatusHalted) == 0, 100))
                throw new InvalidOperationException($"{Name}: did not start");
            if ((capabilities1 & (1u << 3)) != 0)
                PowerPorts();

            _logger.LogInformation("{Name}: xHCI {Major}.{Minor:x2}, {Ports} ports ({Protocols}), {Slots} slots, {Context} B contexts, {Scratchpads} scratchpad pages, {Interrupts}; {Handover}",
                Name, Version >> 8, Version & 0xFF, Ports, DescribeProtocols(), _maxSlots, _contextBytes, scratchpads,
                _line != null ? "MSI-X" : "polled", handover);

            _eventThread = new Thread(EventLoop) { IsBackground = true, Name = Name + " events" };
            _eventThread.Start();
            StartEnumeration();
        }

        public string Name { get; }

        /// <summary>HCIVERSION, BCD: 0x0110 for 1.1.</summary>
        public int Version { get; }

        public int Ports { get; }

        public long Events => Interlocked.Read(ref _eventCount);

        // ---- firmware handover and capabilities ----

        /// <summary>USB 2 or 3 per port, from the Supported Protocol capabilities; 0 where none says.</summary>
        private readonly byte[] _portProtocols;

        /// <summary>Walks the extended capabilities (§7): takes the controller from firmware (USB Legacy Support), and reads which ports are USB 2 and which USB 3.</summary>
        /// <returns>What the handover did, for the log.</returns>
        private string ReadExtendedCapabilities(uint firstDword)
        {
            string handover = "no legacy support";
            uint offset = firstDword * 4;
            for (int guard = 0; offset != 0 && offset + 4 <= _registers.Length && guard < 64; guard++)
            {
                uint header = _registers.Read32(offset);
                switch (header & 0xFF)
                {
                    case 1:
                        handover = TakeFromFirmware(offset);
                        break;
                    case 2:
                        byte major = (byte)(header >> 24);
                        uint ports = _registers.Read32(offset + 8);
                        int first = (int)(ports & 0xFF), count = (int)((ports >> 8) & 0xFF);
                        for (int port = first; port < first + count && port < _portProtocols.Length; port++)
                            _portProtocols[port] = major;
                        break;
                }
                uint next = (header >> 8) & 0xFF;
                offset = next == 0 ? 0 : offset + next * 4;
            }
            return handover;
        }

        /// <summary>
        /// USB Legacy Support (§7.1): sets the OS-owned semaphore and waits for firmware to drop its own, which ends its
        /// legacy keyboard emulation; then turns off the SMIs firmware asked for. A firmware that does not let go within a
        /// second loses the controller anyway, as Linux does.
        /// </summary>
        private string TakeFromFirmware(uint offset)
        {
            const uint BiosOwned = 1u << 16, OsOwned = 1u << 24;
            var clock = Stopwatch.StartNew();
            uint legacy = _registers.Read32(offset);
            string result;
            if ((legacy & BiosOwned) == 0)
                result = "firmware did not own it";
            else
            {
                _registers.Write32(offset, legacy | OsOwned);
                bool released = WaitFor(() => (_registers.Read32(offset) & BiosOwned) == 0, 1000);
                if (!released)
                    _registers.Write32(offset, (_registers.Read32(offset) & ~BiosOwned) | OsOwned);
                result = released ? $"firmware handed it over in {clock.ElapsedMilliseconds} ms" : "firmware did not let go in 1 s; taken";
            }
            uint control = _registers.Read32(offset + 4);
            control &= ~(1u << 0 | 1u << 4 | 1u << 13 | 1u << 14 | 1u << 15);   // SMI on events, host system error, OS ownership change, PCI command, BAR
            control |= 7u << 29;                                                // their status, write 1 to clear
            _registers.Write32(offset + 4, control);
            return result;
        }

        private string DescribeProtocols()
        {
            var parts = new List<string>();
            for (int port = 1; port <= Ports;)
            {
                int first = port;
                while (port <= Ports && _portProtocols[port] == _portProtocols[first])
                    port++;
                parts.Add($"{(first == port - 1 ? first.ToString() : $"{first}-{port - 1}")} USB {(_portProtocols[first] == 0 ? "?" : _portProtocols[first].ToString())}");
            }
            return string.Join(", ", parts);
        }

        private bool Halt()
        {
            Write(_operational + UsbCommand, Read(_operational + UsbCommand) & ~CommandRun);
            return WaitFor(() => (Read(_operational + UsbStatus) & StatusHalted) != 0, 100);
        }

        // ---- events ----

        /// <summary>A command or control transfer waiting for its event, by the bus address of its last TRB.</summary>
        private sealed class Completion
        {
            public readonly ManualResetEventSlim Done = new ManualResetEventSlim();
            public Trb Event;
            /// <summary>A control transfer's data stage: the TRB whose event, which comes only when it was short, says by how much.</summary>
            public ulong DataTrb;
            public int DataBytes;
            public int Transferred;
        }

        private void EventLoop()
        {
            Nucleus.SetThreadRole(Nucleus.DriverRole);
            uint interrupter = _runtime + Interrupter0;
            while (!_disposed)
            {
                Write(interrupter + InterrupterManagement, InterruptPending | InterruptEnable);
                Write(_operational + UsbStatus, StatusEventInterrupt);
                int handled = 0;
                while (_events.TryDequeue(out Trb trb))
                {
                    handled++;
                    try
                    {
                        Dispatch(trb);
                    }
                    catch (Exception e) when (e is not OutOfMemoryException)
                    {
                        _logger.LogWarning(e, "{Name}: an event failed", Name);
                    }
                }
                if (handled != 0)
                {
                    Interlocked.Add(ref _eventCount, handled);
                    _registers.Write64(interrupter + EventRingDequeue, _events.DequeuePointer | EventHandlerBusy);
                    continue;
                }
                if (_line == null)
                    Thread.Sleep(NoInterruptPollMilliseconds);
                else if (_line.Wait(EventPollMilliseconds) < 0)
                    break;
            }
        }

        private void Dispatch(Trb trb)
        {
            switch (trb.Type)
            {
                case Trb.CommandCompletionEvent:
                    Complete(trb.Parameter, trb);
                    break;
                case Trb.TransferEvent:
                    if (!Complete(trb.Parameter, trb))
                        OnTransfer(trb);
                    break;
                case Trb.PortStatusChangeEvent:
                    QueuePortChange(null, (int)(trb.Parameter >> 24));
                    break;
            }
        }

        /// <summary>Completes what waits for the TRB at <paramref name="address"/>; false if nothing does.</summary>
        private bool Complete(ulong address, Trb trb)
        {
            Completion completion;
            lock (_pendingLock)
            {
                if (!_pending.TryGetValue(address, out completion))
                    return false;
                if (completion.DataTrb == address && trb.Type == Trb.TransferEvent)
                {
                    completion.Transferred = completion.DataBytes - trb.Remaining;
                    if (trb.CompletionCode is Trb.Success or Trb.ShortPacket)
                        return true;                                    // the status stage's event completes it
                }
                _pending.Remove(address);
                if (completion.DataTrb != 0)
                    _pending.Remove(completion.DataTrb);
            }
            completion.Event = trb;
            completion.Done.Set();
            return true;
        }

        private Completion Expect(ulong address, ulong dataTrb = 0, int dataBytes = 0)
        {
            var completion = new Completion { DataTrb = dataTrb, DataBytes = dataBytes, Transferred = dataBytes };
            lock (_pendingLock)
            {
                _pending[address] = completion;
                if (dataTrb != 0)
                    _pending[dataTrb] = completion;
            }
            return completion;
        }

        private void Forget(ulong address, Completion completion)
        {
            lock (_pendingLock)
            {
                _pending.Remove(address);
                if (completion.DataTrb != 0)
                    _pending.Remove(completion.DataTrb);
            }
        }

        // ---- commands and transfers ----

        /// <summary>Runs a command (§4.6) and waits for its completion event.</summary>
        /// <returns>The completion event; a completion code of 0 if none came in time.</returns>
        private Trb Command(Trb command)
        {
            Span<ulong> address = stackalloc ulong[1];
            Completion completion;
            lock (_commandLock)
            {
                _commands.Enqueue([command], address);
                completion = Expect(address[0]);
                Write(_doorbells, 0);
            }
            if (completion.Done.Wait(CommandTimeoutMilliseconds))
                return completion.Event;
            Forget(address[0], completion);
            return default;
        }

        private void RingDoorbell(int slot, int endpointIndex) => Write(_doorbells + (uint)slot * 4, (uint)endpointIndex);

        /// <summary>
        /// A control transfer on <paramref name="device"/>'s endpoint 0 (§4.11.2.2): setup, an optional data stage through
        /// the device's buffer, status. A stall is cleared (Reset Endpoint, Set TR Dequeue Pointer) so the next one works.
        /// </summary>
        /// <returns>The completion code, and the bytes the data stage moved.</returns>
        private (byte Code, int Bytes) Control(UsbDevice device, SetupPacket setup)
        {
            int length = setup.Length;
            if (length > device.ControlBuffer.Length)
                throw new ArgumentOutOfRangeException(nameof(setup), "longer than the control buffer");
            uint transferType = length == 0 ? 0u : setup.IsIn ? 3u : 2u;
            Span<Trb> trbs = stackalloc Trb[3];
            int count = 0;
            trbs[count++] = new Trb(setup.Packed, 8, Trb.TypeBits(Trb.SetupStage) | Trb.ImmediateData | transferType << 16);
            if (length != 0)
                trbs[count++] = new Trb(device.ControlBuffer.Physical, (uint)length, Trb.TypeBits(Trb.DataStage) | Trb.InterruptOnShortPacket | (setup.IsIn ? Trb.DirectionIn : 0));
            bool statusIn = length == 0 || !setup.IsIn;
            trbs[count++] = new Trb(0, 0, Trb.TypeBits(Trb.StatusStage) | Trb.InterruptOnCompletion | (statusIn ? Trb.DirectionIn : 0));
            Span<ulong> addresses = stackalloc ulong[3];
            device.Ep0.Enqueue(trbs[..count], addresses);
            Completion completion = Expect(addresses[count - 1], length != 0 ? addresses[1] : 0, length);
            RingDoorbell(device.Slot, 1);
            if (!completion.Done.Wait(CommandTimeoutMilliseconds))
            {
                Forget(addresses[count - 1], completion);
                device.LastCompletion = 0;
                return (0, 0);
            }
            byte code = completion.Event.CompletionCode;
            device.LastCompletion = code;
            if (code is not (Trb.Success or Trb.ShortPacket))
                ClearHalt(device, 1, device.Ep0);
            return (code, length == 0 ? 0 : completion.Transferred);
        }

        /// <summary>After a stall or error: Reset Endpoint, then move its dequeue pointer past what failed (§4.6.8, §4.6.10).</summary>
        private void ClearHalt(UsbDevice device, int endpointIndex, TrbRing ring)
        {
            uint target = (uint)device.Slot << 24 | (uint)endpointIndex << 16;
            Command(new Trb(0, 0, Trb.TypeBits(14) | target));
            Command(new Trb(ring.EnqueuePointer, 0, Trb.TypeBits(16) | target));
        }

        private bool ControlOk(UsbDevice device, SetupPacket setup) => Control(device, setup).Code == Trb.Success;

        // ---- registers ----

        private uint Read(uint offset) => _registers.Read32(offset);
        private void Write(uint offset, uint value) => _registers.Write32(offset, value);

        private uint PortStatus(int port) => Read(_operational + PortRegisters + PortStride * (uint)(port - 1));

        private void WritePort(int port, uint value) => Write(_operational + PortRegisters + PortStride * (uint)(port - 1), value);

        private static bool WaitFor(Func<bool> condition, int milliseconds)
        {
            var clock = Stopwatch.StartNew();
            while (!condition())
            {
                if (clock.ElapsedMilliseconds > milliseconds)
                    return false;
                Thread.Sleep(1);
            }
            return true;
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            StopEnumeration();
            Halt();
            _line?.Dispose();
            _eventThread.Join();
            foreach (UsbDevice device in AllDevices())
                device.Dispose();
            _commandMemory.Dispose();
            _eventMemory.Dispose();
            _eventTable.Dispose();
            foreach (DmaBuffer page in _scratchpads)
                page.Dispose();
            _scratchpadArray?.Dispose();
            _contextBaseArray.Dispose();
            _pci.Dispose();
        }
    }
}
