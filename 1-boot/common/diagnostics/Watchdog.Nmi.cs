using System.Threading;
using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Boot;
using OsNet.Kernel.Threading;
using OsNet.Kernel.Time;

namespace OsNet.Kernel.Diagnostics
{
    /// <summary>Where an NMI came from, as far as the NMI check can tell (<see cref="Watchdog.TakeNmi"/>).</summary>
    internal enum NmiSource
    {
        /// <summary>Not this CPU's counter: another CPU's IPI (a panic, a hang dump), QEMU's monitor, the board's NMI line.</summary>
        Other,
        /// <summary>This CPU's performance counter overflowed: the NMI check's tick, handled.</summary>
        Counter,
        /// <summary>No overflow, but right after an NMI that took one: that overflow's own NMI, arriving late.</summary>
        LateCounter,
    }

    /// <summary>
    /// The NMI check (Remote-Diagnostics-Plan.md A10): the software watchdog's backstop for every CPU stuck with interrupts
    /// off, which its own check, run from timer interrupts, cannot see, and which the device's FCH watchdog does not reset
    /// (Tech-Debt S98).
    /// </summary>
    /// <remarks>
    /// <para>While the watchdog is on, each CPU's core performance counter raises an NMI per period of unhalted cycles
    /// (<see cref="CycleCounterNmi"/>; a period is the TSC's frequency in cycles, about a second of busy time). The NMI
    /// records what it interrupted and compares the TSC with the last time any CPU ran the watchdog's check: a CPU taking
    /// timer interrupts runs it every second, so a check a whole timeout old means none does. Only then it logs the NMI
    /// check's line (the record's cause) and each stuck CPU, dumps every CPU (the NMI hang dump), seals the boot record
    /// (<c>failed: watchdog</c>) and resets through <see cref="Platform.Machine.Reboot"/>'s ways. While one CPU still
    /// takes interrupts, the software watchdog judges, as before. A healthy machine costs one NMI per busy CPU per second,
    /// a few MSR accesses each.</para>
    /// <para>Safe in any context: the NMI path reads and writes only this class's statics (none with an initializer, so no
    /// class constructor runs there, A9's rule) and its CPU's own slot (made at <see cref="Start"/>, never freed), the
    /// counter's MSRs and its local APIC; it allocates nothing and takes no lock. Only the reset path logs, through the
    /// log's bounded lock, as the panic and the hang dump do.</para>
    /// <para>It stands aside during a panic (which resets a guarded boot itself), once the software watchdog fired, and once a
    /// reset began (<see cref="Platform.HardwareWatchdog.ResetBackstopArmed"/>). It cannot see a CPU halted with interrupts
    /// off (no cycles, no NMI), nor a memory fabric that stalls: a load that never completes holds its CPU short of the
    /// instruction boundary where an NMI is taken. Nor can it end a reset way that hangs inside firmware's SMI handler,
    /// where every CPU is held in SMM.</para>
    /// <para><c>watchdog.nmi=off</c> leaves it off, for the tier that proves the hardware watchdog's own reset.</para>
    /// </remarks>
    internal static unsafe partial class Watchdog
    {
        /// <summary>One CPU's NMI check; written by that CPU alone.</summary>
        private struct NmiBeat
        {
            public int Armed;
            public int InterruptsOn;
            public ulong Count;
            /// <summary>The TSC at its last counter NMI, and what that NMI interrupted.</summary>
            public ulong At, Rip;
            /// <summary>Until this TSC an NMI without an overflow is the last overflow's own, late.</summary>
            public ulong LateUntil;
        }

        private const ulong InterruptFlag = 1UL << 9;

        private static NmiBeat* s_nmi;
        /// <summary>Unhalted cycles between a CPU's NMIs; 0 while the NMI check is off.</summary>
        private static ulong s_nmiCycles;
        private static int s_nmiArmedCpus;
        /// <summary>Why the NMI check is off, for the shell; null before <see cref="Start"/>.</summary>
        private static string s_nmiOff;

        /// <summary>From <see cref="Start"/>, before the timeout is set: every CPU arms its counter in its next timer interrupt.</summary>
        private static void StartNmiCheck()
        {
            string unavailable = CommandLine.HasFlag("watchdog.nmi=off") ? "off (watchdog.nmi=off)" : CycleCounterNmi.Unavailable();
            if (unavailable != null)
            {
                s_nmiOff = unavailable;
                Log.Write("watchdog: NMI check: ");
                Log.Write(unavailable);
                Log.WriteLine("; every CPU stuck with interrupts off is left to the hardware watchdog");
                return;
            }
            s_nmi = (NmiBeat*)Memory.NativeHeap.AllocateZeroed((ulong)(Scheduler.MaxCpus * sizeof(NmiBeat)));
            ulong found = CycleCounterNmi.FoundSelect();
            Log.Write("watchdog: NMI check: each CPU's core performance counter 0 raises an NMI every ");
            Log.WriteDecimal(Tsc.Frequency / 1_000_000);
            Log.Write(" million unhalted cycles");
            Log.Write(CycleCounterNmi.GlobalControlled ? " (PerfMonV2)" : "");
            if (found != 0)
            {
                Log.Write("; firmware left PerfEvtSel0 at ");
                Log.WriteHexShort(found);
                Log.Write(", taken over");
            }
            Log.WriteLine("; no watchdog check for the timeout resets the machine");
            Volatile.Write(ref s_nmiCycles, Tsc.Frequency);
        }

        /// <summary>Each timer interrupt while the watchdog is on: arms this CPU's counter the first time.</summary>
        /// <remarks>The counter is armed before the local APIC routes it to an NMI: one firmware left counting delivers nothing before its slot says armed.</remarks>
        private static void ArmNmiCheckOnThisCpu()
        {
            ulong cycles = Volatile.Read(ref s_nmiCycles);
            if (cycles == 0)
                return;
            NmiBeat* mine = &s_nmi[PerCpu.This->Index];
            if (mine->Armed != 0)
                return;
            CycleCounterNmi.Arm(cycles);
            mine->Armed = 1;
            LocalApic.RoutePerformanceCounterToNmi();
            int armed = Interlocked.Increment(ref s_nmiArmedCpus);
            if (armed != Scheduler.CpuCount)
                return;
            Log.Write("watchdog: NMI check armed on ");
            Log.WriteDecimal((ulong)armed);
            Log.Write(" of ");
            Log.WriteDecimal((ulong)Scheduler.CpuCount);
            Log.WriteLine(" CPUs");
        }

        /// <summary>Before a reload's jump, on every CPU: its counter stops, so no NMI reaches the new nucleus before it arms its own.</summary>
        public static void StopNmiCheckOnThisCpu()
        {
            if (s_nmi != null && s_nmi[PerCpu.This->Index].Armed != 0)
                CycleCounterNmi.Stop();
        }

        /// <summary>
        /// First in every NMI (<see cref="ThreadDump"/>'s handler): takes this CPU's counter overflow, if it is one, and runs
        /// the check, which does not return when it resets the machine.
        /// </summary>
        public static NmiSource TakeNmi(InterruptFrame* frame)
        {
            ulong cycles = Volatile.Read(ref s_nmiCycles);
            if (cycles == 0)
                return NmiSource.Other;
            NmiBeat* mine = &s_nmi[PerCpu.This->Index];
            if (mine->Armed == 0)
                return NmiSource.Other;
            ulong now = Tsc.Now;
            if (!CycleCounterNmi.TakeOverflow(cycles))
                return now < mine->LateUntil ? NmiSource.LateCounter : NmiSource.Other;
            LocalApic.RoutePerformanceCounterToNmi();
            mine->Count++;
            mine->Rip = frame->Rip;
            mine->InterruptsOn = (frame->Rflags & InterruptFlag) != 0 ? 1 : 0;
            Volatile.Write(ref mine->At, now);
            CheckFromNmi(frame, now);
            return NmiSource.Counter;
        }

        /// <summary>Last in an NMI that returns: after a counter's, the late-arrival window opens.</summary>
        public static void NmiEnding(NmiSource source)
        {
            if (source == NmiSource.Counter)
                s_nmi[PerCpu.This->Index].LateUntil = Tsc.Now + WatchdogPolicy.LateCounterNmiMilliseconds * (Tsc.Frequency / 1000);
        }

        private static void CheckFromNmi(InterruptFrame* frame, ulong now)
        {
            ulong timeout = Volatile.Read(ref s_timeout);
            if (timeout == 0 || Volatile.Read(ref s_fired) != 0 || Panic.InProgress || Platform.HardwareWatchdog.ResetBackstopArmed)
                return;
            ulong checkedAt = Volatile.Read(ref s_checkedAt);
            if (Late(checkedAt, now, timeout))
                FireFromNmi(frame, now, checkedAt);
        }

        /// <summary>The software watchdog's <see cref="Fire"/>, from an NMI: its first line, the record's cause, names the NMI check.</summary>
        /// <remarks>The log goes straight out: no CPU will drain the ring.</remarks>
        private static void FireFromNmi(InterruptFrame* frame, ulong now, ulong checkedAt)
        {
            if (Interlocked.Exchange(ref s_fired, 1) != 0)
                return;
            Log.BeginDirect();
            ulong position = Log.HistoryEnd;
            Log.Write("watchdog: NMI check: no CPU has run the watchdog's check for ");
            Log.WriteDecimal(Tsc.TicksToNanoseconds(now - checkedAt) / 1_000_000);
            Log.Write(" ms, every CPU stuck with interrupts off; cpu ");
            Log.WriteDecimal((ulong)PerCpu.This->Index);
            Log.Write(" resets the machine, ");
            Log.WriteDecimal(Tsc.NanosecondsSinceBoot / 1_000_000);
            Log.WriteLine(" ms after boot");
            ulong stuck = 2 * PeriodNanoseconds * Tsc.Frequency / 1_000_000_000;
            int cpus = Scheduler.CpuCount;
            for (int i = 0; i < cpus; i++)
                ReportLateCpu(i, now, stuck);
            ThreadDump.DumpEveryCpu(frame);
            BootRecord.Fail(BootCause.Watchdog, position);
            Platform.Machine.Reboot();
        }

        /// <summary>
        /// A CPU whose timer is more than <paramref name="late"/> behind, for both watchdogs' reports: with the NMI check
        /// armed, also what its own last counter NMI found, which tells a CPU spinning with interrupts off from a halted one.
        /// </summary>
        private static void ReportLateCpu(int index, ulong now, ulong late)
        {
            ulong beat = Volatile.Read(ref s_beats.At[index]);
            if (!Late(beat, now, late))
                return;
            Log.Write("watchdog: cpu ");
            Log.WriteDecimal((ulong)index);
            Log.Write(" has taken no timer interrupt for ");
            Log.WriteDecimal(Tsc.TicksToNanoseconds(now - beat) / 1_000_000);
            Log.Write(" ms");
            if (Volatile.Read(ref s_nmiCycles) == 0)
            {
                Log.WriteChar('\n');
                return;
            }
            NmiBeat* nmi = &s_nmi[index];
            ulong nmiAt = Volatile.Read(ref nmi->At);
            if (nmiAt <= beat || nmiAt > now)
            {
                Log.WriteLine("; no NMI since (halted, or its counter not armed)");
                return;
            }
            Log.Write("; its NMI ");
            Log.WriteDecimal(Tsc.TicksToNanoseconds(now - nmiAt) / 1_000_000);
            Log.Write(nmi->InterruptsOn == 0 ? " ms ago found interrupts off, at rip " : " ms ago found interrupts on, at rip ");
            Log.WriteHex(nmi->Rip);
            Log.WriteChar('\n');
        }

        /// <summary>For the shell's <c>watchdog</c>: on how many CPUs the check is armed, and each one's NMIs so far.</summary>
        private static string NmiCheckState()
        {
            if (Volatile.Read(ref s_nmiCycles) == 0)
                return "nmi check: " + (s_nmiOff ?? "off");
            int cpus = Scheduler.CpuCount;
            string text = "nmi check: armed on " + Volatile.Read(ref s_nmiArmedCpus).ToString() + " of " + cpus.ToString() + " CPUs, NMIs per CPU";
            for (int i = 0; i < cpus; i++)
                text += " " + s_nmi[i].Count.ToString();
            return text;
        }
    }
}
