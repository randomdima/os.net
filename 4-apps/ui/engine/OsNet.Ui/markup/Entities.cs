using System;

namespace OsNet.Ui.Parsing
{
    /// <summary>HTML's named character references (generated: Entities.g.cs).</summary>
    internal static partial class Entities
    {
        /// <summary>The characters <paramref name="name"/> (without "&amp;" and ";") stands for, or null.</summary>
        public static string Find(ReadOnlySpan<char> name)
        {
            int low = 0, high = Names.Length - 1;
            while (low <= high)
            {
                int middle = (low + high) >>> 1;
                int order = Names[middle].AsSpan().SequenceCompareTo(name);
                if (order == 0)
                    return Values[middle];
                if (order < 0)
                    low = middle + 1;
                else
                    high = middle - 1;
            }
            return null;
        }
    }
}
