using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Time;

namespace OsNet.Kernel.Arch.X64
{
    /// <summary>Each CPU's local APIC in xAPIC (MMIO) mode: end-of-interrupt, the periodic timer and IPIs.</summary>
    /// <remarks>x2APIC and TSC-deadline mode are not used yet (Scheduling-Plan.md S5 plans a one-shot timer).</remarks>
    internal static class LocalApic
    {
        private const ulong ApicBaseEnable = 1UL << 11;
        private const ulong ApicBaseAddressMask = 0x000F_FFFF_FFFF_F000;

        private const uint RegisterId = 0x020;
        private const uint RegisterTaskPriority = 0x080;
        private const uint RegisterEndOfInterrupt = 0x0B0;
        private const uint RegisterSpurious = 0x0F0;
        private const uint RegisterLvtTimer = 0x320;
        private const uint RegisterTimerInitialCount = 0x380;
        private const uint RegisterTimerCurrentCount = 0x390;
        private const uint RegisterTimerDivide = 0x3E0;
        private const uint RegisterInterruptCommandLow = 0x300;
        private const uint RegisterInterruptCommandHigh = 0x310;
        private const uint IcrAllExcludingSelf = 3u << 18;
        private const uint IcrSelf = 1u << 18;
        private const uint IcrDeliveryPending = 1u << 12;
        private const uint IcrDeliveryNmi = 4u << 8;

        private const uint SpuriousSoftwareEnable = 1u << 8;
        private const uint LvtMasked = 1u << 16;
        private const uint LvtTimerPeriodic = 1u << 17;
        private const uint TimerDivideBy16 = 0x3;

        private const ulong CalibrationMicroseconds = 10_000;

        private static ulong s_registers;
        private static ulong s_timerTicksPerSecond;
        private static uint s_timerPeriod;

        public static uint Id => Read(RegisterId) >> 24;
        public static ulong TimerFrequency => s_timerTicksPerSecond;

        public static void Initialize()
        {
            ulong apicBase = Cpu.ReadMsr(Msr.ApicBase);
            if ((apicBase & ApicBaseEnable) == 0)
                Cpu.WriteMsr(Msr.ApicBase, apicBase | ApicBaseEnable);

            s_registers = KernelAddressSpace.MapMmio(apicBase & ApicBaseAddressMask, PageTables.Size4K);
            Write(RegisterTaskPriority, 0);
            Write(RegisterSpurious, SpuriousSoftwareEnable | Interrupts.SpuriousVector);
        }

        /// <summary>
        /// Enables the calling CPU's local APIC (application processors): every CPU's APIC is at the same physical
        /// address, already mapped by <see cref="Initialize"/>. Allocation-free.
        /// </summary>
        public static void EnableOnThisCpu()
        {
            ulong apicBase = Cpu.ReadMsr(Msr.ApicBase);
            if ((apicBase & ApicBaseEnable) == 0)
                Cpu.WriteMsr(Msr.ApicBase, apicBase | ApicBaseEnable);
            Write(RegisterTaskPriority, 0);
            Write(RegisterSpurious, SpuriousSoftwareEnable | Interrupts.SpuriousVector);
        }

        /// <summary>Starts the timer firing <paramref name="vector"/> at <paramref name="hz"/>, calibrated against the TSC.</summary>
        public static void StartPeriodicTimer(byte vector, ulong hz)
        {
            Write(RegisterTimerDivide, TimerDivideBy16);
            Write(RegisterLvtTimer, LvtMasked | vector);
            Write(RegisterTimerInitialCount, uint.MaxValue);
            Tsc.SpinMicroseconds(CalibrationMicroseconds);
            uint elapsed = uint.MaxValue - Read(RegisterTimerCurrentCount);
            Write(RegisterTimerInitialCount, 0);

            s_timerTicksPerSecond = (ulong)elapsed * (1_000_000 / CalibrationMicroseconds);
            ulong period = s_timerTicksPerSecond / hz;
            if (period == 0 || period > uint.MaxValue)
                Panic.Halt("local APIC timer period out of range");

            s_timerPeriod = (uint)period;
            Write(RegisterLvtTimer, LvtTimerPeriodic | vector);
            Write(RegisterTimerInitialCount, (uint)period);
        }

        /// <summary>Starts the calling CPU's timer with the period the bootstrap CPU calibrated (APs; allocation-free).</summary>
        public static void StartPeriodicTimerOnThisCpu(byte vector)
        {
            Write(RegisterTimerDivide, TimerDivideBy16);
            Write(RegisterLvtTimer, LvtTimerPeriodic | vector);
            Write(RegisterTimerInitialCount, s_timerPeriod);
        }

        /// <summary>Sends a fixed interrupt with <paramref name="vector"/> to every other CPU.</summary>
        public static void SendToOthers(byte vector) => SendCommandToOthers(vector);

        /// <summary>Sends a fixed interrupt with <paramref name="vector"/> to this CPU (it arrives once interrupts are on).</summary>
        public static void SendToSelf(byte vector)
        {
            while ((Read(RegisterInterruptCommandLow) & IcrDeliveryPending) != 0)
                Cpu.Pause();
            Write(RegisterInterruptCommandHigh, 0);
            Write(RegisterInterruptCommandLow, IcrSelf | vector);
        }

        /// <summary>Sends an NMI to every other CPU; it arrives even with their interrupts disabled.</summary>
        public static void SendNmiToOthers() => SendCommandToOthers(IcrDeliveryNmi);

        private static void SendCommandToOthers(uint command)
        {
            while ((Read(RegisterInterruptCommandLow) & IcrDeliveryPending) != 0)
                Cpu.Pause();
            Write(RegisterInterruptCommandHigh, 0);
            Write(RegisterInterruptCommandLow, IcrAllExcludingSelf | command);
        }

        public static void EndOfInterrupt() => Write(RegisterEndOfInterrupt, 0);

        private static uint Read(uint register) => Cpu.MmioRead32(s_registers + register);
        private static void Write(uint register, uint value) => Cpu.MmioWrite32(s_registers + register, value);
    }
}
