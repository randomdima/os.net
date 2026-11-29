using System.Collections.Generic;

namespace OsNet.Kernel.Platform
{
    /// <summary>Objects behind small integer handles, as an ABI hands them out; 0 is never a handle.</summary>
    internal sealed class HandleTable<T> where T : class
    {
        private readonly Dictionary<nint, T> _items = new Dictionary<nint, T>();
        private readonly System.Threading.Lock _lock = new System.Threading.Lock();
        private nint _next = 1;

        public nint Add(T item)
        {
            lock (_lock)
            {
                nint handle = _next++;
                _items.Add(handle, item);
                return handle;
            }
        }

        /// <summary>The object behind <paramref name="handle"/>, or null.</summary>
        public T Get(nint handle)
        {
            lock (_lock)
                return _items.TryGetValue(handle, out T item) ? item : null;
        }

        /// <summary>Puts <paramref name="item"/> behind an existing <paramref name="handle"/>; false if it is not in the table.</summary>
        public bool Replace(nint handle, T item)
        {
            lock (_lock)
            {
                if (!_items.ContainsKey(handle))
                    return false;
                _items[handle] = item;
                return true;
            }
        }

        /// <summary>Takes the object out of the table; null if <paramref name="handle"/> was not in it.</summary>
        public T Remove(nint handle)
        {
            lock (_lock)
                return _items.Remove(handle, out T item) ? item : null;
        }
    }
}
