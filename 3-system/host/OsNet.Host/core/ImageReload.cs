using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace OsNet.Host
{
    /// <summary>
    /// The shell's <c>reload</c> (Remote-Diagnostics-Plan.md A4): hands the nucleus a new image from a directory, which it
    /// checks and prepares while everything runs; the caller then stops the host, and the nucleus starts the image.
    /// </summary>
    /// <remarks>
    /// <para>A reload image is a directory as the build emits it (<c>dotnet build -t:ReloadImages</c>, build/reload/NAME): the
    /// files of one ISO's boot entry at their ISO paths, its <c>limine.conf</c> naming them exactly as Limine reads it, and
    /// <c>SHA256SUMS</c> (sha256sum's format) over every file the entry names and the configuration itself. A copy on
    /// <c>/disk</c> (A3's upload, or the image's own data disk) is what this command reads.</para>
    /// <para>The new command line is the entry's, then <c>reload.boot=N</c> (the boot's number since the firmware started
    /// the machine), <c>reload.trial=SECONDS</c> unless the boot is not on trial, <c>Network.PreviousAddress</c> (DHCP's
    /// INIT-REBOOT asks for it), then the words given to the command, then this boot's <c>watchdog=</c> when none of those
    /// sets one (<see cref="KernelCommandLine.WithInheritedWatchdog"/>).</para>
    /// </remarks>
    internal static unsafe class ImageReload
    {
        public const string Configuration = "limine.conf";
        public const string Manifest = "SHA256SUMS";
        /// <summary>The trial's default (§8, open): long enough for a boot to the shell with the kernel suites before it.</summary>
        public const int DefaultTrialSeconds = 120;

        private const int ChunkBytes = 1 << 20;

        /// <returns>Null when the nucleus is ready to start the image; otherwise why it was refused.</returns>
        public static string Prepare(string directory, int trialSeconds, string words, int boot, string previousAddress, TextWriter output)
        {
            var watch = Stopwatch.StartNew();
            string configuration = Path.Combine(directory, Configuration);
            if (!File.Exists(configuration))
                return $"no {configuration}";
            if (!File.Exists(Path.Combine(directory, Manifest)))
                return $"no {Path.Combine(directory, Manifest)}";
            Dictionary<string, byte[]> sums = ReadManifest(Path.Combine(directory, Manifest), out string refusal);
            if (refusal != null)
                return refusal;
            Entry entry = ReadEntry(File.ReadAllLines(configuration), out refusal);
            if (refusal != null)
                return refusal;

            var files = new List<(int Kind, string LiminePath, string Text)> { (2, "boot():/" + Configuration, null), (1, entry.Kernel, null) };
            foreach ((string path, string text) in entry.Modules)
                files.Add((0, path, text));

            Nucleus.ReloadBegin();
            long bytes = 0;
            foreach ((int kind, string liminePath, string text) in files)
            {
                string relative = liminePath.Substring("boot():/".Length);
                if (!sums.TryGetValue(relative, out byte[] sha256))
                {
                    Nucleus.ReloadCancel();
                    return $"{Manifest} has no sum for {relative}";
                }
                refusal = Stage(Path.Combine(directory, relative), kind, liminePath, text, sha256);
                if (refusal != null)
                {
                    Nucleus.ReloadCancel();
                    return refusal;
                }
                bytes += new FileInfo(Path.Combine(directory, relative)).Length;
            }

            var commandLine = new StringBuilder(entry.CommandLine.Trim());
            commandLine.Append(" reload.boot=").Append(boot.ToString(CultureInfo.InvariantCulture));
            if (trialSeconds > 0)
                commandLine.Append(" reload.trial=").Append(trialSeconds.ToString(CultureInfo.InvariantCulture));
            if (previousAddress != null)
                commandLine.Append(" Network.PreviousAddress=").Append(previousAddress);
            if (words.Length > 0)
                commandLine.Append(' ').Append(words);
            string line = KernelCommandLine.WithInheritedWatchdog(commandLine.ToString().Trim(), Nucleus.CommandLine());
            refusal = Nucleus.ReloadPrepare(line);
            if (refusal != null)
                return refusal;
            output.WriteLine(FormattableString.Invariant($"reload: {files.Count} files, {bytes / (1024.0 * 1024):F1} MiB checked in {watch.Elapsed.TotalSeconds:F1} s"));
            output.WriteLine($"reload: command line: {line}");
            return null;
        }

        private static string Stage(string file, int kind, string liminePath, string text, byte[] sha256)
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
            long length = stream.Length;
            byte* buffer;
            fixed (char* path = liminePath)
            fixed (char* chars = text)
            fixed (byte* sum = sha256)
                buffer = Nucleus.ReloadFile(kind, path, liminePath.Length, chars, text?.Length ?? 0, (ulong)length, sum);
            if (buffer == null)
                return $"no memory for {liminePath} ({length} bytes)";
            for (long done = 0; done < length;)
            {
                int read = stream.Read(new Span<byte>(buffer + done, (int)Math.Min(ChunkBytes, length - done)));
                if (read <= 0)
                    return $"{file}: shorter than its length";
                done += read;
            }
            return null;
        }

        private static Dictionary<string, byte[]> ReadManifest(string path, out string refusal)
        {
            refusal = null;
            var sums = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (string line in File.ReadAllLines(path))
            {
                if (line.Length == 0)
                    continue;
                // sha256sum: 64 hex digits, a space, a space (text) or '*' (binary), the path.
                if (line.Length < 67 || line[64] != ' ' || (line[65] != ' ' && line[65] != '*'))
                {
                    refusal = $"{Manifest}: not sha256sum's format";
                    return null;
                }
                try
                {
                    sums[line.Substring(66).TrimStart('.', '/')] = Convert.FromHexString(line.AsSpan(0, 64));
                }
                catch (FormatException)
                {
                    refusal = $"{Manifest}: not sha256sum's format";
                    return null;
                }
            }
            return sums;
        }

        private sealed class Entry
        {
            public string Kernel;
            public string CommandLine = "";
            public readonly List<(string Path, string Text)> Modules = new List<(string, string)>();
        }

        /// <summary>The configuration's default entry (Limine's <c>default_entry</c>, from 1), or its first.</summary>
        private static Entry ReadEntry(string[] lines, out string refusal)
        {
            refusal = null;
            int wanted = 1, index = 0;
            Entry entry = null;
            foreach (string raw in lines)
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#'))
                    continue;
                if (line.StartsWith('/'))
                {
                    if (++index == wanted)
                        entry = new Entry();
                    else if (entry != null)
                        break;
                    continue;
                }
                int colon = line.IndexOf(':');
                if (colon < 0)
                    continue;
                string key = line.Substring(0, colon).Trim().ToLowerInvariant();
                string value = line.Substring(colon + 1).Trim();
                if (index == 0)
                {
                    if (key == "default_entry" && !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out wanted))
                        wanted = 1;
                    continue;
                }
                if (entry == null)
                    continue;
                switch (key)
                {
                    case "protocol" when value != "limine":
                        refusal = $"{Configuration}: protocol {value}, not limine";
                        return null;
                    case "path" or "kernel_path":
                        entry.Kernel = value;
                        break;
                    case "cmdline" or "kernel_cmdline":
                        entry.CommandLine = value;
                        break;
                    case "module_path":
                        entry.Modules.Add((value, null));
                        break;
                    case "module_string" or "module_cmdline" when entry.Modules.Count > 0:
                        entry.Modules[^1] = (entry.Modules[^1].Path, value);
                        break;
                }
            }
            if (entry?.Kernel == null)
            {
                refusal = $"{Configuration}: no entry {wanted} with a path";
                return null;
            }
            foreach (string path in new[] { entry.Kernel }.Concat(entry.Modules.Select(m => m.Path)))
            {
                if (path.StartsWith('$'))
                {
                    refusal = $"{path}: compressed modules are not reloaded (the build emits reload images uncompressed)";
                    return null;
                }
                if (!path.StartsWith("boot():/", StringComparison.Ordinal) || path.Contains("/../", StringComparison.Ordinal))
                {
                    refusal = $"{path}: only boot():/ paths inside the image";
                    return null;
                }
            }
            return entry;
        }
    }
}
