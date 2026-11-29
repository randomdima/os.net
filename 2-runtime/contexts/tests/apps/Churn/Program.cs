namespace OsNet.Apps.Churn
{
    /// <summary>
    /// Uses what an app's load context owns, so that unloading it has something to reclaim: types and generic
    /// instantiations over them, statics (a 1 MiB array among them), compiled code, delegates and lambdas, interface
    /// dispatch, async state machines, a thread of its own, a finalizable object and exceptions.
    /// </summary>
    public static class Program
    {
        private static readonly byte[] s_ballast = new byte[1024 * 1024];
        private static readonly Dictionary<string, Item> s_items = new Dictionary<string, Item>();
        private static int s_finalized;

        public static async Task<int> Main(string[] args)
        {
            s_ballast[^1] = 1;
            for (int i = 0; i < 200; i++)
                s_items[$"item{i}"] = new Item(i, $"item{i}");
            List<IShape> shapes = s_items.Values.Select(item => item.Id % 2 == 0 ? (IShape)new Square(item.Id) : new Circle(item.Id)).ToList();
            double area = shapes.Sum(shape => shape.Area);
            Func<Item, bool> even = item => item.Id % 2 == 0;
            int evens = s_items.Values.Count(even);

            int fromThread = 0;
            var thread = new Thread(() => fromThread = Fibonacci(20));
            thread.Start();
            thread.Join();

            int awaited = await Compute(10);
            Track();
            GC.Collect();
            GC.WaitForPendingFinalizers();

            int caught = 0;
            try
            {
                throw new ChurnException("expected");
            }
            catch (ChurnException)
            {
                caught = 1;
            }
            bool ok = area > 0 && evens == 100 && fromThread == 6765 && awaited == 55 && caught == 1 && s_ballast[^1] == 1;
            return ok ? 0 : 1;
        }

        private static void Track() => _ = new Finalizable();

        private static async Task<int> Compute(int n)
        {
            await Task.Yield();
            return n <= 1 ? n : Fibonacci(n);
        }

        private static int Fibonacci(int n) => n <= 1 ? n : Fibonacci(n - 1) + Fibonacci(n - 2);

        private sealed record Item(int Id, string Name);

        private interface IShape
        {
            double Area { get; }
        }

        private sealed class Square(int side) : IShape
        {
            public double Area => side * side;
        }

        private sealed class Circle(int radius) : IShape
        {
            public double Area => Math.PI * radius * radius;
        }

        private sealed class Finalizable
        {
            ~Finalizable() => Interlocked.Increment(ref s_finalized);
        }

        private sealed class ChurnException(string message) : Exception(message);
    }
}
