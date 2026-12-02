using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Microsoft.Extensions.Logging;
using OsNet.Devices;
using OsNet.Drivers.Hardware;

namespace OsNet.Drivers.Realtek
{
    /// <summary>
    /// A Realtek RTL8125 2.5 GbE controller (Hardware-Plan.md H3), ported from OpenBSD's rge(4) (README.md here): the
    /// variant read from the chip, its registers mapped from BAR 2, rings of 256 descriptors and 2 KiB buffers in DMA
    /// memory, and one MSI-X vector (polled without one), served by a thread of its own that also polls the link each
    /// second. RTL8126 and RTL8127, which rge also drives, are refused, as is any MAC version rge does not know.
    /// </summary>
    /// <remarks>Never run on the device (Tech-Debt S90); its logic is tested against a model of the chip (<see cref="Rtl8125Port"/>).</remarks>
    public sealed unsafe class Rtl8125 : INetworkInterface, INetworkLink, INetworkCounters, INetworkReset, IDisposable
    {
        public const ushort VendorId = 0x10ec;

        /// <summary>The RTL8125 and Killer E3000, the PCI IDs rge(4) matches for this family.</summary>
        public static bool Matches(ushort vendorId, ushort deviceId) => vendorId == VendorId && deviceId is 0x8125 or 0x3000;

        private const int Descriptors = 256;
        private const int BufferBytes = 2048;
        private const uint RegisterBytes = 64 * 1024;
        private const int PollMilliseconds = 1;

        private readonly PciFunction _pci;
        private readonly ILogger _logger;
        private readonly DmaBuffer _receiveDescriptors, _transmitDescriptors, _receiveBuffers, _transmitBuffers, _tally;
        private readonly InterruptLine _line;
        private readonly Rtl8125Port _port;
        private readonly Thread _service;
        private volatile IFrameReceiver _receiver;
        private volatile bool _disposed;

        /// <summary>Takes over <paramref name="pci"/> (disposed with the driver, or on failure) and starts the chip.</summary>
        /// <exception cref="NotSupportedException">Not a variant this driver knows; logged, nothing else touched.</exception>
        /// <exception cref="InvalidOperationException">No usable register BAR, or the chip did not come up.</exception>
        public Rtl8125(PciFunction pci, ILogger logger)
        {
            _pci = pci;
            _logger = logger;
            Name = "rtl8125 " + pci.Address;
            try
            {
                SetPowerStateD0(pci);
                pci.EnableMemory();
                DisableAspm(pci);
                MmioRegion registers = MapRegisters(pci) ?? throw new InvalidOperationException($"{Name}: no memory BAR with its registers");
                var chip = new Rtl8125Chip(registers, Delay);
                byte revision = pci.Read8(0x08);
                if (!chip.Variant.IsSupported())
                {
                    string what = $"{Name}: MAC version 0x{Rtl8125Variants.MacVersion(chip.TxConfigAtStart):x3} ({chip.Variant.DisplayName()}, "
                        + $"TxConfig 0x{chip.TxConfigAtStart:x8}, PCI revision {revision:x2}) is not one this driver knows; not driven";
                    _logger.LogWarning("{What}", what);
                    throw new NotSupportedException(what);
                }
                // Reset before mastering DMA: a chip a previous nucleus left receiving (a reload) would write to its old ring.
                chip.Stop();
                pci.EnableBusMaster();
                byte[] mac = chip.ReadMacAddress();
                _receiveDescriptors = DmaBuffer.Allocate(Descriptors * Rtl8125ReceiveRing.DescriptorBytes);
                _transmitDescriptors = DmaBuffer.Allocate(Descriptors * Rtl8125TransmitRing.DescriptorBytes);
                _receiveBuffers = DmaBuffer.Allocate(Descriptors * BufferBytes);
                _transmitBuffers = DmaBuffer.Allocate(Descriptors * BufferBytes);
                _tally = DmaBuffer.Allocate(Rtl8125Tally.Bytes);
                var receive = new Rtl8125ReceiveRing(_receiveDescriptors.Pointer, _receiveDescriptors.Physical, _receiveBuffers.Pointer, _receiveBuffers.Physical, Descriptors, BufferBytes);
                var transmit = new Rtl8125TransmitRing(_transmitDescriptors.Pointer, _transmitDescriptors.Physical, _transmitBuffers.Pointer, _transmitBuffers.Physical, Descriptors, BufferBytes);
                _port = new Rtl8125Port(chip, receive, transmit, new Configuration(pci), Name, logger);
                _line = pci.OpenMsiX(0);
                string failure = _port.Start(mac);
                if (failure != null)
                    throw new InvalidOperationException($"{Name}: {chip.Variant.DisplayName()} did not come up: {failure}");
                ushort patched = chip.Variant.PatchedPhyCodeVersion();
                _logger.LogInformation("{Name}: {Variant} (MAC version 0x{Version:x3}, PCI revision {Revision:x2}), {Interrupts}; PHY code version 0x{Phy:x4}, {PhyNote}; no MAC or PHY microcode loaded (Hardware-Plan H3); negotiating up to 2.5 Gb/s",
                    Name, chip.Variant.DisplayName(), Rtl8125Variants.MacVersion(chip.TxConfigAtStart), revision, _line != null ? "MSI-X" : "polled",
                    chip.PhyCodeVersion, chip.PhyCodeVersion == patched ? "rge's patch level" : $"rge(4) patches it to 0x{patched:x4}");
                if (chip.PatchModeTimeouts != 0)
                    _logger.LogWarning("{Name}: the PHY did not enter or leave patch mode {Count} times", Name, chip.PatchModeTimeouts);
            }
            catch
            {
                Release();
                throw;
            }
            _service = new Thread(ServiceLoop) { IsBackground = true, Name = Name };
            _service.Start();
        }

        public string Name { get; }
        public ReadOnlySpan<byte> MacAddress => _port.MacAddress;
        public int Mtu => 1500;
        public bool LinkUp => _port.LinkUp;
        public LinkStatus Link => _port.Link;
        public Rtl8125Port Port => _port;

        public void Start(IFrameReceiver receiver) => _receiver = receiver;

        /// <summary>The chip restarts within the service thread's next round, a second at most (<see cref="Rtl8125Port.RequestReset"/>).</summary>
        public void RequestReset() => _port.RequestReset();

        public bool Send(ReadOnlySpan<byte> frame)
        {
            if (frame.Length > BufferBytes)
                throw new ArgumentException("rtl8125: frame too large");
            return !_disposed && _port.Send(frame);
        }

        public IReadOnlyList<KeyValuePair<string, long>> ReadCounters()
        {
            Rtl8125ReceiveRing receive = _port.Receive;
            var counters = new List<KeyValuePair<string, long>>
            {
                new("rx frames", receive.Frames), new("rx errors", receive.Errors), new("rx too long", receive.TooLong), new("rx runts", receive.Runts),
                new("rx no descriptor", _port.RxUnavailable), new("rx fifo overflow", _port.RxFifoOverflows), new("rx error interrupts", _port.RxErrorInterrupts),
                new("rx most per round", _port.MostDrained), new("tx frames", _port.FramesSent), new("tx ring full", _port.DroppedRingFull),
                new("tx no link", _port.DroppedNoLink), new("tx errors", _port.Transmit.Errors), new("interrupts", _port.Interrupts), new("restarts", _port.Restarts),
            };
            if (!_disposed && _port.ReadTally(_tally.Pointer, _tally.Physical) is Rtl8125Tally tally)
            {
                counters.AddRange([
                    new("chip rx ok", (long)tally.RxOk), new("chip rx errors", tally.RxErrors), new("chip rx missed", tally.RxMissed),
                    new("chip rx alignment errors", tally.FrameAlignmentErrors), new("chip rx unicast", (long)tally.RxUnicast),
                    new("chip rx broadcast", (long)tally.RxBroadcast), new("chip rx multicast", tally.RxMulticast),
                    new("chip tx ok", (long)tally.TxOk), new("chip tx errors", (long)tally.TxErrors), new("chip tx aborted", tally.TxAborted),
                    new("chip tx underrun", tally.TxUnderrun)]);
            }
            return counters;
        }

        private void ServiceLoop()
        {
            Nucleus.SetThreadRole(Nucleus.DriverRole);
            while (!_disposed)
            {
                _port.Service(_receiver, Environment.TickCount64);
                if (_line == null)
                    Thread.Sleep(PollMilliseconds);
                else if (_line.Wait(Rtl8125Port.LinkPollMilliseconds) < 0)
                    break;
            }
        }

        /// <summary>The first memory BAR of 2, then 1, as rge maps them; BAR 0 is I/O.</summary>
        private static MmioRegion MapRegisters(PciFunction pci)
        {
            foreach (int index in (ReadOnlySpan<int>)[2, 1])
            {
                if (pci.Bar(index) is PciBar bar && bar.Size >= 0x5000)
                    return pci.MapBar(index, 0, (uint)Math.Min(bar.Size, RegisterBytes));
            }
            return null;
        }

        /// <summary>D0 through the power management capability, as <c>pci_set_powerstate</c> before rge's attach.</summary>
        private static void SetPowerStateD0(PciFunction pci)
        {
            int power = pci.NextCapability(0x01);
            if (power == 0)
                return;
            ushort control = pci.Read16(power + 4);
            if ((control & 0x3) != 0)
            {
                pci.Write16(power + 4, (ushort)(control & ~0x3));
                Thread.Sleep(10);                               // D3hot to D0: 10 ms (PCI PM 1.2 §5.6.1)
            }
        }

        /// <summary>ASPM L0s and L1 and clock power management off in the PCIe link control (rge's attach).</summary>
        private static void DisableAspm(PciFunction pci)
        {
            int express = pci.NextCapability(0x10);
            if (express != 0)
                pci.Write16(express + 0x10, (ushort)(pci.Read16(express + 0x10) & ~0x0103));
        }

        /// <summary>rge's <c>DELAY</c>: a spin below a millisecond, a sleep from one.</summary>
        private static void Delay(int microseconds)
        {
            if (microseconds >= 1000)
            {
                Thread.Sleep((microseconds + 999) / 1000);
                return;
            }
            long end = Stopwatch.GetTimestamp() + microseconds * Stopwatch.Frequency / 1_000_000;
            while (Stopwatch.GetTimestamp() < end)
                Thread.SpinWait(4);
        }

        private sealed class Configuration(PciFunction pci) : IPciConfiguration
        {
            public uint Read32(int offset) => pci.Read32(offset);
            public void Write32(int offset, uint value) => pci.Write32(offset, value);
        }

        /// <summary>Stops the chip, ends the service thread, frees the DMA memory and the function.</summary>
        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _receiver = null;
            _port.Stop();
            _line?.Dispose();                                   // the service thread's wait ends with -1
            _service.Join();
            Release();
        }

        private void Release()
        {
            _line?.Dispose();
            _receiveDescriptors?.Dispose();
            _transmitDescriptors?.Dispose();
            _receiveBuffers?.Dispose();
            _transmitBuffers?.Dispose();
            _tally?.Dispose();
            _pci.Dispose();
        }
    }
}
