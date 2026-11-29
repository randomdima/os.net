using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace OsNet.Apps.Objects
{
    /// <summary>
    /// The default comparers the JIT devirtualizes (Runtime-Perf-Plan.md S1, §6), per kind of element: each method sets
    /// one bit per check that holds, through the comparer directly and through collections that use it.
    /// </summary>
    public static class Comparers
    {
        private const MethodImplOptions Optimized = MethodImplOptions.AggressiveOptimization;

        /// <summary>Enums (byte-sized, so a widened comparison would show): 127 when all hold.</summary>
        [MethodImpl(Optimized)]
        public static int Enums()
        {
            int bits = 0;
            if (EqualityComparer<Shade>.Default.GetType().Name == "EnumEqualityComparer`1" && Comparer<Shade>.Default.GetType().Name == "EnumComparer`1")
                bits |= 1;
            if (EqualityComparer<Shade>.Default.Equals(Shade.Dark, Shade.Dark) && !EqualityComparer<Shade>.Default.Equals(Shade.Dark, Shade.Light))
                bits |= 2;
            var shades = new Dictionary<Shade, int> { [Shade.Light] = 1, [Shade.Dark] = 2, [Shade.Max] = 3 };
            if (shades[Shade.Dark] == 2 && !shades.ContainsKey(Shade.Mid))
                bits |= 4;
            var list = new List<Shade> { Shade.Max, Shade.Light, Shade.Dark };
            if (list.Contains(Shade.Dark) && !list.Contains(Shade.Mid) && list.IndexOf(Shade.Light) == 1)
                bits |= 8;
            Shade[] sorted = { Shade.Max, Shade.Dark, Shade.Light, Shade.Mid };
            Array.Sort(sorted);
            if (sorted[0] == Shade.Light && sorted[1] == Shade.Mid && sorted[2] == Shade.Dark && sorted[3] == Shade.Max)
                bits |= 16;
            if (Array.BinarySearch(sorted, Shade.Dark) == 2 && Comparer<Shade>.Default.Compare(Shade.Max, Shade.Light) > 0)
                bits |= 32;
            if (new HashSet<Shade>(sorted).Count == 4)
                bits |= 64;
            return bits;
        }

        /// <summary>Nullables, nulls included: 63 when all hold.</summary>
        [MethodImpl(Optimized)]
        public static int Nullables()
        {
            int bits = 0;
            if (EqualityComparer<int?>.Default.GetType().Name == "NullableEqualityComparer`1" && Comparer<int?>.Default.GetType().Name == "NullableComparer`1")
                bits |= 1;
            if (EqualityComparer<int?>.Default.Equals(null, null) && !EqualityComparer<int?>.Default.Equals(null, 0) && EqualityComparer<int?>.Default.Equals(5, 5))
                bits |= 2;
            var list = new List<int?> { 3, null, 5 };
            if (list.Contains(null) && list.Contains(5) && !list.Contains(4) && list.IndexOf(null) == 1)
                bits |= 4;
            int?[] sorted = { 5, null, -1, 3 };
            Array.Sort(sorted);
            if (sorted[0] == null && sorted[1] == -1 && sorted[2] == 3 && sorted[3] == 5)
                bits |= 8;
            var byKey = new Dictionary<int?, int> { [1] = 10, [2] = 20 };
            if (byKey[2] == 20 && !byKey.ContainsKey(3))
                bits |= 16;
            if (Comparer<int?>.Default.Compare(null, 0) < 0 && Comparer<int?>.Default.Compare(4, 4) == 0)
                bits |= 32;
            return bits;
        }

        /// <summary>Strings, as distinct instances of equal text: 63 when all hold.</summary>
        [MethodImpl(Optimized)]
        public static int Strings()
        {
            int bits = 0;
            if (EqualityComparer<string>.Default.GetType().Name == "StringEqualityComparer" && Comparer<string>.Default.GetType().Name == "GenericComparer`1")
                bits |= 1;
            string apple = new string('a', 1) + "pple";
            if (EqualityComparer<string>.Default.Equals(apple, "apple") && !EqualityComparer<string>.Default.Equals(apple, null)
                && EqualityComparer<string>.Default.GetHashCode(apple) == "apple".GetHashCode())
                bits |= 2;
            var counts = new Dictionary<string, int> { ["apple"] = 1, ["pear"] = 2 };
            if (counts.TryGetValue(apple, out int count) && count == 1 && !counts.ContainsKey("plum"))
                bits |= 4;
            var list = new List<string> { "pear", null, "apple" };
            if (list.Contains(apple) && list.Contains(null) && !list.Contains("Apple") && list.IndexOf(apple) == 2)
                bits |= 8;
            string[] sorted = { "pear", "apple", "fig" };
            Array.Sort(sorted);
            if (sorted[0] == "apple" && sorted[1] == "fig" && sorted[2] == "pear")
                bits |= 16;
            if (new HashSet<string> { "apple", apple, "fig" }.Count == 2)
                bits |= 32;
            return bits;
        }

        /// <summary>
        /// IEquatable and IComparable implementations, on a struct and on a class that is not sealed, which compare by
        /// Id alone: the fields' default equality would also compare Tag. 63 when all hold.
        /// </summary>
        [MethodImpl(Optimized)]
        public static int Equatables()
        {
            int bits = 0;
            if (EqualityComparer<Key>.Default.GetType().Name == "GenericEqualityComparer`1" && Comparer<Key>.Default.GetType().Name == "GenericComparer`1"
                && EqualityComparer<Person>.Default.GetType().Name == "GenericEqualityComparer`1")
                bits |= 1;
            if (EqualityComparer<Key>.Default.Equals(new Key(1, 5), new Key(1, 99)) && !EqualityComparer<Key>.Default.Equals(new Key(1, 5), new Key(2, 5)))
                bits |= 2;
            var keys = new List<Key> { new Key(3, 0), new Key(1, 5) };
            if (keys.Contains(new Key(1, 99)) && keys.IndexOf(new Key(3, 7)) == 0 && !keys.Contains(new Key(2, 5)))
                bits |= 4;
            var byKey = new Dictionary<Key, int> { [new Key(4, 1)] = 40 };
            if (byKey.TryGetValue(new Key(4, 2), out int value) && value == 40)
                bits |= 8;
            Key[] sorted = { new Key(9, 0), new Key(2, 0), new Key(5, 0) };
            Array.Sort(sorted);
            if (sorted[0].Id == 2 && sorted[1].Id == 5 && sorted[2].Id == 9)
                bits |= 16;
            var people = new List<Person> { new Person(7, "x"), new Employee(8, "y") };
            if (people.Contains(new Employee(7, "z")) && people.IndexOf(new Person(8, "w")) == 1 && !people.Contains(null))
                bits |= 32;
            return bits;
        }

        /// <summary>A class that overrides Equals and GetHashCode (case-insensitive) and implements only the non-generic IComparable: 31 when all hold.</summary>
        [MethodImpl(Optimized)]
        public static int OverriddenEquals()
        {
            int bits = 0;
            if (EqualityComparer<Name>.Default.GetType().Name == "ObjectEqualityComparer`1" && Comparer<Name>.Default.GetType().Name == "ObjectComparer`1")
                bits |= 1;
            if (EqualityComparer<Name>.Default.Equals(new Name("Ada"), new Name("ADA")) && !EqualityComparer<Name>.Default.Equals(new Name("Ada"), null))
                bits |= 2;
            var ages = new Dictionary<Name, int> { [new Name("Ada")] = 36 };
            if (ages.TryGetValue(new Name("aDa"), out int age) && age == 36)
                bits |= 4;
            var names = new List<Name> { new Name("Bob"), new Name("Ada") };
            if (names.Contains(new Name("BOB")) && names.IndexOf(new Name("ada")) == 1 && !names.Contains(new Name("Cy")))
                bits |= 8;
            Name[] sorted = { new Name("cy"), new Name("Ada"), new Name("bob") };
            Array.Sort(sorted);
            if (sorted[0].Text == "Ada" && sorted[1].Text == "bob" && sorted[2].Text == "cy")
                bits |= 16;
            return bits;
        }
    }

    public enum Shade : byte
    {
        Light = 1,
        Mid = 2,
        Dark = 200,
        Max = 255,
    }

    public readonly struct Key : IEquatable<Key>, IComparable<Key>
    {
        public readonly int Id;
        public readonly int Tag;

        public Key(int id, int tag)
        {
            Id = id;
            Tag = tag;
        }

        public bool Equals(Key other) => Id == other.Id;

        public override int GetHashCode() => Id;

        public int CompareTo(Key other) => Id.CompareTo(other.Id);
    }

    public class Person : IEquatable<Person>
    {
        public readonly int Id;
        public readonly string Label;

        public Person(int id, string label)
        {
            Id = id;
            Label = label;
        }

        public bool Equals(Person other) => other is not null && Id == other.Id;

        public override bool Equals(object obj) => obj is Person other && Equals(other);

        public override int GetHashCode() => Id;
    }

    public sealed class Employee : Person
    {
        public Employee(int id, string label)
            : base(id, label)
        {
        }
    }

    public sealed class Name : IComparable
    {
        public readonly string Text;

        public Name(string text) => Text = text;

        public override bool Equals(object obj) => obj is Name other && string.Equals(Text, other.Text, StringComparison.OrdinalIgnoreCase);

        public override int GetHashCode() => StringComparer.OrdinalIgnoreCase.GetHashCode(Text);

        public int CompareTo(object obj) => string.Compare(Text, ((Name)obj).Text, StringComparison.OrdinalIgnoreCase);
    }
}
