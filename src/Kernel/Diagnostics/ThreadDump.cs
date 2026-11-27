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

        public static void All()
        {
            Log.WriteLine("os.net: thread dump");
            Scheduler.ForEachThread(&One);
        }

        /// <remarks>
        /// A switched-out thread's saved frame (osnet_switch_context) is r15, r14, r13, r12, rbx, rbp, then the
        /// return address; its rbp starts the frame-pointer chain.
        /// </remarks>
        private static void One(ThreadControlBlock* thread)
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
            if (thread == Scheduler.Current || thread->State == ThreadState.Exited)
            {
                Log.WriteChar('\n');
                return;
            }
            Log.WriteLine(":");
            ulong* saved = (ulong*)thread->SavedRsp;
            Frame(saved[6]);
            ulong rbp = saved[5];
            for (int i = 0; i < MaxFrames && rbp >= thread->StackBottom && rbp + 16 <= thread->StackTop; i++)
            {
                ulong returnAddress = ((ulong*)rbp)[1];
                if (returnAddress == 0)
                    break;
                Frame(returnAddress);
                rbp = *(ulong*)rbp;
            }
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
