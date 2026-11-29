using System.Runtime.InteropServices;

namespace OsNet.Ui.Platform.Android;

/// <summary>The NDK's native window (android/native_window_jni.h): what VK_KHR_android_surface presents to.</summary>
internal static partial class Native
{
    /// <summary>The window behind a <c>android.view.Surface</c>, with a reference the caller releases.</summary>
    [LibraryImport("android")]
    internal static partial nint ANativeWindow_fromSurface(nint env, nint surface);

    [LibraryImport("android")]
    internal static partial void ANativeWindow_release(nint window);
}
