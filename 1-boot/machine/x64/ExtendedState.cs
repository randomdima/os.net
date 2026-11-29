using OsNet.Kernel.Diagnostics;

namespace OsNet.Kernel.Arch.X64
{
    /// <summary>
    /// The x87/SSE/AVX/AVX-512 register state the CPU keeps for threads, and how interrupt entry saves it
    /// (<c>isr_common</c> in 1-boot/machine/boot/entry.S).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Interrupt entry is the only save path: every interrupt and exception saves the whole enabled state on the interrupted
    /// thread's stack and restores it on return, so state survives nesting, a switch inside the handler and resuming on
    /// another CPU. A switch at a call (<c>osnet_switch_context</c>) saves none: the SysV ABI makes every vector and opmask
    /// register caller-saved.
    /// </para>
    /// <para>
    /// The kernel image stays at x86-64-v2 (OS-Plan.md D10); the state enabled here bounds the ISA of JIT-compiled code
    /// (<see cref="Execution.JitHost.InstructionSets"/>). <c>isa=v2</c>, <c>isa=v3</c> or <c>isa=v4</c> on the kernel
    /// command line caps <see cref="Level"/> (D59).
    /// </para>
    /// </remarks>
    internal static class ExtendedState
    {
        private const ulong Xcr0X87 = 1UL << 0;
        private const ulong Xcr0Sse = 1UL << 1;
        private const ulong Xcr0Avx = 1UL << 2;
        private const ulong Xcr0Avx512 = (1UL << 5) | (1UL << 6) | (1UL << 7);     // opmask, ZMM_Hi256, Hi16_ZMM

        /// <summary>Legacy region and XSAVE header: where the first extended component may start.</summary>
        private const uint LegacyAndHeaderBytes = 576;

        /// <summary>Above this, an interrupt's share of a thread's stack would be out of proportion; no CPU state is this large.</summary>
        private const uint MaxSaveAreaBytes = 4096;

        /// <summary>Without a command-line cap, the highest level the CPU allows (D59).</summary>
        private const IsaLevel DefaultLevel = IsaLevel.V4;

        /// <summary>Must match <c>isr_common</c>'s modes in 1-boot/machine/boot/entry.S.</summary>
        private enum SaveInstruction : ulong
        {
            Fxsave = 0,
            Xsave = 1,
            /// <summary>Compacted, and skips components in their initial state (no dirty upper halves after VZEROUPPER).</summary>
            Xsavec = 2,
        }

        /// <summary>The ISA level whose state is enabled and saved: what JIT-compiled code may use.</summary>
        public static IsaLevel Level { get; private set; } = IsaLevel.V2;

        public static ulong EnabledComponents { get; private set; } = Xcr0X87 | Xcr0Sse;

        public static uint SaveAreaBytes { get; private set; }

        public static bool Compacted { get; private set; }

        /// <summary>Bytes of the widest vector register enabled: 16, 32 or 64.</summary>
        public static uint VectorBytes => Level switch { IsaLevel.V4 => 64, IsaLevel.V3 => 32, _ => 16 };

        /// <remarks>Before the GC heap exists: allocation-free.</remarks>
        public static void Initialize()
        {
            if (!CpuFeatures.Xsave)
            {
                SaveAreaBytes = 512;
                Cpu.SetInterruptXsaveMode((ulong)SaveInstruction.Fxsave, SaveAreaBytes, VectorBytes);
                return;
            }

            CpuidResult components = Cpu.Cpuid(0xD, 0);
            ulong supported = components.Eax | ((ulong)components.Edx << 32);
            IsaLevel level = RequestedLevel();
            if (level > CpuFeatures.InstructionLevel)
                level = CpuFeatures.InstructionLevel;
            if (level >= IsaLevel.V4 && (supported & Xcr0Avx512) != Xcr0Avx512)
                level = IsaLevel.V3;
            if (level >= IsaLevel.V3 && (supported & Xcr0Avx) == 0)
                level = IsaLevel.V2;
            Level = level;
            EnabledComponents = Xcr0X87 | Xcr0Sse | (level >= IsaLevel.V3 ? Xcr0Avx : 0) | (level >= IsaLevel.V4 ? Xcr0Avx512 : 0);
            EnableOnThisCpu();

            Compacted = (Cpu.Cpuid(0xD, 1).Eax & (1u << 1)) != 0;
            SaveAreaBytes = Compacted ? CompactedBytes(EnabledComponents) : Cpu.Cpuid(0xD, 0).Ebx;     // EBX follows XCR0
            if (SaveAreaBytes > MaxSaveAreaBytes)
                Panic.Halt("XSAVE area for the enabled state exceeds 4 KiB");
            // Every interrupt reserves this much of the interrupted thread's stack, below a 64-byte boundary.
            Cpu.SetInterruptXsaveMode((ulong)(Compacted ? SaveInstruction.Xsavec : SaveInstruction.Xsave), (SaveAreaBytes + 63) & ~63u, VectorBytes);
        }

        /// <summary>The same XSAVE setup on an application processor (CR4 and XCR0 are per CPU; allocation-free).</summary>
        public static void EnableOnThisCpu()
        {
            if (!CpuFeatures.Xsave)
                return;
            Cpu.WriteCr4(Cpu.ReadCr4() | ControlRegisters.Cr4OsXsave);
            Cpu.WriteExtendedControlRegister(0, EnabledComponents);
        }

        private static IsaLevel RequestedLevel() =>
            Boot.CommandLine.HasFlag("isa=v2") ? IsaLevel.V2
            : Boot.CommandLine.HasFlag("isa=v3") ? IsaLevel.V3
            : Boot.CommandLine.HasFlag("isa=v4") ? IsaLevel.V4
            : DefaultLevel;

        /// <summary>The XSAVEC area for <paramref name="components"/>: each component after the previous, some on 64-byte boundaries.</summary>
        private static uint CompactedBytes(ulong components)
        {
            uint bytes = LegacyAndHeaderBytes;
            for (uint i = 2; i < 63; i++)
            {
                if ((components & (1UL << (int)i)) == 0)
                    continue;
                CpuidResult component = Cpu.Cpuid(0xD, i);
                if ((component.Ecx & (1u << 1)) != 0)
                    bytes = (bytes + 63) & ~63u;
                bytes += component.Eax;
            }
            return bytes;
        }
    }
}
