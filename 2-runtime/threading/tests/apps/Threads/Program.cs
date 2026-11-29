using System;
using System.Threading;

namespace OsNet.Apps.Threads
{
    /// <summary>Exit code 0 when every check holds; otherwise the number of the first failing check.</summary>
    public static class Program
    {
        private static int s_shared;
        private static readonly object s_gate = new object();

        public static int Main()
        {
            if (StartAndJoin() != 4 * 1000)
                return 1;
            if (Locked() != 4 * 500)
                return 2;
            if (ThreadIdentity() != 1)
                return 3;
            return 0;
        }

        /// <summary>Four threads increment a counter atomically; Join waits for each.</summary>
        public static int StartAndJoin()
        {
            int counter = 0;
            var threads = new Thread[4];
            for (int i = 0; i < threads.Length; i++)
            {
                threads[i] = new Thread(() =>
                {
                    for (int n = 0; n < 1000; n++)
                        Interlocked.Increment(ref counter);
                });
                threads[i].Start();
            }
            foreach (Thread thread in threads)
                thread.Join();
            return counter;
        }

        /// <summary>Four threads update shared state under <c>lock</c> (Monitor), yielding inside the critical section.</summary>
        public static int Locked()
        {
            s_shared = 0;
            var threads = new Thread[4];
            for (int i = 0; i < threads.Length; i++)
            {
                threads[i] = new Thread(() =>
                {
                    for (int n = 0; n < 500; n++)
                    {
                        lock (s_gate)
                        {
                            int value = s_shared;
                            if ((n & 63) == 0)
                                Thread.Yield();
                            s_shared = value + 1;
                        }
                    }
                });
                threads[i].Start();
            }
            foreach (Thread thread in threads)
                thread.Join();
            return s_shared;
        }

        /// <summary>A started thread sees itself as Thread.CurrentThread, distinct from the starting thread.</summary>
        public static int ThreadIdentity()
        {
            Thread self = Thread.CurrentThread;
            Thread seen = null;
            var thread = new Thread(() => seen = Thread.CurrentThread);
            thread.Start();
            thread.Join();
            return seen == thread && seen != self && thread.ManagedThreadId != self.ManagedThreadId ? 1 : 0;
        }

        /// <summary>A thread asking for 1 MiB of stack can use more than the 256 KiB default.</summary>
        public static int LargeStack()
        {
            int touched = 0;
            var thread = new Thread(() => touched = TouchStack(), maxStackSize: 1024 * 1024);
            thread.Start();
            thread.Join();
            return touched;
        }

        private static int TouchStack()
        {
            Span<byte> buffer = stackalloc byte[640 * 1024];
            int touched = 0;
            for (int i = 0; i < buffer.Length; i += 4096, touched++)
                buffer[i] = 1;
            return touched;
        }

        /// <summary>The test kernel command line sets <c>app.OsNet.Tests.Answer=42</c>.</summary>
        public static int CommandLineAppContextData() => int.Parse((string)AppContext.GetData("OsNet.Tests.Answer"));
    }
}
