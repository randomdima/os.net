using System.Threading;
using System.Threading.Tasks;

namespace OsNet.Apps.Tasks
{
    /// <summary>Exit code 0 when every check holds; otherwise the number of the first failing check.</summary>
    public static class Program
    {
        public static int Main()
        {
            if (TaskRun() != 42)
                return 1;
            if (WhenAll() != 4 * 250)
                return 2;
            if (AsyncAwait() != 3)
                return 3;
            if (Delay() != 1)
                return 4;
            return 0;
        }

        /// <summary>Task.Run on the thread pool, then Result.</summary>
        public static int TaskRun() => Task.Run(() => 6 * 7).Result;

        /// <summary>Several pool tasks incrementing a counter; Task.WaitAll.</summary>
        public static int WhenAll()
        {
            int counter = 0;
            var tasks = new Task[4];
            for (int i = 0; i < tasks.Length; i++)
            {
                tasks[i] = Task.Run(() =>
                {
                    for (int n = 0; n < 250; n++)
                        Interlocked.Increment(ref counter);
                });
            }
            Task.WaitAll(tasks);
            return counter;
        }

        /// <summary>An async method awaiting pool work twice; completion observed with Wait.</summary>
        public static int AsyncAwait() => CountAsync().GetAwaiter().GetResult();

        private static async Task<int> CountAsync()
        {
            int steps = 1;
            steps += await Task.Run(() => 1);
            await Task.Yield();
            steps += await Task.Run(() => 1);
            return steps;
        }

        /// <summary>Task.Delay (the timer queue) completes after roughly the requested time.</summary>
        public static int Delay()
        {
            long start = System.Environment.TickCount64;
            Task.Delay(50).Wait();
            long elapsed = System.Environment.TickCount64 - start;
            return elapsed >= 40 && elapsed < 2000 ? 1 : 0;
        }
    }
}
