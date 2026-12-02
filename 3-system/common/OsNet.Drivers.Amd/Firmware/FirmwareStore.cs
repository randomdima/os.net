using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using OsNet.Drivers.Amd.Discovery;

namespace OsNet.Drivers.Amd.Firmware
{
    /// <summary>
    /// The firmware a device image carries (OS-Plan.md D70, GPU-Device-Plan.md §4.2): one ustar archive laid out as
    /// linux-firmware is (<c>amdgpu/…</c>, <c>LICENSE.amdgpu</c>, <c>WHENCE</c>), with <c>SHA256SUMS</c> (sha256sum's
    /// format) written by the build from the repository's pins. Only a file the manifest lists, with its bytes, is loaded.
    /// </summary>
    /// <remarks>
    /// The build checks the same hashes when it fetches; checking again here catches a damaged stick or a reload image
    /// assembled by hand, before anything reaches the PSP, which also serves the CPU's firmware (GPU-Device-Plan.md §6).
    /// </remarks>
    public sealed class FirmwareStore
    {
        /// <summary>Where device images carry it; QEMU's images have none.</summary>
        public const string ImagePath = "/system/amdgpu-firmware.tar";
        public const string ManifestName = "SHA256SUMS";

        private readonly string _origin;
        private readonly Dictionary<string, ReadOnlyMemory<byte>> _files;
        private readonly Dictionary<string, string> _sums;

        private FirmwareStore(string origin, Dictionary<string, ReadOnlyMemory<byte>> files, Dictionary<string, string> sums)
        {
            _origin = origin;
            _files = files;
            _sums = sums;
        }

        /// <summary>The manifest's paths, sorted.</summary>
        public IReadOnlyList<string> Names => _sums.Keys.OrderBy(n => n, StringComparer.Ordinal).ToList();

        /// <summary>The archive at <paramref name="path"/>, or null when there is none (an image without firmware).</summary>
        /// <exception cref="InvalidDataException">The archive or its manifest is malformed, or it has no manifest.</exception>
        public static FirmwareStore Open(string path = ImagePath)
            => File.Exists(path) ? FromArchive(path, File.ReadAllBytes(path)) : null;

        /// <param name="origin">What to name in messages: the archive's path.</param>
        public static FirmwareStore FromArchive(string origin, ReadOnlyMemory<byte> archive)
        {
            Dictionary<string, ReadOnlyMemory<byte>> files = UstarArchive.Read(archive);
            if (!files.TryGetValue(ManifestName, out ReadOnlyMemory<byte> manifest))
                throw new InvalidDataException($"{origin}: no {ManifestName}");
            return new FirmwareStore(origin, files, ParseManifest(Encoding.ASCII.GetString(manifest.Span)));
        }

        /// <summary>sha256sum's lines, <c>HASH  PATH</c>: lowercase SHA-256 by relative path.</summary>
        public static Dictionary<string, string> ParseManifest(string text)
        {
            var sums = new Dictionary<string, string>(StringComparer.Ordinal);
            int number = 0;
            foreach (string line in text.Split('\n'))
            {
                number++;
                if (line.Length == 0)
                    continue;
                // sha256sum writes '*' instead of the second space for a binary-mode file.
                if (line.Length < 67 || line[64] != ' ' || (line[65] != ' ' && line[65] != '*') || !line[..64].All(Uri.IsHexDigit))
                    throw new InvalidDataException($"{ManifestName}:{number}: not HASH  PATH: {line}");
                if (!sums.TryAdd(line[66..], line[..64].ToLowerInvariant()))
                    throw new InvalidDataException($"{ManifestName}:{number}: {line[66..]} is listed twice");
            }
            return sums;
        }

        /// <summary>The file amdgpu would request for <paramref name="kind"/> on a block of <paramref name="version"/>.</summary>
        public FirmwareImage Load(FirmwareKind kind, IpVersion version) => Load(FirmwareNames.For(kind, version), kind);

        /// <exception cref="InvalidDataException">Not in the manifest or the archive, other bytes than the manifest lists, or not a <paramref name="kind"/> file.</exception>
        public FirmwareImage Load(string path, FirmwareKind kind)
        {
            if (!_sums.TryGetValue(path, out string expected))
                throw new InvalidDataException($"{path}: not in {_origin}'s {ManifestName}");
            if (!_files.TryGetValue(path, out ReadOnlyMemory<byte> bytes))
                throw new InvalidDataException($"{path}: in {_origin}'s {ManifestName}, not in the archive");
            string actual = Convert.ToHexStringLower(SHA256.HashData(bytes.Span));
            if (actual != expected)
                throw new InvalidDataException($"{path}: SHA-256 {actual}, the manifest says {expected}");
            return FirmwareImage.Parse(path, kind, bytes);
        }
    }
}
