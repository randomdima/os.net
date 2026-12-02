using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using Internal.NativeFormat;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// ILC's manifest resource index (ResourceIndexNode), the <c>BlobIdResourceIndex</c> blob NativeAOT's reflection reads
    /// resources through (ExecutionEnvironmentImplementation.ManifestResources.cs): a native hashtable, by the hash of the
    /// assembly's full name, of (assembly full name, resource name), offset in the <c>BlobIdResourceData</c> blob, length.
    /// os.net writes one per assembly, whose data blob is that assembly's resources directory (<see cref="AppResources"/>).
    /// Which resources an assembly contributes follows ILC's policy (ManifestResourceBlockingPolicy,
    /// MetadataManager.IsManifestResourceBlocked) with <c>UseSystemResourceKeys</c> on.
    /// </summary>
    internal static unsafe class ResourceIndex
    {
        /// <summary>One embedded resource of an assembly: its name, and its bytes' offset (after the length prefix) in the resources directory.</summary>
        public readonly struct Resource(string name, uint offset, int length)
        {
            public string Name { get; } = name;
            public uint Offset { get; } = offset;
            public int Length { get; } = length;
        }

        /// <summary>An assembly's resources directory (the CLI header's <c>Resources</c>), where it lies, and the resources ILC would embed from it.</summary>
        public readonly struct ResourceDirectory(byte* start, uint size, List<Resource> resources)
        {
            public byte* Start { get; } = start;
            public uint Size { get; } = size;
            public List<Resource> Resources { get; } = resources;
        }

        /// <summary>An index entry: <paramref name="offset"/> is from the start of the data blob.</summary>
        public readonly struct Entry(string assemblyFullName, string resourceName, uint offset, uint length)
        {
            public string AssemblyFullName { get; } = assemblyFullName;
            public string ResourceName { get; } = resourceName;
            public uint Offset { get; } = offset;
            public uint Length { get; } = length;
        }

        /// <summary>
        /// The assembly's name as the index keys it and the app world's <c>Assembly.GetName().FullName</c> gives it: with
        /// its public key's token (ResourceIndexNode.GenerateIndexBlob over EcmaAssembly.GetName).
        /// </summary>
        public static string AssemblyFullName(MetadataReader reader)
        {
            AssemblyDefinition definition = reader.GetAssemblyDefinition();
            var name = new AssemblyNameInfo(reader.GetString(definition.Name), definition.Version, reader.GetString(definition.Culture),
                (AssemblyNameFlags)((definition.Flags & AssemblyFlags.ContentTypeMask) | AssemblyFlags.PublicKey),
                reader.GetBlobContent(definition.PublicKey));
            var key = new AssemblyName();
            key.SetPublicKey(ImmutableCollectionsMarshal.AsArray(name.PublicKeyOrToken));
            name = new AssemblyNameInfo(name.Name, name.Version, name.CultureName, name.Flags & ~AssemblyNameFlags.PublicKey,
                ImmutableCollectionsMarshal.AsImmutableArray(key.GetPublicKeyToken()));
            return name.FullName;
        }

        /// <summary>
        /// The resources directory of the image <paramref name="image"/> (read in place), with the resources ILC would embed:
        /// those in the assembly itself, but not the trimmer's <c>ILLink.*.xml</c>, nor the <c>SR</c> strings that resource
        /// keys replace. Empty (no start) when the assembly has none.
        /// </summary>
        /// <param name="hasStringsAccessor">Whether the assembly has <c>System.SR.GetResourceString</c>; asked only for a
        /// resource named as its strings are (<see cref="HasStringsAccessor"/> answers it from the metadata).</param>
        public static ResourceDirectory Resources(PEReader image, Func<bool> hasStringsAccessor)
        {
            var resources = new List<Resource>();
            MetadataReader reader = image.GetMetadataReader();
            if (reader.ManifestResources.Count == 0 || image.PEHeaders.CorHeader is not { } header)
                return new ResourceDirectory(null, 0, resources);
            DirectoryEntry directory = header.ResourcesDirectory;
            if (directory.Size == 0)
                return new ResourceDirectory(null, 0, resources);
            PEMemoryBlock block = image.GetSectionData(directory.RelativeVirtualAddress);
            if (block.Length < directory.Size)
                throw new BadImageFormatException("manifest resources outside the image");
            string simpleName = null;
            foreach (ManifestResourceHandle handle in reader.ManifestResources)
            {
                ManifestResource resource = reader.GetManifestResource(handle);
                if (!resource.Implementation.IsNil)
                    continue;
                string name = reader.GetString(resource.Name);
                simpleName ??= reader.GetString(reader.GetAssemblyDefinition().Name);
                if (IsBlocked(simpleName, name, hasStringsAccessor))
                    continue;
                long offset = resource.Offset;
                if (offset + sizeof(int) > directory.Size)
                    throw new BadImageFormatException("manifest resource " + name + " outside its directory");
                int length = *(int*)(block.Pointer + offset);
                if (length < 0 || offset + sizeof(int) + length > directory.Size)
                    throw new BadImageFormatException("manifest resource " + name + " outside its directory");
                resources.Add(new Resource(name, (uint)(offset + sizeof(int)), length));
            }
            return new ResourceDirectory(block.Pointer, (uint)directory.Size, resources);
        }

        /// <summary>
        /// ILC's blocking with <c>UseSystemResourceKeys</c> on: <c>ILLink.*.xml</c> always, and an assembly's strings
        /// resource (InlineableStringsResourceNode.IsInlineableStringsResource) when <c>System.SR.GetResourceString</c> reads it.
        /// </summary>
        public static bool IsBlocked(string simpleName, string resourceName, Func<bool> hasStringsAccessor)
        {
            if (resourceName.StartsWith("ILLink.", StringComparison.Ordinal) && resourceName.EndsWith(".xml", StringComparison.Ordinal))
                return true;
            return (resourceName == simpleName + ".Strings.resources" || resourceName == "FxResources." + simpleName + ".SR.resources")
                && hasStringsAccessor();
        }

        /// <summary>Whether the assembly defines <c>System.SR.GetResourceString</c>, which reads its strings resource.</summary>
        public static bool HasStringsAccessor(MetadataReader reader)
        {
            foreach (TypeDefinitionHandle typeHandle in reader.TypeDefinitions)
            {
                TypeDefinition type = reader.GetTypeDefinition(typeHandle);
                if (!reader.StringComparer.Equals(type.Name, "SR") || !reader.StringComparer.Equals(type.Namespace, "System"))
                    continue;
                foreach (MethodDefinitionHandle methodHandle in type.GetMethods())
                {
                    if (reader.StringComparer.Equals(reader.GetMethodDefinition(methodHandle).Name, "GetResourceString"))
                        return true;
                }
            }
            return false;
        }

        /// <summary>The index blob over <paramref name="entries"/>, written as ResourceIndexNode writes it.</summary>
        public static byte[] Build(IEnumerable<Entry> entries)
        {
            var writer = new NativeWriter();
            Section section = writer.NewSection();
            var hashtable = new VertexHashtable();
            section.Place(hashtable);
            foreach (Entry entry in entries)
            {
                Vertex vertex = writer.GetTuple(writer.GetStringConstant(entry.AssemblyFullName), writer.GetStringConstant(entry.ResourceName));
                vertex = writer.GetTuple(vertex, writer.GetUnsignedConstant(entry.Offset));
                vertex = writer.GetTuple(vertex, writer.GetUnsignedConstant(entry.Length));
                hashtable.Append((uint)TypeHashingAlgorithms.ComputeNameHashCode(entry.AssemblyFullName), section.Place(vertex));
            }
            var blob = new MemoryStream();
            writer.Save(blob);
            return blob.ToArray();
        }

        /// <summary>The index blob of one assembly's resources, its offsets from the start of <paramref name="directory"/>.</summary>
        public static byte[] Build(string assemblyFullName, ResourceDirectory directory)
        {
            var entries = new List<Entry>(directory.Resources.Count);
            foreach (Resource resource in directory.Resources)
                entries.Add(new Entry(assemblyFullName, resource.Name, resource.Offset, (uint)resource.Length));
            return Build(entries);
        }

        /// <summary>
        /// Native-format reflection metadata with no scope, as upstream's MetadataWriter writes it: the <c>EmbeddedMetadata</c>
        /// blob of a module that carries only resources. NativeAOT's reflection enumerates only modules with metadata
        /// (ModuleList), so a resource module needs one; with no scope, it adds no assembly, type or method.
        /// </summary>
        public static ReadOnlySpan<byte> EmptyMetadata => [0xFD, 0xDF, 0xAD, 0xDE, 0x00];
    }
}
