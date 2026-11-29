using System.Runtime;
using System.Runtime.CompilerServices;

namespace OsNet.Kernel.Runtime.Jit
{
    /// <summary>The in-kernel RyuJIT (built from dotnet/runtime v11.0.0, see 2-runtime/code/jit-native) and its JIT-EE entry points.</summary>
    internal static unsafe class RyuJit
    {
        /// <summary>CORINFO_OS (corinfo.h).</summary>
        private const int TargetOsUnix = 1;

        [RuntimeImport("osnet_jit_host"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void* Host();

        [RuntimeImport("jitStartup"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void JitStartup(void* host);

        [RuntimeImport("getJit"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void* GetJit();

        [RuntimeImport("JitSetOs"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void SetOs(void* jit, int os);

        private static void* s_jit;

        /// <summary>The ICorJitCompiler, started on first use.</summary>
        public static void* Compiler
        {
            get
            {
                if (s_jit == null)
                {
                    NativeSupport.RunStaticConstructors();
                    JitStartup(Host());
                    s_jit = GetJit();
                    SetOs(s_jit, TargetOsUnix);    // SysV calling convention and unwind format
                }
                return s_jit;
            }
        }
    }
}
