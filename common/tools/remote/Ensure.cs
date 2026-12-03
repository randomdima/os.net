using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OsNet.Remote
{
    /// <summary>
    /// <c>ensure</c> (Remote-Diagnostics-Plan.md A8): the machine runs the requested image's build, with that build's data
    /// disk, confirmed. When it runs its own image (the stick's, "golden"), another build, or the build over another
    /// <c>/disk</c>, the image is reloaded on trial, the new boot judged healthy and confirmed. Failed attempts are counted
    /// here per device and build, and a build that failed <see cref="MaxFailures"/> times in a row is refused until
    /// <see cref="Force"/>, with why each attempt failed.
    /// </summary>
    /// <remarks>
    /// A failure before the jump (the transfer) is not the build's and is not counted; a refusal by the machine, a boot that
    /// never answers, one the machine resets out of (a panic, a watchdog, the trial, the host's recovery) and one that
    /// answers unhealthy are. On the device a reset loses <c>/disk</c> and RAM may not survive one, so the count lives on the
    /// development machine (<see cref="EnsureState"/>), keyed by a hash of the device's address, never the address.
    /// </remarks>
    internal sealed partial class Ensure(AdminClient client, TextWriter output)
    {
        /// <summary>
        /// A build is a fixed set of bytes: the second failure in a row is no longer chance, and each further try can
        /// cost the device (a boot that defeats the watchdogs needs a person). Transfer failures are not counted, so
        /// chance on the development machine's side does not use this up.
        /// </summary>
        public const int MaxFailures = 2;

        /// <summary>The new boot answers in about 8 s on the device (§9, A1–A5); a boot that never does costs this long.</summary>
        public const int DefaultTrialSeconds = 120;

        /// <summary>
        /// Past the trial, the time a reset takes to bring the machine's own image back on the device (23 to 26 s, up to a
        /// minute with a slow POST): the reload then sees that image answer and the attempt's cause can be read from it.
        /// </summary>
        private static readonly TimeSpan ResetAllowance = TimeSpan.FromSeconds(90);

        private const string PreviousBootLog = "/system/previous-boot.log";

        [GeneratedRegex(@"^\s*(?<key>(reload|image):\w+) = (?<value>.*)$", RegexOptions.Multiline)]
        private static partial Regex ConfigLine();

        public int TrialSeconds { get; init; } = DefaultTrialSeconds;

        public bool Force { get; init; }

        public bool EveryFile { get; init; }

        public TimeSpan? BootTimeout { get; init; }

        public string StatePath { get; init; }

        public async Task<int> RunAsync(string image, CancellationToken cancellationToken)
        {
            string wanted = ImageReload.BuildOf(image)
                ?? throw new RemoteFailure(ExitCodes.Usage, $"{image}: its limine.conf has no {ImageReload.BuildKey}=: not an image this build stamped (dotnet build -p:Image=NAME)");
            Running running = await Running.ReadAsync(client, cancellationToken);
            output.WriteLine($"running: {running}");
            string disk = DiskSet.Of(image);
            if (running.Build == wanted && (disk == null || await new DiskSet(client, output).MatchesAsync(disk, cancellationToken)))
                return await KeepAsync(running, wanted, cancellationToken);

            string why = running.Build == wanted ? "it runs this build over another build's /disk"
                : running.Golden ? "it runs its own image" : $"it runs build {running.Build ?? "unknown"}";
            var state = EnsureState.Load(StatePath);
            string device = DeviceKey(client.Address);
            IReadOnlyList<EnsureState.Attempt> failures = state.Failures(device, wanted);
            if (failures.Count >= MaxFailures && !Force)
            {
                Console.Error.WriteLine($"osnet-remote: ensure: build {wanted} failed {failures.Count} times in a row on this device; refused until --force:");
                foreach (EnsureState.Attempt attempt in failures)
                    Describe(Console.Error, attempt);
                return ExitCodes.Failed;
            }
            output.WriteLine($"ensure: {why}: reloading build {wanted} on a {TrialSeconds} s trial" +
                (failures.Count > 0 ? $" (attempt {failures.Count + 1}; the last {failures.Count} failed)" : ""));

            ImageReload reload = null;
            reload = new ImageReload(client, output)
            {
                TrialSeconds = TrialSeconds,
                EveryFile = EveryFile,
                BootTimeout = BootTimeout ?? TimeSpan.FromSeconds(TrialSeconds) + ResetAllowance,
                Judge = (newClient, token) => JudgeAsync(newClient, wanted, reload, token),
            };
            int code;
            string failure;
            try
            {
                code = await reload.RunAsync(image, cancellationToken);
                failure = reload.Failure;
            }
            catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or JsonException or RemoteFailure
                && !cancellationToken.IsCancellationRequested)
            {
                if (!reload.Stopped)
                {
                    output.WriteLine($"ensure: not counted against build {wanted}: it failed before the jump ({e.Message})");
                    throw;
                }
                code = e is RemoteFailure remote ? remote.ExitCode : ExitCodes.Transport;
                failure = $"after the jump: {e.Message}";
            }
            if (code == ExitCodes.Ok)
            {
                state.Succeeded(device, wanted);
                state.Save();
                output.WriteLine($"ensure: build {wanted} runs, confirmed");
                return ExitCodes.Ok;
            }

            string[] evidence = await EvidenceAsync(reload, code, cancellationToken);
            var failed = new EnsureState.Attempt(DateTimeOffset.UtcNow, failure ?? $"exit {code}", evidence);
            int count = state.Failed(device, wanted, failed);
            state.Save();
            output.WriteLine($"ensure: build {wanted} failed ({count} in a row on this device; refused after {MaxFailures} until --force):");
            Describe(output, failed);
            return code;
        }

        /// <summary>The requested build runs with its data disk: nothing to reload; a trial left on it is ended, so it stays.</summary>
        private async Task<int> KeepAsync(Running running, string wanted, CancellationToken cancellationToken)
        {
            if (running.TrialOn)
            {
                string confirmed = await client.ShellAsync(["confirm"], _ => { }, cancellationToken);
                if (!confirmed.StartsWith("reload: boot confirmed", StringComparison.Ordinal))
                {
                    Console.Error.WriteLine($"osnet-remote: ensure: confirm: {confirmed.Trim()}");
                    return ExitCodes.Failed;
                }
                output.WriteLine($"ensure: build {wanted} runs on trial: {confirmed.Trim()}");
                return ExitCodes.Ok;
            }
            output.WriteLine(running.Golden
                ? $"ensure: build {wanted} runs as the machine's own image; nothing to do"
                : $"ensure: build {wanted} runs; nothing to do");
            return ExitCodes.Ok;
        }

        /// <summary>Healthy: <c>/status</c> answers (Tech-Debt S103's boot failed it), naming the requested build.</summary>
        private async Task<int> JudgeAsync(AdminClient newClient, string wanted, ImageReload reload, CancellationToken cancellationToken)
        {
            Running running = await Running.ReadAsync(newClient, cancellationToken);
            if (running.Build != wanted)
            {
                reload.JudgeFailure = $"the new boot runs build {running.Build ?? "unknown"}, not {wanted}";
                output.WriteLine($"health: {reload.JudgeFailure}");
                return ExitCodes.Failed;
            }
            output.WriteLine($"health: /status answers: {running}");
            return ExitCodes.Ok;
        }

        /// <summary>
        /// What the machine can say about a failed attempt: the failed boot's own end (the first line of the record the
        /// machine's own image found, and its last errors) when the machine came back as its own image; the errors so far
        /// when the boot still answers.
        /// </summary>
        private async Task<string[]> EvidenceAsync(ImageReload reload, int code, CancellationToken cancellationToken)
        {
            if (!reload.Stopped)
                return [];
            using var fresh = new AdminClient(client.Address.ToString(), freshConnections: true);
            try
            {
                if (!reload.CameBackAsOwnImage)
                {
                    if (code != ExitCodes.Transport)
                    {
                        (string errors, _, _) = await fresh.ReadLogAsync(null, errorsOnly: true, cancellationToken);
                        return ["the new boot's errors: " + LastLines(errors, 5, _ => true).DefaultIfEmpty("none").Aggregate((a, b) => a + " | " + b)];
                    }
                    if (!await AnswersAsync(fresh, TimeSpan.FromSeconds(60), cancellationToken))
                        return ["the machine did not answer again: a person may have to look at it"];
                }
                string previous = await fresh.ReadTextOrNullAsync(PreviousBootLog, cancellationToken);
                if (previous == null)
                    return ["the machine's own image found no record of the failed boot (a stick older than A6, or RAM not kept across the reset)"];
                string[] lines = previous.Replace("\r", "").Split('\n', 2);
                return [lines[0], .. LastLines(lines.Length > 1 ? lines[1] : "", 3, Telling).Select(line => "  " + line)];
            }
            catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or RemoteFailure && !cancellationToken.IsCancellationRequested)
            {
                return [$"no evidence read: {e.Message}"];
            }
        }

        private static async Task<bool> AnswersAsync(AdminClient fresh, TimeSpan limit, CancellationToken cancellationToken)
        {
            for (DateTime end = DateTime.UtcNow + limit; DateTime.UtcNow < end; await Task.Delay(1000, cancellationToken))
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                attempt.CancelAfter(TimeSpan.FromSeconds(3));
                try
                {
                    if (await fresh.BootIdAsync(attempt.Token) != null)
                        return true;
                }
                catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or RemoteFailure && !cancellationToken.IsCancellationRequested)
                {
                }
            }
            return false;
        }

        /// <summary>A line of a failed boot's log that tells how it ended.</summary>
        private static bool Telling(string line)
            => new[] { "PANIC", "recovery:", "trial expired", "watchdog: cpu", "watchdog: the host", "fail: ", "crit: ", "Unhandled exception", "reflection: " }
                .Any(marker => line.Contains(marker, StringComparison.Ordinal));

        private static IEnumerable<string> LastLines(string text, int count, Func<string, bool> wanted)
            => text.Replace("\r", "").Split('\n').Where(line => line.Trim().Length > 0 && wanted(line)).TakeLast(count).Select(line => line.TrimEnd());

        private static void Describe(TextWriter writer, EnsureState.Attempt attempt)
        {
            writer.WriteLine($"  {attempt.At.ToString("u", CultureInfo.InvariantCulture)}: {attempt.Reason}");
            foreach (string line in attempt.Evidence ?? [])
                writer.WriteLine($"    {line}");
        }

        /// <summary>The state file's key for a device: a hash of its address, which stays out of the file.</summary>
        public static string DeviceKey(Uri address)
            => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(address.Authority)))[..16];

        /// <summary>Which image a boot runs, from <c>/status</c>, or from the shell's <c>config</c> on an admin service older than A8.</summary>
        internal sealed record Running(bool Golden, string Build, int ReloadBoot, string Trial, int TrialSecondsLeft, string Source = null)
        {
            public bool TrialOn => Trial == "on";

            public static async Task<Running> ReadAsync(AdminClient client, CancellationToken cancellationToken)
            {
                using (JsonDocument status = await client.StatusAsync(cancellationToken))
                {
                    if (FromStatus(status.RootElement) is { } reported)
                        return reported;
                }
                string config = await client.ShellAsync(["config reload", "config image"], _ => { }, cancellationToken);
                Dictionary<string, string> keys = ConfigLine().Matches(config.Replace("\r", "")).ToDictionary(
                    match => match.Groups["key"].Value.ToLowerInvariant(), match => match.Groups["value"].Value.Trim());
                int boot = int.TryParse(keys.GetValueOrDefault("reload:boot"), NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : 0;
                return new Running(boot == 0, keys.GetValueOrDefault("image:build"), boot, boot == 0 ? "none" : "unknown", -1,
                    keys.GetValueOrDefault("image:source"));
            }

            /// <summary>From <c>/status</c>'s <c>image</c>; null from an admin service older than A8, which has none.</summary>
            public static Running FromStatus(JsonElement status)
            {
                if (!status.TryGetProperty("image", out JsonElement image))
                    return null;
                JsonElement trial = image.GetProperty("trial");
                return new Running(image.GetProperty("kind").GetString() == "golden", image.GetProperty("build").GetString(),
                    image.GetProperty("reloadBoot").GetInt32(), trial.GetProperty("state").GetString(), trial.GetProperty("secondsLeft").GetInt32(),
                    image.TryGetProperty("source", out JsonElement source) && source.ValueKind == JsonValueKind.String ? source.GetString() : null);
            }

            public override string ToString()
            {
                string build = $"build {Build ?? "unknown (an image older than A8)"}, source {Source ?? "unknown (an image older than its image.source=)"}";
                if (Golden)
                    return $"the machine's own image (golden), {build}";
                string trial = Trial switch
                {
                    "on" => $"on trial, {TrialSecondsLeft} s left",
                    "confirmed" => "confirmed",
                    "none" => "no trial",
                    _ => "trial not reported",
                };
                return $"reloaded (reload {ReloadBoot}), {build}, {trial}";
            }
        }
    }
}
