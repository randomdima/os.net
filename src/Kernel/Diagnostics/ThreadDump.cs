using OsNet.Kernel.Threading;

namespace OsNet.Kernel.Diagnostics
{
    /// <summary>
    /// Prints every other thread's state and frame-pointer stack (from its saved context), in the format
    /// tools/symbolize.sh resolves: for diagnosing hangs.
    /// </summary>
    internal static unsafe class ThreadDump
    {
        private const int MaxFrames = 24;

        /// <summary>Names code the kernel image's symbols do not cover (JIT-compiled methods); set by the execution engine.</summary>
        public static delegate*<ulong, string> DescribeCode;

        private const int MaxThreads = 512;

        /// <summary>One thread as the dump saw it, taken under the thread list's lock and printed after it.</summary>
        private struct Snapshot
        {
            public ulong Id;
            public ThreadRole Role;
            public ThreadState State;
            public WaitKind WaitKind;
            public bool Walked;
            public int FrameCount;
            public fixed ulong Frames[MaxFrames + 1];
        }

        private static Snapshot* s_snapshots;
        private static int s_count;
        private static int s_universe = -1;

        /// <remarks>
        /// Stacks are walked under the thread list's spinlock and named after it: naming a JIT-compiled frame takes the
        /// kernel lock, which is never taken under a spinlock.
        /// </remarks>
        public static void All() => Universe(-1);

        /// <summary>The threads of type universe <paramref name="universe"/> (-1: every thread).</summary>
        public static void Universe(int universe)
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
        /// return address; its rbp starts the frame-pointer chain.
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
            snapshot->FrameCount = 0;
            snapshot->Walked = thread != Scheduler.Current && thread->State != ThreadState.Exited;
            if (!snapshot->Walked)
                return;
            ulong* saved = (ulong*)thread->SavedRsp;
            snapshot->Frames[snapshot->FrameCount++] = saved[6];
            ulong rbp = saved[5];
            for (int i = 0; i < MaxFrames && rbp >= thread->StackBottom && rbp + 16 <= thread->StackTop; i++)
            {
                ulong returnAddress = ((ulong*)rbp)[1];
                if (returnAddress == 0)
                    break;
                snapshot->Frames[snapshot->FrameCount++] = returnAddress;
                rbp = *(ulong*)rbp;
            }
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
                Log.WriteChar('\n');
                return;
            }
            Log.WriteLine(":");
            for (int i = 0; i < snapshot->FrameCount; i++)
                Frame(snapshot->Frames[i]);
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

        private static void Frame(ulong address)
        {
            Log.Write("    at ");
            Log.WriteHex(address);
            string name = DescribeCode != null ? DescribeCode(address) : null;
            if (name != null)
            {
                Log.Write("  ");
                Log.Write(name);
            }
            Log.WriteChar('\n');
        }
    }
}
