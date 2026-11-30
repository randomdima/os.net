using System;
using System.Collections.Generic;
using System.Threading;

namespace OsNet.Vulkan.FrontEnd
{
    /// <summary>The kinds of objects the front end hands out, as the top byte of their handles.</summary>
    internal enum ObjectKind : byte
    {
        Instance = 1,
        PhysicalDevice,
        Device,
        Queue,
        DeviceMemory,
        Buffer,
        DescriptorSetLayout,
        DescriptorPool,
        DescriptorSet,
        PipelineLayout,
        ShaderModule,
        Pipeline,
        CommandPool,
        CommandBuffer,
        Fence,
        Image,
        ImageView,
        Semaphore,
        Display,
        DisplayMode,
        Surface,
        Swapchain,
        Sampler,
        QueryPool,
    }

    /// <summary>
    /// Every live Vulkan object of every app, by handle: a handle is its kind, a generation and a slot, so a stale or
    /// forged handle finds nothing (the C ABI is app ABI: a bad handle must not reach the host's objects).
    /// </summary>
    /// <remarks>
    /// Dispatchable and non-dispatchable handles alike: the front end is the loader, so a dispatchable handle need not
    /// point at a dispatch table. Handles are unique across apps and never 0, which also makes them valid Venus object
    /// ids. Lookups take no lock and allocate nothing.
    /// </remarks>
    internal sealed class HandleTable
    {
        private const int SlotBits = 24;
        private const ulong SlotMask = (1UL << SlotBits) - 1;

        private readonly Lock _lock = new Lock();
        private readonly Stack<int> _free = new Stack<int>();
        private VkObject[] _slots = new VkObject[256];
        private uint[] _generations = new uint[256];
        private int _used;
        private int _live;

        public int Live => Volatile.Read(ref _live);

        /// <summary>Gives <paramref name="obj"/> a handle and makes it findable.</summary>
        public ulong Add(VkObject obj)
        {
            lock (_lock)
            {
                int slot;
                if (_free.Count > 0)
                    slot = _free.Pop();
                else
                {
                    if (_used == _slots.Length)
                    {
                        if (_used == (int)SlotMask)
                            throw new VulkanException(VkResult.VK_ERROR_OUT_OF_HOST_MEMORY, "vulkan: too many live objects");
                        Array.Resize(ref _generations, _slots.Length * 2);
                        VkObject[] grown = new VkObject[_slots.Length * 2];
                        Array.Copy(_slots, grown, _slots.Length);
                        Volatile.Write(ref _slots, grown);
                    }
                    slot = _used++;
                }
                uint generation = ++_generations[slot];
                ulong handle = (ulong)obj.Kind << 56 | (ulong)generation << SlotBits | (uint)(slot + 1);
                obj.Handle = handle;
                Volatile.Write(ref _slots[slot], obj);
                _live++;
                return handle;
            }
        }

        /// <summary>The live object <paramref name="handle"/> names, if it is a <typeparamref name="T"/>; else null.</summary>
        public T Get<T>(ulong handle) where T : VkObject
        {
            long slot = (long)(handle & SlotMask) - 1;
            VkObject[] slots = Volatile.Read(ref _slots);
            if ((ulong)slot >= (ulong)slots.Length)
                return null;
            VkObject obj = Volatile.Read(ref slots[slot]);
            return obj != null && obj.Handle == handle ? obj as T : null;
        }

        public void Remove(VkObject obj)
        {
            lock (_lock)
            {
                long slot = (long)(obj.Handle & SlotMask) - 1;
                if ((ulong)slot < (ulong)_slots.Length && _slots[slot] == obj)
                {
                    Volatile.Write(ref _slots[slot], null);
                    _free.Push((int)slot);
                    _live--;
                }
            }
        }
    }
}
