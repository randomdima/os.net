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
        PrepareMp1ForUnload = SmuMessages.PrepareMp1ForUnload,
    }

    /// <summary>The graphics core's and the SoC's temperatures from the PMFW's metrics table, in °C.</summary>
    public readonly record struct SmuTemperatures(double Graphics, double Soc);

    /// <summary>
    /// One reading of the PMFW's metrics table (GPU-Device-Plan.md R13b): the temperatures, the graphics clock and how busy
    /// the graphics core was, the whole package's power, and the throttler's status bits as the PMFW reports them.
    /// </summary>
    public readonly record struct SmuMetrics(SmuTemperatures Temperatures, int GfxClockMHz, double GfxActivityPercent, double SocketPowerWatts, ushort ThrottlerStatus)
    {
        public override string ToString()
            => $"graphics {Temperatures.Graphics:F1} °C, SoC {Temperatures.Soc:F1} °C, gfxclk {GfxClockMHz} MHz, activity {GfxActivityPercent:F0} %, " +
               $"socket {SocketPowerWatts:F1} W, throttler 0x{ThrottlerStatus:x4}";
    }

    /// <summary>The range of the metrics over a run of readings (GPU-Device-Plan.md R13b's temperatures under a sustained load).</summary>
    public sealed class SmuMetricsRange
    {
        private double _gfxMin = double.MaxValue, _gfxMax = double.MinValue, _socMin = double.MaxValue, _socMax = double.MinValue;
        private double _activitySum, _activityMax, _powerSum, _powerMax;
        private int _clockMin = int.MaxValue, _clockMax;
        private ushort _throttlers;

        public int Readings { get; private set; }

        public double GraphicsMax => _gfxMax;

        public double ActivityMean => Readings == 0 ? 0 : _activitySum / Readings;

        /// <summary>Every throttler bit seen set in any reading.</summary>
        public ushort Throttlers => _throttlers;

        public void Add(SmuMetrics m)
        {
            Readings++;
            _gfxMin = Math.Min(_gfxMin, m.Temperatures.Graphics);
            _gfxMax = Math.Max(_gfxMax, m.Temperatures.Graphics);
            _socMin = Math.Min(_socMin, m.Temperatures.Soc);
            _socMax = Math.Max(_socMax, m.Temperatures.Soc);
            _clockMin = Math.Min(_clockMin, m.GfxClockMHz);
            _clockMax = Math.Max(_clockMax, m.GfxClockMHz);
            _activitySum += m.GfxActivityPercent;
            _activityMax = Math.Max(_activityMax, m.GfxActivityPercent);
            _powerSum += m.SocketPowerWatts;
            _powerMax = Math.Max(_powerMax, m.SocketPowerWatts);
            _throttlers |= m.ThrottlerStatus;
        }

        /// <summary>One line: each field's range, the activity's and power's mean and maximum.</summary>
        public override string ToString()
            => Readings == 0
                ? "no readings"
                : $"{Readings} readings: graphics {_gfxMin:F1}-{_gfxMax:F1} °C, SoC {_socMin:F1}-{_socMax:F1} °C, gfxclk {_clockMin}-{_clockMax} MHz, " +
                  $"activity mean {ActivityMean:F0} % (max {_activityMax:F0}), socket mean {_powerSum / Readings:F1} W (max {_powerMax:F1}), throttlers seen 0x{_throttlers:x4}";
    }

    /// <summary>
    /// <c>SmuMetrics_t</c>'s fields os.net reads (smu13_driver_if_v13_0_4.h, Linux v7.3, MIT), ported by hand: their byte
    /// offsets in the table the PMFW writes. Each field is a <c>uint16_t</c>: temperatures in centi-°C, the activity in
    /// centi-percent, the clock in MHz, the power in mW.
    /// </summary>
    public static class SmuMetricsLayout
    {
        /// <summary><c>GfxclkFrequency</c>, the first field.</summary>
        public const int GfxClock = 0;

        /// <summary>After <c>Gfxclk</c>, <c>Socclk</c>, <c>Vclk</c>, <c>Dclk</c>, <c>Memclk</c>, <c>spare</c> (12 bytes).</summary>
        public const int GfxActivity = 12;

        /// <summary>
        /// Eight clocks and activities (16 bytes), <c>Voltage[2]</c>, <c>Current[2]</c>, <c>Power[2]</c> (12),
        /// <c>CoreFrequency[8]</c>, <c>CorePower[8]</c>, <c>CoreTemperature[8]</c> (48), <c>L3Frequency</c>,
        /// <c>L3Temperature</c> (4): 80.
        /// </summary>
        public const int GfxTemperature = 80;
        public const int SocTemperature = 82;
        public const int ThrottlerStatus = 84;
        public const int CurrentSocketPower = 86;

        /// <summary>The bytes os.net reads, from the table's start.</summary>
        public const int Bytes = CurrentSocketPower + 2;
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
    /// clock, power-limit, VCN, JPEG, ISP, <c>AllowGfxOff</c> and <c>AllowZstates</c> (Bringup §8: they could power down
    /// or reclock what the firmware's display uses). <c>PrepareMp1ForUnload</c> only by a stop asked to unload as amdgpu
    /// does (Tech-Debt S114's try).</para>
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

        /// <summary>
        /// <c>smu_v13_0_4_system_features_control(false)</c> outside S0ix, which amdgpu's unload and suspend send from
        /// <c>smu_disable_dpms()</c> before the PSP's <c>DESTROY_TMR</c>: the PMFW readied for a driver's next load.
        /// </summary>
        public void PrepareForUnload() => Send(SmuMessage.PrepareMp1ForUnload, 0);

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
        public SmuTemperatures? ReadTemperatures(GpuMemory table, bool logIt = false) => ReadMetrics(table, logIt)?.Temperatures;

        /// <summary><c>smu_cmn_update_table()</c> for <c>TABLE_SMU_METRICS</c>, then the fields <see cref="SmuMetricsLayout"/> names; null as <see cref="ReadTemperatures"/>.</summary>
        public SmuMetrics? ReadMetrics(GpuMemory table, bool logIt = false)
        {
            if (!MetricsLayoutKnown)
                return null;
            Send(SmuMessage.TransferTableSmu2Dram, Smu1304DriverIf.TABLE_SMU_METRICS, logIt: logIt);
            ReadOnlySpan<byte> metrics = table.Span(0, SmuMetricsLayout.Bytes);
            return new SmuMetrics(new SmuTemperatures(ReadField(metrics, SmuMetricsLayout.GfxTemperature) / 100.0, ReadField(metrics, SmuMetricsLayout.SocTemperature) / 100.0),
                ReadField(metrics, SmuMetricsLayout.GfxClock), ReadField(metrics, SmuMetricsLayout.GfxActivity) / 100.0,
                ReadField(metrics, SmuMetricsLayout.CurrentSocketPower) / 1000.0, ReadField(metrics, SmuMetricsLayout.ThrottlerStatus));
        }

        private static ushort ReadField(ReadOnlySpan<byte> metrics, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(metrics[offset..]);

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
