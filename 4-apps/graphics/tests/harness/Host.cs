using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace OsNet.GpuHarness
{
    /// <summary>The C library's calls Python's os module made.</summary>
    public static partial class Native
    {
        public const int ReadOk = 4, WriteOk = 2;

        /// <summary>os.access: whether the real user may open <paramref name="path"/> so.</summary>
        public static bool Access(string path, int mode) => AccessCall(path, mode) == 0;

        /// <summary>os.sysconf("SC_CLK_TCK"): the unit of /proc's CPU times.</summary>
        public static long ClockTicksPerSecond => Sysconf(2);

        /// <summary>os.cpu_count(): the CPUs online, whatever this process may run on.</summary>
        public static int CpuCount => (int)Sysconf(84);

        [LibraryImport("libc", EntryPoint = "access", StringMarshalling = StringMarshalling.Utf8)]
        private static partial int AccessCall(string path, int mode);

        [LibraryImport("libc", EntryPoint = "sysconf")]
        private static partial long Sysconf(int name);
    }

    public sealed record ProcessResult(int ExitCode, string Stdout, string Stderr);

    /// <summary>subprocess.run with capture_output and text: output read whole, in universal newlines.</summary>
    public static class Subprocess
    {
        /// <summary>
        /// Runs <paramref name="command"/> to its end; past <paramref name="timeoutSeconds"/> it is killed and
        /// <see cref="TimeoutException"/> thrown (subprocess.TimeoutExpired), and a program that cannot start throws
        /// IOException (Python's FileNotFoundError, an OSError).
        /// </summary>
        public static ProcessResult Run(IReadOnlyList<string> command, double? timeoutSeconds = null, string workingDirectory = null)
        {
            var info = new ProcessStartInfo(command[0])
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (string argument in command.Skip(1))
                info.ArgumentList.Add(argument);
            if (workingDirectory != null)
                info.WorkingDirectory = workingDirectory;
            Process process;
            try
            {
                process = Process.Start(info);
            }
            catch (Win32Exception e)
            {
                throw new IOException(e.NativeErrorCode == 2 ? $"[Errno 2] No such file or directory: {Py.Repr(command[0])}" : e.Message, e);
            }
            using (process)
            {
                Task<string> stdout = process.StandardOutput.ReadToEndAsync(), stderr = process.StandardError.ReadToEndAsync();
                if (timeoutSeconds is double seconds && !process.WaitForExit(TimeSpan.FromSeconds(seconds)))
                {
                    try
                    {
                        process.Kill();
                    }
                    catch (InvalidOperationException)
                    {
                    }
                    process.WaitForExit();
                    string shown = seconds == Math.Floor(seconds) ? Py.Int((long)seconds) : Py.Float(seconds);
                    throw new TimeoutException($"Command '{Py.Repr(command)}' timed out after {shown} seconds");
                }
                process.WaitForExit();
                return new ProcessResult(ExitStatus(process.ExitCode), Py.UniversalNewlines(stdout.Result), Py.UniversalNewlines(stderr.Result));
            }
        }

        /// <summary>Popen.returncode: .NET reports a child ended by signal N as 128 + N, Python as -N.</summary>
        public static int ExitStatus(int code) => code > 128 && code < 128 + 65 ? -(code - 128) : code;
    }

    /// <summary>The host: whether it can run Venus, how busy it is, and what the measurements depend on.</summary>
    public static class Host
    {
        /// <summary>Whether this host can run the Venus tests: null if so, else why not.</summary>
        public static string Preflight()
        {
            if (!Native.Access("/dev/kvm", Native.WriteOk))
                return "no KVM (/dev/kvm is missing or not writable)";
            string[] nodes = Glob("/dev/dri", "renderD*").Where(n => Native.Access(n, Native.ReadOk | Native.WriteOk)).ToArray();
            if (nodes.Length == 0)
                return "no GPU render node (/dev/dri/renderD*) to open";
            string devices, displays;
            try
            {
                devices = Subprocess.Run(["qemu-system-x86_64", "-device", "virtio-gpu-gl-pci,help"], 30).Stdout;
                displays = Subprocess.Run(["qemu-system-x86_64", "-display", "help"], 30).Stdout;
            }
            catch (Exception e) when (Py.IsOSError(e) || e is TimeoutException)
            {
                return $"no usable qemu-system-x86_64 ({Py.Describe(e)})";
            }
            if (!devices.Contains("venus=", StringComparison.Ordinal))
                return "QEMU's virtio-gpu-gl-pci has no Venus (its `venus` property is missing)";
            if (!displays.Contains("egl-headless", StringComparison.Ordinal))
                return "QEMU has no egl-headless display";
            return null;
        }

        /// <summary>glob.glob(folder/pattern), sorted: no hidden names.</summary>
        public static IEnumerable<string> Glob(string folder, string pattern)
        {
            if (!Directory.Exists(folder))
                return [];
            return Directory.EnumerateFileSystemEntries(folder, pattern)
                .Where(p => !Path.GetFileName(p).StartsWith('.'))
                .Order(StringComparer.Ordinal);
        }

        /// <summary>The discrete GPU's name and driver as the host's Vulkan loader reports them (vulkaninfo), or null.</summary>
        public static JsonObject VulkanDevice()
        {
            string summary;
            try
            {
                summary = Subprocess.Run(["vulkaninfo", "--summary"], 60).Stdout;
            }
            catch (Exception e) when (Py.IsOSError(e) || e is TimeoutException)
            {
                return null;
            }
            foreach (string block in Regex.Split(summary, @"^GPU\d+:$", RegexOptions.Multiline).Skip(1))
            {
                var fields = new Dictionary<string, string>();
                foreach (Match match in Regex.Matches(block, @"^\s*(\w+)\s*=\s*(.+?)\s*$", RegexOptions.Multiline))
                    fields[match.Groups[1].Value] = match.Groups[2].Value;
                if (fields.GetValueOrDefault("deviceType") == "PHYSICAL_DEVICE_TYPE_DISCRETE_GPU")
                {
                    return new JsonObject
                    {
                        ["device"] = fields.GetValueOrDefault("deviceName"),
                        ["driver"] = $"{fields.GetValueOrDefault("driverName") ?? "None"} {fields.GetValueOrDefault("driverInfo") ?? "None"}",
                        ["vulkan"] = fields.GetValueOrDefault("apiVersion"),
                    };
                }
            }
            return null;
        }

        private static string Version(IReadOnlyList<string> command, string pattern)
        {
            string output;
            try
            {
                output = Subprocess.Run(command, 30).Stdout;
            }
            catch (Exception e) when (Py.IsOSError(e) || e is TimeoutException)
            {
                return null;
            }
            Match match = Regex.Match(output, pattern);
            return match.Success ? match.Groups[1].Value : null;
        }

        /// <summary>What the measurements depend on. <see cref="MatchingEnvironment"/> must match a baseline's for its latencies to be judged.</summary>
        public static JsonObject EnvironmentInfo()
        {
            JsonObject device = VulkanDevice() ?? new JsonObject();
            string cpu = File.ReadLines("/proc/cpuinfo").Where(line => line.StartsWith("model name", StringComparison.Ordinal))
                .Select(line => Py.Strip(line.Split(':', 2)[1])).FirstOrDefault();
            return new JsonObject
            {
                ["host_gpu"] = device["device"]?.DeepClone(),
                ["driver"] = device["driver"]?.DeepClone(),
                ["qemu"] = Version(["qemu-system-x86_64", "--version"], @"version (\S+)"),
                ["virglrenderer"] = Version(["rpm", "-q", "--qf", "%{VERSION}", "virglrenderer"], @"^(\d[\w.]*)$")
                                    ?? Version(["pkg-config", "--modversion", "virglrenderer"], @"^(\S+)"),
                ["kernel"] = File.ReadAllText("/proc/sys/kernel/osrelease").TrimEnd('\n'),
                ["cpu"] = cpu,
                ["cpus"] = Native.CpuCount,
                ["commit"] = Version(["git", "-C", Paths.Root, "rev-parse", "--short", "HEAD"], @"^(\w+)"),
            };
        }

        public static readonly string[] MatchingEnvironment = ["host_gpu", "driver", "qemu", "virglrenderer"];

        public const int QuietGpuPercent = 10;
        public const int QuietCpuPercent = 50;

        /// <summary>Whether a metric measured under <paramref name="load"/> is comparable with a baseline: the host's CPUs, and for "gpu" its GPU, mostly idle.</summary>
        public static bool Quiet(JsonNode load, string needs = "gpu")
        {
            if (load == null)
                return false;
            JsonNode gpu = load["gpu_busy_percent"];
            return Py.Number(load["cpu_percent"]) <= QuietCpuPercent && (needs != "gpu" || gpu == null || Py.Number(gpu) <= QuietGpuPercent);
        }
    }

    /// <summary>Samples the host GPU's busy percentage and the host CPUs' use: what else keeps them busy while the guest measures.</summary>
    public sealed class HostLoad
    {
        private readonly List<string> files = AmdgpuBusyFiles();

        /// <summary>gpu_busy_percent of each GPU with one, the largest VRAM first (the discrete card Venus uses).</summary>
        public static List<string> AmdgpuBusyFiles()
        {
            var cards = new HashSet<(long Vram, string Busy)>();
            foreach (string card in Host.Glob("/sys/class/drm", "card*").Where(c => Regex.IsMatch(Path.GetFileName(c), "^card[0-9]")))
            {
                string busy = Path.Combine(card, "device/gpu_busy_percent");
                if (!File.Exists(busy))
                    continue;
                long vram;
                try
                {
                    vram = long.Parse(File.ReadAllText(Path.Combine(card, "device/mem_info_vram_total")), CultureInfo.InvariantCulture);
                }
                catch (Exception e) when (Py.IsOSError(e) || Py.IsValueError(e))
                {
                    vram = 0;
                }
                cards.Add((vram, busy));
            }
            return cards.OrderByDescending(c => c.Vram).ThenByDescending(c => c.Busy, StringComparer.Ordinal).Select(c => c.Busy).ToList();
        }

        public int? GpuBusy()
        {
            try
            {
                return files.Count == 0 ? null : int.Parse(File.ReadAllText(files[0]), NumberStyles.Integer, CultureInfo.InvariantCulture);
            }
            catch (Exception e) when (Py.IsOSError(e) || Py.IsValueError(e))
            {
                return null;
            }
        }

        private static (long Total, long Idle) CpuTimes()
        {
            long[] fields = Py.Split(File.ReadLines("/proc/stat").First()).Skip(1).Select(v => long.Parse(v, CultureInfo.InvariantCulture)).ToArray();
            return (fields.Sum(), fields[3] + fields[4]);
        }

        /// <summary>Mean host GPU busy % and CPU use % over <paramref name="seconds"/> (with the guest idle, this is everyone else's load).</summary>
        public JsonObject Measure(double seconds = 1.0, double interval = 0.1)
        {
            var samples = new List<int>();
            (long total0, long idle0) = CpuTimes();
            double end = Py.Monotonic() + seconds;
            while (Py.Monotonic() < end)
            {
                if (GpuBusy() is int busy)
                    samples.Add(busy);
                Thread.Sleep(TimeSpan.FromSeconds(interval));
            }
            (long total1, long idle1) = CpuTimes();
            double cpu = 100.0 * (1 - (idle1 - idle0) / (double)Math.Max(total1 - total0, 1));
            return new JsonObject
            {
                ["gpu_busy_percent"] = samples.Count > 0 ? JsonValue.Create(Py.Round(samples.Sum() / (double)samples.Count, 1)) : null,
                ["cpu_percent"] = Py.Round(cpu, 1),
            };
        }
    }
}
