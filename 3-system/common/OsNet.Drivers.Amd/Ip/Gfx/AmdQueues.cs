using System;
using System.Collections.Generic;
using OsNet.Drivers.Amd.Interrupts;
using OsNet.Drivers.Amd.Nbio;
using OsNet.Drivers.Amd.Registers;

namespace OsNet.Drivers.Amd.Gfx
{
    /// <summary>
    /// GPU-Device-Plan.md R7's kernel queues (§3.6): SDMA0's ring and one compute queue bound directly to MEC 1 pipe 0
    /// queue 0, their fences and interrupts, and the recovery of a hung one; R10's graphics ring beside them. Started by <see cref="AmdEngines"/> after the
    /// engines when <see cref="AmdGpuOptions.Queues"/> is set; stopped before them.
    /// </summary>
    /// <remarks>
    /// <para><b>Interrupts</b> (<c>sdma_v6_0_sw_init()</c>, <c>gfx_v11_0_sw_init()</c>): SDMA's trap arrives on the GFX client
    /// with <c>SDMA_TRAP</c>, ring id <c>instance &lt;&lt; 4 | queue</c> (<c>sdma_v6_0_process_trap_irq()</c>); the CP's
    /// end of pipe on GRBM_CP with <c>CP_EOP_INTERRUPT</c>, ring id <c>queue &lt;&lt; 4 | me &lt;&lt; 2 | pipe</c>
    /// (<c>gfx_v11_0_eop_irq()</c>). Each wakes its queue's fence waiters. SDMA's queue-hang watchdog
    /// (<c>SDMA_QUEUE_HANG</c>) and the CP's bad-opcode and privilege faults are counted.</para>
    /// <para><b>A hung queue</b> is found by its fence's timeout (amdgpu's job timeout, <c>amdgpu_job_timedout()</c>), then
    /// reset alone (<see cref="SdmaRing.Recover"/>, <see cref="ComputeQueue.Recover"/>); when that fails, the caller resets
    /// the graphics core, R6's mode 2 (<see cref="AmdGpu.ResetEngines"/>).</para>
    /// </remarks>
    public sealed class AmdQueues : IDisposable
    {
        private readonly RegisterLog _log;
        private readonly NbioV7_7 _nbio;
        private readonly List<IDisposable> _registrations = [];
        private long _sdmaHangs, _cpFaults, _strayEop;

        internal AmdQueues(RegisterLog log, NbioV7_7 nbio, SdmaRing sdma, ComputeQueue compute, GraphicsQueue graphics)
        {
            _log = log;
            _nbio = nbio;
            Sdma = sdma;
            Compute = compute;
            Graphics = graphics;
        }

        public SdmaRing Sdma { get; }
        public ComputeQueue Compute { get; }

        /// <summary>R10's graphics ring: ME 0, pipe 0, ring 0.</summary>
        public GraphicsQueue Graphics { get; }

        /// <summary>SDMA watchdog interrupts (<c>SDMA_QUEUE_HANG</c>) seen.</summary>
        public long SdmaHangInterrupts => System.Threading.Interlocked.Read(ref _sdmaHangs);

        /// <summary>The CP's bad-opcode and privilege faults seen.</summary>
        public long CpFaults => System.Threading.Interlocked.Read(ref _cpFaults);

        /// <summary>EOP interrupts for a slot that is not this queue's.</summary>
        public long StrayEndOfPipe => System.Threading.Interlocked.Read(ref _strayEop);

        internal void Start(InterruptDispatcher interrupts)
        {
            _registrations.Add(interrupts.Register(IhClient.Gfx, GfxSources.SDMA_TRAP, OnSdmaTrap));
            _registrations.Add(interrupts.Register(IhClient.Gfx, GfxSources.SDMA_QUEUE_HANG, (in IvEntry _) => System.Threading.Interlocked.Increment(ref _sdmaHangs)));
            _registrations.Add(interrupts.Register(IhClient.GrbmCp, GfxSources.CP_EOP_INTERRUPT, OnEndOfPipe));
            foreach (uint fault in (uint[])[GfxSources.CP_BAD_OPCODE_ERROR, GfxSources.CP_PRIV_REG_FAULT, GfxSources.CP_PRIV_INSTR_FAULT])
                _registrations.Add(interrupts.Register(IhClient.GrbmCp, fault, OnCpFault));
            _log.Line("amdgpu: queues (GPU-Device-Plan R7, R10): SDMA0's ring, a compute queue in MEC 1 pipe 0 queue 0, graphics ring 0");
            Sdma.Start(_nbio);
            Compute.Start();
            Graphics.Start();
            _log.Line($"amdgpu: queues running: SDMA0 ring at 0x{Sdma.Ring.GpuAddress:x}, doorbell {Sdma.DoorbellDword}; " +
                      $"compute {Compute.Slot} ring at 0x{Compute.Ring.GpuAddress:x}, MQD 0x{Compute.MqdGpu:x}, EOP 0x{Compute.EopGpu:x}, doorbell {Compute.DoorbellDword}; " +
                      $"graphics ring at 0x{Graphics.Ring.GpuAddress:x}, doorbell {Graphics.DoorbellDword}");
        }

        /// <summary>
        /// A hung queue brought back alone; false when its reset did not bring it back, and only the graphics core's reset
        /// is left (<see cref="AmdGpu.ResetEngines"/>). The graphics ring has no reset of its own (<see cref="GraphicsQueue"/>).
        /// </summary>
        public bool Recover(KernelRing queue, TimeSpan timeout)
        {
            if (queue == Graphics)
            {
                _log.Line($"amdgpu: queues: the graphics ring hung (fence {Graphics.Timeline.Completed} of {Graphics.Timeline.Emitted}): no queue reset for the legacy ring; the graphics core must be reset");
                _log.Line($"  {Graphics.DescribeHang()}");
                return false;
            }
            _log.Line($"amdgpu: queues: recovering {(queue == Sdma ? "SDMA0's ring" : "the compute queue")}: fence {queue.Timeline.Completed} of {queue.Timeline.Emitted}");
            bool back = queue == Sdma ? Sdma.Recover(timeout, _nbio) : Compute.Recover(timeout);
            _log.Line($"amdgpu: queues: {(back ? "recovered" : "not recovered: the graphics core must be reset")}");
            return back;
        }

        /// <summary>
        /// Stops both queues, before the engines halt: the compute queue taken off its slot, draining
        /// (<c>hqd_destroy_v11()</c>), SDMA's ring left to <see cref="SdmaV6_0.Halt"/>, which stops it first.
        /// </summary>
        /// <returns>False if the compute queue did not come off its slot.</returns>
        internal bool Stop(TimeSpan timeout)
        {
            foreach (IDisposable registration in _registrations)
                registration.Dispose();
            _registrations.Clear();
            bool off = Compute.Unbind(timeout);
            if (!off)
                _log.Line("amdgpu: queues: the compute queue did not come off its slot");
            return off;
        }

        /// <summary>The queues' memory back to the pinned block; only once their engines are halted.</summary>
        public void Dispose()
        {
            Sdma.Dispose();
            Compute.Dispose();
            Graphics.Dispose();
        }

        public IEnumerable<string> Describe()
        {
            yield return $"sdma0 ring: {Sdma.Submissions} submissions, fence {Sdma.Timeline.Completed}/{Sdma.Timeline.Emitted}, {Sdma.Timeline.Signals} traps, " +
                         $"{Sdma.Resets} resets ({Sdma.SoftResets} soft), watchdog {SdmaHangInterrupts}";
            yield return $"compute {Compute.Slot}: {Compute.Submissions} submissions, fence {Compute.Timeline.Completed}/{Compute.Timeline.Emitted}, " +
                         $"{Compute.Timeline.Signals} end-of-pipe interrupts, {Compute.Resets} resets ({Compute.PipeResets} pipe), CP faults {CpFaults}";
            yield return $"graphics ring 0: {Graphics.Submissions} submissions, fence {Graphics.Timeline.Completed}/{Graphics.Timeline.Emitted}, {Graphics.Timeline.Signals} end-of-pipe interrupts";
        }

        private void OnSdmaTrap(in IvEntry entry)
        {
            // sdma_v6_0_process_trap_irq(): queue in the ring id's low nibble, instance in the next.
            if ((entry.RingId & 0xF) == 0 && (entry.RingId >> 4 & 0xF) == (uint)Sdma.Instance)
                Sdma.Timeline.Signal();
        }

        private void OnEndOfPipe(in IvEntry entry)
        {
            // gfx_v11_0_eop_irq(): me in bits 3:2, pipe in 1:0, queue in 6:4.
            var slot = new QueueSlot((int)(entry.RingId >> 2 & 0x3), (int)(entry.RingId & 0x3), (int)(entry.RingId >> 4 & 0x7));
            if (slot == Compute.Slot)
                Compute.Timeline.Signal();
            else if (slot == GraphicsQueue.Slot)
                Graphics.Timeline.Signal();
            else
                System.Threading.Interlocked.Increment(ref _strayEop);
        }

        private void OnCpFault(in IvEntry entry)
        {
            System.Threading.Interlocked.Increment(ref _cpFaults);
            _log.Line($"amdgpu: CP fault: {entry}");
        }
    }
}
