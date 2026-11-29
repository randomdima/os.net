namespace OsNet.Apps.Smoke
{
    /// <summary>Exit code 0 when every check holds; otherwise the number of the first failing check.</summary>
    public static class Program
    {
        public static int Main()
        {
            if (Fibonacci(20) != 6765)
                return 1;
            if (SumOfSquares(100) != 338350)
                return 2;
            if (Collatz(27) != 111)
                return 3;
            return 0;
        }

        public static int Fibonacci(int n) => n < 2 ? n : Fibonacci(n - 1) + Fibonacci(n - 2);

        public static long SumOfSquares(int n)
        {
            long total = 0;
            for (int i = 1; i <= n; i++)
                total += Square(i);
            return total;
        }

        private static long Square(int x) => (long)x * x;

        /// <summary>Steps for <paramref name="start"/> to reach 1 under the Collatz map.</summary>
        public static int Collatz(long start)
        {
            int steps = 0;
            for (long n = start; n != 1; steps++)
                n = (n & 1) == 0 ? n / 2 : 3 * n + 1;
            return steps;
        }
    }
}
