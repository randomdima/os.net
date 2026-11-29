using System;
using OsNet.Drivers.Virtio;
using OsNet.Vulkan.Backend;
using static OsNet.Vulkan.Venus.VenusProtocol;

namespace OsNet.Vulkan.Venus
{
    /// <summary>
    /// The Venus backend (GPU-Plan.md §4.0, V3): each session is a Venus context of its own on the virtio-gpu device, so
    /// an app's Vulkan objects live in a context the app owns, and releasing it releases them all in the host. Objects
    /// are named by the front end's handles, which serve as Venus object ids.
    /// </summary>
    public sealed unsafe class VenusBackend : IGpuBackend
    {
        private readonly VirtioGpu _gpu;

        /// <summary>Speaks the protocol the device's Venus capset describes.</summary>
        /// <exception cref="NotSupportedException">The device has no Venus capset or no host-visible region.</exception>
        public VenusBackend(VirtioGpu gpu)
        {
            _gpu = gpu;
            if (gpu.FindCapset(VirtioGpuCapset.Venus) == null || gpu.HostVisibleBytes == 0)
                throw new NotSupportedException("venus: the device offers no Venus capset or no host-visible region");
            byte[] data = gpu.GetCapset(VirtioGpuCapset.Venus);
            if (!VenusCapset.TryParse(data, out VenusCapset capset) || capset.WireFormatVersion != 1)
                throw new NotSupportedException("venus: unsupported wire format " + capset.WireFormatVersion);
            Capset = capset;
            SetRendererProtocol(capset.VkXmlVersion, VenusCapset.ExtensionMask(data));
        }

        public string Name => "venus";
        public VenusCapset Capset { get; }
        public VirtioGpu Gpu => _gpu;

        public IGpuSession Open(VkInstanceCreateInfo* info, ulong handle, IGpuObjects objects) => new VenusSession(this, info, handle, objects);
    }

    /// <summary>One VkInstance: a Venus context with its instance in the host.</summary>
    internal sealed unsafe class VenusSession : IGpuSession
    {
        private readonly ulong _instance;

        public VenusSession(VenusBackend backend, VkInstanceCreateInfo* info, ulong handle, IGpuObjects objects)
        {
            Objects = objects;
            string name = info->pApplicationInfo != null && info->pApplicationInfo->pApplicationName != null
                ? System.Runtime.InteropServices.Marshal.PtrToStringUTF8((nint)info->pApplicationInfo->pApplicationName) : "vulkan";
            Connection = new VenusConnection(backend.Gpu, name);
            try
            {
                _instance = handle;
                VkResult result;
                lock (Connection.Sync)
                {
                    VnEncoder* enc;
                    do
                    {
                        enc = Connection.Begin(reply: true);
                        vn_encode_vkCreateInstance(enc, VenusConnection.Flags(true), info, null, &handle);
                    }
                    while (Connection.Retry());
                    result = vn_decode_vkCreateInstance_reply(Connection.Call(), info, null, &handle);
                    Connection.EndCall();
                }
                if (result != VkResult.VK_SUCCESS)
                    throw new VulkanException(result, "venus: vkCreateInstance failed in the host: " + result);
            }
            catch
            {
                Connection.Dispose();
                throw;
            }
        }

        public VenusConnection Connection { get; }
        public IGpuObjects Objects { get; }
        public bool IsLost => Connection.IsLost;

        public int CountAdapters()
        {
            uint count = 0;
            VkResult result = EnumeratePhysicalDevices(&count, null);
            if (result != VkResult.VK_SUCCESS)
                throw new VulkanException(result, "venus: vkEnumeratePhysicalDevices failed in the host: " + result);
            return (int)count;
        }

        public IGpuAdapter[] OpenAdapters(ReadOnlySpan<ulong> handles)
        {
            uint count = (uint)handles.Length;
            var adapters = new IGpuAdapter[count];
            if (count == 0)
                return adapters;
            ulong* ids = stackalloc ulong[(int)count];
            handles.CopyTo(new Span<ulong>(ids, (int)count));
            VkResult result = EnumeratePhysicalDevices(&count, ids);
            if (result is not (VkResult.VK_SUCCESS or VkResult.VK_INCOMPLETE) || count != handles.Length)
                throw new VulkanException(VkResult.VK_ERROR_INITIALIZATION_FAILED, "venus: the host's physical devices changed: " + result);
            for (int i = 0; i < adapters.Length; i++)
                adapters[i] = new VenusAdapter(this, handles[i]);
            return adapters;
        }

        private VkResult EnumeratePhysicalDevices(uint* count, ulong* ids)
        {
            ulong instance = _instance;
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: true);
                    vn_encode_vkEnumeratePhysicalDevices(enc, VenusConnection.Flags(true), instance, count, ids);
                }
                while (Connection.Retry());
                VkResult result = vn_decode_vkEnumeratePhysicalDevices_reply(Connection.Call(), instance, count, ids);
                Connection.EndCall();
                return result;
            }
        }

        public void Abort(string reason) => Connection.Lose(reason);

        public void Dispose() => Connection.Dispose();
    }

    /// <summary>A host physical device in a session; what it reports is asked of the host each time.</summary>
    internal sealed unsafe class VenusAdapter(VenusSession session, ulong handle) : IGpuAdapter
    {
        private VkQueueFamilyProperties[] _families;

        private VenusConnection Connection => session.Connection;

        public void GetProperties(VkPhysicalDeviceProperties* properties)
        {
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: true);
                    vn_encode_vkGetPhysicalDeviceProperties(enc, VenusConnection.Flags(true), handle, properties);
                }
                while (Connection.Retry());
                vn_decode_vkGetPhysicalDeviceProperties_reply(Connection.Call(), handle, properties);
                Connection.EndCall();
            }
        }

        public void GetProperties2(VkPhysicalDeviceProperties2* properties)
        {
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: true);
                    vn_encode_vkGetPhysicalDeviceProperties2(enc, VenusConnection.Flags(true), handle, properties);
                }
                while (Connection.Retry());
                vn_decode_vkGetPhysicalDeviceProperties2_reply(Connection.Call(), handle, properties);
                Connection.EndCall();
            }
        }

        public void GetFeatures(VkPhysicalDeviceFeatures* features)
        {
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: true);
                    vn_encode_vkGetPhysicalDeviceFeatures(enc, VenusConnection.Flags(true), handle, features);
                }
                while (Connection.Retry());
                vn_decode_vkGetPhysicalDeviceFeatures_reply(Connection.Call(), handle, features);
                Connection.EndCall();
            }
        }

        public void GetFeatures2(VkPhysicalDeviceFeatures2* features)
        {
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: true);
                    vn_encode_vkGetPhysicalDeviceFeatures2(enc, VenusConnection.Flags(true), handle, features);
                }
                while (Connection.Retry());
                vn_decode_vkGetPhysicalDeviceFeatures2_reply(Connection.Call(), handle, features);
                Connection.EndCall();
            }
        }

        public void GetMemoryProperties(VkPhysicalDeviceMemoryProperties* properties)
        {
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: true);
                    vn_encode_vkGetPhysicalDeviceMemoryProperties(enc, VenusConnection.Flags(true), handle, properties);
                }
                while (Connection.Retry());
                vn_decode_vkGetPhysicalDeviceMemoryProperties_reply(Connection.Call(), handle, properties);
                Connection.EndCall();
            }
        }

        public int GetQueueFamilies(Span<VkQueueFamilyProperties> families)
        {
            if (_families == null)
            {
                uint count = 0;
                QueueFamilies(&count, null);
                var all = new VkQueueFamilyProperties[count];
                fixed (VkQueueFamilyProperties* output = all)
                    QueueFamilies(&count, output);
                _families = all[..(int)count];
            }
            _families.AsSpan(0, Math.Min(families.Length, _families.Length)).CopyTo(families);
            return _families.Length;
        }

        private void QueueFamilies(uint* count, VkQueueFamilyProperties* output)
        {
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: true);
                    vn_encode_vkGetPhysicalDeviceQueueFamilyProperties(enc, VenusConnection.Flags(true), handle, count, output);
                }
                while (Connection.Retry());
                vn_decode_vkGetPhysicalDeviceQueueFamilyProperties_reply(Connection.Call(), handle, count, output);
                Connection.EndCall();
            }
        }

        public void GetFormatProperties(VkFormat format, VkFormatProperties* properties)
        {
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: true);
                    vn_encode_vkGetPhysicalDeviceFormatProperties(enc, VenusConnection.Flags(true), handle, format, properties);
                }
                while (Connection.Retry());
                vn_decode_vkGetPhysicalDeviceFormatProperties_reply(Connection.Call(), handle, format, properties);
                Connection.EndCall();
            }
        }

        public VkResult GetImageFormatProperties(VkFormat format, VkImageType type, VkImageTiling tiling, uint usage, uint flags, VkImageFormatProperties* properties)
        {
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: true);
                    vn_encode_vkGetPhysicalDeviceImageFormatProperties(enc, VenusConnection.Flags(true), handle, format, type, tiling, usage, flags, properties);
                }
                while (Connection.Retry());
                VkResult result = vn_decode_vkGetPhysicalDeviceImageFormatProperties_reply(Connection.Call(), handle, format, type, tiling, usage, flags, properties);
                Connection.EndCall();
                return result;
            }
        }

        /// <summary>None: the front end exposes no device extension yet, so the host's are not asked for.</summary>
        public int GetExtensions(Span<VkExtensionProperties> extensions) => 0;

        public IGpuDevice CreateDevice(VkDeviceCreateInfo* info, ulong device)
        {
            VkResult result;
            lock (Connection.Sync)
            {
                VnEncoder* enc;
                do
                {
                    enc = Connection.Begin(reply: true);
                    vn_encode_vkCreateDevice(enc, VenusConnection.Flags(true), handle, info, null, &device);
                }
                while (Connection.Retry());
                result = vn_decode_vkCreateDevice_reply(Connection.Call(), handle, info, null, &device);
                Connection.EndCall();
            }
            if (result != VkResult.VK_SUCCESS)
                throw new VulkanException(result, "venus: vkCreateDevice failed in the host: " + result);
            return new VenusDevice(session, device);
        }
    }
}
