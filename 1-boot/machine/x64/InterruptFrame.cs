using System.Runtime.InteropServices;

namespace OsNet.Kernel.Arch.X64
{
    /// <summary>
    /// Register state of an interrupted context, built by <c>isr_common</c> in <c>1-boot/machine/boot/entry.S</c>.
    /// Field order is the reverse of that file's push order, followed by the CPU-pushed frame.
    /// </summary>
    /// <remarks>Handlers may modify it; the modified state is restored by <c>iretq</c>.</remarks>
    [StructLayout(LayoutKind.Sequential)]
    internal struct InterruptFrame
    {
        public ulong R15, R14, R13, R12, R11, R10, R9, R8;
        public ulong Rbp, Rdi, Rsi, Rdx, Rcx, Rbx, Rax;
        public ulong Vector;
        /// <summary>CPU error code, or 0 for vectors without one.</summary>
        public ulong ErrorCode;
        public ulong Rip, Cs, Rflags, Rsp, Ss;
    }

    internal static class ExceptionVector
    {
        public const byte DivideError = 0;
        public const byte Debug = 1;
        public const byte Nmi = 2;
        public const byte Breakpoint = 3;
        public const byte InvalidOpcode = 6;
        public const byte DoubleFault = 8;
        public const byte GeneralProtection = 13;
        public const byte PageFault = 14;
        public const byte MachineCheck = 18;
        public const byte SimdFloatingPoint = 19;

        public const int Count = 32;

        public static string Name(ulong vector)
        {
            switch (vector)
            {
                case 0: return "#DE divide error";
                case 1: return "#DB debug";
                case 2: return "NMI";
                case 3: return "#BP breakpoint";
                case 4: return "#OF overflow";
                case 5: return "#BR bound range";
                case 6: return "#UD invalid opcode";
                case 7: return "#NM device not available";
                case 8: return "#DF double fault";
                case 10: return "#TS invalid TSS";
                case 11: return "#NP segment not present";
                case 12: return "#SS stack fault";
                case 13: return "#GP general protection";
                case 14: return "#PF page fault";
                case 16: return "#MF x87 floating point";
                case 17: return "#AC alignment check";
                case 18: return "#MC machine check";
                case 19: return "#XM SIMD floating point";
                case 20: return "#VE virtualization";
                case 21: return "#CP control protection";
                default: return vector < Count ? "reserved exception" : "interrupt";
            }
        }
    }

    /// <summary>Page-fault error code bits.</summary>
    internal static class PageFaultError
    {
        public const ulong Present = 1 << 0;
        public const ulong Write = 1 << 1;
        public const ulong User = 1 << 2;
        public const ulong ReservedBit = 1 << 3;
        public const ulong InstructionFetch = 1 << 4;
    }
}
