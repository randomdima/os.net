using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace OsNet.Apps.Bcl
{
    /// <summary>Each check prints its name and result; Main returns the number of failures.</summary>
    public static partial class Program
    {
        private static int s_failures;

        public static int Main()
        {
            Check("List<T> add/remove/sort", Lists);
            Check("Dictionary<K,V>", Dictionaries);
            Check("HashSet<T>", Sets);
            Check("LINQ", Linq);
            Check("StringBuilder", Builder);
            Check("string.Format and interpolation", Formatting);
            Check("string APIs", Strings);
            Check("Span<T> and stackalloc", Spans);
            Check("Array.Sort with comparer", Sorting);
            Check("Queue and Stack", QueueStack);
            Check("int/double parsing", Parsing);
            Check("generic constraints and interfaces", Generics);
            LanguageChecks();
            LibraryChecks();
            FileChecks();
            Console.WriteLine($"bcl: {s_failures} failures");
            return s_failures;
        }

        /// <summary>Runs one check; an exception it throws fails it and is reported by message.</summary>
        private static void Check(string name, Func<bool> check)
        {
            string failure = Failure(check);
            Console.WriteLine((failure == null ? "  ok    " : "  FAIL  ") + name + failure);
            if (failure != null)
                s_failures++;
        }

        /// <summary>A check of a feature os.net lacks so far: expected to fail; passing is reported, not counted.</summary>
        private static void KnownGap(string name, Func<bool> check)
        {
            string failure = Failure(check);
            Console.WriteLine((failure == null ? "  XPASS " : "  gap   ") + name + failure);
        }

        private static string Failure(Func<bool> check)
        {
            try
            {
                return check() ? null : "";
            }
            catch (Exception e)
            {
                return " (threw: " + e.Message + ")";
            }
        }

        public static bool Lists()
        {
            var list = new List<int> { 5, 3, 9, 1 };
            list.Add(7);
            list.Remove(3);
            list.Sort();
            return list.Count == 4 && list[0] == 1 && list[3] == 9 && list.Contains(7) && list.IndexOf(9) == 3;
        }

        public static bool Dictionaries()
        {
            var ages = new Dictionary<string, int> { ["ada"] = 36, ["alan"] = 41 };
            ages["grace"] = 85;
            ages.Remove("alan");
            int total = 0;
            foreach (KeyValuePair<string, int> pair in ages)
                total += pair.Value;
            return ages.Count == 2 && ages.TryGetValue("grace", out int grace) && grace == 85 && !ages.ContainsKey("alan") && total == 121;
        }

        public static bool Sets()
        {
            var set = new HashSet<string> { "a", "b", "a", "c" };
            set.UnionWith(new[] { "c", "d" });
            return set.Count == 4 && set.Contains("d") && !set.Contains("e");
        }

        public static bool Linq()
        {
            int[] numbers = { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 };
            int sumOfEvenSquares = numbers.Where(n => n % 2 == 0).Select(n => n * n).Sum();
            var grouped = numbers.GroupBy(n => n % 3).OrderBy(g => g.Key).Select(g => g.Count()).ToArray();
            string joined = string.Join(",", numbers.Reverse().Take(3));
            return sumOfEvenSquares == 220 && grouped.SequenceEqual(new[] { 3, 4, 3 }) && joined == "10,9,8"
                && numbers.Any(n => n > 9) && numbers.All(n => n > 0) && numbers.Max() == 10;
        }

        public static bool Builder()
        {
            var builder = new StringBuilder();
            for (int i = 0; i < 5; i++)
                builder.Append(i).Append(';');
            builder.Insert(0, "[").Append(']');
            return builder.ToString() == "[0;1;2;3;4;]" && builder.Length == 12;
        }

        public static bool Formatting()
        {
            int answer = 42;
            double pi = 3.14159;
            string a = string.Format("{0} is {1:X}", answer, answer);
            string b = $"{answer,5}|{pi:F2}|{-7}";
            return a == "42 is 2A" && b == "   42|3.14|-7" && (1234567).ToString("N0") == "1,234,567";
        }

        public static bool Strings()
        {
            string s = "  The quick brown fox  ";
            string[] words = s.Trim().Split(' ');
            return words.Length == 4 && s.Trim().ToUpperInvariant() == "THE QUICK BROWN FOX"
                && s.Contains("quick") && s.Replace("fox", "dog").EndsWith("dog  ")
                && string.Concat(words.Select(w => w[0])) == "Tqbf" && "abc".CompareTo("abd") < 0;
        }

        public static bool Spans()
        {
            Span<int> buffer = stackalloc int[8];
            for (int i = 0; i < buffer.Length; i++)
                buffer[i] = i * i;
            ReadOnlySpan<char> text = "hello world".AsSpan();
            return buffer.Slice(2, 3).ToArray().Sum() == 4 + 9 + 16 && text.IndexOf('w') == 6 && text[6..].SequenceEqual("world");
        }

        public static bool Sorting()
        {
            string[] names = { "delta", "alpha", "charlie", "bravo" };
            Array.Sort(names, (x, y) => string.CompareOrdinal(x, y));
            var byLength = names.OrderBy(n => n.Length).ThenByDescending(n => n).First();
            return names[0] == "alpha" && names[3] == "delta" && byLength == "delta";
        }

        public static bool QueueStack()
        {
            var queue = new Queue<int>();
            var stack = new Stack<int>();
            for (int i = 1; i <= 3; i++)
            {
                queue.Enqueue(i);
                stack.Push(i);
            }
            return queue.Dequeue() == 1 && stack.Pop() == 3 && queue.Peek() == 2 && stack.Count == 2;
        }

        public static bool Parsing()
        {
            return int.Parse("-1234") == -1234 && int.TryParse("12x", out _) == false
                && double.Parse("2.5", System.Globalization.CultureInfo.InvariantCulture) == 2.5
                && long.Parse("9000000000") == 9_000_000_000L;
        }

        private interface IShape
        {
            double Area { get; }
        }

        private readonly struct Rect : IShape
        {
            public Rect(double w, double h) => Area = w * h;
            public double Area { get; }
        }

        private sealed class Circle : IShape
        {
            public Circle(double r) => Area = 3 * r * r;
            public double Area { get; }
        }

        private static double TotalArea<T>(IEnumerable<T> shapes) where T : IShape
        {
            double total = 0;
            foreach (T shape in shapes)
                total += shape.Area;
            return total;
        }

        public static bool Generics()
        {
            var rects = new List<Rect> { new Rect(2, 3), new Rect(1, 1) };
            var mixed = new List<IShape> { new Rect(2, 2), new Circle(1) };
            return TotalArea(rects) == 7 && TotalArea(mixed) == 7;
        }
    }
}
