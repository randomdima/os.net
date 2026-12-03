using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using OsNet.Drivers.Amd;
using OsNet.Drivers.Amd.Discovery;
using OsNet.Drivers.Amd.Firmware;
using OsNet.Drivers.Amd.Gfx;
using OsNet.Drivers.Amd.Memory;
using OsNet.Drivers.Amd.Queues;
using OsNet.Drivers.Amd.Registers;
using OsNet.Drivers.Amd.Shaders;
using Xunit;

namespace OsNet.Kernel.HostTests
{
    /// <summary>
    /// GPU-Device-Plan.md R7's queues over the driver's model of the 780M (<see cref="AmdGpuModel"/>): SDMA0's ring and the
    /// directly bound compute queue set up as amdgpu sets them, their fences and interrupts, the hand-assembled kernel run
    /// by the model's shader core against the CPU, no allocation per submission, and each step of a hung queue's
    /// recovery, down to the mode-2 reset.
    /// </summary>
    public unsafe class AmdQueuesTests
    {
        private static readonly BringUpTimeouts Fast = new(TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(100), TimeSpan.Zero,
            TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100));

        private static readonly TimeSpan HangTimeout = TimeSpan.FromMilliseconds(100);

        private static AmdGpuOptions Queues() => new()
        {
            Queues = true, Timeouts = Fast, SystemMemoryBytes = AmdGpuTests.SystemMemoryBytes,
            Firmware = GpuFirmware.Load(FirmwareStore.FromArchive("test.tar", AmdFirmwareTests.Archive()), new IpVersion(11, 0, 1), new IpVersion(13, 0, 4), new IpVersion(6, 0, 1)),
        };

        /// <summary>Runs <paramref name="test"/> on a started model with its interrupts delivered at once, then stops it and checks it left nothing.</summary>
        private static void WithQueues(Action<AmdGpuModel, AmdGpu, List<string>> test, Action<AmdGpuModel> faults = null, bool putBack = true)
        {
            var model = new AmdGpuModel();
            faults?.Invoke(model);
            var log = new List<string>();
            try
            {
                using (AmdGpu gpu = AmdGpu.Start(model, log.Add, Queues()))
                {
                    model.Interrupted = () => gpu.Interrupts.Drain();
                    test(model, gpu, log);
                    model.Interrupted = null;
                }
                Assert.Empty(model.Violations);
                Assert.Equal(0, model.KeptBlocks);
                if (putBack)
                    AmdEnginesTests.AssertPutBack(model);
            }
            finally
            {
                model.Free();
            }
        }

        [Fact]
        public void StartsBothQueuesAsAmdgpuDoes()
        {
            WithQueues((model, gpu, log) =>
            {
                GcRegisters gc = model.Regs.Gc;
                AmdQueues queues = gpu.Engines.Queues;
                SdmaRing sdma = queues.Sdma;
                ComputeQueue compute = queues.Compute;

                // gfx_v11_0_cp_set_doorbell_range(): byte offsets of the 64-bit doorbells' dword indices; the graphics ring's
                // gfx_v11_0_cp_gfx_set_doorbell() then sets its own range, from its doorbell to the field's top.
                Assert.Equal(0x8Bu * 2 << 2, model.Get(gc.CP_RB_DOORBELL_RANGE_LOWER));
                Assert.Equal(GcRegisters.CP_RB_DOORBELL_RANGE_UPPER__DOORBELL_RANGE_UPPER_MASK, model.Get(gc.CP_RB_DOORBELL_RANGE_UPPER));
                Assert.Equal(0u, model.Get(gc.CP_MEC_DOORBELL_RANGE_LOWER));
                Assert.Equal(0x8Au * 2 << 2, model.Get(gc.CP_MEC_DOORBELL_RANGE_UPPER));

                // sdma_v6_0_gfx_resume_instance(): 64 KiB ring, privileged, read pointer written back, write pointer polled, doorbell 0x200.
                uint rb = model.Get(gc.SDMA_QUEUE0_RB_CNTL(0));
                Assert.Equal(14u, Field.Get(rb, GcRegisters.SDMA_QUEUE0_RB_CNTL__RB_SIZE_MASK, GcRegisters.SDMA_QUEUE0_RB_CNTL__RB_SIZE__SHIFT));
                foreach (uint bit in (uint[])[GcRegisters.SDMA_QUEUE0_RB_CNTL__RB_ENABLE_MASK, GcRegisters.SDMA_QUEUE0_RB_CNTL__RB_PRIV_MASK,
                             GcRegisters.SDMA_QUEUE0_RB_CNTL__RPTR_WRITEBACK_ENABLE_MASK, GcRegisters.SDMA_QUEUE0_RB_CNTL__F32_WPTR_POLL_ENABLE_MASK])
                    Assert.NotEqual(0u, rb & bit);
                Assert.Equal(0u, rb & GcRegisters.SDMA_QUEUE0_RB_CNTL__WPTR_POLL_ENABLE_MASK);
                Assert.Equal((uint)(sdma.Ring.GpuAddress >> 8), model.Get(gc.SDMA_QUEUE0_RB_BASE(0)));
                Assert.Equal((uint)sdma.ReadPointerGpu, model.Get(gc.SDMA_QUEUE0_RB_RPTR_ADDR_LO(0)));
                Assert.Equal((uint)sdma.WritePointerGpu, model.Get(gc.SDMA_QUEUE0_RB_WPTR_POLL_ADDR_LO(0)));
                Assert.Equal(0x200u << 2, model.Get(gc.SDMA_QUEUE0_DOORBELL_OFFSET(0)));
                Assert.NotEqual(0u, model.Get(gc.SDMA_QUEUE0_DOORBELL(0)) & GcRegisters.SDMA_QUEUE0_DOORBELL__ENABLE_MASK);
                Assert.Equal(0u, model.Get(gc.SDMA_QUEUE0_MINOR_PTR_UPDATE(0)));
                Assert.NotEqual(0u, model.Get(gc.SDMA_CNTL(0)) & GcRegisters.SDMA_CNTL__TRAP_ENABLE_MASK);
                Assert.NotEqual(0u, model.Get(gc.SDMA_CNTL(0)) & GcRegisters.SDMA_CNTL__CTXEMPTY_INT_ENABLE_MASK);
                // nbio_v7_7_sdma_doorbell_range(), through the PCIe port window, never the BAR's index pair.
                uint range = model.Values[model.Regs.Nbio.GDC0_BIF_CSDMA_DOORBELL_RANGE.Address];
                Assert.Equal(0x200u, Field.Get(range, NbioRegisters.GDC0_BIF_CSDMA_DOORBELL_RANGE__OFFSET_MASK, NbioRegisters.GDC0_BIF_CSDMA_DOORBELL_RANGE__OFFSET__SHIFT));
                Assert.Equal(20u, Field.Get(range, NbioRegisters.GDC0_BIF_CSDMA_DOORBELL_RANGE__SIZE_MASK, NbioRegisters.GDC0_BIF_CSDMA_DOORBELL_RANGE__SIZE__SHIFT));
                Assert.DoesNotContain(model.Regs.Nbio.GDC0_BIF_CSDMA_DOORBELL_RANGE.Address, model.Indirect);

                // gfx_v11_0_compute_mqd_init() and kiq_init_register(): the HQD holds the MQD's values; the selection is back at 0.
                QueueSlot slot = compute.Slot;
                ref V11ComputeMqd mqd = ref *compute.Mqd;
                Assert.Equal(0xC0310800u, mqd.header);
                Assert.Equal(1u, model.Hqd(slot, gc.CP_HQD_ACTIVE));
                Assert.Equal(mqd.cp_hqd_pq_base_lo, model.Hqd(slot, gc.CP_HQD_PQ_BASE));
                Assert.Equal((uint)(compute.Ring.GpuAddress >> 8), mqd.cp_hqd_pq_base_lo);
                Assert.Equal(13u, Field.Get(model.Hqd(slot, gc.CP_HQD_PQ_CONTROL), GcRegisters.CP_HQD_PQ_CONTROL__QUEUE_SIZE_MASK, GcRegisters.CP_HQD_PQ_CONTROL__QUEUE_SIZE__SHIFT));
                Assert.NotEqual(0u, model.Hqd(slot, gc.CP_HQD_PQ_CONTROL) & GcRegisters.CP_HQD_PQ_CONTROL__KMD_QUEUE_MASK);
                Assert.Equal(8u, Field.Get(model.Hqd(slot, gc.CP_HQD_EOP_CONTROL), GcRegisters.CP_HQD_EOP_CONTROL__EOP_SIZE_MASK, GcRegisters.CP_HQD_EOP_CONTROL__EOP_SIZE__SHIFT));
                Assert.Equal((uint)(compute.EopGpu >> 8), model.Hqd(slot, gc.CP_HQD_EOP_BASE_ADDR));
                uint doorbell = model.Hqd(slot, gc.CP_HQD_PQ_DOORBELL_CONTROL);
                Assert.Equal(6u, Field.Get(doorbell, GcRegisters.CP_HQD_PQ_DOORBELL_CONTROL__DOORBELL_OFFSET_MASK, GcRegisters.CP_HQD_PQ_DOORBELL_CONTROL__DOORBELL_OFFSET__SHIFT));
                Assert.NotEqual(0u, doorbell & GcRegisters.CP_HQD_PQ_DOORBELL_CONTROL__DOORBELL_EN_MASK);
                Assert.Equal((uint)compute.MqdGpu, model.Hqd(slot, gc.CP_MQD_BASE_ADDR));
                Assert.Equal(0u, model.Get(gc.GRBM_GFX_CNTL));
                Assert.NotEqual(0u, model.Get(gc.CP_PQ_STATUS) & GcRegisters.CP_PQ_STATUS__DOORBELL_ENABLE_MASK);
                Assert.NotEqual(0u, model.Get(gc.CP_ME1_PIPE_INT_CNTL(0)) & GcRegisters.CP_ME1_PIPE_INT_CNTL__TIME_STAMP_INT_ENABLE_MASK);

                // Both ring tests went through their doorbells: SDMA's in bytes at 0x200, the compute queue's in dwords at 6.
                Assert.Contains(log, l => l.StartsWith("sdma: SDMA0's ring test passed", StringComparison.Ordinal));
                Assert.Contains(log, l => l.StartsWith("gfx: compute queue 1.0.0's ring test passed", StringComparison.Ordinal));
                Assert.Contains(log, l => l.StartsWith("gfx: graphics ring 0's ring test passed", StringComparison.Ordinal));
                // The graphics ring's: the clear state's packets padded to 256 dwords, then the test's 256.
                Assert.Equal([(0x200u, 16UL * 4), (6u, 256UL), (0x116u, 1024UL), (0x116u, 1280UL)], model.DoorbellsRung);
                int First(Register r) => model.Writes.FindIndex(w => w.Address == r.Address);
                Assert.True(First(gc.CP_RB_DOORBELL_RANGE_LOWER) < First(gc.SDMA_QUEUE0_RB_BASE(0)) && First(gc.SDMA_QUEUE0_RB_BASE(0)) < First(gc.CP_HQD_PQ_BASE));
            });
        }

        [Fact]
        public void SdmaFillsCopiesFencesAndTraps()
        {
            WithQueues((model, gpu, _) =>
            {
                QueueChecks.Outcome outcome = QueueChecks.Sdma(gpu, 64 << 10);
                Assert.True(outcome.Passed, string.Join("\n", outcome.Lines));
                SdmaRing ring = gpu.Engines.Queues.Sdma;
                Assert.Equal(4u, ring.Timeline.Completed);
                Assert.Equal(4, ring.Timeline.Signals);
                Assert.Equal(4, model.InterruptsRaised);
                Assert.Equal(4, gpu.Interrupts.CountFor(OsNet.Drivers.Amd.Interrupts.IhClient.Gfx));
                Assert.Equal(0, gpu.Interrupts.Unhandled);
                Assert.Equal(["sdma CONSTANT_FILL", "sdma FENCE 1", "sdma TRAP"], model.Packets.Where(p => p.StartsWith("sdma", StringComparison.Ordinal)).Skip(1).Take(3));
                // Every commit leaves the write pointer at a 16-dword boundary (sdma_v6_0_ring_funcs.align_mask).
                Assert.All(model.DoorbellsRung.Where(d => d.Dword == 0x200), d => Assert.Equal(0UL, d.Value % 64));
            });
        }

        [Fact]
        public void TheHandAssembledKernelGivesTheCpusAnswer()
        {
            WithQueues((model, gpu, _) =>
            {
                QueueChecks.Outcome outcome = QueueChecks.VectorAdd(gpu, 4096);
                Assert.True(outcome.Passed, string.Join("\n", outcome.Lines));
                GcRegisters gc = model.Regs.Gc;
                Assert.Equal(1, model.Dispatches);
                Assert.Equal(VectorAddKernel.Rsrc2, model.Sh(gc.COMPUTE_PGM_RSRC2));
                Assert.Equal(64u, model.Sh(gc.COMPUTE_NUM_THREAD_X));
                Assert.Equal(["pm4 ACQUIRE_MEM", "pm4 SET_SH_REG"], model.Packets.SkipWhile(p => p != "pm4 ACQUIRE_MEM").Take(2));
                Assert.Contains("pm4 DISPATCH_DIRECT", model.Packets);
                ComputeQueue queue = gpu.Engines.Queues.Compute;
                Assert.Equal(1u, queue.Timeline.Completed);
                Assert.Equal(1, queue.Timeline.Signals);
                Assert.Equal(1, gpu.Interrupts.CountFor(OsNet.Drivers.Amd.Interrupts.IhClient.GrbmCp));
                Assert.Equal(0, gpu.Engines.Queues.StrayEndOfPipe);
            });
        }

        /// <summary>A wait returns at once once the fence is written; one in interrupt mode blocks until the trap's IH entry is dispatched.</summary>
        [Fact]
        public void AFenceWaitPollsOrIsWokenByItsInterrupt()
        {
            WithQueues((model, gpu, _) =>
            {
                SdmaRing ring = gpu.Engines.Queues.Sdma;
                using GpuMemory gate = gpu.SystemMemory.Allocate(4096, "gate");
                uint sequence;
                using (SdmaSubmission s = ring.Begin())
                {
                    s.WaitMemory(gate.GpuAddress, 1, 0xFFFFFFFF);
                    sequence = s.Commit();
                }
                Assert.True(model.SdmaStalled);
                Assert.Equal(FenceResult.TimedOut, ring.Timeline.Wait(sequence, TimeSpan.FromMilliseconds(20), FenceWaitMode.Poll));

                FenceResult woken = FenceResult.TimedOut;
                var waiter = new Thread(() => woken = ring.Timeline.Wait(sequence, TimeSpan.FromSeconds(10), FenceWaitMode.Interrupt));
                waiter.Start();
                Thread.Sleep(50);
                Assert.True(waiter.IsAlive);
                // Delivered by hand: the dispatcher takes the trap's entry when told, as an MSI-X delivery would tell it.
                model.Interrupted = null;
                gate.Span(0, 4)[0] = 1;
                using (SdmaSubmission s = ring.Begin())
                    s.Commit(interrupt: false);
                Assert.True(ring.Timeline.IsCompleted(sequence));
                Assert.True(waiter.IsAlive, "the waiter must sleep until the interrupt, not re-read the fence");
                Assert.Equal(1, gpu.Interrupts.Drain());
                Assert.True(waiter.Join(TimeSpan.FromSeconds(5)));
                Assert.Equal(FenceResult.Signaled, woken);
                Assert.Equal(FenceResult.Signaled, ring.Timeline.Wait(sequence + 1, TimeSpan.Zero, FenceWaitMode.Poll));
            });
        }

        /// <summary>GPU-Plan.md §4.5a: a submission and its wait allocate nothing, the model's own bookkeeping off.</summary>
        [Fact]
        public void NothingIsAllocatedPerSubmission()
        {
            WithQueues((model, gpu, _) =>
            {
                model.Recording = false;
                SdmaRing sdma = gpu.Engines.Queues.Sdma;
                ComputeQueue compute = gpu.Engines.Queues.Compute;
                using GpuMemory target = gpu.SystemMemory.Allocate(4096, "target");
                void Round()
                {
                    uint s1, s2;
                    using (SdmaSubmission s = sdma.Begin())
                    {
                        s.Fill(target.GpuAddress, 7, 4096);
                        s1 = s.Commit();
                    }
                    using (ComputeSubmission s = compute.Begin())
                    {
                        s.WriteData(target.GpuAddress, 9);
                        s2 = s.Commit();
                    }
                    // Checked without Assert, which may box: only the driver's and the model's allocations are counted.
                    if (sdma.Timeline.Wait(s1, TimeSpan.FromSeconds(1), FenceWaitMode.Interrupt) != FenceResult.Signaled
                        || compute.Timeline.Wait(s2, TimeSpan.FromSeconds(1), FenceWaitMode.Poll) != FenceResult.Signaled)
                        throw new TimeoutException("a fence did not arrive");
                }
                for (int i = 0; i < 20; i++)
                    Round();
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 200; i++)
                    Round();
                Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
                Assert.Equal(220u, sdma.Timeline.Completed);
            });
        }

        [Fact]
        public void AHungSdmaQueueIsFoundByItsFenceAndResetAlone()
        {
            WithQueues((model, gpu, log) =>
            {
                QueueChecks.Outcome outcome = QueueChecks.Hang(gpu, HangQueue.Sdma, HangTimeout);
                Assert.True(outcome.Passed, string.Join("\n", outcome.Lines));
                Assert.Equal(1, model.SdmaQueueResets);
                Assert.Equal(0, model.SdmaSoftResets);
                Assert.Equal(0, model.ModeTwoResets);
                Assert.Equal(1, gpu.Engines.Queues.Sdma.Resets);
                Assert.Contains(log, l => l.StartsWith("sdma: reset SDMA0 queue 0 (mes_v11_0_reset_queue_mmio)", StringComparison.Ordinal));
            });
        }

        [Fact]
        public void AnSdmaQueueThatDoesNotResetIsSoftReset()
        {
            WithQueues((model, gpu, _) =>
            {
                QueueChecks.Outcome outcome = QueueChecks.Hang(gpu, HangQueue.Sdma, HangTimeout);
                Assert.True(outcome.Passed, string.Join("\n", outcome.Lines));
                Assert.Equal(1, model.SdmaSoftResets);
                Assert.Equal(1, gpu.Engines.Queues.Sdma.SoftResets);
                Assert.Equal(0, model.ModeTwoResets);
            }, m => m.SdmaQueueResetFails = true, putBack: false);
        }

        [Fact]
        public void AHungComputeQueueIsResetAndBoundAgain()
        {
            WithQueues((model, gpu, log) =>
            {
                QueueChecks.Outcome outcome = QueueChecks.Hang(gpu, HangQueue.Compute, HangTimeout);
                Assert.True(outcome.Passed, string.Join("\n", outcome.Lines));
                Assert.Equal(1, model.ComputeQueueResets);
                Assert.Equal(0, model.PipeResets);
                Assert.Equal(0, model.ModeTwoResets);
                Assert.Equal(1u, model.Hqd(ComputeQueue.DefaultSlot, model.Regs.Gc.CP_HQD_ACTIVE));
                Assert.Contains(log, l => l.StartsWith("gfx: reset compute queue 1.0.0 (mes_v11_0_reset_queue_mmio)", StringComparison.Ordinal));
                // The RLC held the clocks while the queue was reset (amdgpu_gfx_rlc_enter_safe_mode()), and let them go.
                Assert.Contains(model.Writes, w => w.Address == model.Regs.Gc.RLC_SAFE_MODE.Address && (w.Value & GcRegisters.RLC_SAFE_MODE__MESSAGE_MASK) != 0);
                Assert.Equal(1, model.Dispatches);
            });
        }

        [Fact]
        public void AComputeQueueThatWillNotDequeueHasItsPipeReset()
        {
            WithQueues((model, gpu, _) =>
            {
                QueueChecks.Outcome outcome = QueueChecks.Hang(gpu, HangQueue.Compute, HangTimeout);
                Assert.True(outcome.Passed, string.Join("\n", outcome.Lines));
                Assert.Equal(1, model.PipeResets);
                Assert.Equal(1, gpu.Engines.Queues.Compute.PipeResets);
                Assert.Equal(0, model.ModeTwoResets);
            }, m => m.DequeueNeverCompletes = true);
        }

        [Fact]
        public void WhenTheQueuesResetFailsTheGraphicsCoreIsResetInModeTwo()
        {
            WithQueues((model, gpu, log) =>
            {
                AmdQueues before = gpu.Engines.Queues;
                QueueChecks.Outcome outcome = QueueChecks.Hang(gpu, HangQueue.Compute, HangTimeout);
                Assert.True(outcome.Passed, string.Join("\n", outcome.Lines));
                Assert.Equal(1, model.ModeTwoResets);
                Assert.True(gpu.Engines.Reinitialised);
                Assert.NotSame(before, gpu.Engines.Queues);
                Assert.Contains(log, l => l == "amdgpu: resetting the graphics core (mode 2) and starting the engines again");
                Assert.Contains(log, l => l.StartsWith("amdgpu: queues running", StringComparison.Ordinal));
                // As on the 780M (GPU-Device-Plan.md §10, "R13a on the device"): the reset clears the doorbell aperture,
                // which COMMON's resume writes again, so SDMA0 comes back too.
                Assert.Contains(log, l => l.StartsWith("amdgpu: after the mode-2 reset, outside the graphics core: RCC_DOORBELL_APER_EN 0x00000001 -> 0x00000000", StringComparison.Ordinal));
                Assert.Null(gpu.Engines.Queues.Sdma.Unavailable);
                Assert.True(QueueChecks.Sdma(gpu, 64 << 10).Passed);
                GpuIncident incident = Assert.Single(gpu.Incidents.Recent());
                Assert.Contains("mode-2 reset: the engines back", incident.Outcome);
            }, m =>
            {
                m.DequeueNeverCompletes = true;
                m.PipeResetFails = true;
            });
        }

        /// <summary>
        /// SDMA's fallback after a mode-2 reset, for an engine that never fetches again however it is set up: its registers
        /// logged, its soft reset tried, then out of use while the CP's queues go on.
        /// </summary>
        [Fact]
        public void AnSdmaThatStaysDeadAfterTheModeTwoResetIsLeftOutOfUse()
        {
            WithQueues((model, gpu, log) =>
            {
                Assert.True(QueueChecks.Hang(gpu, HangQueue.Compute, HangTimeout, RecoveryStep.Core).Passed);
                Assert.NotNull(gpu.Engines.Queues.Sdma.Unavailable);
                Assert.Contains(log, l => l.StartsWith("  SDMA0: F32_CNTL 0x", StringComparison.Ordinal));
                Assert.Equal(1, model.SdmaSoftResets);
                Assert.Throws<InvalidOperationException>(() => gpu.Engines.Queues.Sdma.Begin());
                Assert.Contains("SDMA0 out of use", Assert.Single(gpu.Incidents.Recent()).Outcome);
            }, m => m.SdmaStallsAfterModeTwo = true, putBack: false);
        }

        // ---- R13a: attribution, the steps on purpose, the innocent work run again ----

        /// <summary>
        /// A hung queue's incident names the queue and the hung submission's owner, and after the queue's reset the guilty
        /// owner's submission completes as faulted while the other owner's, queued behind it, runs again (amdgpu's re-emission).
        /// </summary>
        [Fact]
        public void AQueueResetChargesTheHungSubmissionAndRunsTheOthersAgain()
        {
            foreach (HangQueue queue in (HangQueue[])[HangQueue.Sdma, HangQueue.Compute])
            {
                WithQueues((model, gpu, log) =>
                {
                    QueueChecks.Outcome outcome = QueueChecks.Hang(gpu, queue, HangTimeout);
                    Assert.True(outcome.Passed, string.Join("\n", outcome.Lines));
                    GpuIncident incident = Assert.Single(gpu.Incidents.Recent());
                    Assert.Equal(GpuIncidentKind.Hang, incident.Kind);
                    Assert.Equal(queue == HangQueue.Sdma ? "sdma0" : "compute", incident.Queue);
                    Assert.Equal("the hang check's hung work", incident.Guilty?.ToString());
                    Assert.Equal("queue reset: back; 1 of the hang check's hung work's submissions faulted, 1 of others run again", incident.Outcome);
                    Assert.Contains(outcome.Lines, l => l.Contains("the hung fence Faulted, the other work's Signaled, its mark 0x600df00d", StringComparison.Ordinal));
                    Assert.Equal(0, model.ModeTwoResets);
                });
            }
        }

        /// <summary><c>--from=engine</c> skips the queue's own reset: SDMA's soft reset, the compute pipe's reset, each run on purpose (Tech-Debt S119).</summary>
        [Fact]
        public void TheEnginesResetsCanBeAskedForWithoutTheQueuesFailing()
        {
            WithQueues((model, gpu, _) =>
            {
                Assert.True(QueueChecks.Hang(gpu, HangQueue.Sdma, HangTimeout, RecoveryStep.Engine).Passed);
                Assert.Equal(0, model.SdmaQueueResets);
                Assert.Equal(1, model.SdmaSoftResets);
                Assert.True(QueueChecks.Hang(gpu, HangQueue.Compute, HangTimeout, RecoveryStep.Engine).Passed);
                Assert.Equal(1, model.PipeResets);
                Assert.Equal(0, model.ModeTwoResets);
                Assert.Equal(2, gpu.Incidents.CountOf(GpuIncidentKind.Hang));
            }, putBack: false);
        }

        /// <summary><c>--from=core</c> goes straight to the mode-2 reset; the compute queue works after it.</summary>
        [Fact]
        public void TheModeTwoResetCanBeAskedForDirectly()
        {
            WithQueues((model, gpu, _) =>
            {
                QueueChecks.Outcome outcome = QueueChecks.Hang(gpu, HangQueue.Compute, HangTimeout, RecoveryStep.Core);
                Assert.True(outcome.Passed, string.Join("\n", outcome.Lines));
                Assert.Equal(0, model.ComputeQueueResets);
                Assert.Equal(1, model.ModeTwoResets);
                Assert.Equal(1, gpu.Engines.ModeTwoResets);
            }, putBack: false);
        }

        /// <summary>The graphics ring has no reset of its own: its hang is the mode-2 reset, and the ring works after it.</summary>
        [Fact]
        public void AHungGraphicsRingIsBroughtBackByTheModeTwoReset()
        {
            WithQueues((model, gpu, log) =>
            {
                QueueChecks.Outcome outcome = QueueChecks.Hang(gpu, HangQueue.Graphics, HangTimeout);
                Assert.True(outcome.Passed, string.Join("\n", outcome.Lines));
                Assert.Equal(1, model.ModeTwoResets);
                Assert.Contains(log, l => l.StartsWith("gfx: graphics ring 0 hung: no reset of its own", StringComparison.Ordinal));
                Assert.Contains(outcome.Lines, l => l.StartsWith("graphics: a write through ring 0: fence 1 Signaled", StringComparison.Ordinal));
            }, putBack: false);
        }

        /// <summary>Where the device has not answered: if SDMA's soft reset brings it back after a mode-2 reset, the ring is in use again.</summary>
        [Fact]
        public void SdmaComesBackAfterTheModeTwoResetWhenItsSoftResetRevivesIt()
        {
            WithQueues((model, gpu, _) =>
            {
                Assert.True(QueueChecks.Hang(gpu, HangQueue.Compute, HangTimeout, RecoveryStep.Core).Passed);
                Assert.Null(gpu.Engines.Queues.Sdma.Unavailable);
                Assert.Equal(1, model.SdmaSoftResets);
                Assert.True(QueueChecks.Sdma(gpu, 64 << 10).Passed);
            }, m =>
            {
                m.SdmaStallsAfterModeTwo = true;
                m.SdmaSoftResetRevives = true;
            }, putBack: false);
        }

        /// <summary>
        /// A GC hub fault is charged by its client: CPC's to the compute queue's running submission, SDMA0's to SDMA's, a
        /// shader's to every queue running shaders; an idle queue's last submission when nothing runs.
        /// </summary>
        [Fact]
        public void AGcFaultIsChargedToTheClientsRunningSubmission()
        {
            WithQueues((model, gpu, _) =>
            {
                var app = new object();
                using GpuMemory never = gpu.SystemMemory.Allocate(4096, "a dword nothing writes");
                using (ComputeSubmission s = gpu.Engines.Queues.Compute.Begin(app))
                {
                    s.WaitMemory(never.GpuAddress, 1, 0xFFFFFFFF);
                    s.Commit();
                }
                model.RaiseGcFault(5, 0x1234000, write: true);
                GpuIncident cpc = gpu.Incidents.Recent()[^1];
                Assert.Equal(GpuIncidentKind.GcFault, cpc.Kind);
                Assert.Equal("compute", cpc.Queue);
                Assert.Same(app, cpc.Guilty);
                Assert.Contains("CID 0x05 (CPC), write", cpc.Detail);

                model.RaiseGcFault(10, 0x5678000, write: false);
                GpuIncident shader = gpu.Incidents.Recent()[^1];
                Assert.Equal("compute or graphics", shader.Queue);
                Assert.Same(app, shader.Guilty);

                model.RaiseGcFault(13, 0x9000000, write: false);
                GpuIncident sdma = gpu.Incidents.Recent()[^1];
                Assert.Equal("sdma0", sdma.Queue);
                Assert.Null(sdma.Guilty);
                Assert.True(sdma.Suspects.All(s => s.Completed && s.Owner == null));

                model.RaiseShaderError(2);
                GpuIncident wave = gpu.Incidents.Recent()[^1];
                Assert.Equal(GpuIncidentKind.ShaderError, wave.Kind);
                Assert.Same(app, wave.Guilty);
                Assert.Equal(1, gpu.Incidents.CountOf(GpuIncidentKind.ShaderError));
                Assert.Contains(gpu.Describe(), l => l.StartsWith("incidents: 4 (3 GC fault, 1 shader error)", StringComparison.Ordinal));
                Assert.True(gpu.Engines.Queues.Recover(gpu.Engines.Queues.Compute, TimeSpan.FromMilliseconds(100)).Back);
            });
        }

        [Fact]
        public void StoppingTakesTheComputeQueueOffItsSlotAndStopsSdmasRing()
        {
            var model = new AmdGpuModel();
            try
            {
                using (AmdGpu gpu = AmdGpu.Start(model, _ => { }, Queues()))
                    Assert.Equal(1u, model.Hqd(ComputeQueue.DefaultSlot, model.Regs.Gc.CP_HQD_ACTIVE));
                GcRegisters gc = model.Regs.Gc;
                Assert.Equal(0u, model.Hqd(ComputeQueue.DefaultSlot, gc.CP_HQD_ACTIVE));
                Assert.Equal(DequeueType.DrainPipe, model.Hqd(ComputeQueue.DefaultSlot, gc.CP_HQD_DEQUEUE_REQUEST));
                Assert.Equal(0u, model.Get(gc.SDMA_QUEUE0_RB_CNTL(0)) & GcRegisters.SDMA_QUEUE0_RB_CNTL__RB_ENABLE_MASK);
                Assert.Empty(model.Violations);
                Assert.Equal(0, model.KeptBlocks);
                AmdEnginesTests.AssertPutBack(model);
            }
            finally
            {
                model.Free();
            }
        }
    }
}
