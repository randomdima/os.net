using System;
using System.Collections.Generic;
using System.Threading;
using OsNet.Apps;
using OsNet.Devices;
using OsNet.Vulkan.Abi;
using OsNet.Vulkan.Backend;

namespace OsNet.Vulkan.FrontEnd
{
    /// <summary>
    /// The Vulkan front end's state (GPU-Plan.md §4.0): the backend, every live object by handle, and the instances per
    /// app. An app's instances, and with them everything it made and the backend sessions behind them, are released when
    /// its scope ends (<see cref="IAppResources"/>, OS-Plan.md D31), whatever work it left in flight.
    /// </summary>
    public sealed class VulkanDriver : IAppResources, IGpuObjects
    {
        private static VulkanDriver s_current;

        private readonly List<Instance> _instances = new List<Instance>();
        private long _invalidCalls;
        private long _released;

        public VulkanDriver(IGpuBackend backend) => Backend = backend;

        /// <summary>The driver the C entry points use; the host sets it at start. Without one, there is no GPU.</summary>
        public static VulkanDriver Current
        {
            get => Volatile.Read(ref s_current);
            set => Volatile.Write(ref s_current, value);
        }

        /// <summary>null when the machine has no GPU a backend drives: vkCreateInstance fails with VK_ERROR_INCOMPATIBLE_DRIVER.</summary>
        public IGpuBackend Backend { get; }

        /// <summary>The screen VK_KHR_display shows as a display, and swapchains lease as their presentation port; null without one.</summary>
        public IScreen Screen { get; set; }

        /// <summary>Swapchain images are shown in place when the port can (blob scanout); false copies them, to compare.</summary>
        public bool BlobScanout { get; set; } = true;

        internal HandleTable Handles { get; } = new HandleTable();

        public string Kind => "Vulkan instances";

        /// <summary>Live objects of every kind, instances included.</summary>
        public int LiveObjects => Handles.Live;

        public int LiveInstances
        {
            get
            {
                lock (_instances)
                    return _instances.Count;
            }
        }

        /// <summary>Calls refused for an invalid handle or argument, where the function returns nothing to say so.</summary>
        public long InvalidCalls => Interlocked.Read(ref _invalidCalls);

        /// <summary>Instances released because their app stopped.</summary>
        public long ReleasedInstances => Interlocked.Read(ref _released);

        /// <summary>Called on every invalid call to a function without a result; the first ones are logged.</summary>
        internal void Invalid(string what)
        {
            if (Interlocked.Increment(ref _invalidCalls) <= 16)
                Console.WriteLine("vulkan: invalid call ignored: " + what);
        }

        /// <summary>
        /// A destruction of an unknown object: counted, not logged, since an app whose instance was released (it was
        /// stopped, or lost its device) destroys what it made with handles that are gone, as it should.
        /// </summary>
        internal void UnknownDestroyed() => Interlocked.Increment(ref _invalidCalls);

        internal void Register(Instance instance)
        {
            lock (_instances)
                _instances.Add(instance);
        }

        internal T Get<T>(ulong handle) where T : VkObject => Handles.Get<T>(handle);

        public IGpuObject Find(ulong handle) => Handles.Get<VkObject>(handle) switch
        {
            DeviceChild child => child.Backend,
            CommandBuffer buffer => buffer.Backend,
            Device device => device.Backend,
            Queue queue => queue.Backend,
            _ => null,
        };

        /// <summary>Makes <paramref name="obj"/> findable by a new handle and a child of its instance.</summary>
        internal ulong Add(VkObject obj)
        {
            ulong handle = Handles.Add(obj);
            Instance instance = obj.Instance;
            if (instance != obj)
            {
                lock (instance.Lock)
                    instance.Objects.Add(obj);
            }
            return handle;
        }

        internal void Remove(VkObject obj)
        {
            Handles.Remove(obj);
            Instance instance = obj.Instance;
            if (instance != obj)
            {
                lock (instance.Lock)
                    instance.Objects.Remove(obj);
            }
        }

        /// <summary>
        /// Ends <paramref name="instance"/>: its handles and its children's stop working, and the backend session (for
        /// Venus: the context, its blobs, every host object) is released. <paramref name="abort"/>: the app may still be
        /// using it (it is being stopped), so threads waiting on its fences are woken with device loss first.
        /// </summary>
        internal void Release(Instance instance, string reason, bool abort = false)
        {
            if (!instance.MarkReleased())
                return;
            lock (_instances)
                _instances.Remove(instance);
            VkObject[] children;
            lock (instance.Lock)
            {
                children = new VkObject[instance.Objects.Count];
                instance.Objects.CopyTo(children);
                instance.Objects.Clear();
            }
            // The screens go back to the console before the session takes the swapchains' images with it.
            foreach (VkObject child in children)
            {
                if (child is Swapchain swapchain)
                    swapchain.Stop();
            }
            foreach (VkObject child in children)
            {
                if (child is Surface surface)
                    VulkanAbi.ReleasePort(surface);
            }
            foreach (VkObject child in children)
                Handles.Remove(child);
            Handles.Remove(instance);
            IGpuSession session = instance.Session;
            if (session != null)
            {
                if (abort)
                    session.Abort(reason);
                session.Dispose();
            }
            foreach (VkObject child in children)
            {
                if (child is Swapchain swapchain)
                {
                    swapchain.Close(TimeSpan.FromSeconds(2));
                    Console.WriteLine("vulkan: swapchain " + swapchain.Report());
                }
            }
        }

        public int CountOwnedBy(int app)
        {
            int count = 0;
            lock (_instances)
            {
                foreach (Instance instance in _instances)
                    count += instance.Owner == app ? 1 : 0;
            }
            return count;
        }

        public int ReleaseOwnedBy(int app)
        {
            List<Instance> owned = new List<Instance>();
            lock (_instances)
            {
                foreach (Instance instance in _instances)
                {
                    if (instance.Owner == app)
                        owned.Add(instance);
                }
            }
            foreach (Instance instance in owned)
            {
                Release(instance, "app " + app + " stopped", abort: true);
                Interlocked.Increment(ref _released);
            }
            return owned.Count;
        }
    }
}
