using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using OsNet.Drivers.Amd;
using OsNet.Drivers.Amd.Gfx;
using OsNet.Drivers.Amd.Memory;
using OsNet.Drivers.Amd.Packets;
using OsNet.Drivers.Amd.Shaders;
using OsNet.Vulkan.Backend;

namespace OsNet.Vulkan.Amd
{
    /// <summary>What the AMD backend may be told; the defaults are the device's.</summary>
    public sealed class AmdBackendOptions
    {
        /// <summary>
        /// How long a fence may stay unsignalled before its queue counts as hung and is reset (amdgpu's job timeout,
        /// <c>amdgpu.lockup_timeout</c>, whose bare-metal default is 10 s).
        /// </summary>
        public TimeSpan HangTimeout { get; init; } = TimeSpan.FromSeconds(10);

        /// <summary>How long an app's teardown waits for its work in flight before it resets the queue under it (GPU-Plan.md §4.4).</summary>
        public TimeSpan DrainTimeout { get; init; } = TimeSpan.FromSeconds(1);

        /// <summary>How fence waits learn of completion: the EOP interrupt on the device, polling in the model's tests.</summary>
        public FenceWaitMode WaitMode { get; init; } = FenceWaitMode.Interrupt;

        /// <summary>The PCI device id the physical device reports (the 780M's <c>1002:1900</c>).</summary>
        public uint DeviceId { get; init; } = 0x1900;

        /// <summary>The physical device's name.</summary>
        public string DeviceName { get; init; } = "AMD Radeon 780M (os.net AMD backend)";

        /// <summary>Where the backend's own lines go (teardowns, resets); nowhere by default.</summary>
        public Action<string> Log { get; init; }
    }

    /// <summary>
    /// The AMD backend (GPU-Device-Plan.md R9, R10; GPU-Plan.md §4.0): the backend interface over the AMD driver's compute
    /// queue and graphics ring, its two heaps and the image's pipeline bundle (route B, OS-Plan.md D71).
    /// </summary>
    /// <remarks>
    /// <para><b>Two hardware queues, shared.</b> Queue family 0's VkQueues submit to the driver's one compute queue (MEC 1
    /// pipe 0 queue 0, VMID 0, §4.4), family 1's (graphics, compute and transfer) to its graphics ring (ME pipe 0). A
    /// submission is a job as <c>amdgpu_ib_schedule()</c> writes one: the kernel's cache sync
    /// (<c>gfx_v11_0_emit_mem_sync()</c>), on the graphics ring its context control and frame markers, an indirect buffer
    /// with the bundle's queue state, one indirect buffer per command-buffer segment, and the end-of-pipe fence. Work runs in
    /// submission order on each queue; a semaphore between the two queues waits for the other's fence on the CPU
    /// (<see cref="AmdQueue.Submit"/>).</para>
    /// <para><b>A hang</b> (a fence past <see cref="AmdBackendOptions.HangTimeout"/>) resets the queue
    /// (<see cref="AmdQueues.Recover"/>): the session whose submission was running loses its device and the others' work
    /// runs again, as amdgpu's queue reset re-emits the innocent jobs; else the graphics core
    /// (<see cref="AmdGpu.ResetEngines"/>), after which every session with work in flight reports device loss, as RADV
    /// does after amdgpu's reset, and idle ones go on. A GC fault, a shader error or a CP fault the driver charges to a
    /// session's running submission loses that session's device (<see cref="OnIncident"/>).</para>
    /// <para><b>Memory never reaches the GPU after it is freed:</b> a free waits for the last submission that may use it
    /// (deferred to the next submit or wait when that is still running), and an app's teardown drains or resets its work
    /// before its memory goes back (<see cref="AmdSession.Dispose"/>).</para>
    /// </remarks>
    public sealed unsafe class AmdBackend : IGpuBackend, IDisposable
    {
        /// <summary>A command-buffer segment's memory: 64 KiB of PM4 (16,384 dwords), pooled per command pool.</summary>
        internal const ulong SegmentBytes = 64 << 10;

        private readonly Lock _lock = new Lock();
        private readonly List<AmdSession> _sessions = [];
        private readonly Dictionary<string, DescriptorSetLayout> _setLayouts = [];
        private readonly List<GpuMemory> _kept = [];
        private GpuMemory _preamble, _borderColors, _graphicsPreamble, _ringTable, _attributeRing;
        private uint _preambleDwords, _graphicsPreambleDwords;
        private int _disposed;

        /// <exception cref="NotSupportedException">The driver runs no compute queue, or the bundle's ABI is not this backend's.</exception>
        public AmdBackend(AmdGpu gpu, PipelineBundle bundle, AmdBackendOptions options = null)
        {
            Gpu = gpu;
            Bundle = bundle;
            Options = options ?? new AmdBackendOptions();
            if (gpu.Engines?.Queues?.Compute == null)
                throw new NotSupportedException("amd: the driver runs no compute queue (gpu amd start --queues)");
            if (bundle.Address32High != SystemMemoryHeap.Address32High || gpu.SystemMemory.WindowBase == 0)
                throw new NotSupportedException($"amd: the bundle's 32-bit window 0x{bundle.Address32High:x8} is not the driver's");
            BufferL2Coherent = L2Coherent(gpu);
            foreach (AmdPipeline pipeline in bundle.Pipelines)
            {
                PipelineDescription described = pipeline.DescribedAs();
                for (int i = 0; i < described.SetLayouts.Count && i < pipeline.SetLayouts.Count; i++)
                    _setLayouts.TryAdd(SetLayoutKey(described.SetLayouts[i]), pipeline.SetLayouts[i]);
            }
            DeviceLocalBytes = gpu.CarveOut.FreeBytes;
            HostBytes = gpu.SystemMemory.FreeBytes;
            Surfaces = new Gfx11Surfaces(gpu.Engines.AddressConfig);
            VgtIndexTypeOffset = gpu.Ip.Registers.Gc.VGT_INDEX_TYPE.Address - Pm4.RegisterWindow.SET_UCONFIG_REG_START;
            BuildPreamble();
            BuildGraphicsPreamble();
            gpu.Incidents.Raised += OnIncident;
        }

        /// <summary>The device whose job the graphics ring ran last: <c>amdgpu_ib_schedule()</c>'s context switch is against it.</summary>
        internal AmdDevice LastGraphicsContext { get; set; }

        /// <summary>The GPU's image layouts (addrlib's GFX11, from <c>GB_ADDR_CONFIG</c>).</summary>
        public Gfx11Surfaces Surfaces { get; }

        /// <summary><c>VGT_INDEX_TYPE</c>'s offset in the UCONFIG window, which an indexed draw writes and no captured pipeline does.</summary>
        internal uint VgtIndexTypeOffset { get; }

        public string Name => "amd";
        public AmdGpu Gpu { get; }
        public PipelineBundle Bundle { get; }
        public AmdBackendOptions Options { get; }

        /// <summary>The device-local heap's size, the carve-out free when the backend started.</summary>
        public ulong DeviceLocalBytes { get; }

        /// <summary>The host-visible heap's size, the pinned block free when the backend started.</summary>
        public ulong HostBytes { get; }

        /// <summary>
        /// RADV's <c>can_skip_buffer_l2_flushes()</c> on GFX11: buffers need no L2 invalidation on a barrier's destination
        /// side unless the TCCs are not a power of two (<c>tcc_rb_non_coherent</c>, from the discovery table's GC info).
        /// </summary>
        public bool BufferL2Coherent { get; }

        /// <summary>Queue and engine resets the backend asked for.</summary>
        public int QueueResets { get; private set; }

        public int EngineResets { get; private set; }

        /// <summary>Memory blocks never given back: their work could not be stopped.</summary>
        public int KeptBlocks
        {
            get
            {
                lock (_lock)
                    return _kept.Count;
            }
        }

        public int Sessions
        {
            get
            {
                lock (_lock)
                    return _sessions.Count;
            }
        }

        /// <summary>The compute queue now: a reset of the graphics core makes a new one.</summary>
        internal ComputeQueue Queue => Gpu.Engines?.Queues?.Compute ?? throw VulkanException.DeviceLost("amd: the driver's queues are gone");

        internal FenceTimeline Timeline => Queue.Timeline;

        internal SystemMemoryHeap SystemMemory => Gpu.SystemMemory;

        internal CarveOut CarveOut => Gpu.CarveOut;

        /// <summary>The backend's own memory (queue state, ring table, attribute ring), apart from the driver's and the apps'.</summary>
        private GpuMemoryAccount OwnAccount => Gpu.MemoryAccounts.For(0, "the Vulkan backend");

        internal ulong PreambleAddress => _preamble.GpuAddress;

        internal uint PreambleDwords => _preambleDwords;

        /// <summary>The graphics ring now: a reset of the graphics core makes a new one.</summary>
        internal GraphicsQueue GraphicsQueue => Gpu.Engines?.Queues?.Graphics ?? throw VulkanException.DeviceLost("amd: the driver's queues are gone");

        internal ulong GraphicsPreambleAddress => _graphicsPreamble.GpuAddress;

        internal uint GraphicsPreambleDwords => _graphicsPreambleDwords;

        /// <summary>
        /// RADV's ring table (<c>radv_fill_shader_rings()</c>): what a pixel shader's RingTableAddress slot and the preamble's
        /// <c>SPI_SHADER_PGM_LO/HI_GS</c> and <c>_HS</c> take, through the 32-bit window as <c>Address32High:Address32</c>.
        /// </summary>
        /// <remarks>
        /// Not the pinned block's own range: RADV's NGG code clears bit 46 of the pointer before it loads the attribute
        /// ring's descriptor (<c>s_bitset0_b32 s1, 14</c> in the bundle's vertex shaders), since RADV's VA never reaches
        /// that bit, and the block's range at <c>0x7fffe0000000</c> has it set. On the 780M that load faulted (SQC data,
        /// <c>0x3fffe007a000</c>) and hung the first draw (GPU-Device-Plan.md §10, "R10 on the device").
        /// </remarks>
        internal ulong RingTableAddress => (ulong)SystemMemoryHeap.Address32High << 32 | _ringTable.Address32;

        internal ulong BorderColorsAddress => _borderColors.GpuAddress;

        /// <summary>The attribute ring in the 32-bit window, as <c>SPI_ATTRIBUTE_RING_BASE</c> and its descriptor name it.</summary>
        internal ulong AttributeRingWindowAddress => _attributeRing.WindowAddress;

        /// <summary>Whether <paramref name="timeline"/> is one of the queues' that run now (a reset of the graphics core retires them all).</summary>
        internal bool IsCurrent(FenceTimeline timeline)
        {
            AmdQueues queues = Gpu.Engines?.Queues;
            return queues != null && (timeline == queues.Compute.Timeline || timeline == queues.Graphics.Timeline);
        }

        public IGpuSession Open(VkInstanceCreateInfo* info, ulong handle, IGpuObjects objects)
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new VulkanException(VkResult.VK_ERROR_INITIALIZATION_FAILED, "amd: the backend is detached");
            // vkCreateInstance runs on the app's thread: its memory is charged to it (R13b).
            var session = new AmdSession(this, objects, Gpu.MemoryAccounts.For(OsNet.Runtime.App.CurrentId, OsNet.Runtime.App.Current?.Name));
            lock (_lock)
                _sessions.Add(session);
            return session;
        }

        internal void Closed(AmdSession session)
        {
            lock (_lock)
                _sessions.Remove(session);
        }

        /// <summary>RADV's layout for a set layout the bundle has a pipeline with; null if none does.</summary>
        internal DescriptorSetLayout SetLayout(DescriptorSetLayoutDescription description)
            => _setLayouts.TryGetValue(SetLayoutKey(description), out DescriptorSetLayout layout) ? layout : null;

        private static string SetLayoutKey(DescriptorSetLayoutDescription description)
            => Convert.ToHexString(new PipelineDescription { Kind = PipelineKind.Compute, SetLayouts = [description] }.Canonical());

        /// <summary>
        /// The queue's hang, found by a fence's wait (<paramref name="sequence"/> on <paramref name="hung"/>) or a
        /// teardown's drain (<paramref name="guilty"/>, the session torn down): the queue reset by its own engine, the
        /// guilty session's work faulted and its device lost, every other session's work run again
        /// (<see cref="AmdQueues.Recover"/>); else the graphics core's mode-2 reset, which loses every session with work in
        /// flight on any queue, while idle ones go on. False when nothing brought the queues back (the driver keeps no
        /// engines). A waiter whose submission another waiter's recovery already finished or retired does nothing.
        /// </summary>
        internal bool Recover(string why, FenceTimeline hung, uint? sequence = null, AmdSession guilty = null)
        {
            lock (_lock)
            {
                AmdQueues queues = Gpu.Engines?.Queues;
                if (queues == null)
                    return false;
                if (!IsCurrent(hung) || sequence is { } s && hung.IsCompleted(s))
                    return true;
                KernelRing queue = hung == queues.Graphics.Timeline ? queues.Graphics : queues.Compute;
                List<AmdSession> busy = _sessions.FindAll(session => session.HasWorkInFlight);
                Options.Log?.Invoke($"amd: {why}: resetting the {queue.Name} queue");
                QueueResets++;
                QueueRecovered recovered = queues.Recover(queue, Drivers.Amd.Registers.RegisterLog.HandshakeTimeout, guilty);
                if (recovered.Recovery.Guilty is AmdSession culprit && culprit.Backend == this)
                {
                    culprit.Lose($"its work hung the GPU's {queue.Name} queue ({why}; incident {recovered.Incident.Number})");
                    recovered.Incident.Resolve($"{culprit}'s device lost");
                }
                if (recovered.Back)
                    return true;
                foreach (AmdSession session in busy)
                    session.Lose($"the GPU's graphics core was reset with its work in flight ({why}; incident {recovered.Incident.Number})");
                if (busy.Count > 0)
                    recovered.Incident.Resolve($"{busy.Count} instances with work in flight lost their devices");
                try
                {
                    EngineResets++;
                    Gpu.ResetEngines(recovered.Incident);
                    BuildPreamble();
                    BuildGraphicsPreamble();
                    return true;
                }
                catch (Exception e) when (e is Drivers.Amd.Registers.BringUpStoppedException or InvalidOperationException)
                {
                    Options.Log?.Invoke($"amd: the graphics core did not come back: {e.Message}");
                    foreach (AmdSession session in _sessions)
                        session.Lose("the GPU's graphics core did not come back after its reset: " + e.Message);
                    return false;
                }
            }
        }

        /// <summary>
        /// A fault the driver charged to running submissions (GPU-Device-Plan.md R13a): each of this backend's sessions
        /// among their owners loses its device; its work still in the queue runs out against the dummy page. On the IH's
        /// thread: nothing here blocks.
        /// </summary>
        private void OnIncident(GpuIncident incident)
        {
            if (incident.Kind is not (GpuIncidentKind.GcFault or GpuIncidentKind.ShaderError or GpuIncidentKind.CpFault))
                return;
            foreach (object owner in incident.Owners)
            {
                if (owner is AmdSession session && session.Backend == this && !session.IsLost)
                {
                    session.Lose($"the GPU reported a {GpuIncident.Name(incident.Kind)} while its work ran (incident {incident.Number}): {incident.Detail}");
                    incident.Resolve($"{session}'s device lost");
                }
            }
        }

        /// <summary>Memory whose GPU work could not be stopped: held for the rest of the driver's life, never reused.</summary>
        internal void Keep(IEnumerable<GpuMemory> blocks)
        {
            lock (_lock)
                _kept.AddRange(blocks);
        }

        /// <summary>
        /// The compute queue's state as RADV's preamble sets it (the bundle's queue state): the static SH registers, and
        /// the border-colour table's address in <c>TA_CS_BC_BASE_ADDR</c>/<c>_HI</c> (a table of zeros: R9's pipelines
        /// sample nothing). Built once into an indirect buffer every submission runs first, since other apps' work on the
        /// shared queue may have left other values.
        /// </summary>
        private void BuildPreamble()
        {
            _borderColors ??= SystemMemory.Allocate(4096, "amd backend: border colours", account: OwnAccount);
            _preamble ??= SystemMemory.Allocate(4096, "amd backend: the compute queue's state", account: OwnAccount);
            QueueState state = null;
            foreach (QueueState q in Bundle.Queues)
            {
                if (q.Queue == PipelineKind.Compute)
                    state = q;
            }
            if (state == null)
                throw new NotSupportedException("amd: the bundle has no compute queue state");
            var writer = new Pm4Writer(new Span<uint>(_preamble.At(0, 4096), 1024));
            foreach (RegisterEntry r in state.Registers)
            {
                uint value = r.Value;
                if (r.Use == RegisterUse.Runtime)
                {
                    value = Bundle.NameOf(r) switch
                    {
                        "TA_CS_BC_BASE_ADDR" => (uint)(_borderColors.GpuAddress >> 8),
                        "TA_CS_BC_BASE_ADDR_HI" => (uint)(_borderColors.GpuAddress >> 40) & 0xFF,
                        string name => throw new NotSupportedException($"amd: the compute queue's state has a runtime register {name} the backend does not set"),
                    };
                }
                bool written = r.Space switch
                {
                    RegisterSpace.Sh => writer.SetShRegister(r.Offset, value),
                    RegisterSpace.Uconfig => writer.SetUconfigRegister(r.Offset, value),
                    _ => throw new NotSupportedException($"amd: the compute queue's state writes {Bundle.NameOf(r)} in {r.Space}"),
                };
                if (!written)
                    throw new NotSupportedException("amd: the compute queue's state does not fit a page");
            }
            _preambleDwords = (uint)writer.Position;
        }

        /// <summary>
        /// <c>attribute_ring_size_per_se</c> for one shader engine and 2 MiB of L2 (<c>ac_gpu_info.c</c>: 768 KiB on an APU
        /// with no L3, aligned to 64 KiB), the 780M's: GFX11's attribute ring, which NGG vertex shaders store their
        /// outputs into and pixel shaders' parameter loads read.
        /// </summary>
        private const uint AttributeRingBytes = 768 << 10;

        /// <summary>
        /// The graphics queue's state as RADV's preamble sets it (the bundle's graphics queue state, which holds the compute
        /// state too), after the <c>CONTEXT_CONTROL</c> RADV's starts with (<c>ac_init_graphics_preamble_state()</c>): the
        /// static registers; the ring table's address where RADV's preamble puts it (<c>SPI_SHADER_PGM_LO/HI_GS</c> and
        /// <c>_HS</c>, <c>SPI_SHADER_USER_DATA_PS_0/1</c>); the code's high address byte; the border colours; the attribute
        /// ring (<c>ac_emit_cp_gfx11_ge_rings()</c>, in the 32-bit window as RADV asserts); RADV's constants as captured.
        /// Built once into an indirect buffer every graphics submission runs first.
        /// </summary>
        private void BuildGraphicsPreamble()
        {
            _graphicsPreamble ??= SystemMemory.Allocate(4096, "amd backend: the graphics queue's state", account: OwnAccount);
            _ringTable ??= SystemMemory.Allocate(4096, "amd backend: the shader ring table", account: OwnAccount);
            _attributeRing ??= SystemMemory.Allocate(AttributeRingBytes, "amd backend: the attribute ring", 64 << 10, OwnAccount);
            FillRingTable();
            QueueState state = null;
            foreach (QueueState q in Bundle.Queues)
            {
                if (q.Queue == PipelineKind.Graphics)
                    state = q;
            }
            if (state == null)
                throw new NotSupportedException("amd: the bundle has no graphics queue state");
            var writer = new Pm4Writer(new Span<uint>(_graphicsPreamble.At(0, 4096), 1024));
            writer.Packet(Pm4.Opcode.CONTEXT_CONTROL, [Pm4.Pfp.CONTEXT_CONTROL.update_load_enables_Mask, Pm4.Pfp.CONTEXT_CONTROL.update_shadow_enables_Mask]);
            foreach (RegisterEntry r in state.Registers)
            {
                uint value = r.Value;
                if (r.Use == RegisterUse.Runtime)
                {
                    string name = Bundle.NameOf(r);
                    if (!AmdRenderState.TryKind(name, out RuntimeRegister kind))
                        throw new NotSupportedException($"amd: the graphics queue's state has a runtime register {name} the backend does not set");
                    value = kind switch
                    {
                        RuntimeRegister.RingTableLo => (uint)RingTableAddress,
                        RuntimeRegister.RingTableHi => (uint)(RingTableAddress >> 32),
                        RuntimeRegister.CodeAddressHi => (uint)(SystemMemory.GpuBase >> 40) & 0xFF,
                        RuntimeRegister.BorderColorsLo => (uint)(_borderColors.GpuAddress >> 8),
                        RuntimeRegister.BorderColorsHi => (uint)(_borderColors.GpuAddress >> 40) & 0xFF,
                        RuntimeRegister.AttributeRingBase => (uint)(_attributeRing.WindowAddress >> 16),
                        RuntimeRegister.Captured => r.Value,
                        _ => throw new NotSupportedException($"amd: {name} in the graphics queue's state is a draw's"),
                    };
                }
                bool written = r.Space switch
                {
                    RegisterSpace.Sh => writer.SetShRegister(r.Offset, value),
                    RegisterSpace.Context => writer.SetContextRegister(r.Offset, value),
                    RegisterSpace.Uconfig => writer.SetUconfigRegister(r.Offset, value),
                    _ => false,
                };
                if (!written)
                    throw new NotSupportedException("amd: the graphics queue's state does not fit a page");
            }
            _graphicsPreambleDwords = (uint)writer.Position;
        }

        /// <summary>
        /// <c>radv_fill_shader_rings()</c> with only the ring the census's shaders use: descriptor 10 (byte 0xa0) the
        /// attribute ring (<c>ac_build_attr_ring_descriptor()</c>), then the sample positions for 1, 2, 4 and 8 samples
        /// (<c>radv_get_sample_position()</c>); every other ring's descriptor zero, as RADV leaves a ring it did not create.
        /// </summary>
        private void FillRingTable()
        {
            Span<uint> table = new Span<uint>(_ringTable.At(0, 4096), 1024);
            table.Clear();
            BufferDescriptor.AttributeRing(table.Slice(40, BufferDescriptor.Dwords), _attributeRing.WindowAddress, AttributeRingBytes);
            ReadOnlySpan<float> positions =
            [
                0.5f, 0.5f,
                0.75f, 0.75f, 0.25f, 0.25f,
                0.375f, 0.125f, 0.875f, 0.375f, 0.125f, 0.625f, 0.625f, 0.875f,
                0.5625f, 0.3125f, 0.4375f, 0.6875f, 0.8125f, 0.5625f, 0.3125f, 0.1875f, 0.1875f, 0.8125f, 0.0625f, 0.4375f, 0.6875f, 0.9375f, 0.9375f, 0.0625f,
            ];
            for (int i = 0; i < positions.Length; i++)
                table[44 + i] = BitConverter.SingleToUInt32Bits(positions[i]);
        }

        /// <summary>RADV's <c>tcc_rb_non_coherent</c> negated: the GL2 channels (GC info's <c>num_gl2c</c>) a power of two.</summary>
        private static bool L2Coherent(AmdGpu gpu)
        {
            foreach (KeyValuePair<string, uint> field in gpu.Ip.Table.GcInfo)
            {
                if (field.Key is "num_gl2c" or "num_tccs")
                    return BitOperations.IsPow2(field.Value);
            }
            return false;
        }

        /// <summary>
        /// Detaches from the driver: the caller has released every instance (<see cref="FrontEnd.VulkanDriver.Detach"/>), so
        /// what is left is the backend's own memory.
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            Gpu.Incidents.Raised -= OnIncident;
            AmdSession[] left;
            lock (_lock)
                left = _sessions.ToArray();
            foreach (AmdSession session in left)
            {
                session.Abort("the AMD backend is detached");
                session.Dispose();
            }
            _preamble?.Dispose();
            _graphicsPreamble?.Dispose();
            _ringTable?.Dispose();
            _attributeRing?.Dispose();
            _borderColors?.Dispose();
        }

        /// <summary>The backend's state in a line, for <c>gpu amd status</c>.</summary>
        public string Describe()
            => $"vulkan: the AMD backend, {Sessions} instances, {Bundle.Pipelines.Count} pipelines in the bundle; heaps {DeviceLocalBytes >> 20} MiB device-local, " +
               $"{HostBytes >> 20} MiB host-cached; {QueueResets} queue resets, {EngineResets} engine resets, {KeptBlocks} blocks kept";

        internal static string Utf8(byte* text) => text == null ? null : Marshal.PtrToStringUTF8((nint)text);

        internal static void CopyName(string name, byte* destination, int capacity)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(name);
            int count = Math.Min(bytes.Length, capacity - 1);
            new ReadOnlySpan<byte>(bytes, 0, count).CopyTo(new Span<byte>(destination, capacity));
            destination[count] = 0;
        }
    }
}
