using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace OsNet.Kernel.Arch.X64
{
    /// <summary>Privileged x86_64 instructions, implemented in <c>1-boot/machine/boot/entry.S</c>.</summary>
    /// <remarks>
    /// The single seam between kernel C# and the hardware: host unit tests substitute it,
    /// and nothing else in the kernel may reach the asm shim directly.
    /// </remarks>
    internal static unsafe class Cpu
    {
        [RuntimeImport("osnet_in8"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern byte In8(ushort port);

        [RuntimeImport("osnet_out8"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern void Out8(ushort port, byte value);

        [RuntimeImport("osnet_out32"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern void Out32(ushort port, uint value);

        [RuntimeImport("osnet_in16"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern ushort In16(ushort port);

        [RuntimeImport("osnet_in32"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern uint In32(ushort port);

        [RuntimeImport("osnet_out16"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern void Out16(ushort port, ushort value);

        [RuntimeImport("osnet_mmio_read32"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern uint MmioRead32(ulong address);

        [RuntimeImport("osnet_mmio_write32"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern void MmioWrite32(ulong address, uint value);

        [RuntimeImport("osnet_pause"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern void Pause();

        /// <summary>Disables interrupts and halts this CPU permanently.</summary>
        [RuntimeImport("osnet_halt_forever"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern void HaltForever();

        /// <summary>Enables interrupts and sleeps until the next one, without a lost-wakeup window.</summary>
        [RuntimeImport("osnet_enable_interrupts_and_halt"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern void EnableInterruptsAndHalt();

        [RuntimeImport("osnet_enable_interrupts"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern void EnableInterrupts();

        [RuntimeImport("osnet_disable_interrupts"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern void DisableInterrupts();

        [RuntimeImport("osnet_read_rflags"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern ulong ReadRflags();

        /// <summary>Frame pointer of the calling method.</summary>
        [RuntimeImport("osnet_read_rbp"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern ulong ReadFramePointer();

        [RuntimeImport("osnet_rdtsc"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern ulong ReadTimestampCounter();

        /// <summary>WBINVD: a reset invalidates the caches without writing them back (AMD64 APM vol. 2, §14.2.2).</summary>
        [RuntimeImport("osnet_wbinvd"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern void WriteBackCaches();

        /// <summary>RDRAND; requires <see cref="CpuFeatures.Rdrand"/>.</summary>
        [RuntimeImport("osnet_rdrand64"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern int TryReadRandom(ulong* value);

        [RuntimeImport("osnet_cpuid"), MethodImpl(MethodImplOptions.InternalCall)]
        private static extern void CpuidRaw(uint leaf, uint subleaf, CpuidResult* result);

        public static CpuidResult Cpuid(uint leaf, uint subleaf = 0)
        {
            CpuidResult result;
            CpuidRaw(leaf, subleaf, &result);
            return result;
        }

        [RuntimeImport("osnet_rdmsr"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern ulong ReadMsr(uint msr);

        [RuntimeImport("osnet_wrmsr"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern void WriteMsr(uint msr, ulong value);

        [RuntimeImport("osnet_xsetbv"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern void WriteExtendedControlRegister(uint index, ulong value);

        [RuntimeImport("osnet_read_cr0"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern ulong ReadCr0();

        /// <summary>Faulting linear address of the most recent page fault.</summary>
        [RuntimeImport("osnet_read_cr2"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern ulong ReadCr2();

        [RuntimeImport("osnet_read_cr3"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern ulong ReadCr3();

        [RuntimeImport("osnet_write_cr3"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern void WriteCr3(ulong value);

        [RuntimeImport("osnet_read_cr4"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern ulong ReadCr4();

        [RuntimeImport("osnet_write_cr4"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern void WriteCr4(ulong value);

        [RuntimeImport("osnet_invlpg"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern void InvalidatePage(ulong virtualAddress);

        /// <summary>How <c>isr_common</c> saves extended state, its stack reservation, and the widest vector register (16, 32, 64).</summary>
        [RuntimeImport("osnet_set_xsave_mode"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern void SetInterruptXsaveMode(ulong mode, ulong areaBytes, ulong vectorBytes);

        [RuntimeImport("osnet_load_gdt"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern void LoadGdt(DescriptorTablePointer* gdtr, ushort codeSelector, ushort dataSelector, ushort tssSelector);

        [RuntimeImport("osnet_load_idt"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern void LoadIdt(DescriptorTablePointer* idtr);

        /// <summary>Address of interrupt stub 0; stub N is at <c>+ N * 16</c>.</summary>
        [RuntimeImport("osnet_isr_stubs"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern void IsrStubs();

        /// <summary>Switches to <paramref name="stackTop"/> and calls <paramref name="continuation"/>; never returns.</summary>
        [RuntimeImport("osnet_call_on_stack"), MethodImpl(MethodImplOptions.InternalCall)]
        public static extern void CallOnStack(ulong stackTop, delegate*<void> continuation);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CpuidResult
    {
        public uint Eax, Ebx, Ecx, Edx;
    }

    /// <summary>Operand of <c>lgdt</c>/<c>lidt</c>.</summary>
    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    internal struct DescriptorTablePointer
    {
        public ushort Limit;
        public ulong Base;
    }

    internal static class Msr
    {
        public const uint ApicBase = 0x1B;
        public const uint Efer = 0xC0000080;
    }

    internal static class ControlRegisters
    {
        public const ulong Cr0WriteProtect = 1UL << 16;
        public const ulong Cr4OsXsave = 1UL << 18;
        public const ulong EferNoExecuteEnable = 1UL << 11;
    }
}
