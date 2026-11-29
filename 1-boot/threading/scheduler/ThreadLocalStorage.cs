using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OsNet.Kernel.Arch.X64;
using OsNet.Kernel.Memory;

namespace OsNet.Kernel.Threading
{
    /// <summary>
    /// Per-thread copies of the image's TLS template (.tdata + .tbss), addressed FS-relative.
    /// </summary>
    /// <remarks>
    /// x86_64 variant II, which lld assumes when it relaxes TLS accesses in this static link: the thread pointer
    /// (FS base) points just past the TLS block, variables live at negative offsets, and the word at the thread
    /// pointer holds the thread pointer itself. CoreLib's thread statics (e.g. Thread.CurrentThread) live
    /// here, so the collector scans every thread's block.
    /// </remarks>
    internal static unsafe class ThreadLocalStorage
    {
        private const uint FsBaseMsr = 0xC000_0100;
        private const ulong Alignment = 64;

        [StructLayout(LayoutKind.Sequential)]
        private struct Template
        {
            public byte* Start;
            public byte* DataEnd;
            public byte* End;
        }

        [RuntimeImport("osnet_tls_bounds"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void ReadTemplate(Template* template);

        private static Template s_template;

        private static ulong AlignedSize => ((ulong)(s_template.End - s_template.Start) + Alignment - 1) & ~(Alignment - 1);

        public static void Initialize()
        {
            fixed (Template* template = &s_template)
                ReadTemplate(template);
        }

        /// <summary>Allocates and initialises a TLS block; returns its thread pointer (the FS base to load).</summary>
        /// <remarks>From the native heap, aligned by hand: a block is far smaller than the page it used to get.</remarks>
        public static ulong Create(out ulong blockStart)
        {
            ulong size = AlignedSize;
            blockStart = (ulong)NativeHeap.AllocateZeroed(size + 2 * Alignment);
            ulong threadPointer = ((blockStart + Alignment - 1) & ~(Alignment - 1)) + size;
            byte* image = (byte*)threadPointer - size;
            ulong dataSize = (ulong)(s_template.DataEnd - s_template.Start);
            Runtime.MemoryOps.Move(image, s_template.Start, (nuint)dataSize);
            *(ulong*)threadPointer = threadPointer;
            return threadPointer;
        }

        public static void Free(ulong blockStart) => NativeHeap.Free((void*)blockStart);

        /// <summary>Bytes of one thread's block.</summary>
        public static ulong BlockBytes => AlignedSize + 2 * Alignment;

        public static void Activate(ulong threadPointer) => Cpu.WriteMsr(FsBaseMsr, threadPointer);

        /// <summary>Byte range of a thread's TLS variables (for conservative scanning).</summary>
        public static void Range(ulong threadPointer, out ulong low, out ulong high)
        {
            high = threadPointer;
            low = threadPointer - AlignedSize;
        }
    }
}
