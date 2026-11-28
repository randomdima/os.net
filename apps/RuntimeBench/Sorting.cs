using System;
using System.Collections.Generic;

namespace OsNet.Apps.RuntimeBench
{
    public sealed class Item : IComparable<Item>
    {
        public readonly int Key;

        public Item(int key) => Key = key;

        public int CompareTo(Item? other) => other is null ? 1 : Key.CompareTo(other.Key);
    }

    /// <summary>One operation is one sort of a fresh copy of the same shuffled input.</summary>
    public static class Sorting
    {
        private static int[] s_ints = Array.Empty<int>();
        private static string[] s_strings = Array.Empty<string>();
        private static Item[] s_items = Array.Empty<Item>();
        private static readonly Comparison<Item> s_byKey = (a, b) => a.Key.CompareTo(b.Key);

        public static void Prepare()
        {
            var random = new Lcg(2);
            s_ints = new int[1000];
            for (int i = 0; i < s_ints.Length; i++)
                s_ints[i] = random.Next();
            s_strings = new string[256];
            for (int i = 0; i < s_strings.Length; i++)
                s_strings[i] = "sort-" + random.Next().ToString("x8");
            s_items = new Item[256];
            for (int i = 0; i < s_items.Length; i++)
                s_items[i] = new Item(random.Next());
        }

        public static long Ints(int n)
        {
            int[] work = new int[s_ints.Length];
            long sum = 0;
            for (int i = 0; i < n; i++)
            {
                s_ints.CopyTo(work, 0);
                Array.Sort(work);
                sum += work[0] ^ work[work.Length / 2];
            }
            return sum;
        }

        public static long Strings(int n)
        {
            string[] work = new string[s_strings.Length];
            long sum = 0;
            for (int i = 0; i < n; i++)
            {
                s_strings.CopyTo(work, 0);
                Array.Sort(work, StringComparer.Ordinal);
                sum += work[0].Length + work[work.Length / 2][6];
            }
            return sum;
        }

        public static long WithComparison(int n)
        {
            var work = new List<Item>(s_items.Length);
            long sum = 0;
            for (int i = 0; i < n; i++)
            {
                work.Clear();
                work.AddRange(s_items);
                work.Sort(s_byKey);
                sum += work[0].Key ^ work[work.Count / 2].Key;
            }
            return sum;
        }

        public static long WithIComparable(int n)
        {
            var work = new Item[s_items.Length];
            long sum = 0;
            for (int i = 0; i < n; i++)
            {
                s_items.CopyTo(work, 0);
                Array.Sort(work);
                sum += work[0].Key ^ work[work.Length / 2].Key;
            }
            return sum;
        }
    }
}
