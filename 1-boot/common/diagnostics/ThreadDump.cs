using Interlocked = System.Threading.Interlocked;
using Volatile = System.Threading.Volatile;
using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Threading;
using OsNet.Kernel.Time;

namespace OsNet.Kernel.Diagnostics
{
    /// <summary>
    /// Prints every other thread's state and frame-pointer stack (from its saved context), in the format
    /// common/tools/qemu (Symbolizer) resolves: for diagnosing hangs. Two ways in: <see cref="Request"/> (Ctrl+\, the test watchdog)
    /// runs <see cref="All"/> on a thread of its own, which names JIT-compiled frames; an NMI (QEMU's monitor `nmi`, which
    /// common/tools/qemu and common/tests/system send when a run times out) prints raw frames and the scheduler's state from
    /// every CPU's NMI handler at once, so it works when no thread can run.
    /// </summary>
    internal static unsafe class ThreadDump
    {
        private const int MaxFrames = 24;

        private const int MaxThreads = 512;

        /// <summary>Self-IPI by which the NMI dump asks for <see cref="All"/>, from a context where setting an event is safe.</summary>
        private const byte RequestVector = 0xF4;

        /// <summary>One thread as the dump saw it, taken under the thread list's lock and printed after it.</summary>
        private struct Snapshot
        {
            public ulong Id;
            public ThreadRole Role;
            public ThreadState State;
            public WaitKind WaitKind;
            public bool Walked;
            public int Cpu;
            public int FrameCount;
            public fixed ulong Frames[MaxFrames + 1];
        }

        private static Snapshot* s_snapshots;
        private static int s_count;
        private static int s_universe = -1;
        private static KernelEvent s_requested;

        /// <summary>Starts the thread that serves <see cref="Request"/> and takes the NMI.</summary>
        public static void Initialize()
        {
            s_requested = new KernelEvent(autoReset: true);
            Scheduler.Create(&DumpOnRequest, null, joinable: false);
            s_snapshots = (Snapshot*)Memory.NativeHeap.Allocate((ulong)(MaxThreads * sizeof(Snapshot)));
            s_cpus = (CpuSnapshot*)Memory.NativeHeap.AllocateZeroed((ulong)(Scheduler.MaxCpus * sizeof(CpuSnapshot)));
            Interrupts.SetHandler(RequestVector, &OnRequestInterrupt);
            Interrupts.SetHandler(ExceptionVector.Nmi, &OnNmi);
        }

        /// <summary>Dumps every thread from the dump thread; safe in interrupt handlers.</summary>
        public static void Request() => s_requested?.Set();

        private static void DumpOnRequest(void* argument)
        {
            while (true)
            {
                s_requested.Wait();
                All();
            }
        }

        private static void OnRequestInterrupt(InterruptFrame* frame)
        {
            LocalApic.EndOfInterrupt();
            Request();
        }

        /// <remarks>
        /// Stacks are walked under the thread list's spinlock and named after it: naming a JIT-compiled frame takes the
        /// kernel lock, which is never taken under a spinlock.
        /// </remarks>
        public static void All() => Universe(-1);

        /// <summary>The threads of type universe <paramref name="universe"/> (-1: every thread).</summary>
        public static void Universe(int universe)
        {
            Log.BeginDirect();                                      // whatever else runs, the dump is seen
            try
            {
                UniverseCore(universe);
            }
            finally
            {
                Log.EndDirect();
            }
        }

        private static void UniverseCore(int universe)
        {
            Log.WriteLine("os.net: thread dump");
            s_universe = universe;
            if (s_snapshots == null)
                s_snapshots = (Snapshot*)Memory.NativeHeap.Allocate((ulong)(MaxThreads * sizeof(Snapshot)));
            s_count = 0;
            Scheduler.ForEachThread(&Take);
            for (int i = 0; i < s_count; i++)
                Print(&s_snapshots[i]);
        }

        /// <remarks>
        /// A switched-out thread's saved frame (osnet_switch_context) is r15, r14, r13, r12, rbx, rbp, then the
        /// return address; its rbp starts the frame-pointer chain. A thread running on another CPU has no saved frame.
        /// </remarks>
        private static void Take(ThreadControlBlock* thread)
        {
            if (s_count == MaxThreads || s_universe >= 0 && thread->UniverseId != s_universe)
                return;
            Snapshot* snapshot = &s_snapshots[s_count++];
            snapshot->Id = thread->Id;
            snapshot->Role = thread->Role;
            snapshot->State = thread->State;
            snapshot->WaitKind = thread->WaitKind;
            snapshot->Cpu = thread->Cpu;
            snapshot->FrameCount = 0;
            snapshot->Walked = thread != Scheduler.Current && thread->State != ThreadState.Exited && Volatile.Read(ref thread->OnCpu) == 0;
            if (snapshot->Walked)
                snapshot->FrameCount = WalkSaved(thread, snapshot->Frames, MaxFrames + 1);
        }

        private static int WalkSaved(ThreadControlBlock* thread, ulong* frames, int capacity)
        {
            ulong* saved = (ulong*)thread->SavedRsp;
            if (saved == null || (ulong)saved < thread->StackBottom || (ulong)(saved + 7) > thread->StackTop)
                return 0;
            frames[0] = saved[6];
            return 1 + FrameChain.Walk(saved[5], thread->StackBottom, thread->StackTop, frames + 1, capacity - 1);
        }

        private static void Print(Snapshot* snapshot)
        {
            Log.Write("  thread ");
            Log.WriteDecimal(snapshot->Id);
            Log.Write(" ");
            Log.Write(Name(snapshot->Role));
            Log.Write(" ");
            Log.Write(Name(snapshot->State));
            if (snapshot->WaitKind != WaitKind.None)
            {
                Log.Write(" (");
                Log.Write(Name(snapshot->WaitKind));
                Log.Write(")");
            }
            if (!snapshot->Walked)
            {
                if (snapshot->State == ThreadState.Running)
                {
                    Log.Write(" on cpu ");
                    Log.WriteDecimal((ulong)snapshot->Cpu);
                }
                Log.WriteChar('\n');
                return;
            }
            Log.WriteLine(":");
            for (int i = 0; i < snapshot->FrameCount; i++)
                Frame(snapshot->Frames[i], name: true);
        }

        public static string Name(ThreadRole role) => role switch
        {
            ThreadRole.Nucleus => "nucleus",
            ThreadRole.App => "app",
            ThreadRole.PoolWorker => "pool-worker",
            ThreadRole.PoolGate => "pool-gate",
            ThreadRole.PoolCompensation => "pool-compensation",
            ThreadRole.Timer => "timer",
            ThreadRole.SocketEngine => "socket-engine",
            ThreadRole.Driver => "driver",
            ThreadRole.Service => "service",
            ThreadRole.Idle => "idle",
            _ => "?",
        };

        public static string Name(WaitKind kind) => kind switch
        {
            WaitKind.IdlePark => "idle park",
            WaitKind.UserBlock => "blocked",
            WaitKind.Sleep => "sleep",
            WaitKind.Io => "I/O",
            _ => "none",
        };

        private static string Name(ThreadState state) => state switch
        {
            ThreadState.Ready => "ready",
            ThreadState.Running => "running",
            ThreadState.Sleeping => "sleeping",
            ThreadState.Blocked => "blocked",
            ThreadState.Exited => "exited",
            _ => "?",
        };

        private static void Frame(ulong address, bool name)
        {
            Log.Write("    at ");
            Log.WriteHex(address);
            string described = name && FrameChain.DescribeCode != null ? FrameChain.DescribeCode(address) : null;
            if (described != null)
            {
                Log.Write("  ");
                Log.Write(described);
            }
            Log.WriteChar('\n');
        }

        // ---- The NMI dump ----

        /// <summary>What each CPU's NMI handler saw on its own CPU, for the reporting CPU to print.</summary>
        private struct CpuSnapshot
        {
            public ThreadControlBlock* Thread;
            public ulong Rip, Rbp, Rsp, Rflags;
            public int InterruptNesting, SpinLockDepth, KernelLockDepth;
            public uint TimerCount, LvtTimer, TaskPriority;
            public fixed uint InService[8];
            public fixed uint Requested[8];
            public int HandlingVector, LastEntered, LastAcknowledged;
            public ulong LastEnteredAt, LastAcknowledgedAt, LastAcknowledgedBy, ExternalEntries, Acknowledgements;
            public int Generation;
        }

        private const ulong ArrivalWaitNanoseconds = 100_000_000;
        private const ulong ReportWaitNanoseconds = 10_000_000_000;
        /// <summary>A timed wait this far past its deadline means its CPU's timer is not firing.</summary>
        private const ulong OverdueNanoseconds = 1_000_000_000;

        private static CpuSnapshot* s_cpus;
        private static int s_reporter;
        private static int s_arrived;
        /// <summary>Bumped when a report ends; a CPU waits for the report it arrived for.</summary>
        private static int s_generation;
        /// <summary>The index + 1 of the CPU whose <see cref="DumpEveryCpu"/> sent its NMIs, until its report ends.</summary>
        private static int s_dumpBy;

        /// <remarks>
        /// <para>The watchdog's NMI check takes its counter's NMIs first (<see cref="Watchdog.TakeNmi"/>); they dump nothing
        /// unless another CPU's dump wants this CPU, and halt nothing during a panic's report, which may need the kernel lock
        /// a CPU holds, unless the report is done and its NMI may have merged with theirs.</para>
        /// <para>Every CPU gets QEMU's `nmi` at once. Each records its own frame and local APIC, the first to arrive reports, the
        /// others wait until it is done, so nothing moves while it reads. NMI context: no lock but the log's bounded one, no
        /// allocation, raw frames only; it then asks for <see cref="All"/> by a self-IPI, which names JIT-compiled frames
        /// if threads still run. A panic's NMI to the other CPUs halts them as before.</para>
        /// </remarks>
        private static void OnNmi(InterruptFrame* frame)
        {
            NmiSource source = Watchdog.TakeNmi(frame);
            if (Panic.InProgress)
            {
                if (source == NmiSource.Other || Panic.HaltingOthers && !Panic.ReportingHere)
                    Panic.Interrupt(frame);
                return;
            }
            if (source == NmiSource.Other || DumpWants(PerCpu.This->Index))
                Dump(frame);
            Watchdog.NmiEnding(source);
        }

        /// <summary>
        /// Whether a dump another CPU started waits for this one: an NMI of the watchdog's counter may have carried its IPI
        /// too (two NMIs pending become one).
        /// </summary>
        private static bool DumpWants(int index)
        {
            int by = Volatile.Read(ref s_dumpBy);
            return by != 0 && by != index + 1;
        }

        private static void Dump(InterruptFrame* frame)
        {
            if (s_cpus == null)
                Panic.Interrupt(frame);
            PerCpu* cpu = PerCpu.This;
            CpuSnapshot* mine = &s_cpus[cpu->Index];
            int generation = Volatile.Read(ref s_generation);
            mine->Thread = cpu->CurrentThread;
            mine->Rip = frame->Rip;
            mine->Rbp = frame->Rbp;
            mine->Rsp = frame->Rsp;
            mine->Rflags = frame->Rflags;
            mine->InterruptNesting = cpu->InterruptNesting - 1;
            mine->SpinLockDepth = cpu->SpinLockDepth;
            mine->KernelLockDepth = cpu->KernelLockDepth;
            LocalApic.ReadState(mine->InService, mine->Requested, out mine->TimerCount, out mine->LvtTimer, out mine->TaskPriority);
            mine->HandlingVector = cpu->HandlingVector;
            mine->LastEntered = cpu->LastEntered;
            mine->LastEnteredAt = cpu->LastEnteredAt;
            mine->LastAcknowledged = cpu->LastAcknowledged;
            mine->LastAcknowledgedAt = cpu->LastAcknowledgedAt;
            mine->LastAcknowledgedBy = cpu->LastAcknowledgedBy;
            mine->ExternalEntries = cpu->ExternalEntries;
            mine->Acknowledgements = cpu->Acknowledgements;
            Volatile.Write(ref mine->Generation, generation + 1);
            Interlocked.Increment(ref s_arrived);

            if (Interlocked.CompareExchange(ref s_reporter, cpu->Index + 1, 0) != 0)
            {
                ulong giveUp = Tsc.NanosecondsSinceBoot + ReportWaitNanoseconds;
                while (Volatile.Read(ref s_generation) == generation && Tsc.NanosecondsSinceBoot < giveUp)
                    Cpu.Pause();
                return;
            }

            ulong arrivalDeadline = Tsc.NanosecondsSinceBoot + ArrivalWaitNanoseconds;
            while (Volatile.Read(ref s_arrived) < Scheduler.CpuCount && Tsc.NanosecondsSinceBoot < arrivalDeadline)
                Cpu.Pause();
            Report(cpu->Index, generation + 1);
            Volatile.Write(ref s_dumpBy, 0);
            Volatile.Write(ref s_arrived, 0);
            Volatile.Write(ref s_reporter, 0);
            Interlocked.Increment(ref s_generation);
            LocalApic.SendToSelf(RequestVector);
        }

        /// <summary>
        /// The NMI hang dump from a handler on this CPU (the watchdog): the others get an NMI, this one joins with the frame
        /// it interrupted. Returns once the report is written.
        /// </summary>
        public static void DumpEveryCpu(InterruptFrame* frame)
        {
            if (s_cpus == null)
                return;
            Volatile.Write(ref s_dumpBy, PerCpu.This->Index + 1);
            LocalApic.SendNmiToOthers();
            Dump(frame);
        }

        private static void Report(int reporter, int generation)
        {
            Log.BeginDirect();                                      // never ended: the machine is about to be stopped or looked at
            ulong now = Tsc.NanosecondsSinceBoot;
            Log.Write("os.net: NMI hang dump: cpu ");
            Log.WriteDecimal((ulong)reporter);
            Log.Write(" reports, ");
            Log.WriteDecimal((ulong)Volatile.Read(ref s_arrived));
            Log.Write(" of ");
            Log.WriteDecimal((ulong)Scheduler.CpuCount);
            Log.Write(" CPUs in, ");
            Log.WriteDecimal(now / 1_000_000);
            Log.WriteLine(" ms since boot");
            for (int i = 0; i < Scheduler.CpuCount; i++)
                ReportCpu(i, generation);
            Scheduler.DumpUnlocked(now, OverdueNanoseconds, out int missing, out int overdue);
            PoolScheduling.DumpUnlocked();
            int threads = 0;
            for (ThreadControlBlock* thread = Scheduler.FirstLiveUnlocked; thread != null && threads < 4 * MaxThreads; thread = thread->NextLive, threads++)
                ReportThread(thread, now, generation);
            Log.Write("os.net: NMI hang dump ends: ");
            Log.WriteDecimal((ulong)threads);
            Log.Write(" threads, ");
            Log.WriteDecimal((ulong)missing);
            Log.Write(" timed waits missing from their CPU's list, ");
            Log.WriteDecimal((ulong)overdue);
            Log.WriteLine(" overdue by over 1 s");
        }

        private static void ReportCpu(int index, int generation)
        {
            CpuSnapshot* cpu = &s_cpus[index];
            Log.Write("  cpu ");
            Log.WriteDecimal((ulong)index);
            if (Volatile.Read(ref cpu->Generation) != generation)
            {
                Log.WriteLine(": took no NMI");
                return;
            }
            Log.Write(": thread ");
            Log.WriteDecimal(cpu->Thread != null ? cpu->Thread->Id : 0);
            Log.Write(" rip ");
            Log.WriteHex(cpu->Rip);
            Log.Write((cpu->Rflags & (1 << 9)) != 0 ? " IF=1" : " IF=0");
            Log.Write(" nesting ");
            Log.WriteDecimal((ulong)cpu->InterruptNesting);
            Log.Write(" spinlocks ");
            Log.WriteDecimal((ulong)cpu->SpinLockDepth);
            Log.Write(" kernel-lock ");
            Log.WriteDecimal((ulong)cpu->KernelLockDepth);
            Log.Write(" apic-timer ");
            Log.WriteDecimal(cpu->TimerCount);
            Log.Write((cpu->LvtTimer & (1 << 16)) != 0 ? " (masked)" : "");
            Log.Write(" tpr ");
            Log.WriteDecimal(cpu->TaskPriority);
            WriteVectors(" in-service", cpu->InService);
            WriteVectors(" requested", cpu->Requested);
            Log.WriteChar('\n');
            ulong ticks = Tsc.Now;
            Log.Write("    handling ");
            Log.WriteHex((ulong)cpu->HandlingVector);
            Log.Write(" last-entered ");
            Log.WriteHex((ulong)cpu->LastEntered);
            WriteAgo(ticks, cpu->LastEnteredAt);
            Log.Write(" last-eoi ");
            Log.WriteHex((ulong)cpu->LastAcknowledged);
            Log.Write(cpu->LastAcknowledged == 0 && cpu->Acknowledgements != 0 ? " (thread level)" : "");
            Log.Write(" by thread ");
            Log.WriteDecimal(cpu->LastAcknowledgedBy);
            WriteAgo(ticks, cpu->LastAcknowledgedAt);
            Log.Write(" entries ");
            Log.WriteDecimal(cpu->ExternalEntries);
            Log.Write(" eois ");
            Log.WriteDecimal(cpu->Acknowledgements);
            Log.WriteChar('\n');
        }

        private static void WriteAgo(ulong now, ulong then)
        {
            Log.Write(" (");
            Log.WriteDecimal(then == 0 || then > now ? 0 : Tsc.TicksToNanoseconds(now - then) / 1_000_000);
            Log.Write(" ms ago)");
        }

        private static void WriteVectors(string label, uint* bits)
        {
            Log.Write(label);
            bool any = false;
            for (int vector = 0; vector < 256; vector++)
            {
                if ((bits[vector / 32] & (1u << (vector % 32))) == 0)
                    continue;
                Log.Write(any ? "," : " ");
                Log.WriteHex((ulong)vector);
                any = true;
            }
            if (!any)
                Log.Write(" none");
        }

        private static void ReportThread(ThreadControlBlock* thread, ulong now, int generation)
        {
            Log.Write("  thread ");
            Log.WriteDecimal(thread->Id);
            Log.Write(" ");
            Log.Write(Name(thread->Role));
            Log.Write(" ");
            Log.Write(Name(thread->State));
            if (thread->WaitKind != WaitKind.None)
            {
                Log.Write(" (");
                Log.Write(Name(thread->WaitKind));
                Log.Write(")");
            }
            Log.Write(" cpu ");
            Log.WriteDecimal((ulong)thread->Cpu);
            if (thread->WaitState != 0)
                Log.Write(thread->WaitState == 1 ? " waiting" : " claimed");
            if (thread->WaitingOn != null)
                Log.Write(" queued");
            if (thread->Sleeping)
            {
                Log.Write(" timed on cpu ");
                Log.WriteDecimal((ulong)thread->SleeperCpu);
                Log.Write(" ");
                WriteRelativeMilliseconds(thread->Deadline, now);
            }
            if (thread->CountedBlocked)
                Log.Write(" counted-blocked");
            if (thread->State == ThreadState.Exited)
            {
                Log.WriteChar('\n');
                return;
            }
            Log.WriteLine(":");

            ulong* frames = stackalloc ulong[MaxFrames + 1];
            int count;
            int running = RunningOn(thread, generation);
            if (running >= 0)
            {
                CpuSnapshot* cpu = &s_cpus[running];
                Log.Write("    in ");
                Log.WriteHex(cpu->Rip);
                Log.WriteChar('\n');
                count = FrameChain.Walk(cpu->Rbp, thread->StackBottom, thread->StackTop, frames, MaxFrames);
            }
            else if (Volatile.Read(ref thread->OnCpu) != 0)
            {
                Log.WriteLine("    (on a CPU that took no NMI)");
                return;
            }
            else
            {
                count = WalkSaved(thread, frames, MaxFrames + 1);
            }
            for (int i = 0; i < count; i++)
                Frame(frames[i], name: false);
        }

        private static int RunningOn(ThreadControlBlock* thread, int generation)
        {
            for (int i = 0; i < Scheduler.CpuCount; i++)
            {
                if (s_cpus[i].Thread == thread && Volatile.Read(ref s_cpus[i].Generation) == generation)
                    return i;
            }
            return -1;
        }

        /// <summary>"+12 ms" or "-3 ms": <paramref name="when"/> relative to <paramref name="now"/>.</summary>
        internal static void WriteRelativeMilliseconds(ulong when, ulong now)
        {
            if (when == ulong.MaxValue)
            {
                Log.Write("never");
                return;
            }
            Log.Write(when >= now ? "+" : "-");
            Log.WriteDecimal((when >= now ? when - now : now - when) / 1_000_000);
            Log.Write(" ms");
        }
    }
}
