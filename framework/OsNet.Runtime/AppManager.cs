using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using OsNet.Apps;

namespace OsNet.Runtime
{
    /// <summary>
    /// <see cref="IAppManager"/> over the execution engine: apps run in the caller's domain, on its thread. Apps on the
    /// data disk are read here, through the file system, and handed to the engine with the assemblies they reference
    /// from the disk: the nucleus does not read the disk itself.
    /// </summary>
    public sealed unsafe class AppManager : IAppManager
    {
        /// <summary>Where apps on the data disk live.</summary>
        public const string DiskAppDirectory = "/disk/apps";

        [DllImport("osnet", EntryPoint = "OsNetApps_Run")]
        private static extern int RunNative(char* commandLine, int length);

        [DllImport("osnet", EntryPoint = "OsNetApps_RunImage")]
        private static extern int RunImageNative(byte* image, int length, char* arguments, int argumentsLength);

        [DllImport("osnet", EntryPoint = "OsNetApps_List")]
        private static extern int ListNative(char* buffer, int capacity);

        [DllImport("osnet", EntryPoint = "OsNetApps_ProvideImage")]
        private static extern int ProvideImageNative(char* name, int nameLength, byte* image, int length);

        /// <summary>Runs <paramref name="commandLine"/> through a fresh app manager: for callers without one (the nucleus's tests).</summary>
        public static int RunCommandLine(string commandLine) => new AppManager().Run(commandLine);

        public int Run(string commandLine)
        {
            string name = commandLine.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries) is [string first, ..] ? first : "";
            if (name.Length != 0)
                ProvideFromDisk(name);
            fixed (char* chars = commandLine)
                return RunNative(chars, commandLine.Length);
        }

        public int RunImage(ReadOnlySpan<byte> image, string arguments = "")
        {
            fixed (byte* bytes = image)
            fixed (char* chars = arguments)
                return RunImageNative(bytes, image.Length, chars, arguments.Length);
        }

        /// <summary>The ramdisk's apps, then the data disk's.</summary>
        public IReadOnlyList<string> List()
        {
            var buffer = new char[1024];
            int length;
            while (true)
            {
                fixed (char* chars = buffer)
                    length = ListNative(chars, buffer.Length);
                if (length <= buffer.Length)
                    break;
                buffer = new char[length];
            }
            var names = new List<string>(length == 0 ? Array.Empty<string>() : new string(buffer, 0, length).Split('\n'));
            if (Directory.Exists(DiskAppDirectory))
            {
                foreach (string file in Directory.GetFiles(DiskAppDirectory, "*.dll"))
                {
                    string name = Path.GetFileNameWithoutExtension(file);
                    if (!names.Contains(name))
                        names.Add(name);
                }
            }
            return names;
        }

        /// <summary>
        /// Hands <paramref name="name"/> to the engine if it is on the data disk and not in the ramdisk, with the assemblies
        /// it references from the disk, transitively. Static references only: an assembly loaded by name alone is not found.
        /// </summary>
        private static void ProvideFromDisk(string name)
        {
            var pending = new Stack<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            pending.Push(name);
            while (pending.Count != 0)
            {
                string assembly = pending.Pop();
                if (!seen.Add(assembly) || InRamdisk(assembly))
                    continue;
                string path = Path.Combine(DiskAppDirectory, assembly + ".dll");
                if (!File.Exists(path))
                    continue;
                byte[] image = File.ReadAllBytes(path);
                if (!Provide(assembly, image))
                    continue;                   // provided before, with its references
                foreach (string reference in References(image))
                    pending.Push(reference);
            }
        }

        private static bool InRamdisk(string assembly) => File.Exists("/system/" + assembly + ".dll") || File.Exists("/apps/" + assembly + ".dll");

        private static bool Provide(string assembly, byte[] image)
        {
            fixed (char* name = assembly)
            fixed (byte* bytes = image)
                return ProvideImageNative(name, assembly.Length, bytes, image.Length) != 0;
        }

        private static IEnumerable<string> References(byte[] image)
        {
            using var reader = new PEReader(new MemoryStream(image, writable: false));
            if (!reader.HasMetadata)
                yield break;
            MetadataReader metadata = reader.GetMetadataReader();
            foreach (AssemblyReferenceHandle handle in metadata.AssemblyReferences)
                yield return metadata.GetString(metadata.GetAssemblyReference(handle).Name);
        }
    }
}
