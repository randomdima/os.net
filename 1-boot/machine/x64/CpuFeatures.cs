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

        /// <summary>The last-level cache's size (shared by the CPUs on it, not divided among them); 0 if CPUID reports none.</summary>
        public static ulong LastLevelCacheBytes { get; private set; }

        /// <summary>The level of <see cref="LastLevelCacheBytes"/> (usually 3); 0 if unknown.</summary>
        public static uint LastLevelCacheLevel { get; private set; }

        /// <summary>The CPUID leaf <see cref="LastLevelCacheBytes"/> came from: 4, 0x8000001D or 0x80000006; 0 if none.</summary>
        public static uint LastLevelCacheLeaf { get; private set; }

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
            DetectLastLevelCache(leaf0, maxExtendedLeaf);
        }

        /// <remarks>
        /// AMD (and Hygon) report cache topology in 0x8000001D when TOPOEXT is set, Intel in leaf 4 (reserved on AMD); both
        /// share one format. 0x80000006 is AMD's older summary, which Intel fills only for L2.
        /// </remarks>
        private static void DetectLastLevelCache(CpuidResult leaf0, uint maxExtendedLeaf)
        {
            const uint AuthenticAmd = 0x6874_7541, HygonGenuine = 0x6F67_7948;  // their first four bytes, EBX
            bool amd = leaf0.Ebx == AuthenticAmd || leaf0.Ebx == HygonGenuine;
            bool topologyExtensions = maxExtendedLeaf >= 0x8000_001D && (Cpu.Cpuid(0x8000_0001).Ecx & (1u << 22)) != 0;
            if (amd ? topologyExtensions && WalkCacheLeaf(0x8000_001D) : MaxBasicLeaf >= 4 && WalkCacheLeaf(4))
                return;
            if (maxExtendedLeaf < 0x8000_0006)
                return;
            CpuidResult summary = Cpu.Cpuid(0x8000_0006);
            ulong l3 = (ulong)(summary.Edx >> 18) * 512 * 1024;
            ulong l2 = (ulong)(summary.Ecx >> 16) * 1024;
            if (l3 == 0 && l2 == 0)
                return;
            LastLevelCacheLeaf = 0x8000_0006;
            LastLevelCacheLevel = l3 != 0 ? 3u : 2u;
            LastLevelCacheBytes = l3 != 0 ? l3 : l2;
        }

        private static bool WalkCacheLeaf(uint leaf)
        {
            for (uint index = 0; index < 16; index++)
            {
                CpuidResult cache = Cpu.Cpuid(leaf, index);
                uint type = cache.Eax & 0x1F;                                   // 0 none (the end), 1 data, 2 code, 3 unified
                if (type == 0)
                    break;
                uint level = (cache.Eax >> 5) & 7;
                if (type == 2 || level < LastLevelCacheLevel)
                    continue;
                ulong ways = ((cache.Ebx >> 22) & 0x3FF) + 1, partitions = ((cache.Ebx >> 12) & 0x3FF) + 1;
                ulong lineBytes = (cache.Ebx & 0xFFF) + 1, sets = (ulong)cache.Ecx + 1;
                LastLevelCacheLevel = level;
                LastLevelCacheBytes = ways * partitions * lineBytes * sets;
            }
            if (LastLevelCacheBytes == 0)
                return false;
            LastLevelCacheLeaf = leaf;
            return true;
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
