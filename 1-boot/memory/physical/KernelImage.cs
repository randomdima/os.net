using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace OsNet.Kernel.Memory
{
    /// <summary>Section bounds of the loaded kernel image, from the symbols in <c>1-boot/machine/boot/linker.ld</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct KernelImage
    {
        public ulong Start, TextEnd, RodataStart, RodataEnd, DataStart, End;

        [RuntimeImport("osnet_kernel_layout"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void ReadLayout(KernelImage* layout);

        public static KernelImage Current
        {
            get
            {
                KernelImage image;
                ReadLayout(&image);
                return image;
            }
        }

        public bool IsText(ulong address) => address >= Start && address < TextEnd;
    }
}
