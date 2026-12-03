using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace OsNet.Remote
{
    /// <summary>osnet-remote: drives a running os.net through its admin service. See <see cref="Usage"/>.</summary>
    public static class Program
    {
        private const string Usage = """
            osnet-remote: drives a running os.net through its admin service (Remote-Diagnostics-Plan.md A3).

                osnet-remote [--device=HOST[:PORT]] COMMAND ...

            The machine is --device, else $OSNET_DEVICE, else 127.0.0.1:8081 (QEMU's forward); the port defaults to 8081.

              status [--json]              boot ID, uptime, CPUs, memory, network, AMD GPU, display, apps; --json: the service's JSON
              log [--from=N] [--errors]    the log's history from position N (default: the oldest kept); the position to
                                           continue from goes to stderr as "log: next --from=N"
              log --follow [--from=N] [--errors] [--until=TEXT] [--timeout=S]
                                           the live log from N (default: what is logged next), resumed at the last line
                                           across lost connections and from the start of a new boot; ends once a line
                                           holds TEXT (exit 0) or after S seconds (exit 1 when TEXT was awaited)
              log --previous               the end of the previous boot's log (/system/previous-boot.log): handed over
                                           by a reload, or found in memory after a reset; exit 1 when there is none
              exec COMMAND...              each argument one command line of the machine's shell, all in one session;
                                           the output streams; exit 1 when a line says a command failed
              put LOCAL REMOTE             a file, or a folder's files, to REMOTE under /disk (REMOTE ending in / keeps
                                           the name); each checked by SHA-256 against the machine's count
              get REMOTE [LOCAL]           a file from the machine, to LOCAL or standard output
              rm REMOTE                    deletes a file under /disk
              screen [--scale=N] [LOCAL]   what the machine's display shows, as a PNG read from the memory scanned out,
                                           to LOCAL (default screen.png; - for standard output); --scale=2..8 scales it
                                           down; prints the size, what was shown and the machine's read and encoding
                                           times; exit 1 when nothing readable is shown
              run [--start] APP [ARG...]   APP (an assembly built here, or its build folder) and the private assemblies
                                           its deps.json lists go to /disk/apps; a running instance is stopped first,
                                           then `run APP ARG...` (--start: `start`) on the machine, its output streamed;
                                           exit 1 when the app exits with other than 0
              key [--down|--up] CHORD...   the virtual keyboard (GPU-Device-Plan.md R12): each CHORD (keys joined by +, each
                                           a name such as enter, tab, esc, up, f5, ctrl, shift, alt, altgr, meta; 0xUSAGE;
                                           or a character) pressed and released in turn, routed as a plugged-in keyboard's
                                           (to the app holding the screen; ctrl+alt+backspace takes it back)
              type TEXT...                 the words typed through the machine's layout; \n is Enter, \t Tab
              move [--by] X Y              the virtual pointer to pixel X,Y of the screen (--by: moved by X,Y)
              click [X Y] [BUTTON]         a click (left, right, middle, back, forward; default left), at X,Y if given
              wheel DY [DX]                wheel notches, positive down and right
              input [SCRIPT|-]             a script's event lines (key CHORD [down|up], type TEXT, move X Y, move-by DX DY,
                                           click [X Y] [BUTTON], button BUTTON down|up, wheel DY [DX], wait MS; # comments),
                                           from a file or standard input, injected in order in one request. The input
                                           commands print each line's answer; exit 1 when one was refused
              wait [--new-boot=ID] [--timeout=S]
                                           until the service answers (with a boot ID other than ID); prints the boot ID;
                                           S defaults to 120
              reload [--trial=S|--no-trial] [--no-confirm] [--all] [--timeout=S] [--image=NAME|IMAGE-DIR] [-- WORD...]
                                           a new nucleus in place: IMAGE-DIR (default: this build's build/reload/run, from
                                           dotnet build -p:Image=run), or --image=NAME's (common/images/NAME.json, built
                                           first unless --no-build: dotnet build -p:Image=NAME), checked against its SHA256SUMS and sent to
                                           /disk/reload/NAME, files the machine already has with the same sum skipped
                                           (--all: sent anyway); the shell's `reload` with the trial (default the machine's,
                                           120 s) and WORDs for the new command line; the new boot awaited (S seconds,
                                           default 120), checked to be this reload's by a mark on its command line, and
                                           confirmed (--no-confirm: left on trial). One line per phase with its time;
                                           exit 1 when the image is refused, here or by the machine, or another boot came
                                           back; 3 when no new boot answered
              test [--trial=S] [--no-confirm] [--all] [--timeout=S] [--image=NAME|IMAGE-DIR] [-- WORD...]
                                           the kernel suites on the image (A5): `reload` as above with `test test.end=host`,
                                           then WORDs, then the device's suites (app.OsNet.Tests.Answer=42 and the device
                                           ISO's tests=, each left out when a WORD sets its name); the trial
                                           defaults to 300 s, and the new boot may take until a minute past it
                                           (--timeout) to answer, the suites included. The verdict is read from the
                                           boot's log: counts,
                                           time, and each failed test's lines. A boot that passed is confirmed; one that
                                           failed is left up on trial, to be looked at, and resets into the machine's own
                                           image when the trial ends. Exit 0 passed; 1 failed, refused, or another boot
                                           came back; 3 no answer
              ensure [--trial=S] [--force] [--all] [--timeout=S] [--state=FILE] [--image=NAME|IMAGE-DIR]
                                           the machine runs IMAGE-DIR's build (its image.build=) over that build's /disk,
                                           confirmed (A8): when it runs its own image (golden), another build, or this
                                           one over another /disk, `reload` as above on a trial (default 120 s), the new
                                           boot judged healthy (/status names the build) and confirmed; a trial left on
                                           the build is confirmed; else nothing. Failed attempts are counted per device
                                           and build in FILE (default: the main checkout's .tmp/osnet-remote-ensure.json);
                                           after 2 in a row the build is refused, with why each failed, until --force.
                                           Exit 0 runs it; 1 refused or failed; 3 no answer

            Every reload with an image's disk/ (the build's data disk) first sends /disk the files whose sums differ from
            the machine's /disk/SHA256SUMS (--all: each file read back and hashed instead), so an image never runs over
            another build's disk apps.

            Exit codes: 0 done; 1 the machine answered with a failure; 2 usage; 3 no answer, a lost connection, or a
            checksum that did not match.
            """;

        private const string DeviceVariable = "OSNET_DEVICE";
        private const string DefaultDevice = "127.0.0.1:8081";

        /// <summary>Where a reloaded boot serves the log of the boot before it (a module from the old nucleus; Remote-Diagnostics-Plan.md A4).</summary>
        private const string PreviousBootLog = "/system/previous-boot.log";

        /// <summary>Options that take a value, given as <c>--NAME=VALUE</c> or <c>--NAME VALUE</c>.</summary>
        private static readonly string[] ValueOptions = ["device", "from", "until", "timeout", "new-boot", "trial", "scale", "state", "image"];

        /// <summary>How long a <c>run</c> waits for an earlier instance of its app to unload before starting another.</summary>
        private static readonly TimeSpan UnloadWait = TimeSpan.FromSeconds(20);

        public static int Main(string[] argv)
        {
            try
            {
                return RunAsync(argv).GetAwaiter().GetResult();
            }
            catch (RemoteFailure e)
            {
                Console.Error.WriteLine($"osnet-remote: {e.Message}");
                if (e.ExitCode == ExitCodes.Usage)
                    Console.Error.Write(Usage);
                return e.ExitCode;
            }
            catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or JsonException)
            {
                Console.Error.WriteLine($"osnet-remote: {e.Message}");
                return ExitCodes.Transport;
            }
        }

        private static async Task<int> RunAsync(string[] argv)
        {
            int next = 0;
            Dictionary<string, string> global = Options(argv, ref next);
            if (global.ContainsKey("help") || next == argv.Length)
            {
                Console.Write(Usage);
                return global.ContainsKey("help") ? ExitCodes.Ok : ExitCodes.Usage;
            }
            string command = argv[next++];
            Dictionary<string, string> options = Options(argv, ref next);
            foreach ((string name, string value) in global)
                options.TryAdd(name, value);
            bool separated = argv[next - 1] == "--";
            string[] arguments = argv[next..];
            string device = options.GetValueOrDefault("device") ?? Environment.GetEnvironmentVariable(DeviceVariable) ?? DefaultDevice;
            using var client = new AdminClient(device);
            CancellationToken none = CancellationToken.None;
            return command switch
            {
                "status" => await StatusAsync(client, Allowed(options, "json"), none),
                "log" => await LogAsync(client, Allowed(options, "from", "errors", "follow", "until", "timeout", "previous"), none),
                "exec" => await ExecAsync(client, Positional(arguments, 1, int.MaxValue, "exec COMMAND..."), none),
                "put" => await PutAsync(client, Positional(arguments, 2, 2, "put LOCAL REMOTE"), none),
                "get" => await GetAsync(client, Positional(arguments, 1, 2, "get REMOTE [LOCAL]"), none),
                "rm" => await RemoveAsync(client, Positional(arguments, 1, 1, "rm REMOTE"), none),
                "key" => await InputAsync(client, KeyEvents(Allowed(options, "down", "up"), Positional(arguments, 1, int.MaxValue, "key [--down|--up] CHORD...")), none),
                "type" => await InputAsync(client, [TypeEvent(Positional(arguments, 1, int.MaxValue, "type TEXT..."))], none),
                "move" => await InputAsync(client, [$"{(Allowed(options, "by").ContainsKey("by") ? "move-by" : "move")} {string.Join(' ', Positional(arguments, 2, 2, "move [--by] X Y"))}"], none),
                "click" => await InputAsync(client, [$"click {string.Join(' ', Positional(arguments, 0, 3, "click [X Y] [BUTTON]"))}".TrimEnd()], none),
                "wheel" => await InputAsync(client, [$"wheel {string.Join(' ', Positional(arguments, 1, 2, "wheel DY [DX]"))}"], none),
                "input" => await InputAsync(client, await ScriptAsync(Positional(arguments, 0, 1, "input [SCRIPT|-]")), none),
                "screen" => await ScreenAsync(client, Allowed(options, "scale"), Positional(arguments, 0, 1, "screen [--scale=N] [LOCAL]"), none),
                "run" => await RunAppAsync(client, Allowed(options, "start").ContainsKey("start"), Positional(arguments, 1, int.MaxValue, "run [--start] APP [ARG...]"), none),
                "wait" => await WaitAsync(client, Allowed(options, "new-boot", "timeout"), none),
                "reload" => await ReloadAsync(client, Allowed(options, "trial", "no-trial", "no-confirm", "all", "timeout", "image", "no-build"), arguments, separated, suites: false, none),
                "test" => await ReloadAsync(client, Allowed(options, "trial", "no-confirm", "all", "timeout", "image", "no-build"), arguments, separated, suites: true, none),
                "ensure" => await EnsureAsync(client, Allowed(options, "trial", "force", "all", "timeout", "state", "image", "no-build"),
                    Positional(arguments, 0, 1, "ensure [--trial=S] [--force] [--all] [--timeout=S] [--state=FILE] [--image=NAME|IMAGE-DIR]"), none),
                _ => throw new RemoteFailure(ExitCodes.Usage, $"no command {command}"),
            };
        }

        /// <summary>The <c>--NAME[=VALUE]</c> options from <paramref name="next"/> on, up to the first other word or <c>--</c>.</summary>
        private static Dictionary<string, string> Options(string[] argv, ref int next)
        {
            var options = new Dictionary<string, string>();
            for (; next < argv.Length && argv[next].StartsWith("--", StringComparison.Ordinal); next++)
            {
                if (argv[next] == "--")
                {
                    next++;
                    break;
                }
                int equals = argv[next].IndexOf('=', StringComparison.Ordinal);
                string name = equals < 0 ? argv[next][2..] : argv[next][2..equals];
                string value = equals < 0 ? "" : argv[next][(equals + 1)..];
                if (equals < 0 && ValueOptions.Contains(name))
                {
                    if (++next == argv.Length)
                        throw new RemoteFailure(ExitCodes.Usage, $"--{name} needs a value");
                    value = argv[next];
                }
                options[name] = value;
            }
            return options;
        }

        private static Dictionary<string, string> Allowed(Dictionary<string, string> options, params string[] names)
        {
            string unknown = options.Keys.FirstOrDefault(name => name != "device" && !names.Contains(name));
            return unknown == null ? options : throw new RemoteFailure(ExitCodes.Usage, $"unknown option --{unknown}");
        }

        private static string[] Positional(string[] arguments, int least, int most, string form)
            => arguments.Length >= least && arguments.Length <= most ? arguments : throw new RemoteFailure(ExitCodes.Usage, $"usage: {form}");

        private static long? Number(Dictionary<string, string> options, string name)
            => !options.TryGetValue(name, out string text) ? null
                : long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long value) ? value
                : throw new RemoteFailure(ExitCodes.Usage, $"--{name}={text}: not a number");

        private static async Task<int> StatusAsync(AdminClient client, Dictionary<string, string> options, CancellationToken cancellationToken)
        {
            using JsonDocument status = await client.StatusAsync(cancellationToken);
            if (options.ContainsKey("json"))
            {
                Console.WriteLine(status.RootElement.GetRawText());
                return ExitCodes.Ok;
            }
            JsonElement root = status.RootElement;
            JsonElement memory = root.GetProperty("memory");
            JsonElement gc = root.GetProperty("gc");
            JsonElement network = root.GetProperty("network");
            Console.WriteLine($"boot {root.GetProperty("bootId").GetString()}, up {root.GetProperty("uptimeMs").GetInt64() / 1000.0:F1} s, " +
                $"{root.GetProperty("cpu").GetProperty("count").GetInt32()} CPUs");
            Console.WriteLine($"memory {memory.GetProperty("usedBytes").GetInt64() >> 20} MiB used of {memory.GetProperty("totalBytes").GetInt64() >> 20} MiB; " +
                $"heap {gc.GetProperty("heapBytes").GetInt64() >> 20} MiB after {gc.GetProperty("collections").GetInt32()} collections");
            Console.WriteLine($"network {(network.GetProperty("address").GetString() ?? "down")}");
            Console.WriteLine($"image {Ensure.Running.FromStatus(root) ?? await Ensure.Running.ReadAsync(client, cancellationToken)}");
            if (root.TryGetProperty("gpu", out JsonElement gpu))
            {
                foreach (JsonElement line in gpu.EnumerateArray())
                    Console.WriteLine($"gpu {line.GetString()}");
            }
            if (root.TryGetProperty("display", out JsonElement display))
            {
                foreach (JsonElement line in display.EnumerateArray())
                    Console.WriteLine($"display {line.GetString()}");
            }
            foreach (JsonElement app in root.GetProperty("apps").EnumerateArray())
            {
                Console.WriteLine($"app {app.GetProperty("id").GetInt32()} {app.GetProperty("name").GetString()} {app.GetProperty("state").GetString()}, " +
                    $"up {app.GetProperty("upMs").GetInt64() / 1000.0:F1} s{(app.GetProperty("isolated").GetBoolean() ? ", isolated" : "")}");
            }
            return ExitCodes.Ok;
        }

        private static async Task<int> LogAsync(AdminClient client, Dictionary<string, string> options, CancellationToken cancellationToken)
        {
            long? from = Number(options, "from");
            bool errorsOnly = options.ContainsKey("errors");
            if (options.ContainsKey("previous"))
            {
                if (options.Keys.Any(name => name is not ("previous" or "device")))
                    throw new RemoteFailure(ExitCodes.Usage, "log --previous takes no other option");
                string previous = await client.ReadTextOrNullAsync(PreviousBootLog, cancellationToken);
                if (previous == null)
                {
                    Console.Error.WriteLine($"log: no {PreviousBootLog}: this boot was not reloaded, and found no record of the one before");
                    return ExitCodes.Failed;
                }
                Console.Write(previous);
                return ExitCodes.Ok;
            }
            if (!options.ContainsKey("follow"))
            {
                if (options.ContainsKey("until") || options.ContainsKey("timeout"))
                    throw new RemoteFailure(ExitCodes.Usage, "--until and --timeout are for log --follow");
                (string text, long start, long end) = await client.ReadLogAsync(from, errorsOnly, cancellationToken);
                foreach (string line in text.Replace("\r", "").Split('\n').SkipLast(1))
                    Console.WriteLine(line);
                if (from is { } asked && start > asked)
                    Console.Error.WriteLine($"log: {start - asked} characters were no longer kept");
                Console.Error.WriteLine($"log: next --from={end}");
                return ExitCodes.Ok;
            }
            string until = options.GetValueOrDefault("until");
            long? seconds = Number(options, "timeout");
            using var timeout = seconds is { } limit ? new CancellationTokenSource(TimeSpan.FromSeconds(limit)) : new CancellationTokenSource();
            using var stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            var live = new LiveLog(client, Console.Out, Console.Error) { ErrorsOnly = errorsOnly, Until = until };
            if (await live.FollowAsync(from, stopping.Token))
                return ExitCodes.Ok;
            if (until == null)
                return ExitCodes.Ok;
            Console.Error.WriteLine($"log: no line with \"{until}\" within {seconds} s");
            return ExitCodes.Failed;
        }

        private static async Task<int> ExecAsync(AdminClient client, string[] commands, CancellationToken cancellationToken)
        {
            string output = await client.ShellAsync(commands, Write, cancellationToken);
            string failure = ShellVerdict.Failure(Lines(output));
            if (failure == null)
                return ExitCodes.Ok;
            Console.Error.WriteLine($"osnet-remote: the shell reported a failure: {failure.Trim()}");
            return ExitCodes.Failed;
        }

        /// <summary>The virtual HID's event lines (GPU-Device-Plan.md R12), injected in order by <c>POST /input</c>; exit 1 when a line was refused.</summary>
        private static async Task<int> InputAsync(AdminClient client, IReadOnlyList<string> events, CancellationToken cancellationToken)
        {
            if (events.Count == 0)
                throw new RemoteFailure(ExitCodes.Usage, "no event lines");
            string output = await client.InputAsync(events, Write, cancellationToken);
            string failure = ShellVerdict.Failure(Lines(output));
            if (failure == null)
                return ExitCodes.Ok;
            Console.Error.WriteLine($"osnet-remote: the input was refused: {failure.Trim()}");
            return ExitCodes.Failed;
        }

        /// <summary>Each chord pressed and released in turn; <c>--down</c> or <c>--up</c> only presses or releases them.</summary>
        private static string[] KeyEvents(Dictionary<string, string> options, string[] chords)
        {
            if (options.ContainsKey("down") && options.ContainsKey("up"))
                throw new RemoteFailure(ExitCodes.Usage, "--down or --up, not both");
            string hold = options.ContainsKey("down") ? " down" : options.ContainsKey("up") ? " up" : "";
            return chords.Select(chord => $"key {chord}{hold}").ToArray();
        }

        /// <summary>
        /// The words as one text to type: a newline in them becomes the machine's <c>\n</c> and a space at either end
        /// <c>\s</c>, since the machine's shell trims its lines; other backslash escapes pass through.
        /// </summary>
        internal static string TypeEvent(string[] words)
        {
            string text = string.Join(' ', words).Replace("\r", "").Replace("\n", "\\n");
            string core = text.Trim(' ');
            int leading = core.Length == 0 ? text.Length : text.Length - text.TrimStart(' ').Length;
            int trailing = core.Length == 0 ? 0 : text.Length - text.TrimEnd(' ').Length;
            return "type " + string.Concat(Enumerable.Repeat("\\s", leading)) + core + string.Concat(Enumerable.Repeat("\\s", trailing));
        }

        /// <summary>A script's event lines, from a file or standard input (<c>-</c>, or none given); <c>#</c> starts a comment line.</summary>
        private static async Task<string[]> ScriptAsync(string[] arguments)
        {
            string text = arguments.Length == 0 || arguments[0] == "-" ? await Console.In.ReadToEndAsync()
                : File.Exists(arguments[0]) ? await File.ReadAllTextAsync(arguments[0])
                : throw new RemoteFailure(ExitCodes.Usage, $"{arguments[0]}: no such file");
            return Lines(text).Select(line => line.Trim()).Where(line => line.Length != 0 && line[0] != '#').ToArray();
        }

        private static async Task<int> PutAsync(AdminClient client, string[] arguments, CancellationToken cancellationToken)
        {
            (string local, string remote) = (arguments[0], arguments[1]);
            if (!remote.StartsWith("/disk/", StringComparison.Ordinal))
                throw new RemoteFailure(ExitCodes.Usage, $"{remote}: REMOTE is a path under /disk/");
            List<(string Local, string Remote)> files;
            if (Directory.Exists(local))
            {
                string root = remote.EndsWith('/') ? remote : remote + "/";
                files = Directory.GetFiles(local, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
                    .Select(file => (file, root + Path.GetRelativePath(local, file).Replace('\\', '/'))).ToList();
            }
            else if (File.Exists(local))
                files = [(local, remote.EndsWith('/') ? remote + Path.GetFileName(local) : remote)];
            else
                throw new RemoteFailure(ExitCodes.Usage, $"{local}: no such file or folder");
            await PutFilesAsync(client, files, cancellationToken);
            return ExitCodes.Ok;
        }

        /// <summary>Uploads each file, one line per file: its size, checksum and rate.</summary>
        private static async Task PutFilesAsync(AdminClient client, IEnumerable<(string Local, string Remote)> files, CancellationToken cancellationToken)
        {
            foreach ((string local, string remote) in files)
            {
                Upload upload = await client.PutAsync(local, remote, cancellationToken);
                Console.WriteLine($"put {upload.Path}: {upload.Bytes} bytes, SHA-256 {upload.Sha256[..16]}… verified, " +
                    $"{upload.Elapsed.TotalMilliseconds:F0} ms ({upload.MebibytesPerSecond:F1} MiB/s)" +
                    (upload.Writing is { } writing ? $", {writing.TotalMilliseconds:F0} ms of it writing /disk" : ""));
            }
        }

        private static async Task<int> GetAsync(AdminClient client, string[] arguments, CancellationToken cancellationToken)
        {
            if (arguments.Length == 1 || arguments[1] == "-")
            {
                await using Stream output = Console.OpenStandardOutput();
                await client.GetAsync(arguments[0], output, cancellationToken);
                return ExitCodes.Ok;
            }
            string partial = arguments[1] + ".part";
            await using (FileStream file = File.Create(partial))
                await client.GetAsync(arguments[0], file, cancellationToken);
            File.Move(partial, arguments[1], overwrite: true);
            return ExitCodes.Ok;
        }

        private static async Task<int> ScreenAsync(AdminClient client, Dictionary<string, string> options, string[] arguments, CancellationToken cancellationToken)
        {
            int scale = (int)(Number(options, "scale") ?? 1);
            string local = arguments.Length == 0 ? "screen.png" : arguments[0];
            var clock = Stopwatch.StartNew();
            (byte[] png, string screen, string timing) = await client.ScreenAsync(scale, cancellationToken);
            if (local == "-")
            {
                await using Stream output = Console.OpenStandardOutput();
                await output.WriteAsync(png, cancellationToken);
            }
            else
            {
                await File.WriteAllBytesAsync(local + ".part", png, cancellationToken);
                File.Move(local + ".part", local, overwrite: true);
            }
            (local == "-" ? Console.Error : Console.Out).WriteLine(
                $"screen: {(local == "-" ? "standard output" : local)}: {screen}; {png.Length / 1024} KiB; machine {timing}; {clock.Elapsed.TotalMilliseconds:F0} ms in all");
            return ExitCodes.Ok;
        }

        private static async Task<int> RemoveAsync(AdminClient client, string[] arguments, CancellationToken cancellationToken)
        {
            await client.DeleteAsync(arguments[0], cancellationToken);
            return ExitCodes.Ok;
        }

        /// <summary>The app swap: stop what runs of the app, upload it, wait for the old instance to unload, run it.</summary>
        private static async Task<int> RunAppAsync(AdminClient client, bool background, string[] arguments, CancellationToken cancellationToken)
        {
            (string name, List<string> files) = AppFiles.Find(arguments[0], out string error);
            if (name == null)
                throw new RemoteFailure(ExitCodes.Usage, error);
            if (await client.ExistsAsync($"/apps/{name}.dll", cancellationToken))
                throw new RemoteFailure(ExitCodes.Failed, $"{name} is an app of the machine's ramdisk, which the app manager finds before /disk/apps: rename the assembly");
            foreach (int id in await InstancesAsync(client, name, running: true, cancellationToken))
                await client.ShellAsync([$"stop {id}"], Write, cancellationToken);
            await PutFilesAsync(client, files.Select(file => (file, AppFiles.DiskAppDirectory + Path.GetFileName(file))), cancellationToken);
            var clock = Stopwatch.StartNew();
            while ((await InstancesAsync(client, name, running: false, cancellationToken)).Count != 0)
            {
                if (clock.Elapsed > UnloadWait)
                    throw new RemoteFailure(ExitCodes.Failed, $"an earlier {name} is still not unloaded after {UnloadWait.TotalSeconds:F0} s: something on the machine still references it");
                await Task.Delay(250, cancellationToken);
            }
            string commandLine = string.Join(' ', [background ? "start" : "run", name, .. arguments[1..]]);
            string output = await client.ShellAsync([commandLine], Write, cancellationToken);
            string[] lines = Lines(output);
            int? exitCode = lines.Select(line => ShellVerdict.ExitCode(line, name)).LastOrDefault(code => code != null);
            string failure = exitCode == null ? ShellVerdict.Failure(lines) : null;
            if (failure != null || background && !lines.Any(line => line.StartsWith($"  started {name} as ", StringComparison.Ordinal)))
            {
                Console.Error.WriteLine($"osnet-remote: {commandLine}: {failure?.Trim() ?? "not started"}");
                return ExitCodes.Failed;
            }
            if (exitCode is { } code && code != 0)
            {
                Console.Error.WriteLine($"osnet-remote: {name} exited with {code}");
                return ExitCodes.Failed;
            }
            return ExitCodes.Ok;
        }

        /// <summary>The ids of the app manager's instances of <paramref name="name"/>: running ones, or ones still unloading.</summary>
        private static async Task<List<int>> InstancesAsync(AdminClient client, string name, bool running, CancellationToken cancellationToken)
        {
            using JsonDocument status = await client.StatusAsync(cancellationToken);
            return status.RootElement.GetProperty("apps").EnumerateArray()
                .Where(app => app.GetProperty("name").GetString() == name && (app.GetProperty("state").GetString() == "Running") == running)
                .Select(app => app.GetProperty("id").GetInt32()).ToList();
        }

        private static async Task<int> WaitAsync(AdminClient client, Dictionary<string, string> options, CancellationToken cancellationToken)
        {
            string old = options.GetValueOrDefault("new-boot");
            var limit = TimeSpan.FromSeconds(Number(options, "timeout") ?? 120);
            string last = null;
            for (var clock = Stopwatch.StartNew(); clock.Elapsed < limit; await Task.Delay(500, cancellationToken))
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                attempt.CancelAfter(TimeSpan.FromSeconds(3));
                try
                {
                    last = await client.BootIdAsync(attempt.Token);
                    if (last != null && last != old)
                    {
                        Console.WriteLine(last);
                        return ExitCodes.Ok;
                    }
                }
                catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
                {
                }
            }
            Console.Error.WriteLine(last == null ? $"wait: no answer from {client.Address} within {limit.TotalSeconds:F0} s"
                : $"wait: still boot {last} after {limit.TotalSeconds:F0} s");
            return ExitCodes.Transport;
        }

        /// <param name="separated">The options ended with <c>--</c>: every argument is a word for the command line.</param>
        /// <param name="suites"><c>test</c>: the boot runs the kernel suites, and is judged and confirmed by their verdict (<see cref="SuitesRun"/>).</param>
        private static async Task<int> ReloadAsync(AdminClient client, Dictionary<string, string> options, string[] arguments, bool separated, bool suites,
            CancellationToken cancellationToken)
        {
            string form = suites ? "test [--trial=S] [--no-confirm] [--all] [--timeout=S] [--image=NAME|IMAGE-DIR] [-- WORD...]"
                : "reload [--trial=S|--no-trial] [--no-confirm] [--all] [--timeout=S] [--image=NAME|IMAGE-DIR] [-- WORD...]";
            string image = separated || arguments.Length == 0 ? null : arguments[0];
            string named = NamedReloadImage(options);
            if (named != null && image != null)
                throw new RemoteFailure(ExitCodes.Usage, "--image=NAME or IMAGE-DIR, not both");
            image ??= named;
            string[] words = separated ? arguments
                : arguments.Length <= 1 ? []
                : arguments[1] == "--" ? arguments[2..]
                : throw new RemoteFailure(ExitCodes.Usage, $"usage: {form}");
            if (options.ContainsKey("trial") && options.ContainsKey("no-trial"))
                throw new RemoteFailure(ExitCodes.Usage, "--trial and --no-trial together");
            image ??= ImageReload.DefaultImage()
                ?? throw new RemoteFailure(ExitCodes.Usage, "no IMAGE-DIR, and no build/reload/run beside this client: dotnet build -p:Image=run");
            int? trialSeconds = options.ContainsKey("no-trial") ? 0
                : Number(options, "trial") is { } trial ? checked((int)trial)
                : suites ? SuitesRun.DefaultTrialSeconds : null;
            var bootTimeout = TimeSpan.FromSeconds(Number(options, "timeout") ?? (suites ? SuitesBootTimeout(trialSeconds.Value) : 120));
            var reload = new ImageReload(client, Console.Out)
            {
                TrialSeconds = trialSeconds,
                Confirm = !options.ContainsKey("no-confirm"),
                EveryFile = options.ContainsKey("all"),
                BootTimeout = bootTimeout,
                Words = suites ? SuitesRun.Words(words) : words,
                Judge = suites ? (newClient, token) => SuitesRun.JudgeAsync(newClient, Console.Out, bootTimeout, token) : null,
            };
            return await reload.RunAsync(image, cancellationToken);
        }

        private static async Task<int> EnsureAsync(AdminClient client, Dictionary<string, string> options, string[] arguments, CancellationToken cancellationToken)
        {
            string named = NamedReloadImage(options);
            if (named != null && arguments.Length == 1)
                throw new RemoteFailure(ExitCodes.Usage, "--image=NAME or IMAGE-DIR, not both");
            string image = named ?? (arguments.Length == 1 ? arguments[0] : ImageReload.DefaultImage())
                ?? throw new RemoteFailure(ExitCodes.Usage, "no IMAGE-DIR, and no build/reload/run beside this client: dotnet build -p:Image=run");
            var ensure = new Ensure(client, Console.Out)
            {
                TrialSeconds = Number(options, "trial") is { } trial ? checked((int)trial) : Ensure.DefaultTrialSeconds,
                Force = options.ContainsKey("force"),
                EveryFile = options.ContainsKey("all"),
                BootTimeout = Number(options, "timeout") is { } timeout ? TimeSpan.FromSeconds(timeout) : null,
                StatePath = options.GetValueOrDefault("state"),
            };
            if (ensure.TrialSeconds <= 0)
                throw new RemoteFailure(ExitCodes.Usage, "ensure reloads on a trial: --trial=S with S above 0");
            return await ensure.RunAsync(image, cancellationToken);
        }

        /// <summary>
        /// The reload image of <c>--image=NAME</c> (common/images, Build-Plan.md M17), built first with
        /// <c>dotnet build -p:Image=NAME</c> unless <c>--no-build</c>; null without <c>--image</c>.
        /// </summary>
        private static string NamedReloadImage(Dictionary<string, string> options)
        {
            if (!options.TryGetValue("image", out string name))
                return null;
            string root = OsNet.Qemu.NamedImage.CheckoutOf(AppContext.BaseDirectory)
                ?? throw new RemoteFailure(ExitCodes.Usage, "--image: this client is not in a checkout's build");
            if (!options.ContainsKey("no-build") && OsNet.Qemu.NamedImage.Build(root, name, Console.Out) != 0)
                throw new RemoteFailure(ExitCodes.Failed, $"--image={name}: the build failed");
            try
            {
                return OsNet.Qemu.NamedImage.Read(root, name).Reload
                    ?? throw new RemoteFailure(ExitCodes.Usage, $"--image={name}: not a reload image (its definition does not say \"reload\": true)");
            }
            catch (FileNotFoundException e)
            {
                throw new RemoteFailure(ExitCodes.Usage, e.Message);
            }
        }

        /// <summary>
        /// How long a suites boot may take to answer: past its trial by a minute, so that a boot the trial reset shows as
        /// the machine's own image coming back (exit 1) rather than as no answer.
        /// </summary>
        private static long SuitesBootTimeout(int trialSeconds) => (trialSeconds > 0 ? trialSeconds : SuitesRun.DefaultTrialSeconds) + 60;

        private static void Write(string text)
        {
            Console.Write(text);
            Console.Out.Flush();
        }

        private static string[] Lines(string text) => text.Replace("\r", "").Split('\n');
    }
}
