using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Threading;
using OsNet.Drivers.Amd.Memory;
using OsNet.Drivers.Amd.Registers;

namespace OsNet.Drivers.Amd.Firmware
{
    /// <summary>The messages os.net sends the PMFW: a closed list (GPU-Device-Bringup.md §2.6, §3, §4), by their generated numbers.</summary>
    public enum SmuMessage : uint
    {
        GetPmfwVersion = SmuMessages.GetPmfwVersion,
        GetDriverIfVersion = SmuMessages.GetDriverIfVersion,
        SetDriverDramAddrHigh = SmuMessages.SetDriverDramAddrHigh,
        SetDriverDramAddrLow = SmuMessages.SetDriverDramAddrLow,
        TransferTableSmu2Dram = SmuMessages.TransferTableSmu2Dram,
        GfxDeviceDriverReset = SmuMessages.GfxDeviceDriverReset,
        EnableGfxImu = SmuMessages.EnableGfxImu,
        DisallowGfxOff = SmuMessages.DisallowGfxOff,
    }

    /// <summary>The graphics core's and the SoC's temperatures from the PMFW's metrics table, in °C.</summary>
    public readonly record struct SmuTemperatures(double Graphics, double Soc);

    /// <summary>
    /// <c>SmuMetrics_t</c>'s fields os.net reads (smu13_driver_if_v13_0_4.h, Linux v7.3, MIT), ported by hand: their byte
    /// offsets in the table the PMFW writes. Each field is a <c>uint16_t</c> in centi-°C.
    /// </summary>
    public static class SmuMetricsLayout
    {
        /// <summary>
        /// Eight clocks and activities (16 bytes), <c>Voltage[2]</c>, <c>Current[2]</c>, <c>Power[2]</c> (12),
        /// <c>CoreFrequency[8]</c>, <c>CorePower[8]</c>, <c>CoreTemperature[8]</c> (48), <c>L3Frequency</c>,
        /// <c>L3Temperature</c> (4): 80.
        /// </summary>
        public const int GfxTemperature = 80;
        public const int SocTemperature = 82;
    }

    /// <summary>
    /// MP1 13.0.4's mailbox, the PMFW the system BIOS runs: <c>smu_cmn.c</c>'s message protocol on
    /// <c>smu_v13_0_4_ppt.c</c>'s registers (message <c>C2PMSG_66</c>, argument <c>C2PMSG_82</c>, response <c>C2PMSG_90</c>),
    /// and the few messages os.net sends (GPU-Device-Bringup.md steps 28-31, §3, §4).
    /// </summary>
    /// <remarks>
    /// <para>A message (<c>smu_msg_v1_send_msg()</c>): the previous one must have answered (a non-zero response), then the
    /// response is cleared, the argument and the message written, and the response polled; 1 is OK, anything else stops
    /// the bring-up with its name (<c>smu_msg_v1_decode_response()</c>). amdgpu skips the first message's pre-poll; R1 read
    /// the mailbox's response as 1 with no message since power-on, so os.net polls it every time and stops on a mailbox
    /// that still works on someone else's message.</para>
    /// <para>The timeout is amdgpu's: <c>usec_timeout</c> times 20 (<c>smu_v13_0_4_init_msg_ctl()</c>), 2 s. Never sent:
    /// clock, power-limit, VCN, JPEG, ISP, <c>AllowGfxOff</c>, <c>AllowZstates</c> and <c>PrepareMp1ForUnload</c>
    /// (Bringup §8: they could power down or reclock what the firmware's display uses).</para>
    /// </remarks>
    public sealed class SmuV13_0_4(Mp1Registers mp1, RegisterLog log, BringUpTimeouts timeouts)
    {
        /// <summary><c>Mode_Reset_e</c> <c>MODE2_RESET</c> (smu_v13_0_4_ppsmc.h), <c>GfxDeviceDriverReset</c>'s argument for a mode-2 reset.</summary>
        public const uint Mode2Reset = 2;

        private readonly Lock _lock = new Lock();

        /// <summary>The PMFW's interface version (<c>GetDriverIfVersion</c>), once read.</summary>
        public uint? DriverInterfaceVersion { get; private set; }

        /// <summary>The PMFW's own version (<c>GetPmfwVersion</c>: program, major, minor, debug by byte).</summary>
        public uint? FirmwareVersion { get; private set; }

        /// <summary>True when the metrics table's layout is the one this driver reads: the interface is amdgpu's <c>SMU13_0_4_DRIVER_IF_VERSION</c>.</summary>
        public bool MetricsLayoutKnown => DriverInterfaceVersion == Smu1304DriverIf.SMU13_0_4_DRIVER_IF_VERSION;

        public int Messages { get; private set; }

        /// <summary>True once a message went unanswered: the PMFW's state is unknown from then on.</summary>
        public bool Unanswered { get; private set; }

        /// <summary>
        /// <c>smu_v13_0_check_fw_status()</c>: the PMFW's flags at SMN <c>MP1_Public | smnMP1_V13_0_4_FIRMWARE_FLAGS</c>,
        /// read through NBIO's index pair as amdgpu's <c>RREG32_PCIE</c>, must say its interrupts are on.
        /// </summary>
        public void CheckFirmware()
        {
            const uint smn = SmnAddresses.MP1_Public | SmnAddresses.smnMP1_V13_0_4_FIRMWARE_FLAGS;
            log.Line("smu: the PMFW's flags (smu_v13_0_check_fw_status)");
            uint flags = log.Inspect(new Register(smn / 4), "MP1_FIRMWARE_FLAGS");
            if (Field.Get(flags, Mp1Registers.MP1_FIRMWARE_FLAGS__INTERRUPTS_ENABLED_MASK, Mp1Registers.MP1_FIRMWARE_FLAGS__INTERRUPTS_ENABLED__SHIFT) == 0)
                throw new BringUpStoppedException($"smu: FIRMWARE_FLAGS 0x{flags:x8}: the PMFW is not up");
        }

        /// <summary><c>smu_cmn_get_smc_version()</c>: the interface version, then the firmware's, logged; amdgpu compares neither.</summary>
        public void ReadVersions()
        {
            DriverInterfaceVersion = Send(SmuMessage.GetDriverIfVersion, 0, readArgument: true);
            FirmwareVersion = Send(SmuMessage.GetPmfwVersion, 0, readArgument: true);
            uint v = FirmwareVersion.Value;
            log.Line($"smu: PMFW {v >> 16 & 0xff}.{v >> 8 & 0xff}.{v & 0xff} (program {v >> 24}), interface {DriverInterfaceVersion} " +
                     (MetricsLayoutKnown ? "(amdgpu's)" : $"(amdgpu expects {Smu1304DriverIf.SMU13_0_4_DRIVER_IF_VERSION}: the metrics table is not read)"));
        }

        /// <summary>
        /// <c>smu_v13_0_set_gfx_power_up_by_imu()</c> under PSP loading: the PMFW powers the graphics core up through the
        /// IMU, which lets the RLC load what the PSP put in the TMR (Bringup step 30).
        /// </summary>
        public void EnableGfxImu() => Send(SmuMessage.EnableGfxImu, Smu13Arguments.ENABLE_IMU_ARG_GFXOFF_ENABLE);

        /// <summary><c>smu_v13_0_gfx_off_control(false)</c>: the core stays powered while idle (Bringup §3).</summary>
        public void DisallowGfxOff() => Send(SmuMessage.DisallowGfxOff, 0);

        /// <summary><c>smu_v13_0_4_mode2_reset()</c>: the graphics core reset by the PMFW (Bringup §4).</summary>
        public void ResetMode2() => Send(SmuMessage.GfxDeviceDriverReset, Mode2Reset);

        /// <summary><c>smu_v13_0_set_driver_table_location()</c>: where <c>TransferTableSmu2Dram</c> writes.</summary>
        public void SetDriverTable(GpuMemory table)
        {
            Send(SmuMessage.SetDriverDramAddrHigh, (uint)(table.GpuAddress >> 32));
            Send(SmuMessage.SetDriverDramAddrLow, (uint)table.GpuAddress);
        }

        /// <summary>
        /// <c>smu_cmn_update_table()</c> for <c>TABLE_SMU_METRICS</c> into <paramref name="table"/>, then the two
        /// temperatures (<c>smu_v13_0_4_get_gpu_metrics()</c>); null when the interface is not the one this layout is of.
        /// </summary>
        public SmuTemperatures? ReadTemperatures(GpuMemory table, bool logIt = false)
        {
            if (!MetricsLayoutKnown)
                return null;
            Send(SmuMessage.TransferTableSmu2Dram, Smu1304DriverIf.TABLE_SMU_METRICS, logIt: logIt);
            ReadOnlySpan<byte> metrics = table.Span(0, SmuMetricsLayout.SocTemperature + 2);
            return new SmuTemperatures(BinaryPrimitives.ReadUInt16LittleEndian(metrics[SmuMetricsLayout.GfxTemperature..]) / 100.0,
                BinaryPrimitives.ReadUInt16LittleEndian(metrics[SmuMetricsLayout.SocTemperature..]) / 100.0);
        }

        /// <summary>One message and its answer; returns the argument register when <paramref name="readArgument"/>.</summary>
        private uint Send(SmuMessage message, uint argument, bool readArgument = false, bool logIt = true)
        {
            lock (_lock)
            {
                AmdMmio mmio = log.Mmio;
                long started = Stopwatch.GetTimestamp();
                if (logIt)
                    log.Line($"smu: {message} (0x{(uint)message:x2}), argument 0x{argument:x}");
                uint before = Poll(mmio, message, "the previous message's answer", started);
                if (before != SmuResults.OK && logIt)
                    log.Line($"  the previous message answered 0x{before:x2} ({Name(before)})");
                if (logIt)
                {
                    log.Request(mp1.MP1_SMN_C2PMSG_90, 0);
                    log.Request(mp1.MP1_SMN_C2PMSG_82, argument);
                    log.Request(mp1.MP1_SMN_C2PMSG_66, (uint)message);
                }
                else
                {
                    mmio.Write(mp1.MP1_SMN_C2PMSG_90, 0);
                    mmio.Write(mp1.MP1_SMN_C2PMSG_82, argument);
                    mmio.Write(mp1.MP1_SMN_C2PMSG_66, (uint)message);
                }
                long sent = Stopwatch.GetTimestamp();
                uint response = Poll(mmio, message, "its answer", sent);
                uint output = readArgument ? mmio.Read(mp1.MP1_SMN_C2PMSG_82) : 0;
                Messages++;
                if (logIt)
                    log.Line($"  response 0x{response:x2} ({Name(response)}) after {Stopwatch.GetElapsedTime(sent).TotalMicroseconds:F1} µs" +
                             (readArgument ? $", argument 0x{output:x8}" : ""));
                if (response != SmuResults.OK)
                    throw new BringUpStoppedException($"smu: {message} answered 0x{response:x2} ({Name(response)})");
                return output;
            }
        }

        private uint Poll(AmdMmio mmio, SmuMessage message, string what, long started)
        {
            uint response;
            int polls = 0;
            while ((response = mmio.Read(mp1.MP1_SMN_C2PMSG_90)) == 0)
            {
                polls++;
                if (Stopwatch.GetElapsedTime(started) > timeouts.SmuResponse)
                {
                    Unanswered = true;
                    log.Line($"  MP1_SMN_C2PMSG_90: 0 after {polls} polls");
                    throw new BringUpStoppedException($"smu: {message}: no answer ({what}) within {timeouts.SmuResponse.TotalMilliseconds} ms");
                }
                Thread.SpinWait(20);
            }
            return response;
        }

        /// <summary><c>PPSMC_Result_*</c> by value.</summary>
        public static string Name(uint response) => response switch
        {
            SmuResults.OK => "OK",
            SmuResults.Failed => "failed",
            SmuResults.UnknownCmd => "unknown command",
            SmuResults.CmdRejectedPrereq => "rejected: prerequisite",
            SmuResults.CmdRejectedBusy => "rejected: busy",
            _ => "not a PMFW answer",
        };
    }
}
