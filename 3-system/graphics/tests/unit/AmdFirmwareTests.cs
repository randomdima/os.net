using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Xml.Linq;
using OsNet.Drivers.Amd.Discovery;
using OsNet.Drivers.Amd.Firmware;
using Xunit;

namespace OsNet.Kernel.HostTests
{
    /// <summary>
    /// The AMD driver's firmware loader (GPU-Device-Plan.md R6) on files built here, never on AMD's: the firmware is not
    /// committed, not even as test data (OS-Plan.md D70). <see cref="TheImageFirmwareReads"/> reads the build's
    /// copy when a device image has been built.
    /// </summary>
    public class AmdFirmwareTests
    {
        private const int UcodeArray = 256;

        private static readonly IpVersion Gc1101 = new(11, 0, 1);
        private static readonly IpVersion Mp1304 = new(13, 0, 4);
        private static readonly IpVersion Sdma601 = new(6, 0, 1);

        /// <summary>A file of <paramref name="length"/> bytes starting with <paramref name="header"/>, its common part filled in.</summary>
        private static byte[] File<T>(T header, int length, ushort major, ushort minor, int ucodeSize, int? headerSize = null) where T : struct
        {
            byte[] bytes = new byte[length];
            for (int i = Unsafe.SizeOf<T>(); i < length; i++)
                bytes[i] = (byte)i;
            MemoryMarshal.Write(bytes, in header);
            ref CommonFirmwareHeader common = ref MemoryMarshal.AsRef<CommonFirmwareHeader>(bytes.AsSpan());
            common.size_bytes = (uint)length;
            common.header_size_bytes = (uint)(headerSize ?? Unsafe.SizeOf<T>());
            common.header_version_major = major;
            common.header_version_minor = minor;
            common.ucode_version = 111;
            common.ucode_size_bytes = (uint)ucodeSize;
            common.ucode_array_offset_bytes = UcodeArray;
            return bytes;
        }

        private static byte[] Cp(ushort major = 1, uint jtSize = 0, uint jtOffset = 0) =>
            File(new GfxFirmwareHeaderV1_0 { ucode_feature_version = 35, jt_size = jtSize, jt_offset = jtOffset }, UcodeArray + 1024, major, 0, 1024);

        private static byte[] Rlc(ushort minor)
        {
            var v2_3 = new RlcFirmwareHeaderV2_3 { rlcp_ucode_size_bytes = 64, rlcp_ucode_offset_bytes = 3000, rlcv_ucode_size_bytes = 0, rlcv_ucode_offset_bytes = 0 };
            v2_3.v2_2.rlc_iram_ucode_size_bytes = 512;
            v2_3.v2_2.rlc_iram_ucode_offset_bytes = 2000;
            v2_3.v2_2.rlc_dram_ucode_size_bytes = 256;
            v2_3.v2_2.rlc_dram_ucode_offset_bytes = 2600;
            v2_3.v2_2.v2_1.save_restore_list_cntl_size_bytes = 0;
            v2_3.v2_2.v2_1.save_restore_list_cntl_offset_bytes = 1500;
            v2_3.v2_2.v2_1.save_restore_list_gpm_size_bytes = 100;
            v2_3.v2_2.v2_1.save_restore_list_gpm_offset_bytes = 1500;
            v2_3.v2_2.v2_1.save_restore_list_srm_size_bytes = 200;
            v2_3.v2_2.v2_1.save_restore_list_srm_offset_bytes = 1600;
            v2_3.v2_2.v2_1.v2_0.ucode_feature_version = 1;
            return File(v2_3, 3064, 2, minor, 1024);
        }

        private static byte[] Imu() => File(new ImuFirmwareHeaderV1_0 { imu_iram_ucode_size_bytes = 600, imu_dram_ucode_size_bytes = 400 }, UcodeArray + 1000, 1, 0, 1000);

        private static byte[] Sdma() =>
            File(new SdmaFirmwareHeaderV2_0 { ucode_feature_version = 60, ctx_ucode_size_bytes = 700, ctl_ucode_offset = 956, ctl_ucode_size_bytes = 300 }, 1256, 2, 0, 1000);

        private static byte[] Toc() => File(new PspFirmwareHeaderV1_0 { sos = new PspFwLegacyBinDesc { fw_version = 9 } }, UcodeArray + 512, 1, 0, 512, headerSize: 68);

        [Fact]
        public void HeadersAreTheSizeOfAmdgpusStructs()
        {
            Assert.Equal(32, Unsafe.SizeOf<CommonFirmwareHeader>());
            Assert.Equal(44, Unsafe.SizeOf<GfxFirmwareHeaderV1_0>());
            Assert.Equal(104, Unsafe.SizeOf<RlcFirmwareHeaderV2_0>());
            Assert.Equal(156, Unsafe.SizeOf<RlcFirmwareHeaderV2_1>());
            Assert.Equal(172, Unsafe.SizeOf<RlcFirmwareHeaderV2_2>());
            Assert.Equal(204, Unsafe.SizeOf<RlcFirmwareHeaderV2_3>());
            Assert.Equal(64, Unsafe.SizeOf<SdmaFirmwareHeaderV2_0>());
            Assert.Equal(48, Unsafe.SizeOf<ImuFirmwareHeaderV1_0>());
            Assert.Equal(44, Unsafe.SizeOf<PspFirmwareHeaderV1_0>());
        }

        [Fact]
        public void NamesAreAmdgpus()
        {
            Assert.Equal("amdgpu/gc_11_0_1_pfp.bin", FirmwareNames.For(FirmwareKind.CpPfp, Gc1101));
            Assert.Equal("amdgpu/gc_11_0_4_rlc.bin", FirmwareNames.For(FirmwareKind.Rlc, new IpVersion(11, 0, 4)));
            Assert.Equal("amdgpu/psp_13_0_11_toc.bin", FirmwareNames.For(FirmwareKind.PspToc, new IpVersion(13, 0, 11, Variant: 2)));
            Assert.Equal("amdgpu/sdma_6_0_1.bin", FirmwareNames.For(FirmwareKind.Sdma, Sdma601));
            foreach (FirmwareKind kind in Enum.GetValues<FirmwareKind>())
            {
                Assert.True(FirmwareNames.TryParse(FirmwareNames.For(kind, Gc1101), out FirmwareKind parsed, out IpVersion version));
                Assert.Equal((kind, Gc1101), (parsed, version));
            }
            foreach (string other in new[] { "amdgpu/gc_11_0_1_mes_2.bin", "amdgpu/psp_13_0_4_ta.bin", "amdgpu/sdma_6_0_1_x.bin", "LICENSE.amdgpu", "amdgpu/gc_11_0_pfp.bin" })
                Assert.False(FirmwareNames.TryParse(other, out _, out _), other);
        }

        [Fact]
        public void CpImagesAreTheUcodeArray()
        {
            FirmwareImage pfp = FirmwareImage.Parse("pfp", FirmwareKind.CpPfp, Cp());
            Assert.Equal([new FirmwareRegion(UcodeId.CpPfp, PspFirmwareType.CpPfp, UcodeArray, 1024)], pfp.Regions);
            Assert.Equal((35u, "1.0", 111u), (pfp.FeatureVersion, pfp.HeaderVersion, pfp.Header.ucode_version));
            Assert.Equal(PspFirmwareType.CpMe, FirmwareImage.Parse("me", FirmwareKind.CpMe, Cp()).Regions.Single().Type);
        }

        /// <summary>amdgpu_ucode_init_single_fw(): the MEC's image ends before its jump table, which is a region of its own.</summary>
        [Fact]
        public void MecSplitsOffItsJumpTable()
        {
            FirmwareImage mec = FirmwareImage.Parse("mec", FirmwareKind.CpMec, Cp(jtSize: 16, jtOffset: 240));
            Assert.Equal(
                [new FirmwareRegion(UcodeId.CpMec1, PspFirmwareType.CpMec, UcodeArray, 1024 - 64), new FirmwareRegion(UcodeId.CpMec1Jt, PspFirmwareType.CpMecMe1, UcodeArray + 960, 64)],
                mec.Regions);
        }

        [Fact]
        public void Rs64CpImagesAreRefused()
        {
            var e = Assert.Throws<InvalidDataException>(() => FirmwareImage.Parse("pfp", FirmwareKind.CpPfp, Cp(major: 2)));
            Assert.Contains("RS64", e.Message);
        }

        /// <summary>amdgpu_gfx_rlc_init_microcode(): what each minor version adds, the empty ones left out, RLC G last.</summary>
        [Fact]
        public void RlcImagesFollowTheMinorVersion()
        {
            FirmwareImage v2_3 = FirmwareImage.Parse("rlc", FirmwareKind.Rlc, Rlc(3));
            Assert.Equal(
                [
                    new FirmwareRegion(UcodeId.RlcRestoreListGpmMem, PspFirmwareType.RlcRestoreListGpmMem, 1500, 100),
                    new FirmwareRegion(UcodeId.RlcRestoreListSrmMem, PspFirmwareType.RlcRestoreListSrmMem, 1600, 200),
                    new FirmwareRegion(UcodeId.RlcIram, PspFirmwareType.RlcIram, 2000, 512),
                    new FirmwareRegion(UcodeId.RlcDram, PspFirmwareType.RlcDramBoot, 2600, 256),
                    new FirmwareRegion(UcodeId.RlcP, PspFirmwareType.RlcP, 3000, 64),
                    new FirmwareRegion(UcodeId.RlcG, PspFirmwareType.RlcG, UcodeArray, 1024),
                ],
                v2_3.Regions);
            Assert.Equal(1u, v2_3.FeatureVersion);
            Assert.Equal([UcodeId.RlcRestoreListGpmMem, UcodeId.RlcRestoreListSrmMem, UcodeId.RlcG],
                         FirmwareImage.Parse("rlc", FirmwareKind.Rlc, Rlc(1)).Regions.Select(r => r.Id));
            Assert.Equal([UcodeId.RlcG], FirmwareImage.Parse("rlc", FirmwareKind.Rlc, Rlc(0)).Regions.Select(r => r.Id));
            Assert.Throws<InvalidDataException>(() => FirmwareImage.Parse("rlc", FirmwareKind.Rlc, Rlc(4)));
        }

        [Fact]
        public void ImuDataFollowsItsInstructions()
        {
            FirmwareImage imu = FirmwareImage.Parse("imu", FirmwareKind.Imu, Imu());
            Assert.Equal(
                [new FirmwareRegion(UcodeId.ImuI, PspFirmwareType.ImuI, UcodeArray, 600), new FirmwareRegion(UcodeId.ImuD, PspFirmwareType.ImuD, UcodeArray + 600, 400)],
                imu.Regions);
        }

        [Fact]
        public void SdmaHasTwoThreads()
        {
            FirmwareImage sdma = FirmwareImage.Parse("sdma", FirmwareKind.Sdma, Sdma());
            Assert.Equal(
                [new FirmwareRegion(UcodeId.SdmaUcodeTh0, PspFirmwareType.SdmaUcodeTh0, UcodeArray, 700), new FirmwareRegion(UcodeId.SdmaUcodeTh1, PspFirmwareType.SdmaUcodeTh1, 956, 300)],
                sdma.Regions);
            Assert.Equal(60u, sdma.FeatureVersion);
        }

        /// <summary>psp_init_toc_microcode(): the ucode array, under a header longer than its v1.0 struct, as the real TOCs have.</summary>
        [Fact]
        public void TocIsItsPayload()
        {
            byte[] bytes = Toc();
            FirmwareImage toc = FirmwareImage.Parse("toc", FirmwareKind.PspToc, bytes);
            Assert.Empty(toc.Regions);
            Assert.Equal(9u, toc.FeatureVersion);
            Assert.True(toc.Payload.Span.SequenceEqual(bytes.AsSpan(UcodeArray, 512)));
        }

        [Fact]
        public void DamagedFilesAreRefused()
        {
            byte[] truncated = Cp()[..^4];
            Assert.Contains("the header says 1280 bytes, the file has 1276", Assert.Throws<InvalidDataException>(() => FirmwareImage.Parse("pfp", FirmwareKind.CpPfp, truncated)).Message);

            byte[] beyond = Sdma();
            MemoryMarshal.AsRef<SdmaFirmwareHeaderV2_0>(beyond.AsSpan()).ctl_ucode_size_bytes = 301;
            Assert.Contains("SdmaUcodeTh1", Assert.Throws<InvalidDataException>(() => FirmwareImage.Parse("sdma", FirmwareKind.Sdma, beyond)).Message);

            byte[] shortHeader = File(new GfxFirmwareHeaderV1_0(), UcodeArray + 1024, 1, 0, 1024, headerSize: 40);
            Assert.Throws<InvalidDataException>(() => FirmwareImage.Parse("pfp", FirmwareKind.CpPfp, shortHeader));

            byte[] wrongKind = Imu();
            Assert.Throws<InvalidDataException>(() => FirmwareImage.Parse("imu", FirmwareKind.Sdma, wrongKind));
            Assert.Throws<InvalidDataException>(() => FirmwareImage.Parse("tiny", FirmwareKind.CpMe, new byte[16]));
        }

        /// <summary>
        /// The candidate GC 11.0.1's files and their manifest in a ustar archive, written by .NET's TarWriter, as the
        /// device image carries them; <paramref name="change"/> may alter the files after the manifest is written.
        /// </summary>
        internal static byte[] Archive(Action<Dictionary<string, byte[]>> change = null, bool manifest = true)
        {
            var files = new Dictionary<string, byte[]>
            {
                [FirmwareNames.For(FirmwareKind.PspToc, Mp1304)] = Toc(),
                [FirmwareNames.For(FirmwareKind.CpPfp, Gc1101)] = Cp(),
                [FirmwareNames.For(FirmwareKind.CpMe, Gc1101)] = Cp(),
                [FirmwareNames.For(FirmwareKind.CpMec, Gc1101)] = Cp(jtSize: 16, jtOffset: 240),
                [FirmwareNames.For(FirmwareKind.Rlc, Gc1101)] = Rlc(3),
                [FirmwareNames.For(FirmwareKind.Imu, Gc1101)] = Imu(),
                [FirmwareNames.For(FirmwareKind.Sdma, Sdma601)] = Sdma(),
            };
            string sums = string.Concat(files.Select(f => $"{Convert.ToHexStringLower(SHA256.HashData(f.Value))}  {f.Key}\n"));
            change?.Invoke(files);
            var archive = new MemoryStream();
            using (var writer = new TarWriter(archive, TarEntryFormat.Ustar, leaveOpen: true))
            {
                if (manifest)
                    writer.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, FirmwareStore.ManifestName) { DataStream = new MemoryStream(System.Text.Encoding.ASCII.GetBytes(sums)) });
                writer.WriteEntry(new UstarTarEntry(TarEntryType.Directory, FirmwareNames.Directory + "/"));
                foreach ((string name, byte[] bytes) in files)
                    writer.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(bytes) });
            }
            return archive.ToArray();
        }

        /// <summary>psp_load_non_psp_fw(): SDMA, PFP, ME, MEC, IMU, then the RLC with G last; the MEC's jump table never.</summary>
        [Fact]
        public void TheSetLoadsInAmdgpusOrder()
        {
            GpuFirmware firmware = GpuFirmware.Load(FirmwareStore.FromArchive("test.tar", Archive()), Gc1101, Mp1304, Sdma601);
            Assert.Equal("amdgpu/psp_13_0_4_toc.bin", firmware.Toc.Name);
            Assert.Equal(
                [
                    UcodeId.SdmaUcodeTh0, UcodeId.SdmaUcodeTh1, UcodeId.CpPfp, UcodeId.CpMe, UcodeId.CpMec1, UcodeId.ImuI, UcodeId.ImuD,
                    UcodeId.RlcRestoreListGpmMem, UcodeId.RlcRestoreListSrmMem, UcodeId.RlcIram, UcodeId.RlcDram, UcodeId.RlcP, UcodeId.RlcG,
                ],
                firmware.LoadOrder.Select(load => load.Region.Id));
            (FirmwareImage image, FirmwareRegion region) = firmware.LoadOrder[1];
            Assert.True(image.Of(region).Span.SequenceEqual(Sdma().AsSpan(956, 300)));
        }

        [Fact]
        public void OnlyWhatTheManifestListsLoads()
        {
            FirmwareStore store = FirmwareStore.FromArchive("test.tar", Archive(files => files[FirmwareNames.For(FirmwareKind.CpPfp, Gc1101)][^1] ^= 1));
            Assert.Equal(7, store.Names.Count);
            Assert.Contains("the manifest says", Assert.Throws<InvalidDataException>(() => store.Load(FirmwareKind.CpPfp, Gc1101)).Message);
            Assert.Contains("not in", Assert.Throws<InvalidDataException>(() => store.Load(FirmwareKind.CpPfp, new IpVersion(11, 0, 4))).Message);
            Assert.Throws<InvalidDataException>(() => GpuFirmware.Load(store, Gc1101, Mp1304, Sdma601));

            FirmwareStore missing = FirmwareStore.FromArchive("test.tar", Archive(files => files.Remove(FirmwareNames.For(FirmwareKind.Imu, Gc1101))));
            Assert.Contains("not in the archive", Assert.Throws<InvalidDataException>(() => missing.Load(FirmwareKind.Imu, Gc1101)).Message);
            Assert.Throws<InvalidDataException>(() => FirmwareStore.FromArchive("test.tar", Archive(manifest: false)));
            Assert.Null(FirmwareStore.Open(Path.Combine(AppContext.BaseDirectory, "no-such-firmware.tar")));
            Assert.Throws<InvalidDataException>(() => FirmwareStore.ParseManifest("not a hash  amdgpu/x.bin\n"));
            Assert.Throws<InvalidDataException>(() => FirmwareStore.ParseManifest($"{new string('0', 64)}  a\n{new string('1', 64)}  a\n"));
        }

        [Fact]
        public void UstarHeadersAreChecked()
        {
            byte[] archive = Archive();
            Assert.Equal(8, UstarArchive.Read(archive).Count);
            byte[] corrupt = (byte[])archive.Clone();
            corrupt[0] ^= 1;
            Assert.Contains("checksum", Assert.Throws<InvalidDataException>(() => UstarArchive.Read(corrupt)).Message);
            Assert.Throws<InvalidDataException>(() => UstarArchive.Read(archive.AsMemory(0, 1024)));
        }

        internal static string RepositoryRoot()
        {
            string directory = AppContext.BaseDirectory;
            while (directory != null && !System.IO.File.Exists(Path.Combine(directory, "OsNet.proj")))
                directory = Path.GetDirectoryName(directory);
            return directory ?? throw new DirectoryNotFoundException("no OsNet.proj above " + AppContext.BaseDirectory);
        }

        /// <summary>
        /// The pins in 3-system/layer.targets name each file as amdgpu requests it for its IP version, every GC version has
        /// all five of its files, and every version the selection names has its files.
        /// </summary>
        [Fact]
        public void TheManifestNamesWhatAmdgpuRequests()
        {
            XDocument targets = XDocument.Load(Path.Combine(RepositoryRoot(), "3-system", "layer.targets"));
            XElement[] pins = targets.Descendants().Where(e => e.Name.LocalName == "AmdFirmware" && e.Attribute("Include") != null).ToArray();
            Assert.NotEmpty(pins);
            var kindsByIp = new Dictionary<string, HashSet<FirmwareKind>>();
            foreach (XElement pin in pins)
            {
                string path = pin.Attribute("Include").Value;
                string ip = pin.Attribute("Ip").Value;
                Assert.True(FirmwareNames.TryParse(path, out FirmwareKind kind, out IpVersion version), path);
                Assert.Equal($"{FirmwareNames.Block(kind).ToString().ToUpperInvariant()} {version}", ip);
                Assert.Matches("^[0-9a-f]{64}$", pin.Attribute("Sha256").Value);
                if (!kindsByIp.TryGetValue(ip, out HashSet<FirmwareKind> kinds))
                    kindsByIp.Add(ip, kinds = []);
                Assert.True(kinds.Add(kind), path);
            }
            FirmwareKind[] gc = [FirmwareKind.CpPfp, FirmwareKind.CpMe, FirmwareKind.CpMec, FirmwareKind.Rlc, FirmwareKind.Imu];
            foreach ((string ip, HashSet<FirmwareKind> kinds) in kindsByIp.Where(k => k.Key.StartsWith("GC ", StringComparison.Ordinal)))
                Assert.True(kinds.SetEquals(gc), ip);
            string selection = targets.Descendants().Single(e => e.Name.LocalName == "AmdFirmwareDevice").Value;
            foreach (string ip in selection.Split(';'))
                Assert.True(kindsByIp.ContainsKey(ip), ip);
        }

        /// <summary>The selection is the device's: the versions its own discovery table names (GPU-Device-Plan.md R1).</summary>
        [Fact]
        public void TheSelectionIsTheDevicesVersions()
        {
            using Stream stream = typeof(AmdFirmwareTests).Assembly.GetManifestResourceStream("780m-ip-discovery.bin");
            var bytes = new MemoryStream();
            stream.CopyTo(bytes);
            IpDiscoveryTable device = IpDiscoveryTable.Parse(bytes.ToArray());
            XDocument targets = XDocument.Load(Path.Combine(RepositoryRoot(), "3-system", "layer.targets"));
            string selection = targets.Descendants().Single(e => e.Name.LocalName == "AmdFirmwareDevice").Value;
            Assert.Equal($"GC {device.Find(HardwareId.Gc).Version};MP0 {device.Find(HardwareId.Mp0).Version};SDMA0 {device.Find(HardwareId.Sdma0).Version}", selection);
        }

        /// <summary>
        /// The firmware the device image carries, as `dotnet build -p:Image=device` archived it with GNU tar
        /// (build/amdgpu-firmware.tar); passes without checking anything when no device image has been built. Facts from
        /// GPU-Device-Bringup.md §5 and the files' headers.
        /// </summary>
        [Fact]
        public void TheImageFirmwareReads()
        {
            string archive = Path.Combine(RepositoryRoot(), "build", "amdgpu-firmware.tar");
            FirmwareStore store = FirmwareStore.Open(archive);
            if (store == null)
                return;
            foreach (string name in store.Names)
            {
                Assert.True(FirmwareNames.TryParse(name, out FirmwareKind kind, out _), name);
                FirmwareImage image = store.Load(name, kind);
                string expected = kind switch
                {
                    FirmwareKind.Rlc => "2.3",
                    FirmwareKind.Sdma => "2.0",
                    _ => "1.0",
                };
                Assert.Equal(expected, image.HeaderVersion);
                int structSize = kind switch
                {
                    FirmwareKind.Rlc => Unsafe.SizeOf<RlcFirmwareHeaderV2_3>(),
                    FirmwareKind.Sdma => Unsafe.SizeOf<SdmaFirmwareHeaderV2_0>(),
                    FirmwareKind.Imu => Unsafe.SizeOf<ImuFirmwareHeaderV1_0>(),
                    // A v1.1 header's size under a v1.0 version; amdgpu reads only v1.0's fields.
                    FirmwareKind.PspToc => 68,
                    _ => Unsafe.SizeOf<GfxFirmwareHeaderV1_0>(),
                };
                Assert.Equal((uint)structSize, image.Header.header_size_bytes);
            }
            string[] gcs = store.Names.Where(n => n.EndsWith("_rlc.bin", StringComparison.Ordinal)).ToArray();
            foreach (string rlc in gcs)
            {
                Assert.True(FirmwareNames.TryParse(rlc, out _, out IpVersion gc));
                IpVersion mp0 = gc == Gc1101 ? Mp1304 : new IpVersion(13, 0, 11);
                GpuFirmware firmware = GpuFirmware.Load(store, gc, mp0, Sdma601);
                Assert.Equal(UcodeId.RlcG, firmware.LoadOrder[^1].Region.Id);
                Assert.Equal(13, firmware.LoadOrder.Count);
            }
            Dictionary<string, ReadOnlyMemory<byte>> files = UstarArchive.Read(System.IO.File.ReadAllBytes(archive));
            Assert.Contains("No reverse engineering", System.Text.Encoding.ASCII.GetString(files["LICENSE.amdgpu"].Span));
            Assert.Contains("Driver: amdgpu", System.Text.Encoding.ASCII.GetString(files["WHENCE"].Span));
        }
    }
}
