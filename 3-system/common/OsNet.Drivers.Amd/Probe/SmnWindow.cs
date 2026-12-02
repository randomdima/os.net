using System;
using OsNet.Drivers.Hardware;

namespace OsNet.Drivers.Amd.Probe
{
    /// <summary>
    /// The SoC's system management network (SMN), read through the root complex's index/data pair in its configuration
    /// space (00:00.0, offsets 0x60 and 0x64). It reaches registers the GPU's BAR does not map, such as the PMFW's flags,
    /// without writing any GPU register: amdgpu's own route (<c>RREG32_PCIE</c>) writes the GPU's PCIe index register.
    /// </summary>
    /// <remarks>
    /// The pair is a fact of AMD's family 17h and later root complexes, the one Linux's <c>amd_smn_read()</c> uses; no code
    /// is taken from it. Firmware may use the pair too, so the index is put back after each read.
    /// </remarks>
    internal sealed class SmnWindow : IDisposable
    {
        private const int IndexOffset = 0x60, DataOffset = 0x64;
        private const ushort VendorAmd = 0x1022;

        private readonly PciFunction _root;

        private SmnWindow(PciFunction root) => _root = root;

        /// <summary>The window, or null with <paramref name="why"/>: no AMD root complex at 00:00.0, or it is held.</summary>
        public static SmnWindow Open(out string why)
        {
            PciFunction root = PciFunction.Open(new PciAddress(0, 0, 0));
            why = root == null ? "00:00.0 is held or missing" : root.VendorId != VendorAmd ? $"00:00.0 is {root.VendorId:x4}:{root.DeviceId:x4}, not AMD's root complex" : null;
            if (why == null)
                return new SmnWindow(root);
            root?.Dispose();
            return null;
        }

        public uint Read(uint address)
        {
            uint saved = _root.Read32(IndexOffset);
            _root.Write32(IndexOffset, address);
            uint value = _root.Read32(DataOffset);
            _root.Write32(IndexOffset, saved);
            return value;
        }

        /// <summary>Frees 00:00.0; its command register was never written, so the nucleus leaves it as it was.</summary>
        public void Dispose() => _root.Dispose();
    }
}
