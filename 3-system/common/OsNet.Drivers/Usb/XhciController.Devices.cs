using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.Extensions.Logging;
using OsNet.Drivers.Hardware;

namespace OsNet.Drivers.Usb
{
    public sealed unsafe partial class XhciController
    {
        // PORTSC (§5.4.8): the bits a write must keep, the change bits (write 1 to clear), and the rest.
        private const uint PortConnected = 1u << 0, PortEnabled = 1u << 1, PortReset = 1u << 4, PortPower = 1u << 9;
        private const uint PortPreserve = PortPower | 3u << 14 | 7u << 25;
        private const uint PortChanges = 0x7Fu << 17;
        private const uint PortResetChange = 1u << 21;

        private const int InterruptTransfers = 8;
        private const int ReportBytes = 64;

        private readonly Lock _queueLock = new Lock();
        private readonly Queue<(UsbDevice Hub, int Port)> _portChanges = new();
        private readonly SemaphoreSlim _portChanged = new SemaphoreSlim(0);
        private readonly Dictionary<(int Hub, int Port), UsbDevice> _attached = [];
        private readonly Dictionary<int, InterruptPipe> _pipes = [];       // by slot << 8 | endpoint index
        private readonly Lock _pipesLock = new Lock();
        private Thread _enumerator;

        /// <summary>The devices found, for the shell: what each is and where it hangs.</summary>
        public IReadOnlyList<string> Describe()
        {
            lock (_queueLock)
                return _attached.Values.OrderBy(d => d.Path, StringComparer.Ordinal).Select(d => d.Describe()).ToList();
        }

        private IEnumerable<UsbDevice> AllDevices()
        {
            lock (_queueLock)
                return _attached.Values.ToList();
        }

        private void StartEnumeration()
        {
            for (int port = 1; port <= Ports; port++)
                QueuePortChange(null, port);
            _enumerator = new Thread(EnumerationLoop) { IsBackground = true, Name = Name + " ports" };
            _enumerator.Start();
        }

        private void StopEnumeration()
        {
            _portChanged.Release();
            _enumerator?.Join();
        }

        /// <summary>A port of the root hub (<paramref name="hub"/> null) or of a hub changed; the enumeration thread looks at it.</summary>
        private void QueuePortChange(UsbDevice hub, int port)
        {
            lock (_queueLock)
                _portChanges.Enqueue((hub, port));
            _portChanged.Release();
        }

        private void EnumerationLoop()
        {
            Nucleus.SetThreadRole(Nucleus.DriverRole);
            while (true)
            {
                _portChanged.Wait();
                if (_disposed)
                    return;
                (UsbDevice Hub, int Port) change;
                lock (_queueLock)
                {
                    if (!_portChanges.TryDequeue(out change))
                        continue;
                }
                try
                {
                    if (change.Hub == null)
                        CheckRootPort(change.Port);
                    else if (!change.Hub.Detached)
                        CheckHubPort(change.Hub, change.Port);
                }
                catch (Exception e)
                {
                    _logger.LogWarning(e, "{Name}: port {Port} failed", Name, change.Hub == null ? change.Port.ToString() : change.Hub.Path + "." + change.Port);
                }
            }
        }

        private void PowerPorts()
        {
            for (int port = 1; port <= Ports; port++)
                WritePort(port, PortStatus(port) & PortPreserve | PortPower);
            Thread.Sleep(20);
        }

        // ---- root ports ----

        private void CheckRootPort(int port)
        {
            uint status = PortStatus(port);
            WritePort(port, status & PortPreserve | status & PortChanges);
            UsbDevice attached = Attached(null, port);
            bool connected = (status & PortConnected) != 0;
            if (!connected)
            {
                if (attached != null)
                    Detach(attached);
                return;
            }
            if (attached != null)
                return;
            if (_portProtocols[port] != 3)
            {
                WritePort(port, status & PortPreserve | PortReset);
                if (!WaitFor(() => (PortStatus(port) & PortResetChange) != 0, 500))
                {
                    _logger.Log(FailureLevel(null, port), "{Name}: port {Port} did not finish its reset", Name, port);
                    return;
                }
                status = PortStatus(port);
                WritePort(port, status & PortPreserve | status & PortChanges);
            }
            else if (!WaitFor(() => (PortStatus(port) & PortEnabled) != 0, 1000))
            {
                _logger.Log(FailureLevel(null, port), "{Name}: USB 3 port {Port} is connected but its link did not come up", Name, port);
                return;
            }
            status = PortStatus(port);
            if ((status & PortEnabled) == 0)
            {
                _logger.Log(FailureLevel(null, port), "{Name}: port {Port} is not enabled after its reset (PORTSC {Status:x8})", Name, port, status);
                return;
            }
            Thread.Sleep(10);                                                   // reset recovery (USB 2.0 §7.1.7.5)
            var slot = new SlotInfo(0, (UsbSpeed)((status >> 10) & 0xF), port, 1);
            Attach(null, port, slot, port.ToString());
        }

        /// <summary>
        /// The level of a failure to bring up the device on a port: a warning, or information once the port has lost its
        /// device, since a plug pulled while its contacts bounce fails enumeration of a device already leaving (seen on the
        /// device: Address Device ended in a USB Transaction Error just before the port reported the disconnect).
        /// </summary>
        private LogLevel FailureLevel(UsbDevice hub, int port)
        {
            bool connected = hub == null
                ? (PortStatus(port) & PortConnected) != 0
                : !hub.Detached && ReadHubPort(hub, port, out HubPortStatus status) && status.Connected;
            return connected ? LogLevel.Warning : LogLevel.Information;
        }

        private UsbDevice Attached(UsbDevice hub, int port)
        {
            lock (_queueLock)
                return _attached.GetValueOrDefault((hub?.Slot ?? 0, port));
        }

        // ---- devices ----

        /// <summary>
        /// Gives the device on a port a slot and an address, reads its descriptors, selects its first configuration and
        /// starts what os.net drives on it: a hub's ports, a boot keyboard's or mouse's reports.
        /// </summary>
        private void Attach(UsbDevice hub, int port, SlotInfo slot, string path)
        {
            Trb enabled = Command(new Trb(0, 0, Trb.TypeBits(Trb.EnableSlot)));
            if (enabled.CompletionCode != Trb.Success)
            {
                _logger.Log(FailureLevel(hub, port), "{Name}: no slot for the device on port {Path} (completion {Code})", Name, path, enabled.CompletionCode);
                return;
            }
            var device = new UsbDevice(enabled.SlotId, slot, path, hub, port, _contextBytes);
            ((ulong*)_contextBaseArray.Pointer)[device.Slot] = device.Output.Physical;
            lock (_queueLock)
                _attached[(hub?.Slot ?? 0, port)] = device;

            int packet = slot.Speed switch { UsbSpeed.Low => 8, UsbSpeed.Full => 64, UsbSpeed.High => 64, _ => 512 };
            InputContext input = device.Input();
            input.Clear();
            input.SetAdd(0b11);
            input.SetSlot(slot);
            input.SetEndpoint(1, new EndpointInfo(EndpointInfo.Control, packet, 0, device.Ep0.Physical) { AverageTrbLength = 8 });
            Trb addressed = Command(new Trb(device.InputMemory.Physical, 0, Trb.TypeBits(Trb.AddressDevice) | (uint)device.Slot << 24));
            if (addressed.CompletionCode != Trb.Success)
            {
                _logger.Log(FailureLevel(hub, port), "{Name}: port {Path}: Address Device failed (completion {Code})", Name, path, addressed.CompletionCode);
                return;
            }

            if (!Descriptor(device, SetupPacket.DescriptorDevice, 8, out ReadOnlySpan<byte> head) || !DeviceDescriptor.TryParse(head, out DeviceDescriptor first))
            {
                _logger.Log(FailureLevel(hub, port), "{Name}: port {Path}: no device descriptor (completion {Code})", Name, path, device.LastCompletion);
                return;
            }
            int actualPacket = first.ControlPacketBytes(slot.Speed);
            if (actualPacket != packet && actualPacket >= 8)
            {
                input.Clear();
                input.SetAdd(0b10);
                input.SetEndpoint(1, new EndpointInfo(EndpointInfo.Control, actualPacket, 0, device.Ep0.Physical) { AverageTrbLength = 8 });
                Command(new Trb(device.InputMemory.Physical, 0, Trb.TypeBits(Trb.EvaluateContext) | (uint)device.Slot << 24));
            }
            if (!Descriptor(device, SetupPacket.DescriptorDevice, 18, out ReadOnlySpan<byte> full) || !DeviceDescriptor.TryParse(full, out DeviceDescriptor descriptor))
            {
                _logger.Log(FailureLevel(hub, port), "{Name}: port {Path}: no device descriptor", Name, path);
                return;
            }
            device.Descriptor = descriptor;
            if (!Descriptor(device, SetupPacket.DescriptorConfiguration, 9, out ReadOnlySpan<byte> configHead)
                || !Descriptor(device, SetupPacket.DescriptorConfiguration, (ushort)Math.Min(ConfigurationDescriptor.TotalLength(configHead), device.ControlBuffer.Length), out ReadOnlySpan<byte> config)
                || !ConfigurationDescriptor.TryParse(config, out ConfigurationDescriptor configuration))
            {
                _logger.Log(FailureLevel(hub, port), "{Name}: port {Path}: {Vendor:x4}:{Product:x4} has no readable configuration", Name, path, descriptor.VendorId, descriptor.ProductId);
                return;
            }
            device.Configuration = configuration;
            if (!ControlOk(device, new SetupPacket(0, SetupPacket.SetConfiguration, configuration.Value, 0, 0)))
            {
                _logger.Log(FailureLevel(hub, port), "{Name}: port {Path}: SET_CONFIGURATION failed", Name, path);
                return;
            }

            if (descriptor.Class == DeviceDescriptor.ClassHub)
                StartHub(device);
            else
                StartHid(device);
            _logger.LogInformation("{Name}: {Device}", Name, device.Describe());
        }

        /// <summary>GET_DESCRIPTOR into the device's buffer; the bytes it returned.</summary>
        private bool Descriptor(UsbDevice device, byte type, ushort length, out ReadOnlySpan<byte> bytes, byte requestType = SetupPacket.DeviceToHost)
        {
            bytes = default;
            if (length == 0)
                return false;
            (byte code, int moved) = Control(device, SetupPacket.Descriptor(type, length, requestType));
            if (code is not (Trb.Success or Trb.ShortPacket))
                return false;
            bytes = device.ControlBuffer.Span[..moved];
            return true;
        }

        private void Detach(UsbDevice device)
        {
            device.Detached = true;
            foreach (UsbDevice child in AllDevices().Where(d => d.Parent == device))
                Detach(child);
            lock (_pipesLock)
            {
                foreach (int key in _pipes.Keys.Where(k => k >> 8 == device.Slot).ToList())
                    _pipes.Remove(key);
            }
            lock (_queueLock)
                _attached.Remove((device.Parent?.Slot ?? 0, device.ParentPort));
            Command(new Trb(0, 0, Trb.TypeBits(Trb.DisableSlot) | (uint)device.Slot << 24));
            ((ulong*)_contextBaseArray.Pointer)[device.Slot] = 0;
            _logger.LogInformation("{Name}: {Path} gone", Name, device.Path);
            device.Dispose();
        }

        /// <summary>
        /// Configure Endpoint (§4.6.6) for the interrupt IN endpoints of <paramref name="pipes"/>, the slot context
        /// rewritten with them (and as a hub, if it is one); then their transfers start.
        /// </summary>
        private bool ConfigurePipes(UsbDevice device, List<InterruptPipe> pipes)
        {
            if (pipes.Count == 0 && !device.Info.IsHub)
                return true;
            InputContext input = device.Input();
            input.Clear();
            uint add = 1;
            int entries = 1;
            foreach (InterruptPipe pipe in pipes)
            {
                add |= 1u << pipe.Index;
                entries = Math.Max(entries, pipe.Index);
                input.SetEndpoint(pipe.Index, new EndpointInfo(EndpointInfo.InterruptIn, pipe.PacketBytes, InputContext.InterruptInterval(device.Info.Speed, pipe.Endpoint.Interval), pipe.Ring.Physical)
                {
                    AverageTrbLength = pipe.PacketBytes,
                    MaxPayloadPerInterval = pipe.PacketBytes,
                });
            }
            device.Info = device.Info with { ContextEntries = entries };
            input.SetAdd(add);
            input.SetSlot(device.Info);
            Trb configured = Command(new Trb(device.InputMemory.Physical, 0, Trb.TypeBits(Trb.ConfigureEndpoint) | (uint)device.Slot << 24));
            if (configured.CompletionCode != Trb.Success)
            {
                _logger.LogWarning("{Name}: {Path}: Configure Endpoint failed (completion {Code})", Name, device.Path, configured.CompletionCode);
                return false;
            }
            lock (_pipesLock)
            {
                foreach (InterruptPipe pipe in pipes)
                    _pipes[device.Slot << 8 | pipe.Index] = pipe;
            }
            foreach (InterruptPipe pipe in pipes)
                pipe.Start();
            return true;
        }

        private InterruptPipe Pipe(UsbDevice device, EndpointDescriptor endpoint, Action<ReadOnlySpan<byte>> report)
        {
            var pipe = new InterruptPipe(this, device, endpoint, report);
            device.Pipes.Add(pipe);
            return pipe;
        }

        private void OnTransfer(Trb trb)
        {
            InterruptPipe pipe;
            lock (_pipesLock)
                pipe = _pipes.GetValueOrDefault(trb.SlotId << 8 | trb.EndpointIndex);
            pipe?.OnEvent(trb);
        }

        // ---- HID ----

        /// <summary>
        /// Boot keyboards and mice: SET_PROTOCOL to boot and SET_IDLE 0 on their interface (either may stall on a device
        /// that only has the boot protocol), then their interrupt IN endpoint's reports into the input sink.
        /// </summary>
        private void StartHid(UsbDevice device)
        {
            var pipes = new List<InterruptPipe>();
            foreach (InterfaceDescriptor function in device.Configuration.Interfaces.Where(i => i.AlternateSetting == 0 && (i.IsBootKeyboard || i.IsBootMouse)))
            {
                EndpointDescriptor? endpoint = function.Endpoints.Where(e => e.IsIn && e.IsInterrupt).Cast<EndpointDescriptor?>().FirstOrDefault();
                if (endpoint == null)
                    continue;
                ControlOk(device, new SetupPacket(SetupPacket.Class | SetupPacket.ToInterface, SetupPacket.HidSetProtocol, 0, function.Number, 0));
                ControlOk(device, new SetupPacket(SetupPacket.Class | SetupPacket.ToInterface, SetupPacket.HidSetIdle, 0, function.Number, 0));
                if (function.IsBootKeyboard)
                {
                    var keyboard = new BootKeyboard(_sink);
                    pipes.Add(Pipe(device, endpoint.Value, keyboard.Report));
                    device.Functions.Add("keyboard");
                }
                else
                {
                    var mouse = new BootMouse(_sink);
                    pipes.Add(Pipe(device, endpoint.Value, mouse.Report));
                    device.Functions.Add("mouse");
                }
            }
            if (pipes.Count != 0)
                ConfigurePipes(device, pipes);
        }

        // ---- hubs ----

        /// <summary>
        /// A USB 2.0 hub (USB 2.0 §11): its slot marked a hub with its port count and TT think time, its status change
        /// endpoint started, its ports powered and looked at. A SuperSpeed hub is configured but its ports are not served yet.
        /// </summary>
        private void StartHub(UsbDevice hub)
        {
            bool superSpeed = hub.Info.Speed >= UsbSpeed.Super;
            byte type = superSpeed ? SetupPacket.DescriptorSuperSpeedHub : SetupPacket.DescriptorHub;
            if (!Descriptor(hub, type, 12, out ReadOnlySpan<byte> bytes, SetupPacket.DeviceToHost | SetupPacket.Class) || !HubDescriptor.TryParse(bytes, out HubDescriptor descriptor))
            {
                _logger.LogWarning("{Name}: hub {Path}: no hub descriptor", Name, hub.Path);
                return;
            }
            hub.Hub = descriptor;
            hub.Info = hub.Info with { IsHub = true, HubPorts = descriptor.Ports, ThinkTime = hub.Info.Speed == UsbSpeed.High ? descriptor.ThinkTime : 0 };
            hub.Functions.Add($"hub, {descriptor.Ports} ports");
            var pipes = new List<InterruptPipe>();
            InterfaceDescriptor function = hub.Configuration.Interfaces.FirstOrDefault(i => i.Class == InterfaceDescriptor.ClassHub);
            EndpointDescriptor? status = function?.Endpoints.Where(e => e.IsIn && e.IsInterrupt).Cast<EndpointDescriptor?>().FirstOrDefault();
            if (status != null && !superSpeed)
                pipes.Add(Pipe(hub, status.Value, report => OnHubStatus(hub, report)));
            if (!ConfigurePipes(hub, pipes))
                return;
            if (superSpeed)
            {
                hub.Functions.Add("SuperSpeed ports not served");
                return;
            }
            for (int port = 1; port <= descriptor.Ports; port++)
                ControlOk(hub, HubPortRequest(SetupPacket.SetFeature, HubPortStatus.FeaturePower, port));
            Thread.Sleep(Math.Max(descriptor.PowerGoodMilliseconds, 20));
            for (int port = 1; port <= descriptor.Ports; port++)
                QueuePortChange(hub, port);
        }

        private static SetupPacket HubPortRequest(byte request, ushort feature, int port)
            => new(SetupPacket.Class | SetupPacket.ToOther, request, feature, (ushort)port, 0);

        /// <summary>The status change endpoint's bitmap: bit 0 the hub, bit n port n.</summary>
        private void OnHubStatus(UsbDevice hub, ReadOnlySpan<byte> report)
        {
            for (int port = 1; port <= hub.Hub.Ports && port / 8 < report.Length; port++)
            {
                if ((report[port / 8] & (1 << (port % 8))) != 0)
                    QueuePortChange(hub, port);
            }
        }

        private bool ReadHubPort(UsbDevice hub, int port, out HubPortStatus status)
        {
            status = default;
            (byte code, int moved) = Control(hub, new SetupPacket(SetupPacket.DeviceToHost | SetupPacket.Class | SetupPacket.ToOther, SetupPacket.GetStatus, 0, (ushort)port, 4));
            if (code != Trb.Success || moved < 4)
                return false;
            status = HubPortStatus.Parse(hub.ControlBuffer.Span);
            return true;
        }

        private void CheckHubPort(UsbDevice hub, int port)
        {
            if (!ReadHubPort(hub, port, out HubPortStatus status))
                return;
            for (int change = 0; change < 5; change++)
            {
                if ((status.Change & (1 << change)) != 0)
                    ControlOk(hub, HubPortRequest(SetupPacket.ClearFeature, (ushort)(HubPortStatus.ChangeConnection + change), port));
            }
            UsbDevice attached = Attached(hub, port);
            if (!status.Connected)
            {
                if (attached != null)
                    Detach(attached);
                return;
            }
            if (attached != null)
                return;
            Thread.Sleep(100);                                                  // connect debounce (USB 2.0 §7.1.7.3)
            ControlOk(hub, HubPortRequest(SetupPacket.SetFeature, HubPortStatus.FeatureReset, port));
            HubPortStatus reset = default;
            if (!WaitFor(() => ReadHubPort(hub, port, out reset) && (reset.Change & 1 << 4) != 0, 500))
            {
                _logger.Log(FailureLevel(hub, port), "{Name}: hub {Path} port {Port} did not finish its reset", Name, hub.Path, port);
                return;
            }
            ControlOk(hub, HubPortRequest(SetupPacket.ClearFeature, HubPortStatus.ChangeReset, port));
            if (!reset.Enabled)
            {
                _logger.Log(FailureLevel(hub, port), "{Name}: hub {Path} port {Port} is not enabled after its reset", Name, hub.Path, port);
                return;
            }
            Thread.Sleep(10);
            UsbSpeed speed = reset.Speed;
            int depth = hub.Depth;
            var slot = new SlotInfo(hub.Info.RouteString | (uint)Math.Min(port, 15) << (4 * depth), speed, hub.Info.RootPort, 1);
            if (speed is UsbSpeed.Low or UsbSpeed.Full)
            {
                slot = hub.Info.Speed == UsbSpeed.High
                    ? slot with { TtHubSlot = hub.Slot, TtPort = port }
                    : slot with { TtHubSlot = hub.Info.TtHubSlot, TtPort = hub.Info.TtPort };
            }
            Attach(hub, port, slot, hub.Path + "." + port);
        }

        // ---- per device ----

        /// <summary>A device with a slot: its contexts, endpoint 0's ring and buffer, and what os.net made of it.</summary>
        private sealed class UsbDevice : IDisposable
        {
            public UsbDevice(int slot, SlotInfo info, string path, UsbDevice parent, int parentPort, int contextBytes)
            {
                Slot = slot;
                Info = info;
                Path = path;
                Parent = parent;
                ParentPort = parentPort;
                Depth = parent == null ? 0 : parent.Depth + 1;
                ContextBytes = contextBytes;
                Output = DmaBuffer.Allocate(32 * contextBytes);
                InputMemory = DmaBuffer.Allocate(InputContext.Bytes(contextBytes));
                Ep0Memory = DmaBuffer.Allocate(RingTrbs * Trb.Bytes);
                Ep0 = new TrbRing(Ep0Memory.Pointer, Ep0Memory.Physical, RingTrbs);
                ControlBuffer = DmaBuffer.Allocate(4096);
            }

            public int Slot { get; }
            public SlotInfo Info { get; set; }
            public string Path { get; }
            public UsbDevice Parent { get; }
            public int ParentPort { get; }

            /// <summary>Hubs above this device: 0 on a root port. As a hub, the route string's nibble its children's ports go in.</summary>
            public int Depth { get; }
            public int ContextBytes { get; }
            public DmaBuffer Output { get; }
            public DmaBuffer InputMemory { get; }
            public DmaBuffer Ep0Memory { get; }
            public TrbRing Ep0 { get; }
            public DmaBuffer ControlBuffer { get; }
            public DeviceDescriptor Descriptor { get; set; }
            public ConfigurationDescriptor Configuration { get; set; }
            public HubDescriptor Hub { get; set; }
            public List<string> Functions { get; } = [];
            public List<InterruptPipe> Pipes { get; } = [];
            public volatile bool Detached;

            /// <summary>The last control transfer's completion code, for the log; 0 when it timed out.</summary>
            public byte LastCompletion { get; set; }

            public InputContext Input() => new InputContext(InputMemory.Span, ContextBytes);

            public string Describe()
                => $"port {Path}: {Descriptor.VendorId:x4}:{Descriptor.ProductId:x4}, {Info.Speed} speed, slot {Slot}"
                   + (Functions.Count != 0 ? ", " + string.Join(", ", Functions) : "")
                   + (Pipes.Count != 0 ? $", {Pipes.Sum(p => p.Reports)} reports" : "");

            public void Dispose()
            {
                foreach (InterruptPipe pipe in Pipes)
                    pipe.Dispose();
                Output.Dispose();
                InputMemory.Dispose();
                Ep0Memory.Dispose();
                ControlBuffer.Dispose();
            }
        }

        /// <summary>
        /// An interrupt IN endpoint kept busy: <see cref="InterruptTransfers"/> Normal TRBs outstanding, each into its own
        /// slice of a buffer; each completion hands its bytes on and queues that slice again. Only the event thread touches
        /// it after <see cref="Start"/>.
        /// </summary>
        private sealed class InterruptPipe : IDisposable
        {
            private readonly XhciController _controller;
            private readonly UsbDevice _device;
            private readonly Action<ReadOnlySpan<byte>> _report;
            private readonly DmaBuffer _ringMemory;
            private readonly DmaBuffer _buffer;
            private readonly int[] _sliceAt = new int[RingTrbs];
            private bool _stopped;
            private long _reports;

            public InterruptPipe(XhciController controller, UsbDevice device, EndpointDescriptor endpoint, Action<ReadOnlySpan<byte>> report)
            {
                _controller = controller;
                _device = device;
                _report = report;
                Endpoint = endpoint;
                Index = endpoint.ContextIndex;
                PacketBytes = Math.Clamp(endpoint.PacketBytes, 1, ReportBytes);
                _ringMemory = DmaBuffer.Allocate(RingTrbs * Trb.Bytes);
                Ring = new TrbRing(_ringMemory.Pointer, _ringMemory.Physical, RingTrbs);
                _buffer = DmaBuffer.Allocate(InterruptTransfers * ReportBytes);
            }

            public EndpointDescriptor Endpoint { get; }
            public int Index { get; }
            public int PacketBytes { get; }
            public TrbRing Ring { get; }
            public long Reports => Interlocked.Read(ref _reports);

            public void Start()
            {
                for (int i = 0; i < InterruptTransfers; i++)
                    Queue(i);
                _controller.RingDoorbell(_device.Slot, Index);
            }

            private void Queue(int slice)
            {
                Span<ulong> address = stackalloc ulong[1];
                Ring.Enqueue([new Trb(_buffer.Physical + (ulong)(slice * ReportBytes), (uint)PacketBytes,
                    Trb.TypeBits(Trb.Normal) | Trb.InterruptOnCompletion | Trb.InterruptOnShortPacket)], address);
                _sliceAt[(address[0] - Ring.Physical) / Trb.Bytes] = slice;
            }

            public void OnEvent(Trb trb)
            {
                if (_stopped || _device.Detached)
                    return;
                ulong position = (trb.Parameter - Ring.Physical) / Trb.Bytes;
                if (position >= RingTrbs)
                    return;
                int slice = _sliceAt[position];
                byte code = trb.CompletionCode;
                if (code is not (Trb.Success or Trb.ShortPacket))
                {
                    _stopped = true;                                    // halted, or the device is going: the port change says which
                    return;
                }
                int bytes = Math.Clamp(PacketBytes - trb.Remaining, 0, PacketBytes);
                ReadOnlySpan<byte> report = _buffer.Span.Slice(slice * ReportBytes, bytes);
                Interlocked.Increment(ref _reports);
                try
                {
                    _report(report);
                }
                finally
                {
                    Queue(slice);
                    _controller.RingDoorbell(_device.Slot, Index);
                }
            }

            public void Dispose()
            {
                _stopped = true;
                _ringMemory.Dispose();
                _buffer.Dispose();
            }
        }
    }
}
