#!/usr/bin/env -S dotnet run --file
// Boots a Fedora Cloud guest with QEMU's Venus device, the reference for the host side of Venus (GPU-Plan.md V0).
//
//   3-system/graphics/tools/venus-guest/venus-guest.cs [--gtk] [--keep] [--timeout=SECONDS]
//
// On first use the Fedora Cloud image is downloaded into .tmp/venus/ and checked against Fedora's checksum file. Each
// run boots a fresh overlay with a cloud-init (NoCloud) seed: it installs the Vulkan driver and tools, prints
// `vulkaninfo --summary`, builds and runs hostvisible.c beside this file (maps host-visible memory, which maps a
// host-memory blob), and powers off. Its output goes to the serial console here and to .tmp/venus/serial.log.
//
//   --gtk      show the guest's screen in a GTK window with GL (default: egl-headless, no window)
//   --keep     keep the previous run's overlay: packages are installed already, the checks run again
//   --timeout  give up after this long (default 900 s); the exit status is then 124

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

const int FedoraRelease = 45;
const string FedoraBuild = "1.4";

string display = "egl-headless";
bool keep = false;
int timeoutSeconds = 900;
foreach (string arg in args)
{
    if (arg == "--gtk")
        display = "gtk,gl=on";
    else if (arg == "--keep")
        keep = true;
    else if (arg.StartsWith("--timeout=", StringComparison.Ordinal))
        timeoutSeconds = int.Parse(arg["--timeout=".Length..], CultureInfo.InvariantCulture);
    else
    {
        Console.Error.WriteLine($"venus-guest: unknown option: {arg}");
        return 2;
    }
}

string root = FindRoot();
string work = Path.Combine(root, ".tmp", "venus");
Directory.CreateDirectory(Path.Combine(work, "dl"));
string seed = Directory.CreateDirectory(Path.Combine(work, "seed")).FullName;

string baseImage = Path.Combine(work, "dl", $"fedora{FedoraRelease}.qcow2");
if (!File.Exists(baseImage))
{
    string name = $"Fedora-Cloud-Base-Generic-{FedoraRelease}-{FedoraBuild}.x86_64.qcow2";
    string url = $"https://dl.fedoraproject.org/pub/fedora/linux/releases/{FedoraRelease}/Cloud/x86_64/images";
    using var http = new HttpClient { Timeout = TimeSpan.FromHours(1) };
    string checksums = await http.GetStringAsync($"{url}/Fedora-Cloud-{FedoraRelease}-{FedoraBuild}-x86_64-CHECKSUM");
    Match line = Regex.Match(checksums, $@"^SHA256 \({Regex.Escape(name)}\) = ([0-9a-f]{{64}})$", RegexOptions.Multiline);
    if (!line.Success)
    {
        Console.Error.WriteLine($"venus-guest: no checksum for {name}");
        return 1;
    }
    string part = baseImage + ".part";
    Console.WriteLine($"venus-guest: downloading {name}");
    using (HttpResponseMessage response = await http.GetAsync($"{url}/{name}", HttpCompletionOption.ResponseHeadersRead))
    {
        response.EnsureSuccessStatusCode();
        await using FileStream file = File.Create(part);
        await response.Content.CopyToAsync(file);
    }
    string actual;
    await using (FileStream file = File.OpenRead(part))
        actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(file));
    if (actual != line.Groups[1].Value)
    {
        Console.Error.WriteLine("venus-guest: checksum mismatch");
        return 1;
    }
    File.Move(part, baseImage);
}

string overlay = Path.Combine(work, "overlay.qcow2");
if (!keep || !File.Exists(overlay))
{
    File.Delete(overlay);
    Run("qemu-img", "create", "-q", "-f", "qcow2", "-F", "qcow2", "-b", baseImage, overlay, "20G");
}

// A new instance-id makes cloud-init run the checks again on a kept overlay.
File.WriteAllText(Path.Combine(seed, "meta-data"), $"""
    instance-id: venus-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}
    local-hostname: venus

    """);
string hostVisible = Convert.ToBase64String(File.ReadAllBytes(Path.Combine(root, "3-system/graphics/tools/venus-guest/hostvisible.c")));
File.WriteAllText(Path.Combine(seed, "user-data"), $$"""
    #cloud-config
    packages: [mesa-vulkan-drivers, vulkan-tools, vulkan-loader-devel, gcc]
    write_files:
      - path: /root/hostvisible.c
        encoding: b64
        content: {{hostVisible}}
    runcmd:
      - [sh, -c, 'exec > /dev/ttyS0 2>&1; echo VENUS-BEGIN; uname -r; dmesg | grep -i virtio.gpu; vulkaninfo --summary; gcc -O2 -o /root/hostvisible /root/hostvisible.c -lvulkan && /root/hostvisible; echo "VENUS-END status $?"; poweroff']

    """);
string seedIso = Path.Combine(work, "seed.iso");
Run("xorriso", "-as", "mkisofs", "-quiet", "-V", "cidata", "-J", "-r", "-o", seedIso, seed);

// Venus needs: a GL display (egl-headless or gtk,gl=on), blob resources and a host-memory window for host-visible
// Vulkan memory, and guest RAM the render server can share (memfd).
var qemu = new ProcessStartInfo("qemu-system-x86_64")
{
    ArgumentList =
    {
        "-machine", "q35,memory-backend=ram", "-accel", "kvm", "-cpu", "host", "-smp", "4", "-m", "4G",
        "-object", "memory-backend-memfd,id=ram,size=4G",
        "-nodefaults", "-vga", "none", "-display", display,
        "-device", "virtio-gpu-gl-pci,blob=true,venus=true,hostmem=1G",
        "-drive", $"file={overlay},if=virtio,format=qcow2",
        "-drive", $"file={seedIso},media=cdrom,format=raw",
        "-netdev", "user,id=net0", "-device", "virtio-net-pci,netdev=net0",
        "-chardev", $"stdio,id=serial0,logfile={Path.Combine(work, "serial.log")},signal=on", "-serial", "chardev:serial0",
    },
};
// Ctrl+C reaches QEMU, which owns the terminal: this program waits for it to end.
using PosixSignalRegistration interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, context => context.Cancel = true);
using Process guest = Process.Start(qemu);
if (!guest.WaitForExit(TimeSpan.FromSeconds(timeoutSeconds)))
{
    Console.Error.WriteLine($"venus-guest: no power-off after {timeoutSeconds} s");
    guest.Kill();
    guest.WaitForExit();
    return 124;
}
return guest.ExitCode;

static void Run(string program, params List<string> arguments)
{
    var start = new ProcessStartInfo(program);
    arguments.ForEach(start.ArgumentList.Add);
    using Process process = Process.Start(start);
    process.WaitForExit();
    if (process.ExitCode != 0)
        throw new InvalidOperationException($"{program} exited {process.ExitCode}");
}

static string FindRoot()
{
    for (var folder = new DirectoryInfo(Environment.CurrentDirectory); folder != null; folder = folder.Parent)
    {
        if (File.Exists(Path.Combine(folder.FullName, "global.json")))
            return folder.FullName;
    }
    throw new InvalidOperationException($"run this inside the repository: no global.json above {Environment.CurrentDirectory}");
}
