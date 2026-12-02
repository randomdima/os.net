using System.Collections.Generic;
using OsNet.Drivers.Amd.Interrupts;
using OsNet.Drivers.Amd.Memory;
using OsNet.Drivers.Amd.Nbio;
using OsNet.Drivers.Amd.Registers;

namespace OsNet.Drivers.Amd.Discovery
{
    /// <summary>
    /// The IP-block implementations the discovery table selects, one per block and version, as amdgpu's
    /// <c>amdgpu_discovery_set_ip_blocks()</c> does (GPU-Device-Bringup.md §1). Driver code then holds an implementation
    /// and never switches on a version; a version without one refuses the start, with the reason.
    /// </summary>
    public sealed class IpSelection
    {
        private IpSelection(IpDiscoveryTable table, AmdRegisters registers)
        {
            Table = table;
            Registers = registers;
        }

        public IpDiscoveryTable Table { get; }
        public AmdRegisters Registers { get; }

        /// <summary>One line per block: its version and what drives it, or why nothing does.</summary>
        public IReadOnlyList<string> Lines => _lines;

        /// <summary>Why the driver cannot start on this GPU, or null.</summary>
        public string Refusal { get; private set; }

        private readonly List<string> _lines = [];

        public static IpSelection Select(IpDiscoveryTable table)
        {
            var selection = new IpSelection(table, AmdRegisters.From(table));
            selection.Choose();
            return selection;
        }

        public NbioV7_7 Nbio(RegisterLog log) => new(Registers.Nbio, log);

        public MmhubV3_0_1 MemoryHub(RegisterLog log) => new(Registers.Mmhub, log);

        public IhV6_0 InterruptHandler(RegisterLog log) => new(Registers.Osssys, log);

        private void Choose()
        {
            Require(HardwareId.Nbif, v => v.Major == 7 && v.Minor == 7 && Registers.Nbio != null, "nbio_v7_7",
                "nbio_v7_7.c drives 7.7.0 and 7.7.1 only");
            Require(HardwareId.Mmhub, v => v == new IpVersion(3, 0, 1) && Registers.Mmhub != null, "mmhub_v3_0_1",
                "only mmhub_v3_0_1.c's sequence is ported (3.3 and 3.4 take mmhub_v3_3.c's, with its standalone walker)");
            Require(HardwareId.Osssys, v => v.Major == 6 && v.Minor == 0 && Registers.Osssys != null, "ih_v6_0",
                "only ih_v6_0.c is ported (6.1 takes ih_v6_1.c)");
            Describe(HardwareId.Gc, "gfx_v11_0, gfxhub_v3_0, sdma_v6_0 with the engines (R6); otherwise untouched: unpowered until the SMU's EnableGfxImu, "
                                    + "and amdgpu reads none of it before the RLC's autoload");
            Describe(HardwareId.Dmu, Registers.Dcn != null ? "read; its line interrupt raised on request (gpu amd irq)" : "no definitions: the line interrupt is unavailable");
            Describe(HardwareId.Mp0, "psp_v13_0_4 with the engines (R6); otherwise read at discovery only");
            Describe(HardwareId.Mp1, "smu_v13_0_4 with the engines (R6); otherwise no message");
        }

        private void Require(HardwareId id, System.Func<IpVersion, bool> supported, string driver, string otherwise)
        {
            IpBlock block = Table.Find(id);
            if (block == null)
            {
                Refusal ??= $"no {id} block in the discovery table";
                _lines.Add($"{id.ToString().ToUpperInvariant()}: absent");
            }
            else if (!supported(block.Version))
            {
                Refusal ??= $"{block.Name} {block.Version}: {otherwise}";
                _lines.Add($"{block.Name} {block.Version}: not supported ({otherwise})");
            }
            else
            {
                _lines.Add($"{block.Name} {block.Version}: {driver}");
            }
        }

        private void Describe(HardwareId id, string what)
        {
            IpBlock block = Table.Find(id);
            if (block != null)
                _lines.Add($"{block.Name} {block.Version}: {what}");
        }
    }
}
