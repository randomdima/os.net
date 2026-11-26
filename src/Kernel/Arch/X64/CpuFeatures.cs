namespace OsNet.Kernel.Arch.X64
{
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
        public static uint MaxBasicLeaf { get; private set; }

        public static void Detect()
        {
            CpuidResult leaf0 = Cpu.Cpuid(0);
            MaxBasicLeaf = leaf0.Eax;

            CpuidResult leaf1 = Cpu.Cpuid(1);
            Xsave = (leaf1.Ecx & (1u << 26)) != 0;
            X2Apic = (leaf1.Ecx & (1u << 21)) != 0;
            TscDeadline = (leaf1.Ecx & (1u << 24)) != 0;
            Rdrand = (leaf1.Ecx & (1u << 30)) != 0;

            uint maxExtendedLeaf = Cpu.Cpuid(0x8000_0000).Eax;
            if (maxExtendedLeaf >= 0x8000_0001)
            {
                CpuidResult ext1 = Cpu.Cpuid(0x8000_0001);
                NoExecute = (ext1.Edx & (1u << 20)) != 0;
                HugePages1G = (ext1.Edx & (1u << 26)) != 0;
            }
            if (maxExtendedLeaf >= 0x8000_0007)
                InvariantTsc = (Cpu.Cpuid(0x8000_0007).Edx & (1u << 8)) != 0;
        }
    }
}
