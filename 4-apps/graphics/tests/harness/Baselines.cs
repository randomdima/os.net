using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OsNet.GpuHarness
{
    /// <summary>
    /// A measurement read from the output of the step whose command starts with <paramref name="Step"/>. It regresses
    /// when it is worse than the baseline by more than <paramref name="Ratio"/> times plus <paramref name="Slack"/> (in
    /// <paramref name="Unit"/>). It is judged only when what it depends on (<paramref name="Quiet"/>: "gpu" for the host's
    /// GPU and CPUs, "cpu" for its CPUs alone) was quiet before the step: a host saturating its GPU slows every frame and
    /// every fence, FIFO pacing included, without anything in the guest regressing.
    /// </summary>
    public sealed record Metric(string Name, string Step, string Pattern, string Unit, string Better, double Ratio, double Slack, string Quiet)
    {
        public Regex Regex { get; } = new(Pattern, RegexOptions.CultureInvariant);
    }

    /// <summary>The harness's JSON files: indented, keys sorted so a rewritten file differs only where its values do.</summary>
    public static class JsonFiles
    {
        private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        public static JsonNode Read(string path) => JsonNode.Parse(File.ReadAllText(path));

        public static void Write(string path, JsonNode node) => File.WriteAllText(path, Sorted(node).ToJsonString(Options) + "\n");

        private static JsonNode Sorted(JsonNode node) => node switch
        {
            JsonObject o => new JsonObject(o.OrderBy(p => p.Key, StringComparer.Ordinal)
                                            .Select(p => KeyValuePair.Create(p.Key, Sorted(p.Value)))),
            JsonArray a => new JsonArray(a.Select(Sorted).ToArray()),
            _ => node?.DeepClone(),
        };
    }

    /// <summary>Baselines: what the Venus run measures, where in its output, and how far it may move.</summary>
    public static class Baselines
    {
        public static readonly IReadOnlyList<Metric> Metrics =
        [
            new("ring0_submit_fence_ms", "gpu bench3d", @"submit and fence, blocking: median ([\d.]+) ms", "ms", "lower", 1.5, 0.03, "cpu"),
            new("venus_command_reply_ms", "gpu bench3d", @"venus command and reply: median ([\d.]+) ms", "ms", "lower", 1.5, 0.03, "cpu"),
            new("submit_call_ms", "run vkcompute bench", @"vkQueueSubmit call \(empty command buffer\): median ([\d.]+) ms", "ms", "lower", 1.5, 0.02, "gpu"),
            new("fence_round_trip_ms", "run vkcompute bench", @"vkQueueSubmit \+ fence \(empty command buffer\): median ([\d.]+) ms", "ms", "lower", 1.5, 0.03, "gpu"),
            new("dispatch_round_trip_ms", "run vkcompute bench", @"record \+ submit \+ fence \(one dispatch\): median ([\d.]+) ms", "ms", "lower", 1.5, 0.03, "gpu"),
            new("copy_device_gib_s", "run vkcompute bench", @"copy 64 MiB device-local to device-local: ([\d.]+) GiB/s", "GiB/s", "higher", 1.5, 0, "gpu"),
            new("copy_readback_gib_s", "run vkcompute bench", @"copy 16 MiB device-local to host-visible: ([\d.]+) GiB/s", "GiB/s", "higher", 1.5, 0, "gpu"),
            // Each a few synchronous round trips; a host-visible allocation adds its blob (Tech-Debt.md S39).
            new("host_visible_buffer_ms", "run vkcompute memory", @"host-visible 4 KiB buffer: create\+allocate\+bind\+map median ([\d.]+) ms", "ms", "lower", 1.5, 0.05, "cpu"),
            new("host_visible_free_ms", "run vkcompute memory", @"host-visible 4 KiB buffer: .*?free\+destroy median ([\d.]+) ms", "ms", "lower", 1.5, 0.05, "cpu"),
            new("device_local_buffer_ms", "run vkcompute memory", @"device-local 4 KiB buffer: create\+allocate\+bind median ([\d.]+) ms", "ms", "lower", 1.5, 0.05, "cpu"),
            new("frame_app_thread_ms", "run triangle 3 --check", @"triangle: frame \d+: acquire [\d.]+ ms, record ([\d.]+) ms, submit ([\d.]+) ms, present ([\d.]+) ms",
                "ms", "lower", 1.5, 0.05, "gpu"),
            new("frame_interval_ms", "run triangle 3 --check", @"swapchain 1280x800 \(blob scanout\): \d+ frames shown, interval ([\d.]+) ms", "ms", "lower", 1.0, 0.6, "gpu"),
            new("frame_interval_sd_ms", "run triangle 3 --check", @"swapchain 1280x800 \(blob scanout\): .*?interval [\d.]+ ms \(sd ([\d.]+)", "ms", "lower", 2.0, 0.5, "gpu"),
            new("present_to_shown_ms", "run triangle 3 --check", @"swapchain 1280x800 \(blob scanout\): .*?present to shown ([\d.]+) ms", "ms", "lower", 1.0, 3.0, "gpu"),
            new("show_ms", "run triangle 3 --check", @"swapchain 1280x800 \(blob scanout\): .*?show ([\d.]+) ms", "ms", "lower", 2.0, 0.5, "gpu"),
            // A frame on an idle swapchain: shown as soon as it is rendered (Tech-Debt.md S41).
            new("present_to_shown_on_change_ms", "run triangle 3 --every 100", @"swapchain 1280x800 \(blob scanout\): .*?present to shown ([\d.]+) ms", "ms", "lower", 1.5, 1.0, "gpu"),
            new("present_to_shown_mailbox_ms", "run triangle 3 --mailbox", @"swapchain 1280x800 \(blob scanout, mailbox\): .*?present to shown ([\d.]+) ms", "ms", "lower", 1.5, 1.0, "gpu"),
            new("mailbox_interval_ms", "run triangle 3 --mailbox", @"swapchain 1280x800 \(blob scanout, mailbox\): .*?interval ([\d.]+) ms", "ms", "lower", 1.0, 0.6, "gpu"),
            // The GPU's own time per frame, from timestamps around each frame's commands (GPU-Perf-Plan.md F0).
            new("gpu_frame_cubes_ms", "run cubes 3 --check", @"cubes: frame \d+: .*?, gpu ([\d.]+) ms", "ms", "lower", 1.5, 0.05, "gpu"),
            new("gpu_frame_text3d_ms", "run text3d 3 --check", @"text3d: frame \d+: .*?, gpu ([\d.]+) ms", "ms", "lower", 1.5, 0.2, "gpu"),
            new("gpu_frame_ui_ms", "run htmlview /disk/pages/08-states.html 1 --offscreen --frames 120", @"htmlview:   GPU per frame: median ([\d.]+) ms", "ms", "lower", 1.5, 0.05, "gpu"),
            // A continuous app that waits for each frame to be shown before drawing the next (GPU-Perf-Plan.md F3).
            new("present_to_shown_paced_ms", "run triangle 3 --paced", @"swapchain 1280x800 \(blob scanout\): .*?present to shown ([\d.]+) ms", "ms", "lower", 1.5, 1.0, "gpu"),
            // The UI engine's continuous motion, paced the same way by its host (Blazor Native's Tech-Debt S64).
            new("present_to_shown_ui_ms", "run htmlview /disk/pages/motion.html 4", @"swapchain 1280x800 \(blob scanout\): .*?present to shown ([\d.]+) ms", "ms", "lower", 1.5, 1.0, "gpu"),
            // Presents that say what changed (GPU-Perf-Plan.md F4): the triangle's square, about half the screen.
            new("show_damage_ms", "run triangle 3 --damage", @"swapchain 1280x800 \(blob scanout\): .*?show ([\d.]+) ms", "ms", "lower", 2.0, 0.5, "gpu"),
            new("copy_path_damage_rows_ms", "run triangle 3 --damage", @"swapchain 1280x800 \(copy\): .*?copying rows ([\d.]+) ms", "ms", "lower", 2.0, 0.2, "gpu"),
            new("copy_path_rows_ms", "run triangle 3 --check", @"swapchain 1280x800 \(copy\): .*?copying rows ([\d.]+) ms", "ms", "lower", 2.0, 0.2, "gpu"),
        ];

        /// <summary>The metric's value in a step's output: the last match (a steady report); several groups add up. Null if absent.</summary>
        public static double? Measure(Metric metric, string output)
        {
            MatchCollection matches = metric.Regex.Matches(output);
            if (matches.Count == 0)
                return null;
            Match last = matches[^1];
            IEnumerable<string> values = last.Groups.Count > 1 ? last.Groups.Values.Skip(1).Select(g => g.Value) : [last.Value];
            return Math.Round(values.Sum(v => double.Parse(v, NumberStyles.Float, CultureInfo.InvariantCulture)), 4);
        }

        /// <summary>The metric's rule in words, kept beside its baseline value.</summary>
        public static string Describe(Metric metric)
        {
            string worse = metric.Better == "lower"
                ? $"above {metric.Ratio:0.0#}x the baseline + {metric.Slack:0.0#} {metric.Unit}"
                : $"below the baseline / {metric.Ratio:0.0#} - {metric.Slack:0.0#} {metric.Unit}";
            string when = metric.Quiet == "gpu"
                ? $"judged when the host's GPU was at most {Host.QuietGpuPercent}% and its CPUs {Host.QuietCpuPercent}% busy before the step"
                : $"judged when the host's CPUs were at most {Host.QuietCpuPercent}% busy before the step";
            return $"regresses {worse}; {when}; from `{metric.Step}`";
        }

        /// <summary>Null when within bounds, else what is wrong.</summary>
        public static string Judge(Metric metric, double value, double baselineValue)
        {
            if (metric.Better == "lower")
            {
                double upper = baselineValue * metric.Ratio + metric.Slack;
                return value <= upper ? null : $"{value} {metric.Unit}, more than {upper:F3} (baseline {baselineValue})";
            }
            double lower = baselineValue / metric.Ratio - metric.Slack;
            return value >= lower ? null : $"{value} {metric.Unit}, less than {lower:F3} (baseline {baselineValue})";
        }

        /// <summary>Judges a run's measurements against a baseline. Nothing is judged when a metric is missing from either.</summary>
        public static (List<string> Failures, List<string> Notes) JudgeRun(JsonNode measured, JsonNode baseline, IReadOnlyList<Metric> metrics = null)
        {
            var failures = new List<string>();
            var notes = new List<string>();
            List<string> differing = Host.MatchingEnvironment
                .Where(k => !JsonNode.DeepEquals(baseline["environment"][k], measured["environment"][k])).ToList();
            if (differing.Count > 0)
            {
                notes.Add("environment differs from the baseline's ("
                          + string.Join(", ", differing.Select(k => $"{k}: {baseline["environment"][k]} -> {measured["environment"][k]}"))
                          + "): only the always-judged metrics count; record a new baseline (`dotnet build -t:GpuBaseline`)");
            }
            foreach (Metric metric in metrics ?? Metrics)
            {
                JsonNode entry = measured["metrics"][metric.Name], reference = baseline["metrics"][metric.Name];
                if (entry == null || reference == null)
                    continue;
                double value = entry["value"].GetValue<double>(), baselineValue = reference["value"].GetValue<double>();
                JsonNode load = entry["host_load"];
                if (differing.Count > 0 || !Host.Quiet(load, metric.Quiet))
                {
                    string why = differing.Count > 0 ? "environment differs"
                        : load is not JsonObject { Count: > 0 } ? "host load not measured"
                        : $"host GPU {load["gpu_busy_percent"]?.ToString() ?? "-"}% busy, CPUs {load["cpu_percent"]}%";
                    notes.Add($"{metric.Name}: {value} {metric.Unit} (baseline {baselineValue}): not judged, {why}");
                    continue;
                }
                string problem = Judge(metric, value, baselineValue);
                if (problem != null)
                    failures.Add($"{metric.Name} regressed: {problem}");
                else
                    notes.Add($"{metric.Name}: {value} {metric.Unit} (baseline {baselineValue}): ok");
            }
            return (failures, notes);
        }

        /// <summary>Makes a run's measurements the baseline, unless the host was busy or the run incomplete (FORCE=1 overrides).</summary>
        public static int Record(string path)
        {
            JsonObject measured = JsonFiles.Read(path).AsObject();
            JsonObject entries = measured["metrics"].AsObject();
            List<string> loud = entries.Where(p => p.Value?["quiet"]?.GetValue<bool>() != true).Select(p => p.Key).ToList();
            List<string> missing = Metrics.Where(m => !entries.ContainsKey(m.Name)).Select(m => m.Name).ToList();
            if ((loud.Count > 0 || missing.Count > 0) && Environment.GetEnvironmentVariable("FORCE") != "1")
            {
                var reasons = new List<string>();
                if (loud.Count > 0)
                    reasons.Add($"the host was busy while measuring {string.Join(", ", loud)}");
                if (missing.Count > 0)
                    reasons.Add($"the run did not measure {string.Join(", ", missing)} (a full `dotnet build -t:VenusTest` does)");
                Console.WriteLine("gpu-harness: not recorded: " + string.Join("; ", reasons) + "; measure again, or FORCE=1");
                return 1;
            }
            foreach (Metric metric in Metrics)
            {
                if (entries.ContainsKey(metric.Name))
                    entries[metric.Name]["rule"] = Describe(metric);
            }
            JsonFiles.Write(Paths.BaselineFile, measured);
            Console.WriteLine($"gpu-harness: {Paths.Relative(Paths.BaselineFile)} now holds the run of {measured["recorded"]} "
                              + $"({entries.Count} metrics, {measured["environment"]["host_gpu"]}, {measured["environment"]["driver"]})");
            return 0;
        }
    }
}
