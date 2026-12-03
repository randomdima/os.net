using System;
using System.Collections.Generic;
using System.Linq;
using OsNet.Drivers.Amd;
using OsNet.Drivers.Amd.Discovery;
using OsNet.Drivers.Amd.Firmware;
using OsNet.Drivers.Amd.Gfx;
using OsNet.Drivers.Amd.Registers;
using Xunit;

namespace OsNet.Kernel.HostTests
{
    /// <summary>
    /// GPU-Device-Plan.md R6's engines over the driver's model of the 780M (<see cref="AmdGpuModel"/>) with firmware built
    /// by <see cref="AmdFirmwareTests"/>: the PSP's and the SMU's exchanges in amdgpu's order, their failure answers and
    /// timeouts, the TMR's placement, the graphics core untouched until it is powered, and the stop leaving the GPU for the
    /// next instance.
    /// </summary>
    public unsafe class AmdEnginesTests
    {
        private static readonly IpVersion Gc1101 = new(11, 0, 1), Mp1304 = new(13, 0, 4), Sdma601 = new(6, 0, 1);

        /// <summary>Short waits: the model answers at once or never, so a timeout only needs to be noticed.</summary>
        private static readonly BringUpTimeouts Fast = new(TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(100), TimeSpan.Zero,
            TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100));

        private static GpuFirmware Firmware() => GpuFirmware.Load(FirmwareStore.FromArchive("test.tar", AmdFirmwareTests.Archive()), Gc1101, Mp1304, Sdma601);

        private static AmdGpuOptions Engines(GpuHandOff previous = GpuHandOff.FirmwareState)
            => new() { Engines = true, Firmware = Firmware(), Previous = previous, Timeouts = Fast, SystemMemoryBytes = AmdGpuTests.SystemMemoryBytes };

        [Fact]
        public void StartsTheEnginesInAmdgpusOrder()
        {
            var model = new AmdGpuModel();
            var log = new List<string>();
            GpuFirmware firmware = Firmware();
            try
            {
                using (AmdGpu gpu = AmdGpu.Start(model, log.Add, new AmdGpuOptions { Engines = true, Firmware = firmware, Timeouts = Fast, SystemMemoryBytes = AmdGpuTests.SystemMemoryBytes }))
                {
                    // The PSP: one ring, LOAD_TOC, SETUP_TMR, every image in GpuFirmware's order, then AUTOLOAD_RLC (Bringup 19-25).
                    Assert.Equal(["mailbox 0x20000"], model.PspLog.Where(l => l.StartsWith("mailbox", StringComparison.Ordinal)));
                    PspCommand[] expected = [PspCommand.LoadToc, PspCommand.SetupTmr, .. Enumerable.Repeat(PspCommand.LoadIpFw, firmware.LoadOrder.Count), PspCommand.AutoloadRlc];
                    Assert.Equal(expected, model.PspCommands);
                    Assert.Equal(firmware.LoadOrder.Select(l => (l.Region.Type, (uint)l.Region.Length)), model.Loads);
                    Assert.Equal(PspFirmwareType.RlcG, model.Loads[^1].Type);

                    // The SMU: versions, EnableGfxImu(1), the driver table, one metrics transfer; no reset, no GFXOFF message.
                    Assert.Equal(
                        [SmuMessage.GetDriverIfVersion, SmuMessage.GetPmfwVersion, SmuMessage.EnableGfxImu, SmuMessage.SetDriverDramAddrHigh,
                            SmuMessage.SetDriverDramAddrLow, SmuMessage.TransferTableSmu2Dram],
                        model.SmuMessagesSent.Select(m => m.Message));
                    Assert.Equal(1u, model.SmuMessagesSent.Single(m => m.Message == SmuMessage.EnableGfxImu).Argument);
                    Assert.Equal(7u, model.SmuMessagesSent.Single(m => m.Message == SmuMessage.TransferTableSmu2Dram).Argument);
                    Assert.Empty(model.Violations);

                    // Nothing of the graphics core before EnableGfxImu powered it (Bringup §3).
                    Assert.Equal(0, model.UnpoweredAccesses);

                    // Placement: ring, fence and command buffer in the carve-out; private buffer and images in the GART, the private one 1 MiB-aligned.
                    ulong ring = (ulong)model.Get(model.Regs.Mp0.MP0_SMN_C2PMSG_70) << 32 | model.Get(model.Regs.Mp0.MP0_SMN_C2PMSG_69);
                    Assert.InRange(ring, AmdGpuModel.CarveOutGpu, AmdGpuModel.CarveOutGpu + AmdGpuModel.CarveOutBytes - 1);
                    Assert.Equal(4096u, model.Get(model.Regs.Mp0.MP0_SMN_C2PMSG_71));
                    Assert.Contains(log, l => l.Contains("private 0x7fff", StringComparison.Ordinal));

                    // The TMR: LOAD_TOC's 4 MiB, naturally aligned, just below the GART's 2 MiB table under the firmware's top 2 MiB (R4 suggested 0x1f800000, under R5's 1 MiB table).
                    Assert.Equal(AmdGpuModel.CarveOutGpu + 0x1f400000, model.Tmr.Gpu);
                    Assert.Equal(0x400000u, model.Tmr.Bytes);
                    Assert.Equal(AmdGpuModel.CarveOutPhysical + 0x1f400000, model.Tmr.Physical);
                    Assert.Equal(0x1f400000UL, gpu.Engines.TmrOffset);

                    // The graphics core: GC hub over the same table as MMHUB, golden settings, VMID 0's SH_MEM_CONFIG, CP and SDMA unhalted.
                    GcRegisters gc = model.Regs.Gc;
                    Assert.Equal(model.Get(model.Regs.Mmhub.MMVM_CONTEXT_PAGE_TABLE_BASE_ADDR_LO32(0)), model.Get(gc.GCVM_CONTEXT_PAGE_TABLE_BASE_ADDR_LO32(0)));
                    Assert.Equal(1u, model.Get(gc.GCVM_CONTEXT_CNTL(0)) & GcRegisters.GCVM_CONTEXT_CNTL__ENABLE_CONTEXT_MASK);
                    Assert.NotEqual(0u, model.Get(gc.TCP_CNTL) & 0x20000000);
                    Assert.Equal(0x00f01988u & 0xffff001b, model.Get(gc.GL2C_CTRL3) & 0xffff001b);
                    Assert.Equal(GfxV11_0.DefaultShMemConfig, model.Get(gc.SH_MEM_CONFIG));
                    Assert.Equal(0u, model.Get(gc.CP_ME_CNTL) & (GcRegisters.CP_ME_CNTL__ME_HALT_MASK | GcRegisters.CP_ME_CNTL__PFP_HALT_MASK));
                    Assert.Equal(GcRegisters.CP_MEC_CNTL__MEC_ME2_HALT_MASK, model.Get(gc.CP_MEC_CNTL) & (GcRegisters.CP_MEC_CNTL__MEC_ME1_HALT_MASK | GcRegisters.CP_MEC_CNTL__MEC_ME2_HALT_MASK));
                    Assert.Equal(0u, model.Get(gc.SDMA_F32_CNTL(0)) & GcRegisters.SDMA_F32_CNTL__HALT_MASK);
                    // The order on the graphics core: the hub before the golden settings, those before the CP's unhalt, SDMA last.
                    int First(Register r) => model.Writes.FindIndex(w => w.Address == r.Address);
                    int[] order = [First(gc.GCVM_CONTEXT_PAGE_TABLE_BASE_ADDR_LO32(0)), First(gc.TCP_CNTL), First(gc.SH_MEM_CONFIG), First(gc.RLC_SRM_CNTL),
                        First(gc.CP_MEC_CNTL), First(gc.CP_ME_CNTL), First(gc.SDMA_F32_CNTL(0))];
                    Assert.True(order.All(i => i >= 0) && order.SequenceEqual(order.Order()), string.Join(", ", order));

                    Assert.True(gpu.Engines.Running);
                    Assert.False(gpu.Engines.Reinitialised);
                    Assert.Contains(log, l => l.StartsWith("amdgpu: engines running: 13 images", StringComparison.Ordinal));
                    Assert.Contains(gpu.Describe(), l => l.StartsWith("smu: PMFW 76.42.0, interface 8", StringComparison.Ordinal) && l.Contains("graphics 45.1 °C, SoC 47.9 °C", StringComparison.Ordinal));
                    Assert.Contains(gpu.Describe(), l => l.StartsWith("sdma0: running, idle", StringComparison.Ordinal));

                    // R13b: the metrics read fresh, and their range over readings.
                    SmuMetrics metrics = gpu.Engines.Metrics(TimeSpan.Zero).Value;
                    Assert.Equal(new SmuMetrics(new SmuTemperatures(45.12, 47.89), 2700, 98.0, 31.25, 0), metrics);
                    model.GfxCentiCelsius = 6150;
                    model.ThrottlerStatus = 0x4;
                    var range = new SmuMetricsRange();
                    range.Add(metrics);
                    range.Add(gpu.Engines.Metrics(TimeSpan.Zero).Value);
                    Assert.Equal(61.5, range.GraphicsMax);
                    Assert.Equal(0x4, range.Throttlers);
                    Assert.StartsWith("2 readings: graphics 45.1-61.5 °C, SoC 47.9-47.9 °C, gfxclk 2700-2700 MHz, activity mean 98 %", range.ToString());
                }

                // Stopped: SDMA and the CP halted, TMR and rings destroyed, nothing sent the PMFW, every register put back.
                Assert.False(model.TmrRegistered);
                Assert.False(model.RingRegistered);
                Assert.Equal("mailbox 0x30000", model.PspLog[^1]);
                Assert.Equal(PspCommand.DestroyTmr, model.PspCommands[^1]);
                Assert.Equal(SmuMessage.TransferTableSmu2Dram, model.SmuMessagesSent[^1].Message);
                GcRegisters g = model.Regs.Gc;
                Assert.NotEqual(0u, model.Get(g.CP_ME_CNTL) & GcRegisters.CP_ME_CNTL__ME_HALT_MASK);
                Assert.NotEqual(0u, model.Get(g.CP_MEC_CNTL) & GcRegisters.CP_MEC_CNTL__MEC_ME1_HALT_MASK);
                Assert.NotEqual(0u, model.Get(g.SDMA_F32_CNTL(0)) & GcRegisters.SDMA_F32_CNTL__HALT_MASK);
                Assert.Equal(0, model.KeptBlocks);
                AssertPutBack(model);
                Assert.Contains(log, l => l == "amdgpu: engines: stopped, leaving EnginesStopped");
            }
            finally
            {
                model.Free();
            }
        }

        /// <summary>
        /// The dry run's exchange log, start and stop, in the order Bringup lists the steps; written to
        /// <c>build/amd-dry-run.log</c> for a desk check (the image's firmware there when a device image was built, else the
        /// tests' own).
        /// </summary>
        [Fact]
        public void TheDryRunsLogFollowsBringup()
        {
            var model = new AmdGpuModel();
            var log = new List<string>();
            string archive = System.IO.Path.Combine(AmdFirmwareTests.RepositoryRoot(), "build", "amdgpu-firmware.tar");
            GpuFirmware firmware = FirmwareStore.Open(archive) is { } store ? GpuFirmware.Load(store, model.Discovery) : Firmware();
            try
            {
                using (AmdGpu.Start(model, log.Add, new AmdGpuOptions { Engines = true, Firmware = firmware, Timeouts = Fast, SystemMemoryBytes = AmdGpuTests.SystemMemoryBytes }))
                {
                }
                string[] steps =
                [
                    "amdgpu: discovery", "amdgpu: VMID 0", "amdgpu: the IH", "amdgpu: engines (GPU-Device-Plan R6", "psp: the kernel-mode ring", "psp: LOAD_TOC",
                    "amdgpu: the TMR", "psp: SETUP_TMR", "psp: LOAD_IP_FW", "psp: AUTOLOAD_RLC", "smu: the PMFW's flags", "smu: GetDriverIfVersion", "smu: EnableGfxImu",
                    "smu: SetDriverDramAddrHigh", "gfx: the RLC's autoload", "gfxhub: VMID 0 page table", "gfx: golden settings", "gfx: constants", "gfx: the RLC's save/restore",
                    "gfx: the CP's micro engines", "sdma: 1 engine unhalted", "amdgpu: the engines' status", "amdgpu: engines running", "amdgpu: engines: stopping",
                    "sdma: halt", "gfx: halt the CP", "psp: DESTROY_TMR", "psp: destroy the rings", "amdgpu: engines: stopped, leaving EnginesStopped", "amdgpu: putting back",
                ];
                int at = 0;
                foreach (string step in steps)
                {
                    int found = log.FindIndex(at, l => l.StartsWith(step, StringComparison.Ordinal));
                    Assert.True(found >= 0, $"no \"{step}\" after line {at}");
                    at = found;
                }
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(archive));
                System.IO.File.WriteAllLines(System.IO.Path.Combine(AmdFirmwareTests.RepositoryRoot(), "build", "amd-dry-run.log"), log);
            }
            finally
            {
                model.Free();
            }
        }

        /// <summary>psp_tmr_init(): LOAD_TOC's answer in 1 MiB units, naturally aligned when a power of two; nonsense refused.</summary>
        [Fact]
        public void TheTmrFollowsLoadTocsAnswer()
        {
            Assert.Equal((4UL << 20, 4UL << 20), TmrPlacement.For(0x400000));
            Assert.Equal((4UL << 20, 4UL << 20), TmrPlacement.For(0x3ff000));
            Assert.Equal((5UL << 20, 1UL << 20), TmrPlacement.For(0x500000));
            Assert.Equal((8UL << 20, 8UL << 20), TmrPlacement.For(0x7c0000));
            Assert.Throws<BringUpStoppedException>(() => TmrPlacement.For(0));
            Assert.Throws<BringUpStoppedException>(() => TmrPlacement.For(0x1001));
            Assert.Throws<BringUpStoppedException>(() => TmrPlacement.For((uint)(TmrPlacement.MaxBytes + 4096)));

            var model = new AmdGpuModel { TmrAnswer = 0x500000 };
            try
            {
                using AmdGpu gpu = AmdGpu.Start(model, _ => { }, Engines());
                Assert.Equal(5u << 20, model.Tmr.Bytes);
                Assert.Equal(0UL, gpu.Engines.TmrOffset % (1UL << 20));
                Assert.True(gpu.Engines.TmrOffset + (5UL << 20) <= 0x1fbff000, $"TMR at 0x{gpu.Engines.TmrOffset:x}");
            }
            finally
            {
                model.Free();
            }
        }

        public static TheoryData<string> Faults => new()
        {
            "psp-status:LoadToc", "psp-status:SetupTmr", "psp-status:LoadIpFw", "psp-status:AutoloadRlc", "psp-silent:LoadIpFw", "ring-silent",
            "smu-answer:EnableGfxImu", "smu-answer:GetDriverIfVersion", "smu-silent:SetDriverDramAddrLow", "autoload",
        };

        /// <summary>
        /// The first unexpected answer stops the start with its name, and the stop still runs: the PSP's TMR and rings are
        /// destroyed, every register is put back and all memory given back, and the state handed on says an instance ran.
        /// </summary>
        [Theory]
        [MemberData(nameof(Faults))]
        public void StopsAtTheFirstUnexpectedAnswer(string fault)
        {
            var model = new AmdGpuModel();
            string expect = Inject(model, fault);
            var log = new List<string>();
            try
            {
                BringUpStoppedException stopped = Assert.Throws<BringUpStoppedException>(() => AmdGpu.Start(model, log.Add, Engines()));
                Assert.Contains(expect, stopped.Message);
                Assert.Equal(0, model.UnpoweredAccesses);
                Assert.False(model.TmrRegistered && !model.PspSilent.Contains(PspCommand.DestroyTmr));
                Assert.False(model.RingRegistered);
                Assert.Equal(0, model.KeptBlocks);
                AssertPutBack(model);
                Assert.Contains(log, l => l.StartsWith("amdgpu: engines: stopped, leaving ", StringComparison.Ordinal));
            }
            finally
            {
                model.Free();
            }
        }

        private static string Inject(AmdGpuModel model, string fault)
        {
            string[] parts = fault.Split(':');
            switch (parts[0])
            {
                case "psp-status":
                    model.PspStatus[Enum.Parse<PspCommand>(parts[1])] = 0xFFFF000A;
                    return $"answered status 0xffff000a";
                case "psp-silent":
                    model.PspSilent.Add(Enum.Parse<PspCommand>(parts[1]));
                    return "no fence within";
                case "ring-silent":
                    model.RingCreateSilent = true;
                    return "MP0_SMN_C2PMSG_64 (ring created) did not answer";
                case "smu-answer":
                    model.SmuAnswers[Enum.Parse<SmuMessage>(parts[1])] = SmuResults.CmdRejectedPrereq;
                    return $"{parts[1]} answered 0xfd (rejected: prerequisite)";
                case "smu-silent":
                    model.SmuSilent.Add(Enum.Parse<SmuMessage>(parts[1]));
                    return $"{parts[1]}: no answer";
                case "autoload":
                    model.AutoloadNeverCompletes = true;
                    return "the RLC's autoload did not complete";
                default:
                    throw new ArgumentException(fault);
            }
        }

        /// <summary>
        /// A CP that never idles cannot be halted either: the stop logs it, keeps the memory the engines might still write,
        /// and hands on <see cref="GpuHandOff.Unclean"/>.
        /// </summary>
        [Fact]
        public void AnEngineThatDoesNotHaltLeavesTheGpuUnclean()
        {
            var model = new AmdGpuModel { CpNeverIdle = true };
            var log = new List<string>();
            try
            {
                Assert.Throws<BringUpStoppedException>(() => AmdGpu.Start(model, log.Add, Engines()));
                Assert.Contains(log, l => l.StartsWith("amdgpu: engines: stopping: the CP's halt: CP_STAT did not answer", StringComparison.Ordinal));
                Assert.Contains(log, l => l == "amdgpu: engines: stopped, leaving Unclean (failed: the CP's halt)");
                Assert.Contains(log, l => l.Contains("its system memory stays mapped and allocated", StringComparison.Ordinal));
                Assert.False(model.RingRegistered);
                Assert.Equal(1, model.KeptBlocks);
            }
            finally
            {
                model.Free();
            }
        }

        /// <summary>
        /// A GPU an earlier instance ran since the platform's reset is refused before the PSP or the PMFW is sent anything,
        /// whether the hand-off says so or only the ring size the PSP keeps does (GPU-Device-Plan.md §4.3): on the device
        /// neither a mode-2 reset nor the sequence run again brought it back. The state handed on stays what it was.
        /// </summary>
        [Theory]
        [InlineData(GpuHandOff.EnginesStopped, false)]
        [InlineData(GpuHandOff.Unclean, false)]
        [InlineData(GpuHandOff.FirmwareState, true)]
        public void AGpuAnEarlierInstanceRanIsRefused(GpuHandOff previous, bool ringLeft)
        {
            var model = new AmdGpuModel();
            try
            {
                if (ringLeft)
                {
                    AmdGpu first = AmdGpu.Start(model, _ => { }, Engines());
                    first.Dispose();
                    Assert.Equal(GpuHandOff.EnginesStopped, first.LeftBehind);
                    Assert.Equal(4096u, model.Get(model.Regs.Mp0.MP0_SMN_C2PMSG_71));
                }
                int psp = model.PspLog.Count, smu = model.SmuMessagesSent.Count;
                BringUpStoppedException stopped = Assert.Throws<BringUpStoppedException>(() => AmdGpu.Start(model, _ => { }, Engines(previous)));
                Assert.Contains("only a platform reset (a reboot)", stopped.Message);
                Assert.Equal(psp, model.PspLog.Count);
                Assert.Equal(smu, model.SmuMessagesSent.Count);
                Assert.Equal(GpuHandOff.FirmwareState, stopped.Left);
                Assert.Equal(previous, GpuHandOffWord.After(previous, stopped.Left));
                AssertPutBack(model);
            }
            finally
            {
                model.Free();
            }
        }

        /// <summary>
        /// Tech-Debt S114's try: a stop that unloads as amdgpu does (<c>PrepareMp1ForUnload</c> after the halts, before the
        /// PSP's <c>DESTROY_TMR</c> and <c>DESTROY_RINGS</c>) hands on <see cref="GpuHandOff.Unloaded"/>, which a start takes
        /// only when asked to (<see cref="AmdGpuOptions.AfterUnload"/>), running the whole sequence again with no reset. In
        /// the model, as amdgpu expects; the device decides.
        /// </summary>
        [Theory]
        [InlineData(EngineStopMode.Unload)]
        [InlineData(EngineStopMode.ResetThenUnload)]
        public void AStopThatUnloadsLetsTheNextStartRunTheSequenceAgain(EngineStopMode mode)
        {
            var model = new AmdGpuModel();
            var log = new List<string>();
            try
            {
                AmdGpu first = AmdGpu.Start(model, _ => { }, Engines());
                first.StopMode = mode;
                first.Dispose();
                Assert.Equal(GpuHandOff.Unloaded, first.LeftBehind);
                Assert.Equal("Gpu.Amd.Previous=unloaded", GpuHandOffWord.Format(first.LeftBehind));
                Assert.Equal(GpuHandOff.Unloaded, GpuHandOffWord.Parse("unloaded"));
                Assert.Equal(1, model.PreparedForUnload);
                Assert.Equal(mode == EngineStopMode.ResetThenUnload ? 1 : 0, model.ModeTwoResets);
                // smu_hw_fini() before psp_hw_fini(): the PMFW told before the TMR goes.
                int unload = model.SmuMessagesSent.FindIndex(m => m.Message == SmuMessage.PrepareMp1ForUnload);
                Assert.True(unload >= 0);
                Assert.Equal(PspCommand.DestroyTmr, model.PspCommands[^1]);

                BringUpStoppedException refused = Assert.Throws<BringUpStoppedException>(() => AmdGpu.Start(model, _ => { }, Engines(GpuHandOff.Unloaded)));
                Assert.Contains("--after-unload", refused.Message);

                AmdGpuOptions after = Engines(GpuHandOff.Unloaded);
                using (AmdGpu second = AmdGpu.Start(model, log.Add, new AmdGpuOptions
                       {
                           Engines = true, Firmware = after.Firmware, Previous = GpuHandOff.Unloaded, Timeouts = Fast, SystemMemoryBytes = AmdGpuTests.SystemMemoryBytes,
                           AfterUnload = true,
                       }))
                {
                    Assert.True(second.Engines.Running);
                    Assert.False(second.Engines.Reinitialised);
                }
                Assert.False(model.PmfwLost);
                Assert.Contains(log, l => l.Contains("the whole sequence again, as amdgpu's next load", StringComparison.Ordinal));
                Assert.Empty(model.Violations);
            }
            finally
            {
                model.Free();
            }
        }

        /// <summary>The device's answer, in the model: the sequence again without an unload between loses the PMFW at its first message after <c>AUTOLOAD_RLC</c>.</summary>
        [Fact]
        public void TheSequenceAgainWithoutAnUnloadLosesThePmfw()
        {
            var model = new AmdGpuModel { DestroyClearsRingSize = true };
            try
            {
                using (AmdGpu.Start(model, _ => { }, Engines()))
                {
                }
                BringUpStoppedException stopped = Assert.Throws<BringUpStoppedException>(() => AmdGpu.Start(model, _ => { }, Engines()));
                Assert.Contains("GetDriverIfVersion: no answer", stopped.Message);
                Assert.True(model.PmfwLost);
                Assert.Equal(GpuHandOff.Unclean, stopped.Left);
            }
            finally
            {
                model.Free();
            }
        }

        /// <summary>
        /// A message the PMFW never answers leaves its state unknown, so the stop hands on <see cref="GpuHandOff.Unclean"/>;
        /// the engines' memory is still freed, since no engine was left running. The model's mode-2 reset without a TMR is
        /// such a message, as on the device.
        /// </summary>
        [Fact]
        public void AnUnansweredSmuMessageLeavesTheGpuUnclean()
        {
            var model = new AmdGpuModel();
            model.SmuSilent.Add(SmuMessage.EnableGfxImu);
            var log = new List<string>();
            try
            {
                BringUpStoppedException stopped = Assert.Throws<BringUpStoppedException>(() => AmdGpu.Start(model, log.Add, Engines()));
                Assert.Equal(GpuHandOff.Unclean, stopped.Left);
                Assert.Contains(log, l => l == "amdgpu: engines: stopped, leaving Unclean (failed: a message the SMU never answered)");
                Assert.Equal(0, model.KeptBlocks);
            }
            finally
            {
                model.Free();
            }
        }

        /// <summary>After a platform reset, nothing handed on: the firmware's state, no reset.</summary>
        [Fact]
        public void AFreshGpuIsNotReset()
        {
            var model = new AmdGpuModel();
            try
            {
                using (AmdGpu.Start(model, _ => { }, Engines()))
                {
                }
                model.PlatformReset();
                Assert.Equal(0u, model.Get(model.Regs.Mp0.MP0_SMN_C2PMSG_71));
                using AmdGpu again = AmdGpu.Start(model, _ => { }, Engines());
                Assert.False(again.Engines.Reinitialised);
                Assert.Equal(0, model.ModeTwoResets);
            }
            finally
            {
                model.Free();
            }
        }

        /// <summary>The PSP and the PMFW see only the closed lists (GPU-Device-Bringup.md §8), never PrepareMp1ForUnload, AllowGfxOff or AllowZstates.</summary>
        [Fact]
        public void OnlyTheClosedListsReachThePspAndThePmfw()
        {
            var model = new AmdGpuModel();
            try
            {
                using (AmdGpu gpu = AmdGpu.Start(model, _ => { }, Engines()))
                    gpu.ResetEngines();
                Assert.Equal(1, model.ModeTwoResets);
                Assert.All(model.PspCommands, c => Assert.True(Enum.IsDefined(c), c.ToString()));
                Assert.All(model.SmuMessagesSent, m => Assert.True(Enum.IsDefined(m.Message), m.Message.ToString()));
                uint[] never = [0x0C, 0x19, 0x25];
                Assert.DoesNotContain(model.SmuMessagesSent, m => never.Contains((uint)m.Message));
                Assert.Empty(model.Violations);
            }
            finally
            {
                model.Free();
            }
        }

        [Fact]
        public void WithoutFirmwareTheEnginesDoNotStart()
        {
            var model = new AmdGpuModel();
            try
            {
                BringUpStoppedException stopped = Assert.Throws<BringUpStoppedException>(() => AmdGpu.Start(model, _ => { }, new AmdGpuOptions { Engines = true, Timeouts = Fast, SystemMemoryBytes = AmdGpuTests.SystemMemoryBytes }));
                Assert.Contains("no firmware", stopped.Message);
                Assert.Empty(model.PspLog);
                Assert.Empty(model.SmuMessagesSent);
                AssertPutBack(model);
            }
            finally
            {
                model.Free();
            }
        }

        [Fact]
        public void TheHandOffWordSaysWhatWasLeft()
        {
            Assert.Null(GpuHandOffWord.Format(GpuHandOff.FirmwareState));
            Assert.Equal("Gpu.Amd.Previous=stopped", GpuHandOffWord.Format(GpuHandOff.EnginesStopped));
            Assert.Equal("Gpu.Amd.Previous=unclean", GpuHandOffWord.Format(GpuHandOff.Unclean));
            Assert.Equal(GpuHandOff.FirmwareState, GpuHandOffWord.Parse(null));
            Assert.Equal(GpuHandOff.EnginesStopped, GpuHandOffWord.Parse("stopped"));
            Assert.Equal(GpuHandOff.Unclean, GpuHandOffWord.Parse("unclean"));
            Assert.Equal(GpuHandOff.Unclean, GpuHandOffWord.Parse("garbled"));
            Assert.Equal(GpuHandOff.EnginesStopped, GpuHandOffWord.After(GpuHandOff.EnginesStopped, GpuHandOff.FirmwareState));
            Assert.Equal(GpuHandOff.EnginesStopped, GpuHandOffWord.After(GpuHandOff.Unclean, GpuHandOff.EnginesStopped));
            Assert.Equal(GpuHandOff.Unclean, GpuHandOffWord.After(GpuHandOff.EnginesStopped, GpuHandOff.Unclean));
        }

        /// <summary>The PSP's structures at psp_gfx_if.h's offsets, and SmuMetrics_t's temperatures at their sum of field sizes.</summary>
        [Fact]
        public void TheInterfacesAreLaidOutAsTheHeaders()
        {
            byte[] command = new byte[PspLayout.CommandBytes];
            command.AsSpan().Fill(0xAA);
            PspLayout.Build(command, PspCommand.SetupTmr, [1, 2, 3, 4, 5, 6]);
            Assert.Equal(0u, BitConverter.ToUInt32(command, 0));     // buf_size, as amdgpu leaves it
            Assert.Equal(0u, BitConverter.ToUInt32(command, 4));     // buf_version
            Assert.Equal(5u, BitConverter.ToUInt32(command, 8));
            Assert.Equal(1u, BitConverter.ToUInt32(command, 28));
            Assert.Equal(6u, BitConverter.ToUInt32(command, 48));
            Assert.Equal(0u, BitConverter.ToUInt32(command, 864));
            Assert.Equal(1024, PspLayout.CommandBytes);
            byte[] frame = new byte[PspLayout.FrameBytes];
            PspLayout.Frame(frame, 0x1_2345_6000, 0x7_0000_1000, 9);
            Assert.Equal([0x23456000u, 1u, 0u, 0x1000u, 7u, 9u], Enumerable.Range(0, 6).Select(i => BitConverter.ToUInt32(frame, i * 4)));
            // Eight clocks and activities, Voltage[2], Current[2], Power[2], CoreFrequency[8], CorePower[8], CoreTemperature[8], L3Frequency, L3Temperature.
            Assert.Equal((8 + 2 + 2 + 2 + 8 + 8 + 8 + 1 + 1) * 2, SmuMetricsLayout.GfxTemperature);
            Assert.Equal(SmuMetricsLayout.GfxTemperature + 2, SmuMetricsLayout.SocTemperature);
            // GfxclkFrequency first; Gfxclk, Socclk, Vclk, Dclk, Memclk, spare before GfxActivity; ThrottlerStatus, then CurrentSocketPower.
            Assert.Equal(0, SmuMetricsLayout.GfxClock);
            Assert.Equal(6 * 2, SmuMetricsLayout.GfxActivity);
            Assert.Equal(SmuMetricsLayout.SocTemperature + 2, SmuMetricsLayout.ThrottlerStatus);
            Assert.Equal(SmuMetricsLayout.ThrottlerStatus + 2, SmuMetricsLayout.CurrentSocketPower);
            Assert.Equal(0x20000u, (uint)PspMailboxCommand.CreateKernelRing);
        }

        /// <summary>The golden tables apply as soc15_program_register_sequence(): a full mask writes the value outright.</summary>
        [Fact]
        public void GoldenSettingsApplyAsAmdgpu()
        {
            var full = new GoldenSetting(Register.Absent, 0xFFFFFFFF, 0x1234, "R");
            Assert.False(full.ReadsFirst);
            Assert.Equal(0x1234u, full.Apply(0xFFFF0000));
            var masked = new GoldenSetting(Register.Absent, 0x0007FFFF, 0x0000C200, "CPF_GCR_CNTL");
            Assert.Equal(0xFFF8C200u, masked.Apply(0xFFFFFFFF));
            Assert.Equal(9, GcGoldenSettings.golden_settings_gc_11_0_1(new AmdGpuModel().Regs.Gc).Length);
        }

        /// <summary>The device's IP versions are the ones the engines are ported for.</summary>
        [Fact]
        public void TheDevicesVersionsHaveTheirEngines()
        {
            var model = new AmdGpuModel();
            Assert.Null(AmdEngines.Refusal(IpSelection.Select(model.Discovery)));
        }

        /// <summary>
        /// Every register the start wrote holds after the stop what it held before the start's first write, but for the
        /// requests, which start an operation and are not state: the hubs' invalidations, the L2 invalidation, the mailboxes.
        /// </summary>
        internal static void AssertPutBack(AmdGpuModel model)
        {
            MmhubRegisters mm = model.Regs.Mmhub;
            GcRegisters gc = model.Regs.Gc;
            HashSet<uint> requests =
            [
                mm.MMVM_INVALIDATE_ENG_REQ(17).Address, mm.MMVM_INVALIDATE_ENG_SEM(17).Address, mm.MMVM_L2_CNTL2.Address,
                gc.GCVM_INVALIDATE_ENG_REQ(17).Address, gc.GCVM_L2_CNTL2.Address,
                .. AmdGpuModel.AddressesOf(model.Regs.Mp0), .. AmdGpuModel.AddressesOf(model.Regs.Mp1),
            ];
            foreach ((uint address, uint found) in model.FoundBefore)
            {
                if (!requests.Contains(address))
                    Assert.True(model.Values[address] == found, $"0x{address:x} holds 0x{model.Values[address]:x}, found 0x{found:x}");
            }
        }
    }
}
