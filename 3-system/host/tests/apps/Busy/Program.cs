using System.Diagnostics;

namespace OsNet.Apps.Busy
{
    /// <summary>
    /// <c>busy MILLISECONDS THREADS MEBIBYTES HOLD_SECONDS</c>: THREADS threads of its own each spin for MILLISECONDS and
    /// allocate MEBIBYTES; then one pool work item does the same once; then it holds for HOLD_SECONDS, so its metrics can
    /// be read while it runs, and ends: at once when the host stops it (System Monitor's Stop, Desktop-Plan.md DT5).
    /// </summary>
    public static class Program
    {
        public static int Main(string[] args)
        {
            int milliseconds = args.Length > 0 ? int.Parse(args[0]) : 300;
            int threads = args.Length > 1 ? int.Parse(args[1]) : 2;
            int mebibytes = args.Length > 2 ? int.Parse(args[2]) : 8;
            int hold = args.Length > 3 ? int.Parse(args[3]) : 0;

            var workers = new Thread[threads];
            for (int i = 0; i < threads; i++)
            {
                workers[i] = new Thread(() => Work(milliseconds, mebibytes)) { Name = "busy " + i };
                workers[i].Start();
            }
            foreach (Thread worker in workers)
                worker.Join();
            using (var done = new ManualResetEventSlim())
            {
                // Not Task.Run(...).Wait(): a wait may run a task not yet started inline, on this thread.
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    Work(milliseconds, mebibytes);
                    done.Set();
                });
                done.Wait();
            }
            Console.WriteLine($"busy: {threads} threads and a pool work item, {milliseconds} ms and {mebibytes} MiB each; holding {hold} s");
            bool stopped = OsNet.Runtime.App.Current?.Stopping.WaitHandle.WaitOne(hold * 1000) ?? false;
            if (stopped)
                Console.WriteLine("busy: stopped by the host");
            return 0;
        }

        private static long s_sink;
        private static byte[] s_last;

        private static void Work(int milliseconds, int mebibytes)
        {
            const int Block = 16 * 1024;
            long blocks = (long)mebibytes * 1024 * 1024 / Block;
            var watch = Stopwatch.StartNew();
            long spins = 0;
            for (long i = 0; i < blocks; i++)
                Volatile.Write(ref s_last, new byte[Block]);
            while (watch.ElapsedMilliseconds < milliseconds)
                spins++;
            Interlocked.Add(ref s_sink, spins);
        }
    }
}
