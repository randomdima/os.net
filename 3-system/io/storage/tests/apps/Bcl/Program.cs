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
            Check("array as ICollection", () => ((System.Collections.ICollection)s_bytes).Count == 3);
            Check("array as ICollection<T>", () => ((ICollection<byte>)s_bytes).Count == 3);
            Check("array as IReadOnlyCollection<T>", () => ((IReadOnlyCollection<byte>)s_bytes).Count == 3);
            Check("array as IList<T>", () => ((IList<byte>)s_bytes)[1] == 2);
            Check("array as IReadOnlyList<T>", () => ((IReadOnlyList<byte>)s_bytes)[2] == 3);
            Check("array as IList", () => ((System.Collections.IList)s_bytes)[0] is byte b && b == 1);
            Check("array CopyTo through ICollection<T>", () => { var copy = new byte[3]; ((ICollection<byte>)s_bytes).CopyTo(copy, 0); return copy[2] == 3; });
            Check("array through IEnumerable<T>", () => { int sum = 0; foreach (byte item in (IEnumerable<byte>)s_bytes) sum += item; return sum == 6; });
            Check("array through IEnumerable", () => { int sum = 0; foreach (object item in (System.Collections.IEnumerable)s_bytes) sum += (byte)item; return sum == 6; });
            Check("array Clone through ICloneable", () => ((byte[])((ICloneable)s_bytes).Clone())[1] == 2);
            Check("MD5/SHA-1/SHA-2 of \"abc\"", HashesOfAbc);
            Check("hashes across blocks, incremental", HashesAcrossBlocks);
            Check("HMAC-SHA256 (RFC 4231) and HMAC-SHA512 with a long key", Hmacs);
            Check("struct Equals compares reference fields by value", () => new Named { Name = new string('a', 3), Id = 1 }.Equals(new Named { Name = "aaa", Id = 1 })
                && !new Named { Name = "aaa", Id = 1 }.Equals(new Named { Name = "aab", Id = 1 }));
            Check("struct GetHashCode agrees with Equals", () => new Named { Name = new string('b', 2), Id = 7 }.GetHashCode() == new Named { Name = "bb", Id = 7 }.GetHashCode());
            Check("struct Equals: 0.0 and -0.0 fields", () => new Measured { Value = 0.0 }.Equals(new Measured { Value = -0.0 }));
            Check("struct as a Dictionary key", () => new Dictionary<Named, int> { [new Named { Name = "k", Id = 2 }] = 5 }[new Named { Name = new string('k', 1), Id = 2 }] == 5);
            Check("attribute Equals compares fields", () => new ObsoleteAttribute(new string('x', 2)).Equals(new ObsoleteAttribute("xx")));
            Check("generic method through reflection, reference type arguments", () =>
            {
                System.Reflection.MethodInfo describe = typeof(Program).GetMethod(nameof(NameAndValue), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                return (string)describe.MakeGenericMethod(typeof(string)).Invoke(null, new object[] { "os" }) == "String:os"
                    && (string)describe.MakeGenericMethod(typeof(Version)).Invoke(null, new object[] { new Version(1, 2) }) == "Version:1.2";
            });
            Check("generic instance method of a generic type through reflection", () =>
            {
                var box = new Holder<int> { Value = 5 };
                return (string)typeof(Holder<int>).GetMethod(nameof(Holder<int>.Pair)).MakeGenericMethod(typeof(string)).Invoke(box, new object[] { "x" }) == "5/x";
            });
            Check("generic method through reflection", () => (int)typeof(Program).GetMethod(nameof(Twice), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
                .MakeGenericMethod(typeof(int)).Invoke(null, new object[] { 21 }) == 42);
            Check("framework generic method found by name and invoked", () =>
                typeof(Array).GetMethod("Empty", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
                    ?.MakeGenericMethod(typeof(object)).Invoke(null, null) is object[] { Length: 0 });
            Check("Delegate.Method of a method group and a lambda", () =>
            {
                Func<int, int> twice = Twice;
                Func<int, int> lambda = x => x + 1;
                return twice.Method.Name == "Twice" && twice.Method.IsGenericMethod && lambda.Method.ReturnType == typeof(int);
            });
            Check("MethodInfo.Invoke of abstract and base virtual methods calls the override", () =>
                (string)typeof(Shape).GetMethod(nameof(Shape.Name)).Invoke(new Disc(), null) == "disc"
                && (string)typeof(object).GetMethod(nameof(ToString)).Invoke(new Disc(), null) == "a disc"
                && (int)typeof(Shape).GetProperty(nameof(Shape.Corners)).GetValue(new Disc()) == 0);
            Check("FieldInfo get and set: instance, static (class constructor first), generic static", () =>
            {
                var holder = new Holder<int> { Value = 5 };
                System.Reflection.FieldInfo value = typeof(Holder<int>).GetField(nameof(Holder<int>.Value));
                value.SetValue(holder, 7);
                typeof(Holder<string>).GetField(nameof(Holder<string>.Shared)).SetValue(null, "set");
                return (int)value.GetValue(holder) == 7 && holder.Value == 7
                    && (string)typeof(Configured).GetField(nameof(Configured.Greeting)).GetValue(null) == "hello"
                    && Holder<string>.Shared == "set";
            });
            Check("expression trees name their members (ldtoken)", () =>
            {
                System.Linq.Expressions.Expression<Func<string, int>> length = s => s.Length;
                System.Linq.Expressions.Expression<Func<string, string>> upper = s => s.ToUpperInvariant();
                return ((System.Linq.Expressions.MemberExpression)length.Body).Member.Name == "Length"
                    && ((System.Linq.Expressions.MethodCallExpression)upper.Body).Method.DeclaringType == typeof(string);
            });
            Check("Type.MakeArrayType at run time", () => typeof(Version).MakeArrayType() == typeof(Version[]));
            Check("Type.MakeGenericType at run time", () => typeof(List<>).MakeGenericType(typeof(Version)) == typeof(List<Version>));
            Check("Type.MakePointerType at run time", () => typeof(Program).MakePointerType().ToString() == "OsNet.Apps.Bcl.Program*");
            Check("Type.MakeByRefType at run time", () => typeof(Program).MakeByRefType().IsByRef);
            Check("instance of a constructed generic type via reflection", () =>
            {
                Type listType = typeof(List<>).MakeGenericType(typeof(Version));
                object list = Activator.CreateInstance(listType);
                listType.GetMethod("Add").Invoke(list, new object[] { new Version(1, 2) });
                return (int)listType.GetProperty("Count").GetValue(list) == 1;
            });
            Check("constructed type casts to its base", () => Activator.CreateInstance(typeof(Derived<,>).MakeGenericType(typeof(List<string>), typeof(string))) is Base<List<string>>);
            Check("constructed type equals its typeof", () => typeof(Derived<,>).MakeGenericType(typeof(List<string>), typeof(string)) == typeof(Derived<List<string>, string>));
            Check("constructed type's base type", () => typeof(Derived<,>).MakeGenericType(typeof(List<string>), typeof(string)).BaseType == typeof(Base<List<string>>));
            Check("System.Text.Json round trip (reflection)", () =>
            {
                string json = System.Text.Json.JsonSerializer.Serialize(new Release { Name = "os.net", Version = 11, Tags = new List<string> { "kernel", "il" } });
                Release back = System.Text.Json.JsonSerializer.Deserialize<Release>(json);
                return json == "{\"Name\":\"os.net\",\"Version\":11,\"Tags\":[\"kernel\",\"il\"]}" && back.Name == "os.net" && back.Tags[1] == "il";
            });
            Check("open instance delegate", () => typeof(string).GetProperty(nameof(string.Length)).GetMethod.CreateDelegate<Func<string, int>>()("os.net") == 6);
            Check("ImmutableArray.CreateRange over an array", () => System.Collections.Immutable.ImmutableArray.CreateRange((IEnumerable<byte>)s_bytes).Length == 3);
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
        private static readonly object s_bytes = new byte[] { 1, 2, 3 };

        private static T Twice<T>(T value) where T : System.Numerics.INumber<T> => value + value;

        private static string NameAndValue<T>(T value) => typeof(T).Name + ":" + value;

        public sealed class Holder<T>
        {
            public static string Shared;

            public T Value;

            public string Pair<TOther>(TOther other) => Value + "/" + other;
        }

        public static class Configured
        {
            public static readonly string Greeting = Make();

            private static string Make() => "hel" + "lo".ToString();
        }

        private struct Named
        {
            public string Name;
            public int Id;
        }

        private struct Measured
        {
            public double Value;
        }

        public abstract class Shape
        {
            public abstract string Name();

            public virtual int Corners => 4;
        }

        public sealed class Disc : Shape
        {
            public override string Name() => "disc";

            public override int Corners => 0;

            public override string ToString() => "a disc";
        }

        public class Base<T> { }

        public sealed class Derived<T, TElement> : Base<T> { }

        public sealed class Release
        {
            public string Name { get; set; }
            public int Version { get; set; }
            public List<string> Tags { get; set; }
        }

        private static string Hex(byte[] bytes, int count) => Convert.ToHexStringLower(bytes, 0, count);

        private static bool HashesOfAbc()
        {
            byte[] abc = System.Text.Encoding.ASCII.GetBytes("abc");
            return Hex(System.Security.Cryptography.MD5.HashData(abc), 8) == "900150983cd24fb0"
                && Hex(System.Security.Cryptography.SHA1.HashData(abc), 8) == "a9993e364706816a"
                && Hex(System.Security.Cryptography.SHA256.HashData(abc), 8) == "ba7816bf8f01cfea"
                && Hex(System.Security.Cryptography.SHA384.HashData(abc), 8) == "cb00753f45a35e8b"
                && Hex(System.Security.Cryptography.SHA512.HashData(abc), 8) == "ddaf35a193617aba";
        }

        /// <summary>1000 bytes, fed to IncrementalHash in uneven pieces, against host-computed digests.</summary>
        private static bool HashesAcrossBlocks()
        {
            var data = new byte[1000];
            for (int i = 0; i < data.Length; i++)
                data[i] = (byte)(i * 7 + 3);
            (System.Security.Cryptography.HashAlgorithmName Name, string Expected)[] cases =
            {
                (System.Security.Cryptography.HashAlgorithmName.MD5, "10046f077f2082ac"),
                (System.Security.Cryptography.HashAlgorithmName.SHA1, "4231a8a50a10fa97"),
                (System.Security.Cryptography.HashAlgorithmName.SHA256, "1e9bc38cbf860b9e"),
                (System.Security.Cryptography.HashAlgorithmName.SHA384, "94c38db521ca733b"),
                (System.Security.Cryptography.HashAlgorithmName.SHA512, "00e36fccf193e596"),
            };
            foreach (var (name, expected) in cases)
            {
                using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(name);
                for (int offset = 0; offset < data.Length; offset += 37)
                    hash.AppendData(data, offset, Math.Min(37, data.Length - offset));
                if (Hex(hash.GetHashAndReset(), 8) != expected)
                    return false;
            }
            return true;
        }

        private static bool Hmacs()
        {
            byte[] mac = System.Security.Cryptography.HMACSHA256.HashData(System.Text.Encoding.ASCII.GetBytes("Jefe"),
                System.Text.Encoding.ASCII.GetBytes("what do ya want for nothing?"));
            var data = new byte[1000];
            for (int i = 0; i < data.Length; i++)
                data[i] = (byte)(i * 7 + 3);
            byte[] longKey = System.Security.Cryptography.HMACSHA512.HashData(new byte[131], data);
            return Hex(mac, 32) == "5bdcc146bf60754e6a042426089575c75a003f089d2739839dec58b964ec3843"
                && Hex(longKey, 16) == "ced0ae63256626b68d4b3b17c89894fa";
        }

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
