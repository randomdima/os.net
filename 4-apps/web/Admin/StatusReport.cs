using OsNet.Apps;
using OsNet.Apps.Logs;

namespace Admin;

/// <summary>
/// The machine's state for <c>GET /status</c>: the host's sample (<see cref="ISystemStatus"/>), the running apps, the
/// log's errors so far (<see cref="LogErrorCounts"/>), and what the shell's <c>cpu</c>, <c>gc</c>, <c>jitcache</c>,
/// <c>devices</c>, <c>net</c>, <c>gpu amd status</c> and <c>display</c> print, a line to an array entry.
/// </summary>
internal static class StatusReport
{
    private static readonly string[] Commands = ["cpu", "gc", "jitcache", "devices", "net", "gpu amd status", "display"];

    public static async Task<object> SampleAsync(ISystemStatus status, IAppManager apps, IShell shell, LogErrorCounts errors,
        CancellationToken cancellationToken)
    {
        var printed = new string[Commands.Length];
        await ShellCommands.RunAsync(shell, Commands, (command, text) =>
        {
            printed[command] += text;
            return Task.CompletedTask;
        }, cancellationToken);
        string[][] lines = printed.Select(Lines).ToArray();
        SystemStatus sample = status.Sample();
        (long logEnd, int warn, int fail, int crit) = errors.Update();
        long now = Environment.TickCount64;
        return new
        {
            bootId = sample.BootId,
            uptimeMs = sample.UptimeNanoseconds / 1_000_000,
            cpu = new { count = sample.Processors, busyMs = sample.BusyNanoseconds / 1_000_000, contextSwitches = sample.ContextSwitches, lines = lines[0] },
            memory = new { totalBytes = sample.MemoryBytes, freeBytes = sample.MemoryFreeBytes, usedBytes = sample.MemoryBytes - sample.MemoryFreeBytes },
            gc = new { heapBytes = sample.HeapBytes, collections = sample.Collections, lines = lines[1] },
            jitCache = lines[2],
            devices = lines[3],
            network = new { up = sample.NetworkUp, address = sample.NetworkAddress, lines = lines[4] },
            gpu = lines[5],
            display = lines[6],
            log = new { end = logEnd, errors = new { warn, fail, crit } },
            image = new
            {
                kind = sample.ReloadBoot == 0 ? "golden" : "reloaded",
                build = sample.ImageBuild,
                source = sample.ImageSource,
                reloadBoot = sample.ReloadBoot,
                trial = new
                {
                    state = TrialState(sample),
                    seconds = sample.TrialSeconds,
                    secondsLeft = sample.TrialSecondsLeft,
                },
            },
            apps = apps.Running.Select(app => new
            {
                id = app.Id,
                name = app.Name,
                state = app.State.ToString(),
                upMs = now - app.StartedAt,
                descriptors = app.OpenDescriptors,
                isolated = app.Isolated,
            }).ToArray(),
        };
    }

    /// <summary>
    /// <c>on</c> (an unconfirmed trial resets the machine when it ends), <c>confirmed</c>, or <c>none</c>: the bootloader's
    /// own image, which the device's stick boots (Remote-Diagnostics-Plan.md A8's golden image), or a reload without one.
    /// </summary>
    private static string TrialState(SystemStatus sample)
        => sample.TrialSecondsLeft >= 0 ? "on" : sample.ReloadBoot > 0 && sample.TrialSeconds > 0 ? "confirmed" : "none";

    /// <summary>A command's output as lines, without the shell's two-space indent.</summary>
    public static string[] Lines(string text) => (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(line => line.StartsWith("  ", StringComparison.Ordinal) ? line.Substring(2) : line).ToArray();
}
