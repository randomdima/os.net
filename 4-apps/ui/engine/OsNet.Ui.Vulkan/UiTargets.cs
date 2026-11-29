using System;
using OsNet.Samples.Vulkan;
using Vortice.Vulkan;

namespace OsNet.Ui.Vulkan
{
    /// <summary>The renderer's Vulkan device: an instance and a graphics queue (with the screen's extensions when it presents).</summary>
    public sealed class UiDevice : IDisposable
    {
        /// <summary>What the renderer draws into: the samples' and the screen's format, blended in its own (sRGB) space.</summary>
        /// <remarks>Android's swapchains need not offer B8G8R8A8; its compatibility definition requires R8G8B8A8.</remarks>
        public static VkFormat Format => OperatingSystem.IsAndroid() ? VkFormat.R8G8B8A8Unorm : VkFormat.B8G8R8A8Unorm;

        private UiDevice(Gpu gpu, UiSurface surface)
        {
            Gpu = gpu;
            Surface = surface;
        }

        internal Gpu Gpu { get; }

        /// <summary>The kind of surface the device can present to; null for one that only renders off the screen.</summary>
        public UiSurface Surface { get; }
        public bool CanPresent => Surface != null;
        public string Name => Gpu.Name;

        /// <summary>Draws with Vulkan 1.3's dynamic rendering and synchronization2; else with 1.1's render pass and barriers.</summary>
        public bool Vulkan13 => Gpu.Vulkan13;

        /// <summary>A device for <paramref name="application"/>; with <paramref name="screen"/>, one that can present to the display.</summary>
        public static UiDevice Create(string application, bool screen, string preferredDevice = null)
            => Create(application, screen ? UiSurface.Screen : null, preferredDevice);

        /// <summary>A device for <paramref name="application"/> that can present to <paramref name="surface"/>'s kind; with none, off the screen only.</summary>
        /// <param name="preferredDevice">Part of a device's name to prefer: llvmpipe (lavapipe) renders the same frames on any host.</param>
        /// <param name="vulkan13">False draws as on a Vulkan 1.1 device: tests of that path.</param>
        /// <exception cref="VulkanException">No Vulkan, or no device that draws.</exception>
        public static UiDevice Create(string application, UiSurface surface, string preferredDevice = null, bool vulkan13 = true)
        {
            try
            {
                return new UiDevice(new Gpu(application, graphics: true, surface?.InstanceExtensions, surface != null ? ScreenPresenter.DeviceExtensions : null, preferredDevice, vulkan13), surface);
            }
            catch (VulkanFailure e)
            {
                throw new VulkanException(e.Message, e.Result);
            }
        }

        public void Dispose() => Gpu.Dispose();
    }

    /// <summary>A failed Vulkan call; <see cref="DeviceLost"/> when the GPU went away and everything must be made anew.</summary>
    public sealed class VulkanException(string message, VkResult result) : Exception(message)
    {
        public VkResult Result => result;
        public bool DeviceLost => result == VkResult.ErrorDeviceLost;
    }

    /// <summary>The renderer as the samples' presenters draw a scene.</summary>
    internal sealed class RendererScene(UiRenderer renderer) : IScene
    {
        public ImageWrite Written => ImageWrite.ColourAttachment;
        public string Checked => "";

        public void Advance(long frame, double seconds)
        {
        }

        public void Record(VkCommandBuffer commands, VkImage image, VkImageView view, VkExtent2D extent) => renderer.Record(commands, image, view, extent);

        public int Check(ReadOnlySpan<uint> pixels, int width, int height) => 0;

        public void Dispose()
        {
        }
    }

    /// <summary>Frames rendered into an image off the screen and read back: references, tests, the harness.</summary>
    public sealed class UiOffscreen : IDisposable
    {
        private readonly OffscreenTarget _target;
        private readonly CommandRecorder _recorder;

        public UiOffscreen(UiDevice device, int width, int height)
        {
            _target = new OffscreenTarget(device.Gpu, new VkExtent2D(width, height), UiDevice.Format);
            _recorder = device.Gpu.CreateRecorder();
        }

        public int Width => (int)_target.Extent.width;
        public int Height => (int)_target.Extent.height;

        /// <summary>Renders the renderer's display list and waits; the frame as B8G8R8A8 words, <see cref="Width"/> per row.</summary>
        public ReadOnlySpan<uint> Render(UiRenderer renderer)
        {
            try
            {
                _recorder.Begin();
                _target.Record(_recorder.Buffer, new RendererScene(renderer), readBack: true);
                _recorder.End();
                _recorder.SubmitAndWait();
            }
            catch (VulkanFailure e)
            {
                throw new VulkanException(e.Message, e.Result);
            }
            return _target.Pixels.As<uint>()[..(Width * Height)];
        }

        public void Dispose()
        {
            _recorder.Dispose();
            _target.Dispose();
        }
    }

    /// <summary>
    /// The screen: a surface (VK_KHR_display's display, or a window's) through a swapchain (UI-Engine-Plan.md §4.9). A frame
    /// is presented only when asked, so an unchanged page costs no submission; a new screen size shows as <see cref="Resized"/>.
    /// </summary>
    public sealed class UiScreen : IDisposable
    {
        private readonly Gpu _gpu;
        private readonly ScreenPresenter _presenter;
        private readonly RendererScene _scene;
        private GpuBuffer _readBack;

        private UiScreen(Gpu gpu, ScreenPresenter presenter, UiRenderer renderer)
        {
            _gpu = gpu;
            _presenter = presenter;
            _scene = new RendererScene(renderer);
        }

        /// <summary>The display for <paramref name="renderer"/>, or null with the reason (no display, or another app has it).</summary>
        public static UiScreen TryCreate(UiDevice device, UiRenderer renderer, bool mailbox, out string reason)
            => TryCreate(device, renderer, UiSurface.Screen, mailbox, 0, 0, out reason);

        /// <summary>
        /// The screen on <paramref name="surface"/> for <paramref name="renderer"/>, or null with the reason. A window's
        /// surface starts at <paramref name="width"/> by <paramref name="height"/> (<see cref="Resize"/> follows it).
        /// <paramref name="translucent"/>: the compositor blends the frames' alpha, where it can (<see cref="Translucent"/>).
        /// </summary>
        public static UiScreen TryCreate(UiDevice device, UiRenderer renderer, UiSurface surface, bool mailbox, int width, int height, out string reason, bool translucent = false)
        {
            if (device.Surface?.Kind != surface.Kind)
            {
                reason = $"the device was made without the {surface.Kind} surface's extensions";
                return null;
            }
            try
            {
                VkSurfaceKHR handle = surface.Create(device.Gpu, out reason);
                if (handle == VkSurfaceKHR.Null)
                    return null;
                ScreenPresenter presenter = ScreenPresenter.TryCreate(device.Gpu, handle, UiDevice.Format, mailbox, new VkExtent2D(width, height), out reason, translucent);
                return presenter == null ? null : new UiScreen(device.Gpu, presenter, renderer);
            }
            catch (VulkanFailure e)
            {
                throw new VulkanException(e.Message, e.Result);
            }
        }

        public int Width => (int)_presenter.Extent.width;
        public int Height => (int)_presenter.Extent.height;

        /// <summary>The compositor blends the frames' (premultiplied) alpha with what is behind the window.</summary>
        public bool Translucent => _presenter.Translucent;

        /// <summary>The window's new size, for a surface that leaves it to the swapchain; taken at the next <see cref="CheckResized"/> or present.</summary>
        public void Resize(int width, int height) => _presenter.RequestedExtent = new VkExtent2D(width, height);

        /// <summary>Whether the last present read its frame back.</summary>
        public bool FrameRead { get; private set; }

        /// <summary>The frame the last present read back, as B8G8R8A8 words, <see cref="Width"/> per row.</summary>
        public ReadOnlySpan<uint> Frame => FrameRead ? _readBack.As<uint>()[..(Width * Height)] : default;

        /// <summary>The screen wants another size: the swapchain was made anew, and the page should be laid out again at it.</summary>
        public bool Resized { get; private set; }

        private bool _recreatedInPresent;

        /// <summary>The last present's wait for a swapchain image, in milliseconds (the screen's pace, not work).</summary>
        public double LastAcquireMilliseconds { get; private set; }

        /// <summary>
        /// Presents a frame of the renderer's display list; returns the app thread's milliseconds of work for it (recording,
        /// submitting, presenting; the wait for an image is <see cref="LastAcquireMilliseconds"/>). With
        /// <paramref name="readBack"/>, also copies the swapchain image into <see cref="Frame"/> and waits for it.
        /// </summary>
        public double Present(bool readBack = false)
        {
            try
            {
                ulong bytes = _presenter.Extent.width * _presenter.Extent.height * 4;
                if (readBack && (_readBack == null || _readBack.Size < bytes))
                {
                    _readBack?.Dispose();
                    _readBack = _gpu.CreateBuffer(bytes, hostVisible: true);
                }
                ScreenPresenter.FrameTimes times = _presenter.Present(_scene, readBack ? _readBack : null);
                FrameRead = readBack && times.Drawn;
                Resized = times.Recreated;
                _recreatedInPresent |= times.Recreated;
                LastAcquireMilliseconds = times.Acquire;
                return times.Record + times.Submit + times.Present;
            }
            catch (VulkanFailure e)
            {
                throw new VulkanException(e.Message, e.Result);
            }
        }

        /// <summary>
        /// Whether the display's size changed since the last check: a present made the swapchain anew (it was out of date), or
        /// the surface's size differs from it, which makes it anew now. A round trip: polled, not per frame.
        /// </summary>
        public bool CheckResized()
        {
            try
            {
                Resized = _presenter.SurfaceChanged() | _recreatedInPresent;
                _recreatedInPresent = false;
                return Resized;
            }
            catch (VulkanFailure e)
            {
                throw new VulkanException(e.Message, e.Result);
            }
        }

        public void Dispose()
        {
            _presenter.Dispose();
            _readBack?.Dispose();
        }
    }
}
