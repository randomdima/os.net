using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace OsNet.Platform
{
    /// <summary>
    /// The BCL's dynamic loading (NativeLibrary, <c>SystemNative_LoadLibrary</c> and <c>SystemNative_GetProcAddress</c>)
    /// over libraries host services provide in IL: os.net loads no native code (OS-Plan.md D6), so a "library" is a name
    /// and a table of managed entry points, called through function pointers with the C ABI's signatures (D48). The
    /// Vulkan front end registers <c>libvulkan.so.1</c> this way, which is how unmodified bindings find it.
    /// </summary>
    public static unsafe class NativeLibraries
    {
        private static readonly object s_lock = new object();
        private static readonly List<(string[] Names, Func<string, nint> Exports)> s_libraries = new List<(string[], Func<string, nint>)>();
        /// <summary>On the pinned heap: the BCL reads it through the pointer after the call returns.</summary>
        private static readonly byte[] s_notFound = Pinned("os.net: no library of that name (native libraries are not loaded; only those host services provide)");

        private static byte[] Pinned(string text)
        {
            byte[] bytes = GC.AllocateArray<byte>(System.Text.Encoding.UTF8.GetByteCount(text) + 1, pinned: true);
            System.Text.Encoding.UTF8.GetBytes(text, bytes);
            return bytes;
        }

        /// <summary>Makes a library loadable under <paramref name="names"/> (file names, matched without their directory).</summary>
        public static void Register(string[] names, Func<string, nint> exports)
        {
            lock (s_lock)
                s_libraries.Add((names, exports));
        }

        /// <summary>A handle for the library named by <paramref name="filename"/>'s last path segment: its index plus one; 0 if none.</summary>
        [AbiExport("SystemNative_LoadLibrary")]
        public static nint LoadLibrary(byte* filename)
        {
            if (filename == null)
                return 0;
            string name = Path.GetFileName(Marshal.PtrToStringUTF8((nint)filename));
            lock (s_lock)
            {
                for (int i = 0; i < s_libraries.Count; i++)
                {
                    if (Array.IndexOf(s_libraries[i].Names, name) >= 0)
                        return i + 1;
                }
            }
            return 0;
        }

        [AbiExport("SystemNative_GetProcAddress")]
        public static nint GetProcAddress(nint handle, byte* symbol)
        {
            Func<string, nint> exports;
            lock (s_lock)
            {
                if (handle <= 0 || handle > s_libraries.Count || symbol == null)
                    return 0;
                exports = s_libraries[(int)handle - 1].Exports;
            }
            return exports(Marshal.PtrToStringUTF8((nint)symbol));
        }

        /// <summary>Libraries stay: what they export is host code.</summary>
        [AbiExport("SystemNative_FreeLibrary")]
        public static void FreeLibrary(nint handle)
        {
        }

        [AbiExport("SystemNative_GetLoadLibraryError")]
        public static nint GetLoadLibraryError()
        {
            fixed (byte* message = s_notFound)
                return (nint)message;
        }

        /// <summary>The main program exports nothing.</summary>
        [AbiExport("SystemNative_GetDefaultSearchOrderPseudoHandle")]
        public static nint GetDefaultSearchOrderPseudoHandle() => 0;
    }
}
