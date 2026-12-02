using System.Diagnostics;
using System.Security.Cryptography;

namespace OsNet.Remote
{
    /// <summary>
    /// A reload image's data disk (its <c>disk/</c> folder: the build's data disk files and their <c>SHA256SUMS</c>), made
    /// the machine's <c>/disk</c> before the jump (Remote-Diagnostics-Plan.md A8). A reload keeps the running data disk, while
    /// the reflection metadata for its apps comes with the image; an app of another build under it fails far from the
    /// cause (Tech-Debt S103), so the two travel together.
    /// </summary>
    /// <remarks>
    /// <para>Only files whose sum differs are sent, judged by the machine's <c>/disk/SHA256SUMS</c>, which the build writes
    /// onto the data disk and this side rewrites after the last file. It is removed before any file is replaced, so it only
    /// names files that arrived with those sums. A machine without it (a stick older than A8), or <see cref="Hash"/>, has
    /// each file read back and hashed here instead: downloads run at tens of MB/s where uploads to the device run at about
    /// 2 MiB/s (Tech-Debt S97).</para>
    /// <para>Files on <c>/disk</c> the manifest does not name (uploads, the code cache, reload images, apps the build no longer
    /// makes) are left alone.</para>
    /// </remarks>
    internal sealed class DiskSet(AdminClient client, TextWriter output)
    {
        public const string Folder = "disk";
        private const string RemoteManifest = "/disk/" + ImageReload.Manifest;

        /// <summary>Compare by reading each file back instead of trusting the machine's manifest.</summary>
        public bool Hash { get; init; }

        /// <summary>The image's data disk folder; null when it carries none.</summary>
        public static string Of(string image)
        {
            string folder = Path.Combine(image, Folder);
            return File.Exists(Path.Combine(folder, ImageReload.Manifest)) ? folder : null;
        }

        /// <summary>The machine's <c>/disk/SHA256SUMS</c> equals <paramref name="folder"/>'s: one small read, no hashing.</summary>
        public async Task<bool> MatchesAsync(string folder, CancellationToken cancellationToken)
            => await client.ReadTextOrNullAsync(RemoteManifest, cancellationToken) == await File.ReadAllTextAsync(Path.Combine(folder, ImageReload.Manifest), cancellationToken);

        public async Task SyncAsync(string folder, CancellationToken cancellationToken)
        {
            var clock = Stopwatch.StartNew();
            string manifestText = await File.ReadAllTextAsync(Path.Combine(folder, ImageReload.Manifest), cancellationToken);
            Dictionary<string, string> sums = ImageReload.ParseManifest(manifestText)
                ?? throw new RemoteFailure(ExitCodes.Failed, $"{folder}/{ImageReload.Manifest}: not sha256sum's format");
            foreach ((string path, string sum) in sums)
            {
                await using FileStream stream = File.OpenRead(Path.Combine(folder, path));
                if (Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken)) != sum)
                    throw new RemoteFailure(ExitCodes.Failed, $"the image's data disk is refused here: checksum mismatch: {path}");
            }

            string thereText = await client.ReadTextOrNullAsync(RemoteManifest, cancellationToken);
            bool readBack = Hash || thereText == null;
            Dictionary<string, string> there = readBack ? [] : ImageReload.ParseManifest(thereText) ?? [];
            if (readBack)
            {
                foreach (string path in sums.Keys)
                    there[path] = await client.Sha256OrNullAsync("/disk/" + path, cancellationToken);
            }
            List<string> changed = sums.Where(file => there.GetValueOrDefault(file.Key) != file.Value).Select(file => file.Key).Order(StringComparer.Ordinal).ToList();

            long bytes = 0;
            if (changed.Count > 0 || thereText != manifestText)
            {
                if (thereText != null)
                    await client.DeleteAsync(RemoteManifest, cancellationToken);
                foreach (string path in changed.Append(ImageReload.Manifest))
                    bytes += (await client.PutAsync(Path.Combine(folder, path), "/disk/" + path, cancellationToken)).Bytes;
            }
            string how = thereText == null ? "the machine has no /disk/SHA256SUMS, so each file was read back and hashed"
                : Hash ? "each file read back and hashed" : "by the machine's /disk/SHA256SUMS";
            output.WriteLine(FormattableString.Invariant(
                $"disk: {clock.Elapsed.TotalSeconds:F2} s, {changed.Count} of {sums.Count} files of the image's data disk sent to /disk ({bytes / 1048576.0:F1} MiB), ") +
                $"{sums.Count - changed.Count} unchanged ({how})" + (changed.Count is > 0 and <= 5 ? $": {string.Join(", ", changed)}" : ""));
        }
    }
}
