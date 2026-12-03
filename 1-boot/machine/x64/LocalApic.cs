using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Time;

namespace OsNet.Kernel.Arch.X64
{
    /// <summary>Each CPU's local APIC in xAPIC (MMIO) mode: end-of-interrupt, the one-shot timer and IPIs.</summary>
    /// <remarks>
    /// The timer counts down from a value computed with the frequency calibrated at boot; TSC-deadline mode would save the
    /// conversion but is not universal under emulation. x2APIC is not used. LINT1 is an unmasked NMI input on every CPU:
    /// QEMU's monitor `nmi` reaches a CPU under KVM only through it, and the hang dump wants every CPU (Diagnostics.ThreadDump).
    /// </remarks>
    internal static unsafe class LocalApic
    {
        private const ulong ApicBaseEnable = 1UL << 11;
        private const ulong ApicBaseAddressMask = 0x000F_FFFF_FFFF_F000;

        private const uint RegisterId = 0x020;
        private const uint RegisterTaskPriority = 0x080;
        private const uint RegisterEndOfInterrupt = 0x0B0;
        private const uint RegisterSpurious = 0x0F0;
        private const uint RegisterInService = 0x100;
        private const uint RegisterInterruptRequest = 0x200;
        private const uint RegisterLvtTimer = 0x320;
        private const uint RegisterLvtPerformanceCounter = 0x340;
        private const uint RegisterLvtLint1 = 0x360;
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
        private const uint LvtDeliveryNmi = 4u << 8;
        private const uint TimerDivideBy16 = 0x3;

        private const ulong CalibrationMicroseconds = 10_000;

        private static ulong s_registers;
        private static ulong s_timerTicksPerSecond;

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
            Write(RegisterLvtLint1, LvtDeliveryNmi);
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
            Write(RegisterLvtLint1, LvtDeliveryNmi);
        }

        /// <summary>Measures the timer's frequency against the TSC (bootstrap CPU, once); the timer stays stopped.</summary>
        public static void CalibrateTimer(byte vector)
        {
            Write(RegisterTimerDivide, TimerDivideBy16);
            Write(RegisterLvtTimer, LvtMasked | vector);
            Write(RegisterTimerInitialCount, uint.MaxValue);
            Tsc.SpinMicroseconds(CalibrationMicroseconds);
            uint elapsed = uint.MaxValue - Read(RegisterTimerCurrentCount);
            Write(RegisterTimerInitialCount, 0);
            s_timerTicksPerSecond = (ulong)elapsed * (1_000_000 / CalibrationMicroseconds);
            if (s_timerTicksPerSecond < 1_000_000)
                Panic.Halt("local APIC timer slower than 1 MHz");
        }

        /// <summary>Sets up the calling CPU's timer in one-shot mode on <paramref name="vector"/>, stopped (allocation-free).</summary>
        public static void EnableTimerOnThisCpu(byte vector)
        {
            Write(RegisterTimerDivide, TimerDivideBy16);
            Write(RegisterLvtTimer, vector);
            Write(RegisterTimerInitialCount, 0);
        }

        /// <summary>Fires the calling CPU's timer once after <paramref name="nanoseconds"/> (rounded up to a timer tick); 0 stops it.</summary>
        public static void ArmTimer(ulong nanoseconds)
        {
            if (nanoseconds == 0)
            {
                Write(RegisterTimerInitialCount, 0);
                return;
            }
            ulong count = nanoseconds / 1000 * s_timerTicksPerSecond / 1_000_000 + 1;
            Write(RegisterTimerInitialCount, count > uint.MaxValue ? uint.MaxValue : (uint)count);
        }

        /// <summary>Sends a fixed interrupt with <paramref name="vector"/> to the CPU whose local APIC has <paramref name="apicId"/>.</summary>
        public static void SendTo(int apicId, byte vector)
        {
            while ((Read(RegisterInterruptCommandLow) & IcrDeliveryPending) != 0)
                Cpu.Pause();
            Write(RegisterInterruptCommandHigh, (uint)apicId << 24);
            Write(RegisterInterruptCommandLow, vector);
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

        /// <summary>
        /// The calling CPU's performance-counter entry delivers an NMI, unmasked (<see cref="CycleCounterNmi"/>); written again
        /// after each such NMI, since some local APICs mask the entry when they deliver it.
        /// </summary>
        public static void RoutePerformanceCounterToNmi() => Write(RegisterLvtPerformanceCounter, LvtDeliveryNmi);

        /// <summary>Sends an NMI to every other CPU; it arrives even with their interrupts disabled.</summary>
        public static void SendNmiToOthers() => SendCommandToOthers(IcrDeliveryNmi);

        private static void SendCommandToOthers(uint command)
        {
            while ((Read(RegisterInterruptCommandLow) & IcrDeliveryPending) != 0)
                Cpu.Pause();
            Write(RegisterInterruptCommandHigh, 0);
            Write(RegisterInterruptCommandLow, IcrAllExcludingSelf | command);
        }

        public static void EndOfInterrupt()
        {
            PerCpu* cpu = PerCpu.This;
            cpu->LastAcknowledged = cpu->HandlingVector;
            cpu->LastAcknowledgedAt = Time.Tsc.Now;
            cpu->LastAcknowledgedBy = cpu->CurrentThread != null ? cpu->CurrentThread->Id : 0;
            cpu->Acknowledgements++;
            Write(RegisterEndOfInterrupt, 0);
        }

        /// <summary>
        /// Before a reload's jump (Remote-Diagnostics-Plan.md A4), with interrupts off: the calling CPU's APIC as Limine hands
        /// it over (TPR 0, SVR 0x1FF, every local interrupt masked), its timer stopped and nothing left in service.
        /// </summary>
        /// <remarks>
        /// What is still requested stays requested: the new nucleus takes it once it enables interrupts, and a device
        /// vector no line owns is acknowledged and dropped there (<see cref="DeviceInterrupts"/>).
        /// </remarks>
        public static void QuiesceForReload()
        {
            const uint RegisterVersion = 0x030, RegisterLvtThermal = 0x330, RegisterLvtLint0 = 0x350, RegisterLvtError = 0x370;
            Write(RegisterTimerInitialCount, 0);
            uint lastLvt = (Read(RegisterVersion) >> 16) & 0xFF;
            Write(RegisterLvtTimer, Read(RegisterLvtTimer) | LvtMasked);
            if (lastLvt >= 5)
                Write(RegisterLvtThermal, Read(RegisterLvtThermal) | LvtMasked);
            if (lastLvt >= 4)
                Write(RegisterLvtPerformanceCounter, Read(RegisterLvtPerformanceCounter) | LvtMasked);
            Write(RegisterLvtLint0, Read(RegisterLvtLint0) | LvtMasked);
            Write(RegisterLvtLint1, Read(RegisterLvtLint1) | LvtMasked);
            Write(RegisterLvtError, Read(RegisterLvtError) | LvtMasked);
            Write(RegisterTaskPriority, 0);
            Write(RegisterSpurious, SpuriousSoftwareEnable | 0xFF);
            for (int i = 0; i < 256 && InServiceAny(); i++)
                Write(RegisterEndOfInterrupt, 0);
        }

        private static bool InServiceAny()
        {
            for (uint i = 0; i < 8; i++)
            {
                if (Read(RegisterInService + i * 0x10) != 0)
                    return true;
            }
            return false;
        }

        /// <summary>The calling CPU's in-service and requested vectors (256 bits each) and its timer: for hang diagnostics.</summary>
        public static void ReadState(uint* inService, uint* requested, out uint timerCount, out uint lvtTimer, out uint taskPriority)
        {
            for (uint i = 0; i < 8; i++)
            {
                inService[i] = Read(RegisterInService + i * 0x10);
                requested[i] = Read(RegisterInterruptRequest + i * 0x10);
            }
            timerCount = Read(RegisterTimerCurrentCount);
            lvtTimer = Read(RegisterLvtTimer);
            taskPriority = Read(RegisterTaskPriority);
        }

        private static uint Read(uint register) => Cpu.MmioRead32(s_registers + register);
        private static void Write(uint register, uint value) => Cpu.MmioWrite32(s_registers + register, value);
    }
}
