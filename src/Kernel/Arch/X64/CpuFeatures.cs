namespace OsNet.Kernel.Arch.X64
{
    /// <summary>x86-64 psABI microarchitecture levels; v2 is the kernel image's floor (OS-Plan.md D10).</summary>
    internal enum IsaLevel
    {
        V2 = 2,
        /// <summary>AVX, AVX2, BMI1/2, F16C, FMA, LZCNT, MOVBE: 256-bit vectors, the YMM state.</summary>
        V3 = 3,
        /// <summary>AVX-512 F, BW, CD, DQ and VL: 512-bit vectors, the opmask and ZMM state.</summary>
        V4 = 4,
    }

    /// <summary>CPU capabilities the kernel adapts to, read once on the bootstrap CPU.</summary>
    internal static class CpuFeatures
    {
        public static bool Xsave { get; private set; }
        public static bool NoExecute { get; private set; }
        public static bool HugePages1G { get; private set; }
        public static bool InvariantTsc { get; private set; }
        public static bool TscDeadline { get; private set; }
        public static bool X2Apic { get; private set; }
        public static bool Rdrand { get; private set; }
        /// <summary>CPUID.1:ECX[31]: running under a hypervisor (KVM, TCG), where HLT and IPIs are VM exits.</summary>
        public static bool Hypervisor { get; private set; }
        public static uint MaxBasicLeaf { get; private set; }

        /// <summary>The highest level whose instructions the CPU reports, before the OS enables their state.</summary>
        public static IsaLevel InstructionLevel { get; private set; }

        /// <summary>AVX-512 IFMA and VBMI (RyuJIT's AVX512v2).</summary>
        public static bool Avx512Vbmi { get; private set; }

        /// <summary>AVX-512 BITALG, VBMI2, VNNI and VPOPCNTDQ (RyuJIT's AVX512v3).</summary>
        public static bool Avx512Vbmi2 { get; private set; }

        public static void Detect()
        {
            CpuidResult leaf0 = Cpu.Cpuid(0);
            MaxBasicLeaf = leaf0.Eax;

            CpuidResult leaf1 = Cpu.Cpuid(1);
            Xsave = (leaf1.Ecx & (1u << 26)) != 0;
            X2Apic = (leaf1.Ecx & (1u << 21)) != 0;
            TscDeadline = (leaf1.Ecx & (1u << 24)) != 0;
            Rdrand = (leaf1.Ecx & (1u << 30)) != 0;
            Hypervisor = (leaf1.Ecx & (1u << 31)) != 0;

            uint maxExtendedLeaf = Cpu.Cpuid(0x8000_0000).Eax;
            if (maxExtendedLeaf >= 0x8000_0001)
            {
                CpuidResult ext1 = Cpu.Cpuid(0x8000_0001);
                NoExecute = (ext1.Edx & (1u << 20)) != 0;
                HugePages1G = (ext1.Edx & (1u << 26)) != 0;
            }
            if (maxExtendedLeaf >= 0x8000_0007)
                InvariantTsc = (Cpu.Cpuid(0x8000_0007).Edx & (1u << 8)) != 0;

            DetectInstructionLevel(leaf1, maxExtendedLeaf);
        }

        /// <remarks>The groups upstream's minipal_getcpufeatures requires for RyuJIT's AVX2 and AVX512 sets.</remarks>
        private static void DetectInstructionLevel(CpuidResult leaf1, uint maxExtendedLeaf)
        {
            InstructionLevel = IsaLevel.V2;
            const uint Leaf1V3 = (1u << 12) | (1u << 22) | (1u << 26) | (1u << 28) | (1u << 29);    // FMA, MOVBE, XSAVE, AVX, F16C
            if ((leaf1.Ecx & Leaf1V3) != Leaf1V3 || MaxBasicLeaf < 7 || maxExtendedLeaf < 0x8000_0001)
                return;
            bool lzcnt = (Cpu.Cpuid(0x8000_0001).Ecx & (1u << 5)) != 0;
            CpuidResult leaf7 = Cpu.Cpuid(7, 0);
            const uint Leaf7V3 = (1u << 3) | (1u << 5) | (1u << 8);                                 // BMI1, AVX2, BMI2
            if (!lzcnt || (leaf7.Ebx & Leaf7V3) != Leaf7V3)
                return;
            InstructionLevel = IsaLevel.V3;

            const uint Leaf7V4 = (1u << 16) | (1u << 17) | (1u << 28) | (1u << 30) | (1u << 31);    // F, DQ, CD, BW, VL
            if ((leaf7.Ebx & Leaf7V4) != Leaf7V4)
                return;
            InstructionLevel = IsaLevel.V4;
            Avx512Vbmi = (leaf7.Ebx & (1u << 21)) != 0 && (leaf7.Ecx & (1u << 1)) != 0;
            const uint Leaf7Vbmi2 = (1u << 6) | (1u << 11) | (1u << 12) | (1u << 14);               // VBMI2, VNNI, BITALG, VPOPCNTDQ
            Avx512Vbmi2 = Avx512Vbmi && (leaf7.Ecx & Leaf7Vbmi2) == Leaf7Vbmi2;
        }
    }
}
