using System;
using OsNet.Samples.Vulkan;
using Vortice.Vulkan;

namespace OsNet.Ui.Vulkan
{
    /// <summary>What a platform presents to: the kinds of Vulkan surface.</summary>
    public enum UiSurfaceKind
    {
        /// <summary>VK_KHR_display: the GPU's display, full screen (os.net).</summary>
        Display,

        /// <summary>VK_KHR_wayland_surface: a <c>wl_surface</c> on a <c>wl_display</c>.</summary>
        Wayland,

        /// <summary>VK_KHR_win32_surface: an <c>HWND</c> of an <c>HINSTANCE</c>.</summary>
        Win32,

        /// <summary>VK_KHR_xcb_surface: an X11 window on an <c>xcb_connection_t</c>.</summary>
        Xcb,

        /// <summary>VK_KHR_android_surface: an <c>ANativeWindow</c>.</summary>
        Android,
    }

    /// <summary>
    /// The surface a screen presents to (Cross-Platform-Plan.md §4): a kind and the platform's native handles, which the
    /// platform owns and keeps alive while the screen exists. Only the instance extensions and the surface's creation differ
    /// between platforms; the swapchain is the same.
    /// </summary>
    public sealed class UiSurface
    {
        private UiSurface(UiSurfaceKind kind, nint display, nint window) => (Kind, Display, Window) = (kind, display, window);

        public UiSurfaceKind Kind { get; }

        /// <summary>The <c>wl_display*</c>, <c>HINSTANCE</c> or <c>xcb_connection_t*</c>; 0 for a display or Android.</summary>
        public nint Display { get; }

        /// <summary>The <c>wl_surface*</c>, <c>HWND</c>, X11 window id or <c>ANativeWindow*</c>; 0 for a display.</summary>
        public nint Window { get; }

        /// <summary>The GPU's first display, as os.net has it.</summary>
        public static UiSurface Screen { get; } = new UiSurface(UiSurfaceKind.Display, 0, 0);

        public static UiSurface Wayland(nint display, nint surface) => new UiSurface(UiSurfaceKind.Wayland, display, surface);

        public static UiSurface Win32(nint instance, nint window) => new UiSurface(UiSurfaceKind.Win32, instance, window);

        public static UiSurface Xcb(nint connection, uint window) => new UiSurface(UiSurfaceKind.Xcb, connection, (nint)window);

        public static UiSurface Android(nint nativeWindow) => new UiSurface(UiSurfaceKind.Android, 0, nativeWindow);

        /// <summary>Whether the swapchain's extent follows the surface (a display's mode) rather than the window's size.</summary>
        public bool SizedBySurface => Kind == UiSurfaceKind.Display;

        internal string[] InstanceExtensions => Kind switch
        {
            UiSurfaceKind.Wayland => ["VK_KHR_surface", "VK_KHR_wayland_surface"],
            UiSurfaceKind.Win32 => ["VK_KHR_surface", "VK_KHR_win32_surface"],
            UiSurfaceKind.Xcb => ["VK_KHR_surface", "VK_KHR_xcb_surface"],
            UiSurfaceKind.Android => ["VK_KHR_surface", "VK_KHR_android_surface"],
            _ => ScreenPresenter.InstanceExtensions,
        };

        /// <summary>The Vulkan surface; null, with the reason, when there is none to present to.</summary>
        internal unsafe VkSurfaceKHR Create(Gpu gpu, out string reason)
        {
            VkSurfaceKHR surface;
            reason = null;
            switch (Kind)
            {
                case UiSurfaceKind.Wayland:
                {
                    var info = new VkWaylandSurfaceCreateInfoKHR { display = Display, surface = Window };
                    Gpu.Check(gpu.InstanceApi.vkCreateWaylandSurfaceKHR(&info, null, &surface), "vkCreateWaylandSurfaceKHR");
                    return surface;
                }
                case UiSurfaceKind.Win32:
                {
                    var info = new VkWin32SurfaceCreateInfoKHR { hinstance = Display, hwnd = Window };
                    Gpu.Check(gpu.InstanceApi.vkCreateWin32SurfaceKHR(&info, null, &surface), "vkCreateWin32SurfaceKHR");
                    return surface;
                }
                case UiSurfaceKind.Xcb:
                {
                    var info = new VkXcbSurfaceCreateInfoKHR { connection = Display, window = (uint)Window };
                    Gpu.Check(gpu.InstanceApi.vkCreateXcbSurfaceKHR(&info, null, &surface), "vkCreateXcbSurfaceKHR");
                    return surface;
                }
                case UiSurfaceKind.Android:
                {
                    var info = new VkAndroidSurfaceCreateInfoKHR { window = Window };
                    Gpu.Check(gpu.InstanceApi.vkCreateAndroidSurfaceKHR(&info, null, &surface), "vkCreateAndroidSurfaceKHR");
                    return surface;
                }
                default:
                    return ScreenPresenter.CreateDisplaySurface(gpu, out reason);
            }
        }
    }
}
