using OsNet.Kernel.Arch.X64;

namespace OsNet.Kernel.Platform
{
    /// <summary>
    /// Whether this machine is QEMU, whose test devices (<see cref="QemuDebugExit"/>) may then be touched; on any other
    /// machine their ports may be something else (Hardware-Plan.md §4).
    /// </summary>
    /// <remarks>
    /// The CPUID hypervisor bit (CPUID.1:ECX[31]) first, so a real machine's I/O ports are never touched; then the
    /// fw_cfg device's signature (QEMU's docs/specs/fw_cfg.rst: a 16-bit selector at port 0x510, data at 0x511,
    /// key 0 reads "QEMU"), which other hypervisors lack. Allocation-free, for the first moments of boot.
    /// </remarks>
    internal static class Qemu
    {
        private const ushort FwCfgSelector = 0x510;
        private const ushort FwCfgData = 0x511;
        private const ushort FwCfgSignature = 0x0000;

        public static bool Detected { get; private set; }

        public static void Detect()
        {
            if ((Cpu.Cpuid(1).Ecx & (1u << 31)) == 0)
                return;
            Cpu.Out16(FwCfgSelector, FwCfgSignature);
            Detected = Cpu.In8(FwCfgData) == 'Q' && Cpu.In8(FwCfgData) == 'E' && Cpu.In8(FwCfgData) == 'M' && Cpu.In8(FwCfgData) == 'U';
        }
    }
}
