using System;
using System.Threading;
using System.Threading.Tasks;

namespace OsNet.Apps.Fault
{
    /// <summary>
    /// Fails on purpose: on the main thread (no argument), on a thread of its own (<c>thread</c>) or on a thread-pool
    /// worker (<c>pool</c>). Each ends the app with 255 (Tech-Debt C28); the failed thread unwinds first, and the pool
    /// keeps running other work.
    /// </summary>
    public static class Program
    {
        public static int Main(string[] args)
        {
            switch (args.Length == 0 ? "" : args[0])
            {
                case "thread":
                    var thread = new Thread(() => Fail(1)) { Name = "doomed" };
                    thread.Start();
                    thread.Join();
                    Console.WriteLine("fault: main thread continues after its thread failed");
                    return 3;
                case "pool":
                    using (var failing = new ManualResetEventSlim())
                    {
                        ThreadPool.QueueUserWorkItem(_ =>
                        {
                            failing.Set();
                            Fail(1);
                        });
                        failing.Wait();
                    }
                    Thread.Sleep(200);
                    bool ran = Task.Run(() => Thread.Sleep(100)).Wait(TimeSpan.FromSeconds(30));
                    Console.WriteLine(ran ? "fault: the pool still runs work" : "fault: the pool stopped");
                    return ran ? 4 : 1;
                default:
                    Console.WriteLine("fault: about to throw");
                    Fail(3);
                    return 0;
            }
        }

        private static void Fail(int depth)
        {
            if (depth == 0)
                throw new InvalidOperationException("deliberate failure");
            Fail(depth - 1);
        }
    }
}
