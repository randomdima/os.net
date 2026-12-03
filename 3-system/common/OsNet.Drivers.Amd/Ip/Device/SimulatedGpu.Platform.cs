using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using OsNet.Drivers.Amd.Firmware;
using OsNet.Drivers.Amd.Registers;

namespace OsNet.Drivers.Amd
{
    /// <summary>The model's PSP, SMU and graphics core: what they answer, and the faults a test or a dry run injects.</summary>
    public unsafe partial class SimulatedGpu
    {
        /// <summary>What <c>LOAD_TOC</c> answers: amdgpu's default TMR, which the device's TOC may change.</summary>
        public uint TmrAnswer { get; set; } = 0x400000;

        /// <summary>Whether <c>DESTROY_RINGS</c> clears <c>C2PMSG_71</c>; on the 780M it stays (GPU-Device-Plan.md §10), the default.</summary>
        public bool DestroyClearsRingSize { get; set; }

        /// <summary>The PSP's answer status per command; absent is 0.</summary>
        public Dictionary<PspCommand, uint> PspStatus { get; } = [];

        /// <summary>Commands whose fence the PSP never writes.</summary>
        public HashSet<PspCommand> PspSilent { get; } = [];

        /// <summary>True: the mailbox never answers a ring's creation.</summary>
        public bool RingCreateSilent { get; set; }

        /// <summary>The PMFW's answer per message; absent is OK.</summary>
        public Dictionary<SmuMessage, uint> SmuAnswers { get; } = [];

        /// <summary>Messages the PMFW never answers.</summary>
        public HashSet<SmuMessage> SmuSilent { get; } = [];

        public bool AutoloadNeverCompletes { get; set; }

        /// <summary>True: once its micro engine is unhalted, the CP reads busy for good.</summary>
        public bool CpNeverIdle { get; set; }

        /// <summary>Every PSP ring command answered or not, in order; mailbox commands as <c>PspMailboxCommand</c> values.</summary>
        public List<string> PspLog { get; } = [];

        public List<PspCommand> PspCommands { get; } = [];

        /// <summary>Every <c>LOAD_IP_FW</c>: the firmware type and its size.</summary>
        public List<(PspFirmwareType Type, uint Bytes)> Loads { get; } = [];

        public List<(SmuMessage Message, uint Argument)> SmuMessagesSent { get; } = [];

        /// <summary>Protocol errors the model saw: a message written before the response was cleared, a frame the PSP could not read.</summary>
        public List<string> Violations { get; } = [];

        public bool RingRegistered { get; private set; }
        public bool TmrRegistered { get; private set; }
        public (ulong Gpu, uint Bytes, ulong Physical) Tmr { get; private set; }
        public bool AutoloadRequested { get; private set; }
        public bool GraphicsPowered { get; private set; }
        public int ModeTwoResets { get; private set; }

        /// <summary>True once a second <c>AUTOLOAD_RLC</c> came without <c>PrepareMp1ForUnload</c> between: the PMFW answers nothing more.</summary>
        public bool PmfwLost { get; private set; }

        /// <summary><c>PrepareMp1ForUnload</c> messages taken.</summary>
        public int PreparedForUnload { get; private set; }

        private bool _loadedSinceUnload;

        /// <summary>A platform reset (a reboot): the PSP and the PMFW as the firmware leaves them, the graphics core unpowered.</summary>
        public void PlatformReset()
        {
            RingRegistered = TmrRegistered = AutoloadRequested = GraphicsPowered = PmfwLost = _loadedSinceUnload = false;
            Set(Regs.Mp0.MP0_SMN_C2PMSG_71.Address, 0);
            Set(Regs.Mp1.MP1_SMN_C2PMSG_90.Address, SmuResults.OK);
            ResetQueues();
        }

        /// <summary>The temperatures the PMFW's metrics table reports, in centi-°C.</summary>
        public ushort GfxCentiCelsius { get; set; } = 4512;
        public ushort SocCentiCelsius { get; set; } = 4789;

        /// <summary>The rest of what the metrics table reports (<see cref="SmuMetricsLayout"/>), in its units.</summary>
        public ushort GfxClockMHz { get; set; } = 2700;
        public ushort GfxActivityCentiPercent { get; set; } = 9800;
        public ushort ThrottlerStatus { get; set; }
        public ushort SocketPowerMilliwatts { get; set; } = 31250;

        /// <summary>The model's status for a command it would not take; any non-zero value is a refusal to the driver.</summary>
        public const uint Refused = 0xFFFF0001;

        private uint _ringReadPointer;
        private ulong _driverTable;

        private void InitPlatform()
        {
            Set(Regs.Mp0.MP0_SMN_C2PMSG_64.Address, 0x80c00000);
            Set(Regs.Mp0.MP0_SMN_C2PMSG_81.Address, 0x0015dc35);
            Set(Regs.Mp1.MP1_SMN_C2PMSG_90.Address, SmuResults.OK);
            Set((SmnAddresses.MP1_Public | SmnAddresses.smnMP1_V13_0_4_FIRMWARE_FLAGS) / 4, 1);
        }

        /// <summary>What a write to <paramref name="address"/> starts.</summary>
        private void Written(uint address, uint value)
        {
            if (address == Regs.Mp0.MP0_SMN_C2PMSG_64.Address)
                Mailbox(value);
            else if (address == Regs.Mp0.MP0_SMN_C2PMSG_67.Address)
                Ring(value);
            else if (address == Regs.Mp1.MP1_SMN_C2PMSG_66.Address)
                Smu((SmuMessage)value);
            else if (address == Regs.Gc.CP_ME_CNTL.Address && CpNeverIdle && (value & GcRegisters.CP_ME_CNTL__ME_HALT_MASK) == 0)
                Set(Regs.Gc.CP_STAT.Address, 0x8000_0000);
            else
                DisplayWritten(address, value);
        }

        private void Mailbox(uint command)
        {
            PspLog.Add($"mailbox 0x{command:x}");
            switch ((PspMailboxCommand)command)
            {
                case PspMailboxCommand.CreateKernelRing when RingCreateSilent:
                    return;
                case PspMailboxCommand.CreateKernelRing:
                    RingRegistered = true;
                    _ringReadPointer = 0;
                    Set(Regs.Mp0.MP0_SMN_C2PMSG_67.Address, 0);
                    Set(Regs.Mp0.MP0_SMN_C2PMSG_64.Address, PspGfxInterface.GFX_FLAG_RESPONSE);
                    return;
                case PspMailboxCommand.DestroyRings:
                    RingRegistered = false;
                    if (DestroyClearsRingSize)
                        Set(Regs.Mp0.MP0_SMN_C2PMSG_71.Address, 0);
                    Set(Regs.Mp0.MP0_SMN_C2PMSG_64.Address, PspGfxInterface.GFX_FLAG_RESPONSE);
                    return;
                default:
                    // An unknown control command: the response bit with a status.
                    Set(Regs.Mp0.MP0_SMN_C2PMSG_64.Address, PspGfxInterface.GFX_FLAG_RESPONSE | 1);
                    return;
            }
        }

        /// <summary>A new write pointer: every frame from the last read pointer up to it, as the PSP would take them.</summary>
        private void Ring(uint writePointer)
        {
            if (!RingRegistered)
            {
                Violations.Add($"write pointer 0x{writePointer:x} with no ring");
                return;
            }
            ulong ring = (ulong)Get(Regs.Mp0.MP0_SMN_C2PMSG_70) << 32 | Get(Regs.Mp0.MP0_SMN_C2PMSG_69);
            uint ringDwords = Get(Regs.Mp0.MP0_SMN_C2PMSG_71) / 4;
            while (_ringReadPointer != writePointer)
            {
                byte* frame = Translate(ring + _ringReadPointer * 4UL);
                _ringReadPointer = (_ringReadPointer + PspLayout.FrameBytes / 4) % ringDwords;
                if (frame == null)
                {
                    Violations.Add($"ring frame at 0x{ring:x} + 0x{_ringReadPointer * 4:x} not reachable");
                    continue;
                }
                var f = new ReadOnlySpan<byte>(frame, PspLayout.FrameBytes);
                ulong commandAddress = (ulong)BinaryPrimitives.ReadUInt32LittleEndian(f[PspLayout.FrameCommandHigh..]) << 32 | BinaryPrimitives.ReadUInt32LittleEndian(f[PspLayout.FrameCommandLow..]);
                ulong fenceAddress = (ulong)BinaryPrimitives.ReadUInt32LittleEndian(f[PspLayout.FrameFenceHigh..]) << 32 | BinaryPrimitives.ReadUInt32LittleEndian(f[PspLayout.FrameFenceLow..]);
                uint fence = BinaryPrimitives.ReadUInt32LittleEndian(f[PspLayout.FrameFenceValue..]);
                byte* command = Translate(commandAddress), fenceWord = Translate(fenceAddress);
                if (command == null || fenceWord == null)
                {
                    Violations.Add($"command 0x{commandAddress:x} or fence 0x{fenceAddress:x} not reachable");
                    continue;
                }
                var buffer = new Span<byte>(command, PspLayout.CommandBytes);
                var id = (PspCommand)BinaryPrimitives.ReadUInt32LittleEndian(buffer[PspLayout.CommandId..]);
                uint[] fields = new uint[6];
                for (int i = 0; i < fields.Length; i++)
                    fields[i] = BinaryPrimitives.ReadUInt32LittleEndian(buffer[(PspLayout.Command + 4 * i)..]);
                PspCommands.Add(id);
                PspLog.Add($"{PspLayout.Name(id)}");
                uint status = Execute(id, i => fields[i], buffer);
                if (PspStatus.TryGetValue(id, out uint injected))
                    status = injected;
                BinaryPrimitives.WriteUInt32LittleEndian(buffer[PspLayout.ResponseStatus..], status);
                if (!PspSilent.Contains(id))
                    *(uint*)fenceWord = fence;
            }
        }

        private uint Execute(PspCommand id, Func<int, uint> field, Span<byte> buffer)
        {
            ulong Address(int low) => (ulong)field(low + 1) << 32 | field(low);
            switch (id)
            {
                case PspCommand.LoadToc:
                    if (Translate(Address(0)) == null || field(2) == 0)
                        return Refused;
                    BinaryPrimitives.WriteUInt32LittleEndian(buffer[PspLayout.ResponseTmrSize..], TmrAnswer);
                    return 0;
                case PspCommand.SetupTmr:
                    ulong gpu = Address(0), physical = Address(4);
                    if (field(3) != PspLayout.TmrFlagVirtualAndPhysical || physical != gpu - CarveOutGpu + CarveOutPhysical || field(2) % 4096 != 0)
                        return Refused;
                    Tmr = (gpu, field(2), physical);
                    TmrRegistered = true;
                    return 0;
                case PspCommand.LoadIpFw:
                    if (!TmrRegistered || Translate(Address(0)) == null || Address(0) % 4096 != 0)
                        return Refused;
                    Loads.Add(((PspFirmwareType)field(3), field(2)));
                    BinaryPrimitives.WriteUInt64LittleEndian(buffer[PspLayout.ResponseFirmwareAddressLow..], Tmr.Gpu + (ulong)Loads.Count * 0x10000);
                    return 0;
                case PspCommand.AutoloadRlc:
                    if (Loads.Count == 0 || Loads[^1].Type != PspFirmwareType.RlcG)
                        return Refused;
                    // The 780M's answer (GPU-Device-Plan.md §10, "R6 on the device"): a second load without an unload
                    // between loses the PMFW, which answers no message after it.
                    PmfwLost |= _loadedSinceUnload;
                    _loadedSinceUnload = true;
                    AutoloadRequested = true;
                    return 0;
                case PspCommand.DestroyTmr:
                    if (!TmrRegistered)
                        return Refused;
                    TmrRegistered = false;
                    return 0;
                default:
                    return Refused;
            }
        }

        private void Smu(SmuMessage message)
        {
            uint argument = Get(Regs.Mp1.MP1_SMN_C2PMSG_82);
            SmuMessagesSent.Add((message, argument));
            if (Get(Regs.Mp1.MP1_SMN_C2PMSG_90) != 0)
                Violations.Add($"SMU message {message} written before the response was cleared");
            if (SmuSilent.Contains(message) || PmfwLost)
                return;
            uint response = SmuAnswers.TryGetValue(message, out uint injected) ? injected : Answer(message, argument);
            Set(Regs.Mp1.MP1_SMN_C2PMSG_90.Address, response);
        }

        private uint Answer(SmuMessage message, uint argument)
        {
            switch (message)
            {
                case SmuMessage.GetDriverIfVersion:
                    Set(Regs.Mp1.MP1_SMN_C2PMSG_82.Address, Smu1304DriverIf.SMU13_0_4_DRIVER_IF_VERSION);
                    return SmuResults.OK;
                case SmuMessage.GetPmfwVersion:
                    Set(Regs.Mp1.MP1_SMN_C2PMSG_82.Address, 0x004C_2A00);
                    return SmuResults.OK;
                case SmuMessage.EnableGfxImu:
                    if (argument != Smu13Arguments.ENABLE_IMU_ARG_GFXOFF_ENABLE)
                        return SmuResults.Failed;
                    PowerGraphics();
                    return SmuResults.OK;
                case SmuMessage.DisallowGfxOff:
                    return GraphicsPowered ? SmuResults.OK : SmuResults.CmdRejectedPrereq;
                case SmuMessage.SetDriverDramAddrHigh:
                    _driverTable = (ulong)argument << 32;
                    return SmuResults.OK;
                case SmuMessage.SetDriverDramAddrLow:
                    _driverTable |= argument;
                    return SmuResults.OK;
                case SmuMessage.TransferTableSmu2Dram:
                    byte* table = Translate(_driverTable);
                    if (argument != Smu1304DriverIf.TABLE_SMU_METRICS || table == null)
                        return SmuResults.Failed;
                    var metrics = new Span<byte>(table, SmuMetricsLayout.Bytes);
                    BinaryPrimitives.WriteUInt16LittleEndian(metrics[SmuMetricsLayout.GfxTemperature..], GfxCentiCelsius);
                    BinaryPrimitives.WriteUInt16LittleEndian(metrics[SmuMetricsLayout.SocTemperature..], SocCentiCelsius);
                    BinaryPrimitives.WriteUInt16LittleEndian(metrics[SmuMetricsLayout.GfxClock..], GfxClockMHz);
                    BinaryPrimitives.WriteUInt16LittleEndian(metrics[SmuMetricsLayout.GfxActivity..], GfxActivityCentiPercent);
                    BinaryPrimitives.WriteUInt16LittleEndian(metrics[SmuMetricsLayout.ThrottlerStatus..], ThrottlerStatus);
                    BinaryPrimitives.WriteUInt16LittleEndian(metrics[SmuMetricsLayout.CurrentSocketPower..], SocketPowerMilliwatts);
                    return SmuResults.OK;
                case SmuMessage.GfxDeviceDriverReset:
                    if (argument != SmuV13_0_4.Mode2Reset)
                        return SmuResults.Failed;
                    // The device's answer (GPU-Device-Plan.md §10): with no TMR to reload the IMU and RLC from, no answer.
                    if (!TmrRegistered)
                        return 0;
                    ModeTwoResets++;
                    // The PMFW has the PSP reload the IMU and RLC from the TMR (amdgpu_device_ip_suspend_phase2()'s comment).
                    ResetQueues();
                    if (GraphicsPowered)
                        PowerGraphics();
                    // As the 780M answered (GPU-Device-Plan.md §10, "R13a on the device"): the reset also clears NBIO's doorbell
                    // aperture and HDP's flush remap, which amdgpu's COMMON resume writes again.
                    Set(Regs.Nbio.RCC_DEV0_EPF0_0_RCC_DOORBELL_APER_EN.Address, 0);
                    Set(Regs.Nbio.BIF_BX0_REMAP_HDP_MEM_FLUSH_CNTL.Address, 0x385c);
                    return SmuResults.OK;
                case SmuMessage.PrepareMp1ForUnload:
                    // The model's guess, as amdgpu's unload expects (Tech-Debt S114): the next load is a first one again.
                    PreparedForUnload++;
                    _loadedSinceUnload = false;
                    return SmuResults.OK;
                default:
                    return SmuResults.UnknownCmd;
            }
        }

        /// <summary>The graphics core at power-up: CP and SDMA halted and idle, the RLC booted once the PSP's autoload ran.</summary>
        private void PowerGraphics()
        {
            GcRegisters gc = Regs.Gc;
            GraphicsPowered = true;
            Set(gc.CP_ME_CNTL.Address, GcRegisters.CP_ME_CNTL__ME_HALT_MASK | GcRegisters.CP_ME_CNTL__PFP_HALT_MASK | GcRegisters.CP_ME_CNTL__CE_HALT_MASK);
            Set(gc.CP_MEC_CNTL.Address, GcRegisters.CP_MEC_CNTL__MEC_ME1_HALT_MASK | GcRegisters.CP_MEC_CNTL__MEC_ME2_HALT_MASK);
            Set(gc.CP_STAT.Address, 0);
            // Phoenix's, as Mesa's amdgpu_devices.c recorded it from the hardware (4 pipes, 4 packers).
            Set(gc.GB_ADDR_CONFIG.Address, 0x00000242);
            for (int i = 0; i < gc.SDMA_F32_CNTL_Count; i++)
            {
                Set(gc.SDMA_F32_CNTL(i).Address, GcRegisters.SDMA_F32_CNTL__HALT_MASK);
                Set(gc.SDMA_STATUS_REG(i).Address, GcRegisters.SDMA_STATUS_REG__IDLE_MASK);
            }
            bool booted = AutoloadRequested && !AutoloadNeverCompletes;
            Set(gc.RLC_RLCS_BOOTLOAD_STATUS.Address, booted ? GcRegisters.RLC_RLCS_BOOTLOAD_STATUS__BOOTLOAD_COMPLETE_MASK : 0);
            Set(gc.RLC_CNTL.Address, booted ? GcRegisters.RLC_CNTL__RLC_ENABLE_F32_MASK : 0);
        }
    }
}
