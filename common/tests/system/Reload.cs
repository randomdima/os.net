using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using OsNet.GpuHarness;
using OsNet.Qemu;

namespace OsNet.SystemTest
{
    /// <summary>
    /// The reload tier (Remote-Diagnostics-Plan.md A4, §7), on the image whose data disk holds reload images
    /// (common/build/reload.targets) as a RAM disk: reloads in a row, each marked on its command line and passing the kernel
    /// suites with every CPU online and the same RAM in its memory map, with HTTP traffic through the port forward in flight;
    /// the RAM disk's contents, the address and the previous boot's log carried over; corrupt images refused; an
    /// unconfirmed trial and a panic on trial resetting into the ISO; and reload against cold boot timed. One reload, two
    /// refusals and the unconfirmed trial are driven by osnet-remote alone, as an agent drives the device (A3 and A4). Then
    /// A6: a CPU hung with interrupts off and a host that stops feeding the watchdog reset into the ISO, timed, and after
    /// each reset, one from outside included, the ISO's boot serves the failed boot's log it found in memory.
    /// </summary>
    internal static partial class Reload
    {
        /// <summary>The suites a reloaded boot runs: all but those needing q35's virtio-blk, which this machine lacks (its disk is a RAM disk).</summary>
        private const string Suites = "test app.OsNet.Tests.Answer=42 test.end=host tests=!pci.enumerates_q35,!caps.refuse,!host.pci_drivers,!host.virtio_blk";
        private const string Image = "/disk/reload/os.net";
        private const int Reloads = 3;
        /// <summary>The longest a reload or a reset may take to reach the shell, the suites included.</summary>
        private const double StepSeconds = 600;

        private static readonly byte[] Prompt = Machine.Prompt;

        /// <summary>How long one osnet-remote command may take: a reload's upload, the new boot and the confirm.</summary>
        private static readonly TimeSpan ClientTimeout = TimeSpan.FromSeconds(StepSeconds);

        [GeneratedRegex(@"memory map: (\d+) KiB of RAM")]
        private static partial Regex RamLine();

        [GeneratedRegex(@"address (\d+\.\d+\.\d+\.\d+)")]
        private static partial Regex AddressLine();

        /// <summary>osnet-remote reload's upload line: how many of the image's files it sent.</summary>
        [GeneratedRegex(@"^upload: .*, (?<sent>\d+) of \d+ files sent", RegexOptions.Multiline)]
        private static partial Regex UploadLine();

        /// <summary>4-apps/web/Httpd's page for "/", which carries a request number and the time: every byte else is fixed.</summary>
        [GeneratedRegex(@"\AHello from os\.net httpd: / \(request \d+, 4 CPUs, \d{4}-\d\d-\d\d \d\d:\d\d:\d\dZ\)\n\z")]
        private static partial Regex Page();

        /// <param name="remote">osnet-remote against the admin service's forward.</param>
        /// <param name="images">The build's reload images (build/reload): run, and the corrupt-sum and corrupt-elf the tier's disk also holds.</param>
        /// <param name="only">"a6": only <see cref="Survival"/>; "a7": only <see cref="Recovery"/>; "a8": only
        /// <see cref="Golden"/>; "a10": only <see cref="NmiBackstop"/>; null: everything.</param>
        public static void Run(Machine machine, double coldBootSeconds, RemoteClient remote, string images, List<string> failures, string only = null)
        {
            if (only == "a7")
            {
                Recovery(machine, failures);
                return;
            }
            if (only == "a8")
            {
                Golden(machine, remote, images, failures);
                return;
            }
            if (only == "a10")
            {
                NmiBackstop(machine, failures);
                return;
            }
            bool survivalOnly = only == "a6";
            if (remote == null)
            {
                failures.Add("--reload needs --remote=CLIENT (osnet-remote.dll)");
                return;
            }
            int bootStart = 0;
            string ram = Ram(machine, bootStart);
            string address = Address(machine, failures);
            if (ram == null || address == null)
            {
                failures.Add("no memory map total or address in the first boot");
                return;
            }
            Console.WriteLine($"reload-test: first boot: {ram} KiB of RAM, address {address}");
            if (survivalOnly)
            {
                // The ISO's own boot starts the admin service, as the device's stick does (A8).
                if (machine.ReadUntil("admin: listening"u8.ToArray(), start: 0) == null)
                {
                    failures.Add("the admin service did not start");
                    return;
                }
                Survival(machine, remote, imageSent: false, failures);
                return;
            }

            // The ISO's boot starts the admin service (A8); its start is settled first, as on the device's stick.
            if (!Expect(machine, 0, "admin: listening", failures))
                return;
            // Something only this boot writes to the RAM disk: an app's code cache, written once the app has unloaded.
            int hello = machine.Transcript.Length;
            Check(machine, "run hello", ["hello exited with 0"], failures);
            if (!Expect(machine, hello, "os.net: unloaded hello", failures))
                return;
            for (int attempt = 0; attempt < 20 && machine.Shell("ls /disk/cache/apps").Output?.Contains("hello.jitcache", StringComparison.Ordinal) != true; attempt++)
                Thread.Sleep(500);
            Check(machine, "ls /disk/cache/apps", ["hello.jitcache"], failures);
            if (failures.Count > 0)
                return;

            Check(machine, $"reload /disk/reload/corrupt-sum", ["reload: refused: checksum mismatch: boot():/boot/osnet-kernel.elf"], failures);
            Check(machine, $"reload /disk/reload/corrupt-elf", ["reload: refused: the nucleus: not an ELF file"], failures);
            Check(machine, "echo still the first boot", ["still the first boot"], failures);
            if (failures.Count > 0)
                return;

            for (int n = 1; n <= Reloads && failures.Count == 0; n++)
            {
                // HTTP requests into the guest while it reloads: frames in flight in virtio-net's queues when it stops.
                Check(machine, "start httpd", ["httpd"], failures);
                string body = TryGet(machine.HostPort);
                if (body == null || !Page().IsMatch(body))
                    failures.Add($"before reload {n}: httpd's page is {Text.Quote(body ?? "missing")}");
                using var traffic = new Traffic(machine.HostPort);
                // A suites boot does not read the persistent shared cache (A5), so every reload runs the whole suites.
                bootStart = ReloadInto(machine, $"reload {Image} --trial=900 {Suites} marker={n}", $"marker={n}", failures);
                if (bootStart < 0)
                    return;
                Console.WriteLine($"reload-test: reload {n}: {traffic.Answered} HTTP answers in flight, {traffic.Wrong} wrong");
                if (traffic.Wrong > 0)
                    failures.Add($"reload {n}: {traffic.Wrong} HTTP answers were not httpd's page");
                string suites = machine.Transcript.Ascii(bootStart, machine.Transcript.Length);
                if (!suites.Contains("os.net: kernel suites PASSED", StringComparison.Ordinal))
                    failures.Add($"reload {n}: the kernel suites did not pass");
                if (!suites.Contains("cpus: 4 of 4 online", StringComparison.Ordinal))
                    failures.Add($"reload {n}: not every CPU online");
                string newRam = Ram(machine, bootStart);
                if (newRam != ram)
                    failures.Add($"reload {n}: {newRam ?? "no"} KiB of RAM in the memory map, {ram} in the first boot's");
                if (!suites.Contains("the previous address " + address + " acknowledged", StringComparison.Ordinal))
                    failures.Add($"reload {n}: no INIT-REBOOT for {address}");
                Check(machine, "net", [$"address {address} "], failures);
                Check(machine, "ls /disk/cache/apps", ["hello.jitcache"], failures);
                // Its last 64 KiB: a suites boot's start has scrolled out, its last words are the reload that ended it.
                PreviousLog(machine, n.ToString(CultureInfo.InvariantCulture), ["os.net: the previous boot's log", "reload: command line: image.build=", $" Apps.Start=admin Apps.Supervise=admin@8081/health reload.boot={n} ", $"marker={n}", "os.net: reloading"], failures);
                Check(machine, "confirm", ["reload: boot confirmed"], failures);
                Check(machine, "start httpd", ["httpd"], failures);
                string after = TryGet(machine.HostPort);
                if (after == null || !Page().IsMatch(after))
                    failures.Add($"after reload {n}: httpd's page is {Text.Quote(after ?? "missing")}");
                Check(machine, "stop httpd", [], failures);
            }
            if (failures.Count > 0)
                return;

            ClientReload(machine, remote, images, failures);
            if (failures.Count > 0)
                return;

            // Time to the shell: a reload without the suites against the cold boot.
            double sent = Clock.Seconds;
            int timed = ReloadInto(machine, $"reload {Image} --no-trial marker=timed", "marker=timed", failures);
            if (timed < 0)
                return;
            double reloadSeconds = Clock.Seconds - sent;
            string jumpToPrompt = JumpToPrompt(machine, timed);
            Console.WriteLine(FormattableString.Invariant($"reload-test: reload to the shell {reloadSeconds:F1} s ({jumpToPrompt}); cold boot to the shell {coldBootSeconds:F1} s"));
            Survival(machine, remote, imageSent: true, failures);
            if (failures.Count == 0)
                Recovery(machine, failures);
            if (failures.Count == 0)
                Golden(machine, remote, images, failures);
            if (failures.Count == 0)
                NmiBackstop(machine, failures);
        }

        /// <summary>
        /// A10, the NMI check: armed on every CPU of a guarded boot, and what resets a machine whose every CPU stopped with
        /// interrupts off when no hardware watchdog runs (<c>fch.watchdog=off</c> keeps the i6300esb, the FCH's stand-in,
        /// unarmed and stops the one the reload handed over, as the device's FCH watchdog resets nothing). The NMI check's
        /// line is the record's cause, and the ISO's boot finds that the i6300esb did not reset it. Alone with the system
        /// test's <c>--reload=a10</c>.
        /// </summary>
        public static void NmiBackstop(Machine machine, List<string> failures)
        {
            int from = machine.Transcript.Length;
            if (!HangResets(machine, "all", "watchdog: NMI check: no CPU has run the watchdog's check for", failures, "fch.watchdog=off"))
                return;
            if (!Expect(machine, from, "watchdog: NMI check armed on 4 of 4 CPUs", failures)
                || !Expect(machine, from, "i6300esb: hardware watchdog stopped: fch.watchdog=off", failures))
                return;
            int isoBoot = LastIndex(machine, "os.net: kernel entered");
            if (machine.Transcript.Ascii(isoBoot, machine.Transcript.Length).Contains("it reset the machine last", StringComparison.Ordinal))
                failures.Add("hang=all with fch.watchdog=off: the i6300esb reset the machine, not the NMI check");
            PreviousLog(machine, "hang-all-nmi", ["): failed: watchdog", "checksum ok: watchdog: NMI check: no CPU has run the watchdog's check for",
                "ms ago found interrupts off, at rip", "os.net: NMI hang dump", "i6300esb: hardware watchdog stopped: fch.watchdog=off"], failures);
        }

        /// <summary>
        /// A8, from the ISO's own boot, the stand-in for the device's golden stick: <c>osnet-remote ensure</c> puts the run
        /// image back, first making <c>/disk</c> this build's (here: a file changed behind the manifest's back, with the
        /// manifest gone, as on a stick older than A8), then confirms it; a second <c>ensure</c> of the same build does
        /// nothing; an image whose boot never answers (no admin service) is reset out of by its trial, counted with the
        /// failed boot's record as the cause, and refused after <c>Ensure.MaxFailures</c> attempts; the run image is then
        /// put back again. Alone with the system test's <c>--reload=a8</c>.
        /// </summary>
        public static void Golden(Machine machine, RemoteClient remote, string images, List<string> failures)
        {
            string state = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(images)), "reload-ensure-test.json");
            File.Delete(state);
            string run = Path.Combine(images, "run");
            string build = ImageBuildOf(run);
            if (build == null)
            {
                failures.Add($"{run}/limine.conf has no image.build=");
                return;
            }
            string broken = BrokenImage(images);
            string brokenBuild = ImageBuildOf(broken);

            RemoteClient.Result ready = remote.Run(ClientTimeout, "wait", "--timeout=120");
            if (ready.ExitCode != 0)
            {
                failures.Add(ready.Describe("osnet-remote wait (the ISO's admin service)"));
                return;
            }
            string changed = Path.Combine(Path.GetDirectoryName(state), "reload-ensure-changed.txt");
            File.WriteAllText(changed, "not the build's nested.txt\n");
            RemoteClient.Result put = remote.Run(ClientTimeout, "put", changed, "/disk/docs/nested.txt");
            RemoteClient.Result rm = remote.Run(ClientTimeout, "rm", "/disk/SHA256SUMS");
            if (put.ExitCode != 0 || rm.ExitCode != 0)
            {
                failures.Add(put.ExitCode != 0 ? put.Describe("osnet-remote put") : rm.Describe("osnet-remote rm /disk/SHA256SUMS"));
                return;
            }

            RemoteClient.Result first = remote.Run(ClientTimeout, "ensure", "--trial=60", $"--state={state}", run);
            Report(first);
            if (first.ExitCode != 0 || !first.Output.Contains("ensure: it runs its own image", StringComparison.Ordinal)
                || !Regex.IsMatch(first.Output, @"^disk: .*, 1 of \d+ files .*read back and hashed\): docs/nested\.txt$", RegexOptions.Multiline)
                || !first.Output.Contains($"health: /status answers: reloaded (reload 1), build {build}, on trial", StringComparison.Ordinal)
                || !first.Output.Contains($"ensure: build {build} runs, confirmed", StringComparison.Ordinal))
            {
                failures.Add(first.Describe("osnet-remote ensure from the ISO's boot (golden)"));
                return;
            }
            RemoteClient.Result status = remote.Run(ClientTimeout, "status");
            if (!status.Output.Contains($"image reloaded (reload 1), build {build}, confirmed", StringComparison.Ordinal))
                failures.Add(status.Describe("osnet-remote status after ensure"));

            RemoteClient.Result again = remote.Run(ClientTimeout, "ensure", $"--state={state}", run);
            Report(again);
            if (again.ExitCode != 0 || !again.Output.Contains($"ensure: build {build} runs; nothing to do", StringComparison.Ordinal)
                || again.Output.Contains("upload:", StringComparison.Ordinal))
            {
                failures.Add(again.Describe("a second osnet-remote ensure of the same build (nothing to do)"));
                return;
            }

            for (int attempt = 1; attempt <= 2; attempt++)
            {
                RemoteClient.Result failed = remote.Run(ClientTimeout, "ensure", "--trial=20", $"--state={state}", broken);
                Report(failed);
                if (failed.ExitCode != 1 || !failed.Output.Contains($"ensure: build {brokenBuild} failed ({attempt} in a row", StringComparison.Ordinal)
                    || !failed.Output.Contains("the machine was reset and booted its own image", StringComparison.Ordinal)
                    || !failed.Output.Contains("failed: trial expired", StringComparison.Ordinal))
                {
                    failures.Add(failed.Describe($"osnet-remote ensure of an image that never answers, attempt {attempt}"));
                    return;
                }
            }
            RemoteClient.Result refused = remote.Run(ClientTimeout, "ensure", "--trial=20", $"--state={state}", broken);
            Report(refused);
            if (refused.ExitCode != 1 || !refused.Errors.Contains($"build {brokenBuild} failed 2 times in a row on this device; refused until --force", StringComparison.Ordinal)
                || Regex.Matches(refused.Errors, "failed: trial expired").Count != 2 || refused.Output.Contains("upload:", StringComparison.Ordinal))
            {
                failures.Add(refused.Describe("osnet-remote ensure of the image after two failures (refused, nothing sent)"));
                return;
            }

            RemoteClient.Result back = remote.Run(ClientTimeout, "ensure", "--trial=60", $"--state={state}", run);
            Report(back);
            if (back.ExitCode != 0 || !back.Output.Contains($"ensure: build {build} runs, confirmed", StringComparison.Ordinal))
                failures.Add(back.Describe("osnet-remote ensure of the run image after the refused one"));
        }

        /// <summary>The image's <c>image.build=</c>, as the build stamps it on its entry's command line.</summary>
        private static string ImageBuildOf(string image)
        {
            Match match = Regex.Match(File.ReadAllText(Path.Combine(image, "limine.conf")), @"\bimage\.build=(\S+)");
            return match.Success ? match.Groups[1].Value : null;
        }

        /// <summary>
        /// The run image with <c>Apps.Start=hello</c> last (the host takes a name's last value), so its boot starts no admin
        /// service and never answers, under a build ID of its own. In a folder named run, so the client sends only its
        /// limine.conf and SHA256SUMS over a machine's copy of the run image.
        /// </summary>
        private static string BrokenImage(string images)
        {
            string source = Path.Combine(images, "run");
            string image = Path.Combine(images, "broken", "run");
            if (Directory.Exists(image))
                Directory.Delete(image, recursive: true);
            string build = ImageBuildOf(source);
            string brokenBuild = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes("broken " + build)))[..16];
            var sums = new StringBuilder();
            foreach (string line in File.ReadAllLines(Path.Combine(source, "SHA256SUMS")))
            {
                string path = line[66..];
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(image, path)));
                if (path != "limine.conf")
                {
                    File.Copy(Path.Combine(source, path), Path.Combine(image, path));
                    sums.Append(line).Append('\n');
                    continue;
                }
                string conf = string.Join('\n', File.ReadAllLines(Path.Combine(source, path)).Select(l => l.TrimStart().StartsWith("cmdline:", StringComparison.Ordinal)
                    ? l.Replace("image.build=" + build, "image.build=" + brokenBuild, StringComparison.Ordinal) + " Apps.Start=hello" : l)) + "\n";
                File.WriteAllText(Path.Combine(image, path), conf);
                sums.Append(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(conf)))).Append("  ").Append(path).Append('\n');
            }
            File.WriteAllText(Path.Combine(image, "SHA256SUMS"), sums.ToString());
            return image;
        }

        /// <summary>
        /// A7, each layer firing on a reloaded boot (guarded: on trial) of the ISO's machine, which has an i6300esb for the
        /// device's FCH watchdog: the admin service restarted after a stop and after failed health checks; a stalled receive
        /// path ended by the interface's reset; a boot that stays unreachable resetting itself; a reset whose ways do nothing
        /// ended by the hardware watchdog; and every CPU stopped, which only the hardware watchdog ends. Alone with the system
        /// test's <c>--reload=a7</c>.
        /// </summary>
        public static void Recovery(Machine machine, List<string> failures)
        {
            double deadline = machine.Deadline;
            machine.Deadline = Math.Min(deadline, Clock.Seconds + StepSeconds);
            try
            {
                // The admin service and the network, supervised: a health check that cannot pass, and frames dropped from 5 s on.
                int boot = ReloadIntoWithin(machine, $"reload {Image} --trial=600 marker=supervise Apps.Supervise=admin@8099/health Network.Test.StallReceive=5", "marker=supervise", failures);
                if (boot < 0 || !Expect(machine, boot, "admin: listening", failures))
                    return;
                Check(machine, "watchdog", ["watchdog: on, 10 s;", "passing checks", "nmi check: armed on 4 of 4 CPUs, NMIs per CPU", "i6300esb: running"], failures);
                Console.WriteLine($"reload-test: {Line(machine, "nmi check: armed on")}");
                double stopped = Clock.Seconds;
                machine.Send("stop admin");
                int stop = machine.Transcript.Length;
                if (!Expect(machine, stop, "App admin ended; started again as", failures) || !Expect(machine, LastIndex(machine, "started again as"), "admin: listening", failures))
                    return;
                Console.WriteLine(FormattableString.Invariant($"reload-test: admin stopped, listening again {Clock.Seconds - stopped:F1} s later"));
                if (!Expect(machine, boot, "no proof of reachability for", failures) || !Expect(machine, boot, "s after its reset", failures))
                    return;
                Console.WriteLine($"reload-test: {Line(machine, "no proof of reachability for")}; {Line(machine, "s after its reset")}");
                if (!Expect(machine, boot, "health checks of http://127.0.0.1:8099/health failed in a row; restarting it", failures)
                    || !Expect(machine, LastIndex(machine, "failed in a row"), "App admin ended; started again as", failures))
                    return;
                Console.WriteLine("reload-test: admin restarted after its failed health checks");

                // Unreachable for good: the machine resets itself into the ISO, the cause sealed in its record.
                int unreachable = machine.Transcript.Length;
                machine.Send($"reload {Image} --trial=600 marker=unreachable Network.Test.StallReceive=5,stays Recovery.UnreachableSeconds=45");
                if (!BackToTheIso(machine, "recovery: network: no proof of reachability for 45 s", unreachable, failures))
                    return;
                // Reloaded from the first reloaded boot: reload 2.
                PreviousLog(machine, "unreachable", ["(reload 2): failed: recovery", "checksum ok: recovery: network: no proof of reachability for 45 s", "resetting the interface"], failures);

                // An app that dies at every start (as the stick's admin.dll does under a newer image's metadata, §9 "A7 on the
                // device"): five ends, then the machine resets into the ISO.
                int crashLoop = machine.Transcript.Length;
                machine.Send($"reload {Image} --trial=600 marker=crashloop Apps.Start=admin,fault Apps.Supervise=fault");
                if (!BackToTheIso(machine, "recovery: apps: fault ended 5 times within 10 minutes", crashLoop, failures))
                    return;
                PreviousLog(machine, "crashloop", ["(reload 1): failed: recovery", "checksum ok: recovery: apps: fault ended 5 times"], failures);

                // A panic before the watchdog starts, on a boot whose command line asks for it and no trial: it resets
                // (Remote-Diagnostics-Plan.md §9, A9: the device's AP panicked at its start and halted).
                int early = machine.Transcript.Length;
                machine.Send($"reload {Image} --no-trial marker=early-panic watchdog=10 crash=early");
                if (!BackToTheIso(machine, "watchdog: panic on a boot that runs the watchdog: resetting in 5 s", early, failures))
                    return;
                PreviousLog(machine, "early-panic", ["(reload 1): failed: panic", "checksum ok: os.net: PANIC: crash=early", "i6300esb: hardware watchdog armed for the boot: 60 s"], failures);

                // A reset whose ways do nothing: the hardware watchdog, armed by the reset itself, resets the machine.
                boot = ReloadIntoWithin(machine, $"reload {Image} --trial=600 marker=backstop reboot.via=none reboot.backstop=10", "marker=backstop", failures);
                if (boot < 0)
                    return;
                int reboot = machine.Transcript.Length;
                machine.Send("reboot");
                if (!BackToTheIso(machine, "only a hardware watchdog resets the machine now", reboot, failures))
                    return;
                Console.WriteLine($"reload-test: backstop: {Line(machine, "hardware watchdog armed for the reset")}");
                if (!Expect(machine, LastIndex(machine, "only a hardware watchdog"), "it reset the machine last", failures))
                    return;
                PreviousLog(machine, "backstop", ["(reload 1): ended: reboot", "reboot.via=none", "i6300esb: hardware watchdog armed for the reset: 10 s"], failures);

                // Every CPU stopped with interrupts off: the software watchdog cannot act, the hardware one resets after 30 s
                // (the NMI check, which would reset first, is A10's).
                int all = machine.Transcript.Length;
                machine.Send($"reload {Image} --trial=600 marker=hang-all hang=all watchdog.nmi=off");
                double hung = 0;
                if (machine.ReadUntil("every CPU stops"u8.ToArray(), start: all) != null)
                    hung = Clock.Seconds;
                if (!BackToTheIso(machine, "every CPU stops", all, failures))
                    return;
                Console.WriteLine(FormattableString.Invariant($"reload-test: hang=all: the ISO's shell {Clock.Seconds - hung:F1} s after the hang began"));
                if (!Expect(machine, LastIndex(machine, "every CPU stops"), "it reset the machine last", failures))
                    return;
                PreviousLog(machine, "hang-all", ["reset while running, with no record of why", "every CPU stops"], failures);
            }
            finally
            {
                machine.Deadline = deadline;
            }
        }

        private static bool Expect(Machine machine, int from, string text, List<string> failures)
        {
            if (machine.ReadUntil(Encoding.ASCII.GetBytes(text), start: from) != null)
                return true;
            failures.Add($"no '{text}' ({Tail(machine, from)})");
            return false;
        }

        private static int LastIndex(Machine machine, string text) => machine.Transcript.LastIndexOf(Encoding.ASCII.GetBytes(text));

        /// <summary>The transcript's last line holding <paramref name="text"/>.</summary>
        private static string Line(Machine machine, string text)
        {
            int at = LastIndex(machine, text);
            if (at < 0)
                return "";
            string rest = machine.Transcript.Ascii(at, Math.Min(machine.Transcript.Length, at + 400));
            int start = machine.Transcript.Ascii(Math.Max(0, at - 200), at).LastIndexOf('\n');
            string before = start < 0 ? "" : machine.Transcript.Ascii(Math.Max(0, at - 200), at)[(start + 1)..];
            int end = rest.IndexOf('\n');
            return (before + (end < 0 ? rest : rest[..end])).Trim();
        }

        /// <summary>
        /// A6 (and A4's resets): an unconfirmed trial, a panic on trial, a CPU hung with interrupts off and a host that stops
        /// feeding the watchdog each reset into the ISO, whose boot then serves the failed boot's log it found in memory,
        /// sealed with its cause; and after a reset from outside, unsealed. Alone with the system test's <c>--reload=a6</c>,
        /// when the client has not sent the image before (<paramref name="imageSent"/> false).
        /// </summary>
        public static void Survival(Machine machine, RemoteClient remote, bool imageSent, List<string> failures)
        {
            // An unconfirmed trial resets: the machine boots the ISO again, which knows nothing of the reload. Driven by the
            // client with its default image, which it sent before: nothing to send again.
            int beforeTrial = machine.Transcript.Length;
            RemoteClient.Result unconfirmed = remote.Run(ClientTimeout, "reload", "--trial=20", "--no-confirm", "--", "marker=unconfirmed");
            Report(unconfirmed);
            if (unconfirmed.ExitCode != 0 || !unconfirmed.Output.Contains("confirm: not asked", StringComparison.Ordinal)
                || imageSent && (UploadLine().Match(unconfirmed.Output) is not { Success: true } upload || upload.Groups["sent"].Value != "0"))
            {
                failures.Add(unconfirmed.Describe("osnet-remote reload --trial=20 --no-confirm (the default image, nothing sent, not confirmed)"));
                return;
            }
            int trial = AwaitNewBoot(machine, beforeTrial, "osnet-remote reload --no-confirm", "marker=unconfirmed", giveUpAtPrompt: false, failures);
            if (trial < 0)
                return;
            if (!BackToTheIso(machine, "reload: trial expired", trial, failures))
                return;
            PreviousLog(machine, "trial", ["recovered from memory after a reset", "): failed: trial expired", "checksum ok", "marker=unconfirmed"], failures);

            // A panic on trial resets after a few seconds instead of halting.
            int panic = machine.Transcript.Length;
            machine.Send($"reload {Image} --trial=600 marker=panic crash");
            if (!BackToTheIso(machine, "reload: panic on trial", panic, failures))
                return;
            // reload.boot counts from the firmware's start: the ISO's boot after a reset reloads into 1 again.
            PreviousLog(machine, "panic", ["(reload 1): failed: panic", "checksum ok: os.net: PANIC: unhandled", "marker=panic"], failures);

            // Hangs on a reloaded boot: the watchdog, on for every trial, resets them.
            if (!HangResets(machine, "cpu", "has taken no timer interrupt for", failures))
                return;
            PreviousLog(machine, "hang-cpu", ["(reload 1): failed: watchdog", "checksum ok: watchdog: cpu", "os.net: NMI hang dump", "marker=hang-cpu"], failures);
            if (!HangResets(machine, "host", "watchdog: the host has not fed the watchdog", failures))
                return;
            PreviousLog(machine, "hang-host", ["(reload 1): failed: watchdog", "checksum ok: watchdog: the host", "marker=hang-host"], failures);

            // A reset from outside, which no code in the machine sees: the next boot still finds the log, unsealed.
            int reset = machine.Transcript.Length;
            machine.MonitorCommand("system_reset");
            if (machine.ReadUntil("os.net: kernel entered"u8.ToArray(), start: reset) == null || machine.ReadUntil(Prompt, start: reset) == null)
            {
                failures.Add("after system_reset: the ISO did not boot to the shell");
                return;
            }
            PreviousLog(machine, "reset", ["reset while running, with no record of why", "end of the previous log hang-host"], failures);
        }

        /// <summary>
        /// Reloads with <c>hang=WHAT</c> on trial, whose deadline is far off: the watchdog must log <paramref name="stall"/>
        /// and reset into the ISO. Prints the times from the hang to the reset and to the ISO's shell.
        /// </summary>
        private static bool HangResets(Machine machine, string what, string stall, List<string> failures, string words = "")
        {
            double deadline = machine.Deadline;
            machine.Deadline = Math.Min(deadline, Clock.Seconds + StepSeconds);
            try
            {
                int from = machine.Transcript.Length;
                machine.Send($"reload {Image} --trial=600 marker=hang-{what} hang={what} {words}".TrimEnd());
                if (machine.ReadUntil("watchdog test: "u8.ToArray(), start: from) == null)
                {
                    failures.Add($"hang={what}: the hang did not start ({Tail(machine, from)})");
                    return false;
                }
                double hung = Clock.Seconds;
                int start = machine.Transcript.LastIndexOf("watchdog test: "u8.ToArray());
                if (machine.ReadUntil(" resets the machine"u8.ToArray(), start: start) == null)
                {
                    failures.Add($"hang={what}: the watchdog did not reset ({Tail(machine, start)})");
                    return false;
                }
                double fired = Clock.Seconds;
                int resets = machine.Transcript.LastIndexOf(" resets the machine"u8.ToArray());
                if (machine.ReadUntil("os.net: kernel entered"u8.ToArray(), start: resets) == null)
                {
                    failures.Add($"hang={what}: no boot after the watchdog's reset");
                    return false;
                }
                double entered = Clock.Seconds;
                // The NMI check names itself first and the late CPUs after (a hang=cpu that a collection's stop of the other
                // CPUs made total, as on the device): the stall is looked for up to the next boot.
                int next = machine.Transcript.LastIndexOf("os.net: kernel entered"u8.ToArray());
                if (!machine.Transcript.Ascii(start, next).Contains(stall, StringComparison.Ordinal))
                    failures.Add($"hang={what}: the watchdog did not log '{stall}'");
                if (machine.ReadUntil(Prompt, start: resets) == null)
                {
                    failures.Add($"hang={what}: the ISO did not boot to the shell after the watchdog's reset");
                    return false;
                }
                double prompt = Clock.Seconds;
                string boot = machine.Transcript.Ascii(resets, machine.Transcript.Length);
                if (boot.Contains("reload.boot=", StringComparison.Ordinal))
                {
                    failures.Add($"hang={what}: a reloaded image came back, not the ISO");
                    return false;
                }
                string log = machine.Transcript.Ascii(start, machine.Transcript.Length);
                Match hang = Regex.Match(log, @"^watchdog test: .*, (\d+) ms after boot", RegexOptions.Multiline);
                Match reset = Regex.Match(log, @"resets the machine, (\d+) ms after boot");
                string inGuest = hang.Success && reset.Success
                    ? $"{long.Parse(reset.Groups[1].Value, CultureInfo.InvariantCulture) - long.Parse(hang.Groups[1].Value, CultureInfo.InvariantCulture)} ms by the guest's clock"
                    : "no guest times";
                Console.WriteLine(FormattableString.Invariant(
                    $"reload-test: hang={what}: reset {fired - hung:F1} s after the hang began ({inGuest}), the ISO's kernel entered {entered - fired:F1} s later, its shell {prompt - fired:F1} s after the reset"));
                return true;
            }
            finally
            {
                machine.Deadline = deadline;
            }
        }

        /// <summary>Sends a reload and waits for the new boot's prompt; the transcript offset where the new boot began, or -1.</summary>
        private static int ReloadInto(Machine machine, string command, string marker, List<string> failures)
        {
            double deadline = machine.Deadline;
            machine.Deadline = Math.Min(deadline, Clock.Seconds + StepSeconds);
            try
            {
                return ReloadIntoWithin(machine, command, marker, failures);
            }
            finally
            {
                machine.Deadline = deadline;
            }
        }

        private static int ReloadIntoWithin(Machine machine, string command, string marker, List<string> failures)
        {
            int before = machine.Transcript.Length;
            machine.Send(command);
            return AwaitNewBoot(machine, before, command, marker, giveUpAtPrompt: true, failures);
        }

        /// <summary>
        /// The boot a reload started after <paramref name="before"/>, up to its prompt: the transcript offset where it began,
        /// or -1. A prompt before the jump means a refusal when the reload was typed (<paramref name="giveUpAtPrompt"/>).
        /// </summary>
        private static int AwaitNewBoot(Machine machine, int before, string command, string marker, bool giveUpAtPrompt, List<string> failures)
        {
            if (machine.ReadUntil("os.net: reloading"u8.ToArray(), giveUpAt: giveUpAtPrompt ? Prompt : null, start: before) == null)
            {
                failures.Add($"'{command}': no reload ({Tail(machine, before)})");
                return -1;
            }
            int start = machine.Transcript.LastIndexOf("os.net: reloading"u8.ToArray());
            if (machine.ReadUntil(Encoding.ASCII.GetBytes(marker), start: start) == null)
            {
                failures.Add($"'{command}': the new boot's command line has no {marker}");
                return -1;
            }
            // The suites' own host prints prompts: the boot's shell is the one after "boot ok".
            if (machine.ReadUntil("os.net: boot ok"u8.ToArray(), start: start) == null
                || machine.ReadUntil(Prompt, start: machine.Transcript.LastIndexOf("os.net: boot ok"u8.ToArray())) == null)
            {
                failures.Add($"'{command}': no shell prompt after the reload");
                return -1;
            }
            return start;
        }

        /// <summary>
        /// osnet-remote's reload end to end: an image refused on this side by its own sums and one the machine refuses, the
        /// boot running on after both; then the run image sent to /disk/reload/run, reloaded into, told by its mark and
        /// confirmed, all by the client; and the previous boot's log read back with <c>log --previous</c>.
        /// </summary>
        private static void ClientReload(Machine machine, RemoteClient remote, string images, List<string> failures)
        {
            RemoteClient.Result ready = remote.Run(ClientTimeout, "wait", "--timeout=60");
            if (ready.ExitCode != 0)
            {
                failures.Add(ready.Describe("osnet-remote wait"));
                return;
            }
            string boot = ready.Output.Trim();

            RemoteClient.Result local = remote.Run(ClientTimeout, "reload", Path.Combine(images, "corrupt-sum"));
            Report(local);
            if (local.ExitCode != 1 || !local.Errors.Contains("the image is refused here: checksum mismatch: boot/osnet-kernel.elf", StringComparison.Ordinal))
                failures.Add(local.Describe("osnet-remote reload of corrupt-sum (refused here, exit 1)"));
            RemoteClient.Result refused = remote.Run(ClientTimeout, "reload", Path.Combine(images, "corrupt-elf"));
            Report(refused);
            if (refused.ExitCode != 1 || !refused.Errors.Contains("reload refused: the nucleus: not an ELF file", StringComparison.Ordinal))
                failures.Add(refused.Describe("osnet-remote reload of corrupt-elf (refused by the machine, exit 1)"));
            RemoteClient.Result still = remote.Run(ClientTimeout, "wait", "--timeout=10");
            if (still.Output.Trim() != boot)
                failures.Add($"after the refused images: boot {still.Output.Trim()}, not the same {boot}");
            if (failures.Count > 0)
                return;

            int before = machine.Transcript.Length;
            RemoteClient.Result reload = remote.Run(ClientTimeout, "reload", Path.Combine(images, "run"), "--", "marker=client");
            Report(reload);
            if (reload.ExitCode != 0 || !reload.Output.Contains("confirm: ", StringComparison.Ordinal) || !reload.Output.Contains("reload: boot confirmed", StringComparison.Ordinal))
            {
                failures.Add(reload.Describe("osnet-remote reload of run"));
                return;
            }
            int start = AwaitNewBoot(machine, before, "osnet-remote reload", "marker=client", giveUpAtPrompt: false, failures);
            if (start < 0)
                return;
            if (machine.ReadUntil("reload: boot confirmed"u8.ToArray(), start: start) == null)
                failures.Add("osnet-remote reload: no 'reload: boot confirmed' in the new boot's log");

            RemoteClient.Result previous = remote.Run(ClientTimeout, "log", "--previous");
            string[] expected = ["admin: shell: reload /disk/reload/run reload.mark=", "marker=client", "os.net: reloading"];
            string[] missing = expected.Where(e => !previous.Output.Contains(e, StringComparison.Ordinal)).ToArray();
            Console.WriteLine($"reload-test: osnet-remote log --previous: {previous.Output.Length} characters, {(previous.ExitCode == 0 && missing.Length == 0 ? "ok" : "FAILED")}");
            if (previous.ExitCode != 0 || missing.Length > 0)
                failures.Add($"osnet-remote log --previous: exit {previous.ExitCode}, missing {string.Join(", ", missing.Select(Text.Quote))}");
        }

        /// <summary>A client run's output and errors, each line marked, for the tier's log.</summary>
        private static void Report(RemoteClient.Result result)
        {
            foreach (string line in (result.Output + result.Errors).Split('\n', StringSplitOptions.RemoveEmptyEntries))
                Console.WriteLine($"reload-test: osnet-remote: {line}");
        }

        /// <summary>After a reset: the ISO's own boot, with no reload word on its command line, up to the shell.</summary>
        private static bool BackToTheIso(Machine machine, string cause, int from, List<string> failures)
        {
            double deadline = machine.Deadline;
            machine.Deadline = Math.Min(deadline, Clock.Seconds + StepSeconds);
            if (machine.ReadUntil(Encoding.ASCII.GetBytes(cause), start: from) == null)
            {
                machine.Deadline = deadline;
                failures.Add($"no '{cause}'");
                return false;
            }
            int reset = machine.Transcript.LastIndexOf(Encoding.ASCII.GetBytes(cause));
            if (machine.ReadUntil("os.net: kernel entered"u8.ToArray(), start: reset) == null || machine.ReadUntil(Prompt, start: reset) == null)
            {
                machine.Deadline = deadline;
                failures.Add($"after '{cause}': the ISO did not boot to the shell");
                return false;
            }
            machine.Deadline = deadline;
            string boot = machine.Transcript.Ascii(reset, machine.Transcript.Length);
            if (boot.Contains("reload.boot=", StringComparison.Ordinal))
            {
                failures.Add($"after '{cause}': a reloaded image came back, not the ISO");
                return false;
            }
            Console.WriteLine($"reload-test: after '{cause}', the ISO booted again");
            return true;
        }

        private static void Check(Machine machine, string command, string[] expected, List<string> failures)
        {
            (string output, _) = machine.Shell(command);
            if (output == null)
            {
                failures.Add($"'{command}': no prompt after it");
                return;
            }
            string[] missing = expected.Where(e => !output.Contains(e, StringComparison.Ordinal)).ToArray();
            Console.WriteLine($"reload-test: '{command}' {(missing.Length == 0 ? "ok" : "FAILED")}");
            if (missing.Length > 0)
                failures.Add($"'{command}': missing {string.Join(", ", missing.Select(Text.Quote))}");
        }

        /// <summary>
        /// The previous boot's log holds that boot's prompts, so its end is told by a line echoed after it, not by a prompt.
        /// </summary>
        private static void PreviousLog(Machine machine, string label, string[] expected, List<string> failures)
        {
            int from = machine.Transcript.Length;
            machine.Send("cat /system/previous-boot.log");
            // Labelled: the previous boot's own log holds the end line of the check before.
            byte[] end = Encoding.ASCII.GetBytes($"\nend of the previous log {label}");
            machine.Send($"echo end of the previous log {label}");
            if (machine.ReadUntil(end, start: from) == null || machine.ReadUntil(Prompt, start: machine.Transcript.LastIndexOf(end)) == null)
            {
                failures.Add("'cat /system/previous-boot.log': no end");
                return;
            }
            string output = machine.Transcript.Ascii(from, machine.Transcript.Length);
            string[] missing = expected.Where(e => !output.Contains(e, StringComparison.Ordinal)).ToArray();
            Console.WriteLine($"reload-test: 'cat /system/previous-boot.log' {(missing.Length == 0 ? "ok" : "FAILED")}");
            if (missing.Length > 0)
                failures.Add($"'cat /system/previous-boot.log': missing {string.Join(", ", missing.Select(Text.Quote))}");
        }

        private static string Ram(Machine machine, int from)
        {
            Match match = RamLine().Match(machine.Transcript.Ascii(from, machine.Transcript.Length));
            return match.Success ? match.Groups[1].Value : null;
        }

        private static string Address(Machine machine, List<string> failures)
        {
            (string output, _) = machine.Shell("net");
            Match match = output == null ? Match.Empty : AddressLine().Match(output);
            return match.Success ? match.Groups[1].Value : null;
        }

        /// <summary>The new nucleus's own measure: from kernel entry to its shell, as its log tells it.</summary>
        private static string JumpToPrompt(Machine machine, int from)
        {
            Match match = Regex.Match(machine.Transcript.Ascii(from, machine.Transcript.Length), @"boot ok, (\d+) ms after kernel entry");
            return match.Success ? $"kernel entry to boot ok {match.Groups[1].Value} ms" : "no boot ok line";
        }

        private static string TryGet(int port)
        {
            for (int attempt = 0; attempt < 30; attempt++)
            {
                try
                {
                    return Web.HttpGet(port, "/");
                }
                catch (IOException)
                {
                    Thread.Sleep(500);
                }
            }
            return null;
        }

        private static string Tail(Machine machine, int from)
        {
            string text = machine.Transcript.Ascii(from, machine.Transcript.Length).Trim();
            return text.Length > 300 ? "..." + text[^300..] : text;
        }

        /// <summary>GETs in a loop until disposed, 20 a second, each answer checked; failures to connect are expected once the guest stops.</summary>
        private sealed class Traffic : IDisposable
        {
            private readonly Thread _thread;
            private volatile bool _stop;

            public int Answered;
            public int Wrong;

            public Traffic(int port)
            {
                _thread = new Thread(() =>
                {
                    while (!_stop)
                    {
                        try
                        {
                            string body = Web.HttpGet(port, "/");
                            Interlocked.Increment(ref Answered);
                            if (!Page().IsMatch(body))
                                Interlocked.Increment(ref Wrong);
                            Thread.Sleep(50);
                        }
                        catch (Exception e) when (e is IOException or InvalidOperationException)
                        {
                            Thread.Sleep(20);
                        }
                    }
                }) { IsBackground = true };
                _thread.Start();
            }

            public void Dispose()
            {
                _stop = true;
                _thread.Join(TimeSpan.FromSeconds(130));
            }
        }
    }
}
