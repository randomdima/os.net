using OsNet.Kernel.Memory;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// A growable list of addresses in native memory, appended under its owner's lock and read without one, by the
    /// collector while the world is stopped: an append writes the item before it counts it, and growing publishes a
    /// complete copy before it frees the old one.
    /// </summary>
    internal unsafe struct NativeList
    {
        private nint _items;
        private int _count;
        private int _capacity;

        public int Count => System.Threading.Volatile.Read(ref _count);

        public nint this[int index] => ((nint*)System.Threading.Volatile.Read(ref _items))[index];

        public void Set(int index, nint item) => ((nint*)_items)[index] = item;

        public void Add(nint item)
        {
            if (_count == _capacity)
            {
                int capacity = _capacity == 0 ? 32 : _capacity * 2;
                var grown = (nint*)NativeHeap.Allocate((ulong)capacity * (ulong)sizeof(nint));
                if (grown == null)
                    throw new System.OutOfMemoryException();
                var items = (nint*)_items;
                for (int i = 0; i < _count; i++)
                    grown[i] = items[i];
                System.Threading.Volatile.Write(ref _items, (nint)grown);
                _capacity = capacity;
                NativeHeap.Free(items);
            }
            ((nint*)_items)[_count] = item;
            System.Threading.Volatile.Write(ref _count, _count + 1);
        }

        /// <summary>Frees the list's own memory; it is empty after.</summary>
        public void Release()
        {
            NativeHeap.Free((void*)_items);
            _items = 0;
            _count = _capacity = 0;
        }
    }
}
