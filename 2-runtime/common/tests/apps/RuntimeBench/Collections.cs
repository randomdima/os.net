using System;
using System.Collections.Generic;

namespace OsNet.Apps.RuntimeBench
{
    public readonly struct Point : IEquatable<Point>
    {
        public readonly int X;
        public readonly int Y;

        public Point(int x, int y)
        {
            X = x;
            Y = y;
        }

        public bool Equals(Point other) => X == other.X && Y == other.Y;

        public override bool Equals(object? obj) => obj is Point other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(X, Y);
    }

    /// <summary>
    /// Default-comparer paths (<c>EqualityComparer&lt;T&gt;.Default</c>), which upstream's JIT devirtualizes and os.net's
    /// does not yet (Tech-Debt E13). Lookups use separate string instances, so equality compares contents.
    /// </summary>
    public static class Collections
    {
        private const int Keys = 1024;

        private static int[] s_intKeys = Array.Empty<int>();
        private static int[] s_intProbes = Array.Empty<int>();
        private static Dictionary<int, int> s_intDictionary = new();
        private static Dictionary<int, int> s_insertDictionary = new();
        private static HashSet<int> s_intSet = new();
        private static string[] s_stringProbes = Array.Empty<string>();
        private static Dictionary<string, int> s_stringDictionary = new();
        private static List<int> s_list64 = new();
        private static int[] s_list64Probes = Array.Empty<int>();
        private static List<string> s_list16 = new();
        private static string[] s_list16Probes = Array.Empty<string>();
        private static List<Point> s_list32 = new();
        private static Point[] s_list32Probes = Array.Empty<Point>();

        public static void Prepare()
        {
            var random = new Lcg(1);
            s_intKeys = new int[Keys];
            s_intDictionary = new Dictionary<int, int>(Keys);
            s_intSet = new HashSet<int>(Keys);
            s_stringDictionary = new Dictionary<string, int>(Keys);
            s_stringProbes = new string[Keys];
            for (int i = 0; i < Keys; i++)
            {
                int key;
                do
                    key = random.Next();
                while (!s_intSet.Add(key));
                s_intKeys[i] = key;
                s_intDictionary.Add(key, i);
                string name = "key-" + key.ToString("x8");
                s_stringDictionary.Add(name, i);
                s_stringProbes[i] = new string(name.AsSpan());
            }
            s_intProbes = new int[2 * Keys];                // half of them hit
            for (int i = 0; i < s_intProbes.Length; i++)
                s_intProbes[i] = (i & 1) == 0 ? s_intKeys[i >> 1] : random.Next();
            s_insertDictionary = new Dictionary<int, int>(Keys);

            s_list64 = new List<int>();
            for (int i = 0; i < 64; i++)
                s_list64.Add(random.Next());
            s_list64Probes = new int[64];
            for (int i = 0; i < 64; i++)
                s_list64Probes[i] = (i & 1) == 0 ? s_list64[i] : random.Next();

            s_list16 = new List<string>();
            s_list16Probes = new string[16];
            for (int i = 0; i < 16; i++)
            {
                string item = "list-item-" + random.Next().ToString("x8");
                s_list16.Add(item);
                s_list16Probes[i] = (i & 1) == 0 ? new string(item.AsSpan()) : "list-item-" + random.Next().ToString("x8");
            }

            s_list32 = new List<Point>();
            s_list32Probes = new Point[32];
            for (int i = 0; i < 32; i++)
            {
                s_list32.Add(new Point(random.Next(), i));
                s_list32Probes[i] = (i & 1) == 0 ? s_list32[i] : new Point(random.Next(), -i);
            }
        }

        public static long DictionaryIntLookup(int n)
        {
            Dictionary<int, int> dictionary = s_intDictionary;
            int[] probes = s_intProbes;
            long sum = 0;
            for (int i = 0; i < n; i++)
            {
                if (dictionary.TryGetValue(probes[i & (2 * Keys - 1)], out int value))
                    sum += value;
            }
            return sum;
        }

        public static long DictionaryStringLookup(int n)
        {
            Dictionary<string, int> dictionary = s_stringDictionary;
            string[] probes = s_stringProbes;
            long sum = 0;
            for (int i = 0; i < n; i++)
            {
                if (dictionary.TryGetValue(probes[i & (Keys - 1)], out int value))
                    sum += value;
            }
            return sum;
        }

        public static long DictionaryIntInsert(int n)
        {
            Dictionary<int, int> dictionary = s_insertDictionary;
            int[] keys = s_intKeys;
            dictionary.Clear();
            long sum = 0;
            for (int i = 0; i < n; i++)
            {
                if ((i & (Keys - 1)) == 0)
                {
                    sum += dictionary.Count;
                    dictionary.Clear();
                }
                dictionary[keys[i & (Keys - 1)]] = i;
            }
            return sum + dictionary.Count;
        }

        public static long HashSetIntContains(int n)
        {
            HashSet<int> set = s_intSet;
            int[] probes = s_intProbes;
            long hits = 0;
            for (int i = 0; i < n; i++)
            {
                if (set.Contains(probes[i & (2 * Keys - 1)]))
                    hits += i;
            }
            return hits;
        }

        public static long ListIntContains(int n)
        {
            List<int> list = s_list64;
            int[] probes = s_list64Probes;
            long hits = 0;
            for (int i = 0; i < n; i++)
            {
                if (list.Contains(probes[i & 63]))
                    hits += i;
            }
            return hits;
        }

        public static long ListStringContains(int n)
        {
            List<string> list = s_list16;
            string[] probes = s_list16Probes;
            long hits = 0;
            for (int i = 0; i < n; i++)
            {
                if (list.Contains(probes[i & 15]))
                    hits += i;
            }
            return hits;
        }

        public static long ListStructContains(int n)
        {
            List<Point> list = s_list32;
            Point[] probes = s_list32Probes;
            long hits = 0;
            for (int i = 0; i < n; i++)
            {
                if (list.Contains(probes[i & 31]))
                    hits += i;
            }
            return hits;
        }
    }

    /// <summary>A deterministic generator (Knuth's MMIX LCG): the same inputs on every runtime.</summary>
    public struct Lcg
    {
        private ulong _state;

        public Lcg(ulong seed) => _state = seed;

        /// <summary>A non-negative int.</summary>
        public int Next()
        {
            _state = _state * 6364136223846793005UL + 1442695040888963407UL;
            return (int)(_state >> 33);
        }
    }
}
