using System;
using OsNet.Ui.Css;

namespace OsNet.Ui.Style
{
    /// <summary>
    /// One group's computed values (UI-Engine-Plan.md §4.5, U1.10): immutable, so elements whose values agree share one
    /// group, and an element that changes none of an inherited group shares its parent's. Values are compact (8 bytes);
    /// the objects of those that have one (font lists, gradients) sit beside them, null when none does.
    /// </summary>
    public sealed class StyleGroup
    {
        internal StyleGroup(CompactValue[] values, object[] objects)
        {
            Values = values;
            Objects = objects;
        }

        internal CompactValue[] Values { get; }
        internal object[] Objects { get; }

        internal CssValue Get(int slot) => Values[slot].ToCssValue(Objects?[slot]);

        /// <summary>Equal values: a memory compare, then the objects (font lists by their families, others by equality).</summary>
        internal bool SameValues(ReadOnlySpan<CompactValue> values, ReadOnlySpan<object> objects)
        {
            if (!System.Runtime.InteropServices.MemoryMarshal.AsBytes(Values.AsSpan()).SequenceEqual(System.Runtime.InteropServices.MemoryMarshal.AsBytes(values)))
                return false;
            object[] own = Objects;
            for (int i = 0; i < objects.Length; i++)
            {
                object mine = own?[i], theirs = objects[i];
                if (ReferenceEquals(mine, theirs))
                    continue;
                if (mine is FontFamily[] a && theirs is FontFamily[] b ? !a.AsSpan().SequenceEqual(b) : !Equals(mine, theirs))
                    return false;
            }
            return true;
        }
    }

    /// <summary>The custom properties in effect on an element, inherited down the tree: immutable, sorted by name atom.</summary>
    public sealed class CustomProperties
    {
        public static readonly CustomProperties Empty = new CustomProperties([], []);

        private readonly int[] _names;
        private readonly string[] _values;

        internal CustomProperties(int[] names, string[] values)
        {
            _names = names;
            _values = values;
        }

        public int Count => _names.Length;

        /// <summary>The value of the custom property <paramref name="name"/>, or null when it is not set (or was invalid).</summary>
        public string Get(int name)
        {
            int index = Array.BinarySearch(_names, name);
            return index >= 0 ? _values[index] : null;
        }

        /// <summary>These properties with <paramref name="name"/> set to <paramref name="value"/> (null removes it).</summary>
        internal CustomProperties With(int name, string value)
        {
            int index = Array.BinarySearch(_names, name);
            if (index >= 0)
            {
                if (value == _values[index])
                    return this;
                if (value == null)
                    return new CustomProperties(Remove(_names, index), Remove(_values, index));
                string[] values = (string[])_values.Clone();
                values[index] = value;
                return new CustomProperties(_names, values);
            }
            if (value == null)
                return this;
            int at = ~index;
            return new CustomProperties(Insert(_names, at, name), Insert(_values, at, value));
        }

        private static T[] Insert<T>(T[] array, int at, T item)
        {
            var result = new T[array.Length + 1];
            Array.Copy(array, result, at);
            result[at] = item;
            Array.Copy(array, at, result, at + 1, array.Length - at);
            return result;
        }

        private static T[] Remove<T>(T[] array, int at)
        {
            var result = new T[array.Length - 1];
            Array.Copy(array, result, at);
            Array.Copy(array, at + 1, result, at, array.Length - at - 1);
            return result;
        }
    }

    /// <summary>
    /// An element's computed style: one <see cref="StyleGroup"/> per <see cref="CssGroup"/>, and its custom properties.
    /// Lengths are in px, colours resolved, keywords kept; percentages stay for layout to resolve (§4.5).
    /// </summary>
    public sealed partial class ComputedStyle
    {
        internal ComputedStyle(StyleGroup[] groups, CustomProperties custom)
        {
            Groups = groups;
            Custom = custom;
        }

        internal StyleGroup[] Groups { get; }

        public CustomProperties Custom { get; }

        /// <summary>A computed value as a <see cref="CssValue"/>: for tests and cold paths; hot ones read the typed accessors (ComputedStyle.g.cs).</summary>
        public CssValue this[CssProperty property] => Groups[(int)CssProperties.Group(property)].Get(CssProperties.Slot(property));

        public StyleGroup Group(CssGroup group) => Groups[(int)group];
    }
}
