using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OsNet.Remote
{
    /// <summary>
    /// <c>reload</c> (Remote-Diagnostics-Plan.md A3 and A4): a reload image to the machine's <c>/disk/reload/NAME</c>, the
    /// shell's <c>reload</c> from there, the new boot awaited, told from any other boot by a mark on its command line, and
    /// its trial confirmed. Each phase's time goes to standard output.
    /// </summary>
    /// <remarks>
    /// <para>A reload image is a directory as <c>dotnet build -p:Image=NAME</c> emits it (build/reload/NAME, for an image whose definition says "reload": true): the files,
    /// <c>limine.conf</c>, and <c>SHA256SUMS</c> over them, which is checked here before anything is sent.</para>
    /// <para>An image with a <c>disk/</c> folder (the build's data disk) first makes
    /// the machine's <c>/disk</c> match it (<see cref="DiskSet"/>): the image's reflection metadata describes those apps.</para>
    /// <para>A file is sent only when the machine's copy of <c>SHA256SUMS</c> names it with another sum. That copy is
    /// removed before any file is replaced and written after the last, so it names only files that arrived with that
    /// sum (each <c>PUT</c> is checked). A file changed on the machine since then makes the nucleus refuse the image with
    /// a checksum mismatch; <see cref="EveryFile"/> sends them all.</para>
    /// </remarks>
    internal sealed partial class ImageReload(AdminClient client, TextWriter output)
    {
        public const string Manifest = "SHA256SUMS";
        public const string RemoteRoot = "/disk/reload/";

        /// <summary>The command-line word that tells this reload's boot from any other: <c>reload.mark=</c> a value drawn per reload.</summary>
        private const string MarkKey = "reload.mark";

        /// <summary>The line the shell's <c>reload</c> prints once the image was staged and the host stops for the jump.</summary>
        private const string StoppingLine = "reload: stopping the host";

        private const string RefusedPrefix = "reload: refused: ";

        private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(100);
        private static readonly TimeSpan Attempt = TimeSpan.FromSeconds(2);

        /// <summary>How long the old boot may take to end the answer after it said it stops: the connection may also just drop.</summary>
        private static readonly TimeSpan AfterStopping = TimeSpan.FromSeconds(5);

        [GeneratedRegex(@"^  reload:(?<key>\w+) = (?<value>.*)$", RegexOptions.Multiline)]
        private static partial Regex ReloadSetting();

        /// <summary>The trial in seconds; null leaves the machine's default, 0 is none.</summary>
        public int? TrialSeconds { get; init; }

        public bool Confirm { get; init; } = true;

        public bool EveryFile { get; init; }

        /// <summary>How long after the old boot stopped the new one may take to answer.</summary>
        public TimeSpan BootTimeout { get; init; } = TimeSpan.FromSeconds(120);

        /// <summary>Words for the new boot's command line, after the ones the machine adds.</summary>
        public IReadOnlyList<string> Words { get; init; } = [];

        /// <summary>
        /// Judges the new boot once it answered with this reload's mark: an exit code (<see cref="ExitCodes"/>). Its trial
        /// is confirmed only on <see cref="ExitCodes.Ok"/>; null judges nothing.
        /// </summary>
        public Func<AdminClient, CancellationToken, Task<int>> Judge { get; init; }

        /// <summary>Why <see cref="Judge"/> failed the boot, when it says; becomes <see cref="Failure"/>.</summary>
        public string JudgeFailure { get; set; }

        /// <summary>Why the reload failed, for <c>ensure</c>'s record; null while it has not.</summary>
        public string Failure { get; private set; }

        /// <summary>The machine said it stops for the jump: what follows is the new image's doing, not the transfer's.</summary>
        public bool Stopped { get; private set; }

        /// <summary>A boot answered after the jump, but without this reload's mark and with no reload keys: the machine was reset into its own image.</summary>
        public bool CameBackAsOwnImage { get; private set; }

        /// <summary>build/reload/run of the build this client belongs to (build/host/OsNet.Remote/…); null when there is none.</summary>
        public static string DefaultImage()
        {
            for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
            {
                string image = Path.Combine(directory.FullName, "reload", "run");
                if (File.Exists(Path.Combine(image, Manifest)))
                    return image;
            }
            return null;
        }

        /// <summary>The command-line word that names an image's build (common/build/tasks/ImageBuild.cs).</summary>
        public const string BuildKey = "image.build";

        /// <summary>The image's build ID: <c>image.build=</c> on its entry's command line, as the build stamps it; null when it has none.</summary>
        public static string BuildOf(string image)
        {
            string configuration = Path.Combine(image, "limine.conf");
            if (!File.Exists(configuration))
                return null;
            foreach (string line in File.ReadLines(configuration))
            {
                string trimmed = line.Trim();
                if (trimmed.StartsWith("cmdline:", StringComparison.Ordinal))
                {
                    return trimmed["cmdline:".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries)
                        .Where(word => word.StartsWith(BuildKey + "=", StringComparison.Ordinal)).Select(word => word[(BuildKey.Length + 1)..]).FirstOrDefault();
                }
            }
            return null;
        }

        public async Task<int> RunAsync(string image, CancellationToken cancellationToken)
        {
            var clock = Stopwatch.StartNew();
            Dictionary<string, string> sums = CheckImage(image);
            string remote = RemoteRoot + Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(image)));
            string oldBoot = await client.BootIdAsync(cancellationToken);
            if (DiskSet.Of(image) is { } disk)
                await new DiskSet(client, output) { Hash = EveryFile }.SyncAsync(disk, cancellationToken);
            await UploadAsync(image, remote, sums, cancellationToken);
            TimeSpan uploaded = clock.Elapsed;

            string mark = Guid.NewGuid().ToString("N")[..16];
            string trial = TrialSeconds switch { null => "", 0 => " --no-trial", { } seconds => $" --trial={seconds}" };
            string command = $"reload {remote}{trial} {string.Join(' ', [$"{MarkKey}={mark}", .. Words])}";
            TimeSpan? stopping = await StageAsync(command, oldBoot, clock, cancellationToken);
            if (stopping is not { } stopped)
                return ExitCodes.Failed;
            Stopped = true;
            output.WriteLine(FormattableString.Invariant($"stage: {(stopped - uploaded).TotalSeconds:F2} s, the machine's check and staging up to its stop"));

            using var newClient = new AdminClient(client.Address.ToString(), freshConnections: true);
            string newBoot = await NewBootAsync(newClient, oldBoot, stopped, clock, cancellationToken);
            if (newBoot == null)
            {
                Failure = FormattableString.Invariant($"no boot answered within {BootTimeout.TotalSeconds:F0} s of the stop");
                return ExitCodes.Transport;
            }
            TimeSpan answered = clock.Elapsed;
            using JsonDocument status = await newClient.StatusAsync(cancellationToken);
            TimeSpan entered = clock.Elapsed - TimeSpan.FromMilliseconds(status.RootElement.GetProperty("uptimeMs").GetInt64());
            Dictionary<string, string> settings = ReloadSettings(await newClient.ShellAsync(["config reload"], _ => { }, cancellationToken));
            if (status.RootElement.GetProperty("bootId").GetString() != newBoot || settings.GetValueOrDefault("mark") != mark)
            {
                CameBackAsOwnImage = settings.Count == 0;
                Failure = CameBackAsOwnImage ? "the machine was reset and booted its own image" : "another reload came first";
                Console.Error.WriteLine($"osnet-remote: boot {newBoot} answered without this reload's {MarkKey}={mark} on its command line: {Failure}");
                return ExitCodes.Failed;
            }
            settings.TryGetValue("trial", out string trialLeft);
            output.WriteLine(FormattableString.Invariant(
                $"boot: {newBoot} answered {(answered - stopped).TotalSeconds:F2} s after the stop: the new kernel entered about {(entered - stopped).TotalSeconds:F2} s after it, ") +
                FormattableString.Invariant($"and answered {(answered - entered).TotalSeconds:F2} s after its entry; reload.boot={settings.GetValueOrDefault("boot")}, ") +
                (trialLeft != null ? $"trial {trialLeft} s" : "no trial"));

            int verdict = ExitCodes.Ok;
            if (Judge != null)
            {
                verdict = await Judge(newClient, cancellationToken);
                newBoot = await newClient.BootIdAsync(cancellationToken);      // a host started again since has a boot ID of its own
            }
            if (verdict != ExitCodes.Ok)
            {
                Failure ??= JudgeFailure ?? "the new boot was judged failed";
                if (trialLeft != null)
                {
                    int left = int.Parse(trialLeft, System.Globalization.CultureInfo.InvariantCulture) - (int)(clock.Elapsed - entered).TotalSeconds;
                    output.WriteLine($"confirm: not asked: boot {newBoot} stays up for a look and resets into the machine's own image in about {Math.Max(left, 0)} s; " +
                        "`osnet-remote exec confirm` keeps it, `osnet-remote exec reboot` resets now");
                }
                output.WriteLine(FormattableString.Invariant($"total: {clock.Elapsed.TotalSeconds:F2} s, boot {newBoot}"));
                return verdict;
            }

            if (trialLeft != null && Confirm)
            {
                TimeSpan asked = clock.Elapsed;
                string confirmed = await newClient.ShellAsync(["confirm"], _ => { }, cancellationToken);
                if (!confirmed.StartsWith("reload: boot confirmed", StringComparison.Ordinal))
                {
                    Failure = $"confirm: {confirmed.Trim()}";
                    Console.Error.WriteLine($"osnet-remote: confirm: {confirmed.Trim()}");
                    return ExitCodes.Failed;
                }
                output.WriteLine(FormattableString.Invariant($"confirm: {(clock.Elapsed - asked).TotalSeconds:F2} s, {confirmed.Trim()}"));
            }
            else if (trialLeft != null)
                output.WriteLine($"confirm: not asked; the machine resets {trialLeft} s after the new boot started unless `osnet-remote exec confirm`");
            output.WriteLine(FormattableString.Invariant($"total: {clock.Elapsed.TotalSeconds:F2} s, boot {newBoot}"));
            return ExitCodes.Ok;
        }

        /// <summary>The image's <c>SHA256SUMS</c> (path to sum), each file checked against it.</summary>
        private static Dictionary<string, string> CheckImage(string image)
        {
            string manifest = Path.Combine(image, Manifest);
            if (!File.Exists(manifest))
                throw new RemoteFailure(ExitCodes.Usage, $"{image}: not a reload image (no {Manifest}; dotnet build -p:Image=run emits build/reload/run)");
            Dictionary<string, string> sums = ParseManifest(File.ReadAllText(manifest))
                ?? throw new RemoteFailure(ExitCodes.Failed, $"{manifest}: not sha256sum's format");
            foreach ((string path, string sum) in sums)
            {
                string file = Path.Combine(image, path);
                if (!File.Exists(file))
                    throw new RemoteFailure(ExitCodes.Failed, $"the image is refused here: {path} is named in {Manifest} but missing");
                using FileStream stream = File.OpenRead(file);
                if (Convert.ToHexStringLower(SHA256.HashData(stream)) != sum)
                    throw new RemoteFailure(ExitCodes.Failed, $"the image is refused here: checksum mismatch: {path}");
            }
            return sums;
        }

        /// <summary>sha256sum's lines as path to lowercase sum, as the machine's <c>reload</c> reads them; null when one is not.</summary>
        public static Dictionary<string, string> ParseManifest(string text)
        {
            var sums = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string line in text.Replace("\r", "").Split('\n'))
            {
                if (line.Length == 0)
                    continue;
                if (line.Length < 67 || line[64] != ' ' || line[65] is not (' ' or '*') || !line[..64].All(char.IsAsciiHexDigit))
                    return null;
                sums[line[66..].TrimStart('.', '/')] = line[..64].ToLowerInvariant();
            }
            return sums;
        }

        private async Task UploadAsync(string image, string remote, Dictionary<string, string> sums, CancellationToken cancellationToken)
        {
            var clock = Stopwatch.StartNew();
            string remoteManifest = $"{remote}/{Manifest}";
            string thereText = await client.ReadTextOrNullAsync(remoteManifest, cancellationToken);
            Dictionary<string, string> there = thereText == null ? null : ParseManifest(thereText);
            List<string> changed = sums.Where(file => EveryFile || there?.GetValueOrDefault(file.Key) != file.Value)
                .Select(file => file.Key).Order(StringComparer.Ordinal).ToList();
            long bytes = 0;
            TimeSpan? writing = TimeSpan.Zero;
            if (changed.Count > 0 || there == null || there.Count != sums.Count)
            {
                if (thereText != null)
                    await client.DeleteAsync(remoteManifest, cancellationToken);
                foreach (string path in changed.Append(Manifest))
                {
                    Upload upload = await client.PutAsync(Path.Combine(image, path), $"{remote}/{path}", cancellationToken);
                    bytes += upload.Bytes;
                    writing += upload.Writing;
                }
            }
            double seconds = clock.Elapsed.TotalSeconds;
            output.WriteLine(FormattableString.Invariant(
                $"upload: {seconds:F2} s, {changed.Count} of {sums.Count} files sent to {remote} ({bytes / 1048576.0:F1} MiB, {bytes / 1048576.0 / Math.Max(seconds, 1e-3):F1} MiB/s), ") +
                $"{sums.Count - changed.Count} unchanged" +
                (writing is { } written ? FormattableString.Invariant($"; {written.TotalSeconds:F2} s of it writing /disk") : ""));
        }

        /// <summary>
        /// The shell's <c>reload</c>, its lines streamed to the output: the clock's time when the machine said it stops for
        /// the jump, or null when it refused (the reason on standard error).
        /// </summary>
        private async Task<TimeSpan?> StageAsync(string command, string oldBoot, Stopwatch clock, CancellationToken cancellationToken)
        {
            var text = new StringBuilder();
            TimeSpan? stopping = null;
            using var reading = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            try
            {
                await client.ShellAsync([command], piece =>
                {
                    output.Write(piece);
                    output.Flush();
                    text.Append(piece);
                    if (stopping == null && text.ToString().Contains(StoppingLine, StringComparison.Ordinal))
                    {
                        stopping = clock.Elapsed;
                        reading.CancelAfter(AfterStopping);
                    }
                }, reading.Token);
            }
            catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                if (stopping == null)
                    throw new RemoteFailure(ExitCodes.Transport, $"the connection was lost before the machine's answer to `reload` ({e.Message}); " +
                        $"`osnet-remote wait --new-boot={oldBoot} --timeout=10` tells whether it reloads");
            }
            if (stopping != null)
                return stopping;
            string[] lines = text.ToString().Replace("\r", "").Split('\n');
            string refusal = lines.FirstOrDefault(line => line.StartsWith(RefusedPrefix, StringComparison.Ordinal));
            Failure = refusal != null ? $"reload refused: {refusal[RefusedPrefix.Length..]}"
                : $"`{command}` ended without a verdict: {ShellVerdict.Failure(lines)?.Trim() ?? text.ToString().Trim()}";
            Console.Error.WriteLine($"osnet-remote: {Failure}");
            return null;
        }

        /// <summary>The first boot ID other than <paramref name="oldBoot"/> the service answers with; null at the timeout.</summary>
        /// <remarks>
        /// A request every <see cref="Poll"/>, each on its own connection and left running up to <see cref="Attempt"/>
        /// beside the later ones: one sent while the new boot's network is not up yet waits for its connection's
        /// retransmission, and the first answer would come that much late.
        /// </remarks>
        private async Task<string> NewBootAsync(AdminClient newClient, string oldBoot, TimeSpan stopped, Stopwatch clock, CancellationToken cancellationToken)
        {
            using var answered = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var attempts = new List<Task<string>>();
            try
            {
                while (clock.Elapsed - stopped < BootTimeout)
                {
                    attempts.Add(BootIdOrNullAsync(newClient, answered.Token));
                    await Task.Delay(Poll, cancellationToken);
                    foreach (Task<string> attempt in attempts.Where(attempt => attempt.IsCompleted).ToList())
                    {
                        attempts.Remove(attempt);
                        if (await attempt is { } id && id != oldBoot)
                            return id;
                    }
                }
            }
            finally
            {
                await answered.CancelAsync();
                await Task.WhenAll(attempts);
            }
            Console.Error.WriteLine($"osnet-remote: no new boot answered within {BootTimeout.TotalSeconds:F0} s of the stop");
            return null;
        }

        /// <summary>The boot ID the service answers with within <see cref="Attempt"/>; null when it does not.</summary>
        private static async Task<string> BootIdOrNullAsync(AdminClient newClient, CancellationToken cancellationToken)
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attempt.CancelAfter(Attempt);
            try
            {
                return await newClient.BootIdAsync(attempt.Token);
            }
            catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or RemoteFailure)
            {
                return null;
            }
        }

        /// <summary><c>config reload</c>'s keys (<c>boot</c>, <c>trial</c>, <c>mark</c>) and values.</summary>
        private static Dictionary<string, string> ReloadSettings(string config)
            => ReloadSetting().Matches(config.Replace("\r", "")).ToDictionary(match => match.Groups["key"].Value, match => match.Groups["value"].Value, StringComparer.OrdinalIgnoreCase);
    }
}
