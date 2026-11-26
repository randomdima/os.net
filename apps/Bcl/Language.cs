using System;
using System.Collections.Generic;
using System.Numerics;

namespace OsNet.Apps.Bcl
{
    /// <summary>C# language features whose lowering needs runtime support beyond plain calls.</summary>
    public static partial class Program
    {
        private static void LanguageChecks()
        {
            Check("enum ToString and Parse", Enums);
            Check("struct default Equals/GetHashCode", StructEquality);
            Check("record class equality and ToString", Records);
            Check("tuples and deconstruction", Tuples);
            Check("iterators (yield)", Iterators);
            Check("pattern matching and switch", Patterns);
            Check("default interface methods", DefaultInterfaceMethods);
            Check("static abstract interface members", StaticAbstract);
            Check("multi-dimensional arrays", MultiDimensionalArrays);
            Check("checked arithmetic and custom exceptions", Exceptions);
            Check("object.ToString and GetType().Name", TypeNames);
            Check("attributes and type properties", TypeReflection);
            KnownGap("members via reflection", MemberReflection);
            Check("nullable value types", Nullables);
            Check("closures and local functions", Closures);
        }

        private enum Color { Red, Green = 5, Blue }

        [Flags]
        private enum Access { None = 0, Read = 1, Write = 2 }

        public static bool Enums()
            => Color.Green.ToString() == "Green" && Enum.Parse<Color>("Blue") == Color.Blue
               && (Access.Read | Access.Write).ToString() == "Read, Write" && ((Color)42).ToString() == "42"
               && Enum.GetValues<Color>().Length == 3;

        private struct Point
        {
            public int X;
            public int Y;
            public string Tag;
        }

        public static bool StructEquality()
        {
            var a = new Point { X = 1, Y = 2, Tag = "p" };
            var b = new Point { X = 1, Y = 2, Tag = "p" };
            var c = new Point { X = 1, Y = 3, Tag = "p" };
            var seen = new HashSet<Point> { a, b, c };
            return a.Equals(b) && !a.Equals(c) && a.GetHashCode() == b.GetHashCode() && seen.Count == 2;
        }

        private sealed record Person(string Name, int Age);

        public static bool Records()
        {
            var ada = new Person("Ada", 36);
            var older = ada with { Age = 37 };
            return ada == new Person("Ada", 36) && ada != older && older.Name == "Ada"
                && ada.ToString() == "Person { Name = Ada, Age = 36 }";
        }

        private static (int Min, int Max) Range(int[] values)
        {
            int min = int.MaxValue, max = int.MinValue;
            foreach (int v in values)
                (min, max) = (Math.Min(min, v), Math.Max(max, v));
            return (min, max);
        }

        public static bool Tuples()
        {
            var (min, max) = Range(new[] { 4, -2, 9 });
            var pair = (1, "one");
            return min == -2 && max == 9 && pair.Equals((1, "one")) && pair.GetHashCode() == (1, "one").GetHashCode()
                && pair.ToString() == "(1, one)";
        }

        private static IEnumerable<int> Fibonacci()
        {
            int a = 0, b = 1;
            while (true)
            {
                yield return a;
                (a, b) = (b, a + b);
            }
        }

        public static bool Iterators()
        {
            int sum = 0, count = 0;
            foreach (int f in Fibonacci())
            {
                if (count++ == 10)
                    break;
                sum += f;
            }
            return sum == 88;
        }

        private static string Describe(object value) => value switch
        {
            null => "null",
            int n when n < 0 => "negative",
            int => "int",
            string { Length: 0 } => "empty",
            string s => "string:" + s,
            int[] { Length: > 1 } array => "array:" + array[1],
            _ => "other",
        };

        private static int Classify(string word) => word switch
        {
            "alpha" => 1,
            "beta" => 2,
            "gamma" => 3,
            "delta" => 4,
            "epsilon" => 5,
            "zeta" => 6,
            "eta" => 7,
            _ => 0,
        };

        public static bool Patterns()
            => Describe(null) == "null" && Describe(-3) == "negative" && Describe(3) == "int" && Describe("") == "empty"
               && Describe("x") == "string:x" && Describe(new[] { 1, 2 }) == "array:2" && Describe(2.0) == "other"
               && Classify("epsilon") == 5 && Classify("omega") == 0;

        private interface IGreeter
        {
            string Name { get; }
            string Greet() => "Hello, " + Name;
        }

        private sealed class English : IGreeter
        {
            public string Name => "world";
        }

        private sealed class Pirate : IGreeter
        {
            public string Name => "matey";
            public string Greet() => "Ahoy, " + Name;
        }

        public static bool DefaultInterfaceMethods()
        {
            IGreeter english = new English();
            IGreeter pirate = new Pirate();
            return english.Greet() == "Hello, world" && pirate.Greet() == "Ahoy, matey";
        }

        private static T SumAll<T>(IEnumerable<T> values) where T : INumber<T>
        {
            T total = T.Zero;
            foreach (T value in values)
                total += value;
            return total;
        }

        private interface IShapeFactory<TSelf> where TSelf : IShapeFactory<TSelf>
        {
            static abstract TSelf Unit();
            double Size { get; }
        }

        private sealed class Square : IShapeFactory<Square>
        {
            public static Square Unit() => new Square();
            public double Size => 1;
        }

        private static double UnitSize<T>() where T : IShapeFactory<T> => T.Unit().Size;

        public static bool StaticAbstract()
            => SumAll(new[] { 1, 2, 3 }) == 6 && SumAll(new[] { 0.5, 0.25 }) == 0.75 && SumAll(new decimal[] { 1.1m, 2.2m }) == 3.3m
               && UnitSize<Square>() == 1;

        public static bool MultiDimensionalArrays()
        {
            var grid = new int[3, 4];
            for (int r = 0; r < 3; r++)
                for (int c = 0; c < 4; c++)
                    grid[r, c] = r * 10 + c;
            int[][] jagged = { new[] { 1 }, new[] { 2, 3 } };
            return grid[2, 3] == 23 && grid.Length == 12 && grid.GetLength(1) == 4 && grid.Rank == 2 && jagged[1][1] == 3;
        }

        private sealed class ValidationException : Exception
        {
            public ValidationException(string field) : base("invalid " + field) => Field = field;
            public string Field { get; }
        }

        private static int Validate(string field) => throw new ValidationException(field);

        public static bool Exceptions()
        {
            bool overflowed = false, validated = false, finallyRan = false;
            int big = int.MaxValue;
            try
            {
                _ = checked(big + 1);
            }
            catch (OverflowException)
            {
                overflowed = true;
            }
            try
            {
                Validate("age");
            }
            catch (ValidationException e) when (e.Field == "age")
            {
                validated = e.Message == "invalid age";
            }
            finally
            {
                finallyRan = true;
            }
            return overflowed && validated && finallyRan;
        }

        public static bool TypeNames()
            => new object().ToString() == "System.Object" && new Person("a", 1).GetType().Name == "Person"
               && typeof(List<int>).Name == "List`1" && 42.GetType() == typeof(int);

        public static bool TypeReflection()
            => typeof(Access).IsDefined(typeof(FlagsAttribute), false) && !typeof(Color).IsDefined(typeof(FlagsAttribute), false)
               && typeof(Person).Namespace == "OsNet.Apps.Bcl" && typeof(Person).IsSealed && typeof(Point).IsValueType
               && typeof(List<string>).GetGenericTypeDefinition() == typeof(List<>) && typeof(IGreeter).IsInterface;

        public static bool MemberReflection()
        {
            Type person = typeof(Person);
            return person.GetProperties().Length == 2 && person.GetProperty("Name") != null
                && (string)person.GetProperty("Name").GetValue(new Person("Ada", 36)) == "Ada"
                && Activator.CreateInstance(typeof(List<int>)) is List<int>;
        }

        public static bool Nullables()
        {
            int? none = null;
            int? some = 5;
            object boxed = some;
            return !none.HasValue && (some + 1) == 6 && (none ?? 7) == 7 && boxed is int i && i == 5 && (object)none == null;
        }

        public static bool Closures()
        {
            var counters = new List<Func<int>>();
            for (int i = 0; i < 3; i++)
            {
                int captured = i;
                counters.Add(() => captured * Square(captured));
            }
            int total = 0;
            foreach (Func<int> counter in counters)
                total += counter();
            return total == 0 + 1 + 8;

            static int Square(int x) => x * x;
        }
    }
}
