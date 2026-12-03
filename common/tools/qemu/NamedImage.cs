using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace OsNet.Qemu
{
    /// <summary>
    /// An image built by name (common/images/NAME.json, Build-Plan.md M17), as the build resolved it into
    /// build/images/NAME.json: its ISO, its reload image, its data disk and the machine it is meant for. Shared by osnet-qemu
    /// and osnet-remote (linked).
    /// </summary>
    internal sealed class NamedImage
    {
        /// <summary>The image's name: the definition's file name.</summary>
        public string Name { get; private init; }

        public string Iso { get; private init; }

        /// <summary>The reload image's folder (build/reload/NAME); null when the definition asks for none.</summary>
        public string Reload { get; private init; }

        /// <summary><c>attached</c> (QEMU's virtio disk, given when it boots) or <c>embedded</c>.</summary>
        public string DataDisk { get; private init; }

        /// <summary>The definition's machine: firmware, gpu, size, smp, device.</summary>
        public JsonElement Machine { get; private init; }

        /// <summary>
        /// Builds IMAGE, a name in common/images or a definition's path, with <c>dotnet build -p:Image=…</c> in the checkout
        /// at <paramref name="root"/>, its output on this process's; returns the build's exit status.
        /// </summary>
        /// <remarks>
        /// Without build servers: a node left running would inherit this process's descriptors, a lock taken around the
        /// run included (Engineering-Notes.md, "Build").
        /// </remarks>
        public static int Build(string root, string image, TextWriter log)
        {
            string value = image.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? Path.GetFullPath(image) : image;
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet") { WorkingDirectory = root };
            start.ArgumentList.Add("build");
            start.ArgumentList.Add("--disable-build-servers");
            start.ArgumentList.Add($"-p:Image={value}");
            log.WriteLine($"image: dotnet build --disable-build-servers -p:Image={value}");
            using Process build = Process.Start(start);
            build.WaitForExit();
            return build.ExitCode;
        }

        /// <summary>IMAGE as the last build resolved it; throws <see cref="FileNotFoundException"/> when it was not built.</summary>
        public static NamedImage Read(string root, string image)
        {
            string name = Path.GetFileNameWithoutExtension(image);
            string resolved = Path.Combine(root, "build", "images", name + ".json");
            if (!File.Exists(resolved))
                throw new FileNotFoundException($"no {resolved}: build it with dotnet build -p:Image={image}", resolved);
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(resolved));
            JsonElement top = document.RootElement;
            string reload = top.TryGetProperty("reload", out JsonElement r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
            return new NamedImage
            {
                Name = name,
                Iso = Path.Combine(root, top.GetProperty("iso").GetString()),
                Reload = reload == null ? null : Path.Combine(root, reload),
                DataDisk = top.GetProperty("dataDisk").GetString(),
                Machine = top.TryGetProperty("machine", out JsonElement machine) ? machine.Clone() : default,
            };
        }

        /// <summary>A machine setting as text (a number's digits, true and false), or null when the definition sets none.</summary>
        public string MachineSetting(string name)
            => Machine.ValueKind == JsonValueKind.Object && Machine.TryGetProperty(name, out JsonElement value)
                ? value.ValueKind switch
                {
                    JsonValueKind.String => value.GetString(),
                    JsonValueKind.Number => value.GetRawText(),
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    _ => null,
                }
                : null;

        /// <summary>The checkout whose build <paramref name="from"/> lies in (the folder holding OsNet.proj); null outside one.</summary>
        public static string CheckoutOf(string from)
        {
            for (var directory = new DirectoryInfo(from); directory != null; directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(directory.FullName, "OsNet.proj")))
                    return directory.FullName;
            }
            return null;
        }
    }
}
