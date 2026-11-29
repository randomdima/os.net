using System.Threading;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// A map from non-zero addresses (MethodTables, cells) to objects, for the engine's hot paths: lookups
    /// take no lock; adds are serialised.
    /// </summary>
    /// <remarks>
    /// Open addressing with linear probing. An add writes the value before publishing the key, and growing publishes a
    /// complete new table, so a reader sees either no entry or a complete one. Superseded tables are left to the GC.
    /// </remarks>
    internal sealed class AddressMap<T> where T : class
    {
        private sealed class Table
        {
            public readonly nint[] Keys;
            public readonly T[] Values;
            public int Count;

            public Table(int capacity)
            {
                Keys = new nint[capacity];
                Values = new T[capacity];
            }
        }

        private Table _table = new Table(256);
        private readonly Lock _lock = new Lock();

        /// <summary>The value added for <paramref name="key"/>, or null.</summary>
        public T Get(nint key)
        {
            Table table = Volatile.Read(ref _table);
            int mask = table.Keys.Length - 1;
            for (int i = Hash(key) & mask; ; i = (i + 1) & mask)
            {
                nint found = Volatile.Read(ref table.Keys[i]);
                if (found == key)
                    return table.Values[i];
                if (found == 0)
                    return null;
            }
        }

        /// <summary>Adds <paramref name="value"/> unless <paramref name="key"/> has one; returns the value the map keeps.</summary>
        public T GetOrAdd(nint key, T value)
        {
            lock (_lock)
            {
                T existing = Get(key);
                if (existing != null)
                    return existing;
                Table table = _table;
                if ((table.Count + 1) * 2 > table.Keys.Length)
                {
                    var larger = new Table(table.Keys.Length * 2);
                    for (int i = 0; i < table.Keys.Length; i++)
                    {
                        if (table.Keys[i] != 0)
                            Insert(larger, table.Keys[i], table.Values[i]);
                    }
                    Volatile.Write(ref _table, larger);
                    table = larger;
                }
                Insert(table, key, value);
                return value;
            }
        }

        /// <summary>Removes <paramref name="keys"/>: a new table without them is published whole.</summary>
        public void Remove(System.Collections.Generic.HashSet<nint> keys)
        {
            if (keys.Count == 0)
                return;
            lock (_lock)
            {
                Table table = _table;
                var rebuilt = new Table(table.Keys.Length);
                for (int i = 0; i < table.Keys.Length; i++)
                {
                    if (table.Keys[i] != 0 && !keys.Contains(table.Keys[i]))
                        Insert(rebuilt, table.Keys[i], table.Values[i]);
                }
                Volatile.Write(ref _table, rebuilt);
            }
        }

        private static void Insert(Table table, nint key, T value)
        {
            int mask = table.Keys.Length - 1;
            int i = Hash(key) & mask;
            while (table.Keys[i] != 0)
                i = (i + 1) & mask;
            table.Values[i] = value;
            Volatile.Write(ref table.Keys[i], key);
            table.Count++;
        }

        /// <summary>Addresses are at least 8-byte aligned: mix the high bits down (Fibonacci hashing).</summary>
        private static int Hash(nint key) => (int)(((ulong)key * 0x9E37_79B9_7F4A_7C15UL) >> 32);
    }
}
