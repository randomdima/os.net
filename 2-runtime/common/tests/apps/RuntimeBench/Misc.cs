using System;
using System.Linq;
using System.Threading;

namespace OsNet.Apps.RuntimeBench
{
    /// <summary>LINQ (delegates, interface enumerators, a small allocation per query), locks and exceptions, uncontended.</summary>
    public static class Misc
    {
        private static int[] s_ints = Array.Empty<int>();
        private static readonly object s_gate = new object();
        private static long s_counter;
        private static InvalidOperationException s_exception = new InvalidOperationException("benchmark");

        public static void Prepare()
        {
            var random = new Lcg(3);
            s_ints = new int[256];
            for (int i = 0; i < s_ints.Length; i++)
                s_ints[i] = random.Next() & 0xFFFF;
            s_exception = new InvalidOperationException("benchmark");
        }

        public static long WhereSum(int n)
        {
            int[] ints = s_ints;
            long sum = 0;
            for (int i = 0; i < n; i++)
                sum += ints.Where(x => (x & 1) == 0).Sum();
            return sum;
        }

        public static long Lock(int n)
        {
            object gate = s_gate;
            s_counter = 0;
            for (int i = 0; i < n; i++)
            {
                lock (gate)
                    s_counter += i;
            }
            return s_counter;
        }

        public static long InterlockedAdd(int n)
        {
            s_counter = 0;
            for (int i = 0; i < n; i++)
                Interlocked.Add(ref s_counter, i);
            return s_counter;
        }

        public static long ThrowCatch(int n)
        {
            long caught = 0;
            for (int i = 0; i < n; i++)
            {
                try
                {
                    Throw(i);
                }
                catch (InvalidOperationException)
                {
                    caught += i;
                }
            }
            return caught;
        }

        private static void Throw(int i)
        {
            if (i >= 0)
                throw s_exception;
        }
    }
}
