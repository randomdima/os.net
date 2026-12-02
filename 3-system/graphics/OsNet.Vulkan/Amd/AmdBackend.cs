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
    /// The AMD backend (GPU-Device-Plan.md R9, GPU-Plan.md §4.0): the backend interface over the AMD driver's compute queue,
    /// its two heaps and the image's pipeline bundle (route B, OS-Plan.md D71). Compute only: images, samplers' hardware
    /// state and graphics are R10's and refused.
    /// </summary>
    /// <remarks>
    /// <para><b>One hardware queue, shared.</b> Every VkQueue of every app submits to the driver's one compute queue (MEC 1
    /// pipe 0 queue 0, VMID 0, §4.4): a submission is the kernel's cache sync (<c>gfx_v11_0_emit_mem_sync()</c>, as
    /// <c>amdgpu_ib_schedule()</c> starts a job), an indirect buffer with the bundle's compute queue state, one indirect
    /// buffer per command-buffer segment, and the end-of-pipe fence (<see cref="ComputeSubmission.Commit"/>). Work runs in
    /// submission order, so a binary semaphore needs no GPU work.</para>
    /// <para><b>A hang</b> (a fence past <see cref="AmdBackendOptions.HangTimeout"/>) resets the queue
    /// (<see cref="AmdQueues.Recover"/>), else the graphics core (<see cref="AmdGpu.ResetEngines"/>); every session with
    /// work in flight then reports device loss, as RADV does after amdgpu's reset.</para>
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
        private GpuMemory _preamble, _borderColors;
        private uint _preambleDwords;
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
            BuildPreamble();
        }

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

        internal ulong PreambleAddress => _preamble.GpuAddress;

        internal uint PreambleDwords => _preambleDwords;

        public IGpuSession Open(VkInstanceCreateInfo* info, ulong handle, IGpuObjects objects)
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new VulkanException(VkResult.VK_ERROR_INITIALIZATION_FAILED, "amd: the backend is detached");
            var session = new AmdSession(this, objects);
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
        /// The queue's hang, found by a fence's wait or a teardown's drain: the queue reset, else the graphics core; every
        /// session with work in flight is lost. False when neither brought the queue back (the driver keeps no engines).
        /// </summary>
        internal bool Recover(string why)
        {
            lock (_lock)
            {
                Options.Log?.Invoke($"amd: {why}: resetting the compute queue");
                foreach (AmdSession session in _sessions)
                    session.Lose("the GPU's compute queue was reset: " + why);
                AmdQueues queues = Gpu.Engines?.Queues;
                if (queues != null)
                {
                    QueueResets++;
                    if (queues.Recover(queues.Compute, Drivers.Amd.Registers.RegisterLog.HandshakeTimeout))
                        return true;
                }
                try
                {
                    EngineResets++;
                    Gpu.ResetEngines();
                    BuildPreamble();
                    return true;
                }
                catch (Exception e) when (e is Drivers.Amd.Registers.BringUpStoppedException or InvalidOperationException)
                {
                    Options.Log?.Invoke($"amd: the graphics core did not come back: {e.Message}");
                    return false;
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
            _borderColors ??= SystemMemory.Allocate(4096, "amd backend: border colours");
            _preamble ??= SystemMemory.Allocate(4096, "amd backend: the compute queue's state");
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
            AmdSession[] left;
            lock (_lock)
                left = _sessions.ToArray();
            foreach (AmdSession session in left)
            {
                session.Abort("the AMD backend is detached");
                session.Dispose();
            }
            _preamble?.Dispose();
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
