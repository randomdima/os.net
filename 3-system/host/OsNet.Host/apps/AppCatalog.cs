using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using Microsoft.Extensions.DependencyModel;

namespace OsNet.Host.Apps
{
    /// <summary>
    /// An app as found on the ramdisk or the data disk: its directory, main assembly, the private assemblies its
    /// <c>deps.json</c> lists, and what its <c>runtimeconfig.json</c> asks for.
    /// </summary>
    internal sealed class AppDescriptor
    {
        public required string Name { get; init; }

        /// <summary>With a trailing slash.</summary>
        public required string BaseDirectory { get; init; }

        /// <summary>The ramdisk's apps are the nucleus's to read: the engine takes them from <c>/apps</c> itself.</summary>
        public bool InRamdisk { get; init; }

        /// <summary>Private assemblies by simple name, as the app's <c>deps.json</c> lists them (runtime assets).</summary>
        public IReadOnlyDictionary<string, string> Assemblies { get; init; } = new Dictionary<string, string>();

        /// <summary>Shared frameworks from <c>runtimeconfig.json</c>, beyond <c>Microsoft.NETCore.App</c>.</summary>
        public IReadOnlyList<string> Frameworks { get; init; } = Array.Empty<string>();

        /// <summary>
        /// <c>runtimeconfig.json</c>'s <c>configProperties</c>. AppContext data is one store for every app, so they are not
        /// applied; apps read them here.
        /// </summary>
        public IReadOnlyDictionary<string, string> RuntimeProperties { get; init; } = new Dictionary<string, string>();

        /// <summary>The file of a private assembly: as <c>deps.json</c> lists it, else beside the main assembly; null if neither has it.</summary>
        public string PrivateAssembly(string name)
        {
            if (InRamdisk)
                return null;
            if (Assemblies.TryGetValue(name, out string listed) && File.Exists(listed))
                return listed;
            string beside = BaseDirectory + name + ".dll";
            return File.Exists(beside) ? beside : null;
        }
    }

    /// <summary>
    /// Where apps and shared libraries live: apps in the ramdisk's <c>/apps</c> and in <c>/disk/apps</c>; libraries shared
    /// by every app (frameworks, contract assemblies) in <c>/disk/shared</c>, loaded once into the shared context. A shared
    /// location wins over an app's own copy, so a type crossing between apps is one type (OS-Plan.md §3.11).
    /// </summary>
    internal sealed unsafe class AppCatalog
    {
        public const string DiskAppDirectory = "/disk/apps/";
        public const string SharedDirectory = "/disk/shared/";
        private const string RamdiskAppDirectory = "/apps/";
        private const string CoreFramework = "Microsoft.NETCore.App";

        private readonly object _gate = new object();
        private Dictionary<string, string> _shared;

        /// <summary>The ramdisk's apps, then the data disk's: assemblies with a <c>runtimeconfig.json</c> or an entry point.</summary>
        public List<string> List()
        {
            var names = new List<string>(RamdiskApps());
            if (!Directory.Exists(DiskAppDirectory))
                return names;
            foreach (string file in Directory.GetFiles(DiskAppDirectory, "*.dll"))
            {
                string name = Path.GetFileNameWithoutExtension(file);
                if (!names.Contains(name) && (File.Exists(DiskAppDirectory + name + ".runtimeconfig.json") || HasEntryPoint(file)))
                    names.Add(name);
            }
            return names;
        }

        private static IEnumerable<string> RamdiskApps()
        {
            var buffer = new char[1024];
            int length;
            while (true)
            {
                fixed (char* chars = buffer)
                    length = Nucleus.ListRamdiskApps(chars, buffer.Length);
                if (length <= buffer.Length)
                    break;
                buffer = new char[length];
            }
            return length == 0 ? Array.Empty<string>() : new string(buffer, 0, length).Split('\n');
        }

        private static bool HasEntryPoint(string path)
        {
            try
            {
                using var reader = new PEReader(File.OpenRead(path));
                return reader.PEHeaders.CorHeader is { } header && header.EntryPointTokenOrRelativeVirtualAddress != 0
                    && (reader.PEHeaders.CoffHeader.Characteristics & Characteristics.Dll) == 0;
            }
            catch (Exception e) when (e is IOException or BadImageFormatException)
            {
                return false;
            }
        }

        /// <summary>The app <paramref name="name"/>: the ramdisk's first, then the data disk's; null if neither has it.</summary>
        public AppDescriptor Find(string name)
        {
            if (Array.IndexOf((string[])RamdiskApps(), name) >= 0)
                return new AppDescriptor { Name = name, BaseDirectory = RamdiskAppDirectory, InRamdisk = true };
            string main = DiskAppDirectory + name + ".dll";
            if (!File.Exists(main))
                return null;
            var assemblies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string deps = DiskAppDirectory + name + ".deps.json";
            if (File.Exists(deps))
            {
                using FileStream stream = File.OpenRead(deps);
                DependencyContext context = new DependencyContextJsonReader().Read(stream);
                foreach (RuntimeLibrary library in context.RuntimeLibraries)
                {
                    foreach (RuntimeAssetGroup group in library.RuntimeAssemblyGroups)
                    {
                        if (group.Runtime.Length != 0)
                            continue;                   // RID-specific assets: os.net has no RID of its own
                        foreach (RuntimeFile asset in group.RuntimeFiles)
                        {
                            string file = Path.GetFileName(asset.Path);
                            assemblies.TryAdd(Path.GetFileNameWithoutExtension(file), DiskAppDirectory + file);
                        }
                    }
                }
            }
            var frameworks = new List<string>();
            var properties = new Dictionary<string, string>();
            string config = DiskAppDirectory + name + ".runtimeconfig.json";
            if (File.Exists(config))
                ReadRuntimeConfig(config, frameworks, properties);
            return new AppDescriptor
            {
                Name = name,
                BaseDirectory = DiskAppDirectory,
                Assemblies = assemblies,
                Frameworks = frameworks,
                RuntimeProperties = properties,
            };
        }

        private static void ReadRuntimeConfig(string path, List<string> frameworks, Dictionary<string, string> properties)
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(path));
            if (!document.RootElement.TryGetProperty("runtimeOptions", out JsonElement options))
                return;
            if (options.TryGetProperty("frameworks", out JsonElement list))
            {
                foreach (JsonElement framework in list.EnumerateArray())
                    AddFramework(framework);
            }
            if (options.TryGetProperty("framework", out JsonElement single))
                AddFramework(single);
            if (options.TryGetProperty("configProperties", out JsonElement values))
            {
                foreach (JsonProperty property in values.EnumerateObject())
                    properties[property.Name] = property.Value.ToString();
            }

            void AddFramework(JsonElement framework)
            {
                if (framework.TryGetProperty("name", out JsonElement name) && name.GetString() is { } text && text != CoreFramework)
                    frameworks.Add(text);
            }
        }

        /// <summary>Whether <paramref name="framework"/> is installed (a directory of <c>/disk/shared</c>).</summary>
        public bool HasFramework(string framework) => Directory.Exists(SharedDirectory + framework);

        /// <summary>The shared library <paramref name="name"/> under <c>/disk/shared</c>, at any depth; null if there is none.</summary>
        public string SharedAssembly(string name)
        {
            lock (_gate)
            {
                if (_shared == null || !_shared.ContainsKey(name))
                    _shared = IndexShared();
                return _shared.TryGetValue(name, out string path) ? path : null;
            }
        }

        private static Dictionary<string, string> IndexShared()
        {
            var index = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!Directory.Exists(SharedDirectory))
                return index;
            var pending = new Stack<string>();
            pending.Push(SharedDirectory);
            while (pending.Count != 0)
            {
                string directory = pending.Pop();
                foreach (string file in Directory.GetFiles(directory, "*.dll"))
                    index.TryAdd(Path.GetFileNameWithoutExtension(file), file);
                foreach (string child in Directory.GetDirectories(directory))
                    pending.Push(child);
            }
            return index;
        }

        /// <summary>The assemblies <paramref name="image"/> references by name.</summary>
        public static IEnumerable<string> References(byte[] image)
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
