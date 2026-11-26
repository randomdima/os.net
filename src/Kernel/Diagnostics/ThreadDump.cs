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
            Log.Write(" state ");
            Log.WriteDecimal((ulong)thread->State);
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
