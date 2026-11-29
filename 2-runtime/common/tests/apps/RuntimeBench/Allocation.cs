using System.Collections.Generic;

namespace OsNet.Apps.RuntimeBench
{
    public sealed class Pair
    {
        public readonly long A;
        public readonly long B;

        public Pair(long a, long b)
        {
            A = a;
            B = b;
        }
    }

    /// <summary>
    /// Objects stored into a long-lived array, so they escape (no stack allocation) and every store goes through the
    /// card-marking write barrier; collections are part of the cost.
    /// </summary>
    public static class Allocation
    {
        private const int Kept = 1024;
        private static readonly object[] s_kept = new object[Kept];

        public static long SmallObject(int n)
        {
            object[] kept = s_kept;
            long sum = 0;
            for (int i = 0; i < n; i++)
            {
                var pair = new Pair(i, sum);
                kept[i & (Kept - 1)] = pair;
                sum += pair.A & 1;
            }
            return sum;
        }

        public static long ByteArray(int n)
        {
            object[] kept = s_kept;
            long sum = 0;
            for (int i = 0; i < n; i++)
            {
                var bytes = new byte[64];
                bytes[i & 63] = 1;
                kept[i & (Kept - 1)] = bytes;
                sum += bytes.Length;
            }
            return sum;
        }

        public static long FilledList(int n)
        {
            object[] kept = s_kept;
            long sum = 0;
            for (int i = 0; i < n; i++)
            {
                var list = new List<int>(16);
                for (int j = 0; j < 16; j++)
                    list.Add(i + j);
                kept[i & (Kept - 1)] = list;
                sum += list[15];
            }
            return sum;
        }
    }
}
