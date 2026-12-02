using System.Collections.Generic;
using System.IO;
using System.Linq;
using OsNet.Drivers.Amd.Discovery;

namespace OsNet.Drivers.Amd.Firmware
{
    /// <summary>
    /// The firmware GPU-Device-Bringup.md §2.5 loads through the PSP, for one GPU's IP versions: the TOC for
    /// <c>LOAD_TOC</c> (step 21) and the images for <c>LOAD_IP_FW</c> (step 24) in amdgpu's order.
    /// </summary>
    /// <remarks>Not MES (§2.9) and not the TA file: GPU-Device-Plan.md §9 has R6 try without both first.</remarks>
    public sealed class GpuFirmware
    {
        private GpuFirmware(FirmwareImage toc, FirmwareImage[] images)
        {
            Toc = toc;
            Images = images;
            LoadOrder = images
                .SelectMany(image => image.Regions.Select(region => (image, region)))
                // fw_load_skip_check(): the PSP's autoload (autoload_supported, both candidates' PSPs) takes the MEC's jump table itself.
                .Where(load => load.region.Id != UcodeId.CpMec1Jt)
                .OrderBy(load => load.region.Id)
                .ToList();
        }

        /// <summary>The PSP's table of contents; its <see cref="FirmwareImage.Payload"/> is what <c>LOAD_TOC</c> sends.</summary>
        public FirmwareImage Toc { get; }

        /// <summary>SDMA, PFP, ME, MEC, IMU and RLC.</summary>
        public IReadOnlyList<FirmwareImage> Images { get; }

        /// <summary>
        /// Every <c>LOAD_IP_FW</c>, in <c>psp_load_non_psp_fw()</c>'s order: SDMA's two threads, PFP, ME, MEC, the IMU,
        /// then the RLC's images with RLC G last, after which <c>AUTOLOAD_RLC</c> follows.
        /// </summary>
        public IReadOnlyList<(FirmwareImage Image, FirmwareRegion Region)> LoadOrder { get; }

        /// <exception cref="InvalidDataException">A file is missing from the manifest, differs from it, or does not read.</exception>
        public static GpuFirmware Load(FirmwareStore store, IpVersion gc, IpVersion mp0, IpVersion sdma)
        {
            FirmwareImage toc = store.Load(FirmwareKind.PspToc, mp0);
            FirmwareImage[] images =
            [
                store.Load(FirmwareKind.Sdma, sdma),
                store.Load(FirmwareKind.CpPfp, gc),
                store.Load(FirmwareKind.CpMe, gc),
                store.Load(FirmwareKind.CpMec, gc),
                store.Load(FirmwareKind.Imu, gc),
                store.Load(FirmwareKind.Rlc, gc),
            ];
            return new GpuFirmware(toc, images);
        }

        /// <summary>For the versions the GPU's discovery table gives GC, MP0 and SDMA0, instance 0.</summary>
        public static GpuFirmware Load(FirmwareStore store, IpDiscoveryTable table)
            => Load(store, Version(table, HardwareId.Gc), Version(table, HardwareId.Mp0), Version(table, HardwareId.Sdma0));

        private static IpVersion Version(IpDiscoveryTable table, HardwareId id)
            => table.Find(id)?.Version ?? throw new InvalidDataException($"the discovery table has no {id} block");
    }
}
