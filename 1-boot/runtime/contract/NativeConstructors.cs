using System.Runtime;
using System.Runtime.CompilerServices;

namespace OsNet.Kernel.Runtime
{
    /// <summary>The C++ static constructors of the native code linked into the image (the GC's and the JIT's glue).</summary>
    internal static unsafe class NativeConstructors
    {
        [RuntimeImport("osnet_init_array_bounds"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void InitArrayBounds(delegate* unmanaged<void>** start, delegate* unmanaged<void>** end);

        private static bool s_constructed;

        /// <summary>Runs them once, before the GC or the JIT is first used.</summary>
        public static void Run()
        {
            if (s_constructed)
                return;
            s_constructed = true;
            delegate* unmanaged<void>* start;
            delegate* unmanaged<void>* end;
            InitArrayBounds(&start, &end);
            for (delegate* unmanaged<void>* constructor = start; constructor < end; constructor++)
                (*constructor)();
        }
    }
}
