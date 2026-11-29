using System.Runtime;
using System.Runtime.CompilerServices;
using OsNet.Kernel.Diagnostics;
using OsNet.Kernel.Memory;
using OsNet.Kernel.Time;

namespace OsNet.Kernel.Runtime.Jit
{
    /// <summary>Kernel services for the JIT's native support code (2-runtime/code/jit-native/osnet_native.h), and its static constructors.</summary>
    internal static unsafe class NativeSupport
    {
        [RuntimeImport("osnet_init_array_bounds"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void InitArrayBounds(delegate* unmanaged<void>** start, delegate* unmanaged<void>** end);

        private static bool s_constructed;

        /// <summary>Runs the C++ static constructors of linked native code, once, before the JIT is used.</summary>
        public static void RunStaticConstructors()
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

        [RuntimeExport("osnet_native_alloc")]
        private static void* Allocate(nuint size) => NativeHeap.Allocate(size);

        [RuntimeExport("osnet_native_free")]
        private static void Free(void* block) => NativeHeap.Free(block);

        [RuntimeExport("osnet_log_write")]
        private static void LogWrite(byte* text, int length)
        {
            for (int i = 0; i < length; i++)
                Log.WriteChar((char)text[i]);
        }

        /// <summary>
        /// The JIT gave up (bad IL, an implementation limit, an internal assertion). During a compilation this throws
        /// into <see cref="Execution.JitHost.Compile(Internal.TypeSystem.MethodDesc)"/>, which fails that method only;
        /// anywhere else it is fatal.
        /// </summary>
        [RuntimeExport("osnet_native_fatal")]
        private static void Fatal(byte* reason)
        {
            Log.Write("os.net: native code failed: ");
            Log.WriteAscii(reason);
            Log.WriteChar('\n');
            if (Execution.JitHost.MethodBeingCompiled != null)
                throw new System.InvalidProgramException("RyuJIT: " + new string((sbyte*)reason));
            Panic.Halt("fatal error in native code");
        }

        [RuntimeExport("osnet_tsc_frequency")]
        private static ulong TscFrequency() => Tsc.Frequency;
    }
}
