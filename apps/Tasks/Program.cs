using System;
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
            if (AsyncShapes() != 0)
                return 5;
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

        /// <summary>
        /// Runtime-async (this app is compiled with <c>runtime-async=on</c>): awaits that suspend and resume on
        /// pool threads, ValueTask, a generic async method, exceptions across awaits, a deep await chain.
        /// 0 when all hold, else the number of the first failing check.
        /// </summary>
        public static int AsyncShapes() => AsyncShapesAsync().GetAwaiter().GetResult();

        private static async Task<int> AsyncShapesAsync()
        {
            if (await AddLaterAsync(40, 2) != 42)
                return 1;
            if (await IdentityAsync("os.net") != "os.net")
                return 2;
            try
            {
                await ThrowLaterAsync();
                return 3;
            }
            catch (InvalidOperationException e) when (e.Message == "after await")
            {
            }
            if (await ChainAsync(50) != 50)
                return 4;
            long sum = 0;
            for (int i = 0; i < 20; i++)
                sum += await SquareAsync(i);
            if (sum != 2470)
                return 5;
            return 0;
        }

        private static async ValueTask<int> AddLaterAsync(int a, int b)
        {
            await Task.Delay(1);
            return a + b;
        }

        private static async Task<T> IdentityAsync<T>(T value)
        {
            await Task.Yield();
            return value;
        }

        private static async Task ThrowLaterAsync()
        {
            await Task.Yield();
            throw new InvalidOperationException("after await");
        }

        private static async Task<int> ChainAsync(int depth)
        {
            if (depth == 0)
                return 0;
            if (depth % 10 == 0)
                await Task.Yield();
            return 1 + await ChainAsync(depth - 1);
        }

        private static async ValueTask<long> SquareAsync(int value)
        {
            if ((value & 3) == 0)
                await Task.Yield();
            return (long)value * value;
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
