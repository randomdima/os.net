using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using Internal.NativeFormat;
using OsNet.Kernel.Execution;

namespace OsNet.Kernel.HostTests;

/// <summary>
/// The manifest resource index the engine serves per assembly (Tech-Debt E41, E42), read back as NativeAOT's reflection reads it
/// (ExecutionEnvironmentImplementation.ManifestResources.cs), and its view of real assemblies checked against stock .NET's.
/// </summary>
public sealed unsafe class ResourceIndexTests
{
    /// <summary>This file, embedded in the test assembly by its project.</summary>
    private const string OwnResource = "ResourceIndexTests.cs";

    private const string Alpha = "Alpha, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null";
    private const string Beta = "Beta, Version=2.0.0.0, Culture=neutral, PublicKeyToken=0123456789abcdef";

    [Fact]
    public void FindsEachResourceByAssemblyAndName()
    {
        var entries = new List<ResourceIndex.Entry>
        {
            new(Alpha, "Alpha.Strings.resources", 0, 100),
            new(Alpha, "page.html", 100, 5000),
            new(Beta, "page.html", 0x3FFF_F000, 7),
        };
        for (int i = 0; i < 200; i++)
            entries.Add(new($"Filler{i}, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null", $"r{i}", (uint)i, 1));
        byte[] index = ResourceIndex.Build(entries);

        Assert.Equal((100u, 5000u), Find(index, Alpha, "page.html"));
        Assert.Equal((0x3FFF_F000u, 7u), Find(index, Beta, "page.html"));
        Assert.Equal((150u, 1u), Find(index, "Filler150, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null", "r150"));
        Assert.Null(Find(index, Alpha, "missing"));
        Assert.Null(Find(index, "Gamma, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null", "page.html"));
        Assert.Equal(new[] { "Alpha.Strings.resources", "page.html" }, Names(index, Alpha).Order());
        Assert.Empty(Names(index, "Gamma"));
    }

    [Fact]
    public void ListsWhatStockReflectionDoesLessWhatIlcBlocks()
    {
        foreach (Assembly assembly in new[] { typeof(ResourceIndexTests).Assembly, typeof(System.Xml.XmlReader).Assembly })
        {
            using PinnedImage image = PinnedImage.Of(assembly);
            MetadataReader reader = image.Reader.GetMetadataReader();
            ResourceIndex.ResourceDirectory directory = ResourceIndex.Resources(image.Reader, () => ResourceIndex.HasStringsAccessor(reader));
            List<ResourceIndex.Resource> resources = directory.Resources;
            string simpleName = assembly.GetName().Name;
            string[] expected = assembly.GetManifestResourceNames()
                .Where(name => !(name.StartsWith("ILLink.", StringComparison.Ordinal) && name.EndsWith(".xml", StringComparison.Ordinal)))
                .Where(name => name != $"FxResources.{simpleName}.SR.resources")
                .Order().ToArray();
            Assert.Equal(expected, resources.Select(resource => resource.Name).Order());
            foreach (ResourceIndex.Resource resource in resources)
            {
                using Stream stream = assembly.GetManifestResourceStream(resource.Name);
                var bytes = new byte[stream.Length];
                stream.ReadExactly(bytes);
                Assert.True(resource.Offset + (uint)resource.Length <= directory.Size, resource.Name);
                Assert.True(bytes.AsSpan().SequenceEqual(new ReadOnlySpan<byte>(directory.Start + resource.Offset, resource.Length)), resource.Name);
            }
            Assert.Equal(assembly.GetName().FullName, ResourceIndex.AssemblyFullName(reader));
        }
    }

    [Fact]
    public void FindsTheTestAssemblysOwnResource()
    {
        using PinnedImage image = PinnedImage.Of(typeof(ResourceIndexTests).Assembly);
        MetadataReader reader = image.Reader.GetMetadataReader();
        Assert.False(ResourceIndex.HasStringsAccessor(reader));
        Assert.Contains(ResourceIndex.Resources(image.Reader, () => false).Resources, resource => resource.Name == OwnResource);
    }

    [Fact]
    public void IndexesOneAssemblyWithinItsDirectory()
    {
        using PinnedImage image = PinnedImage.Of(typeof(System.Xml.XmlReader).Assembly);
        MetadataReader reader = image.Reader.GetMetadataReader();
        ResourceIndex.ResourceDirectory directory = ResourceIndex.Resources(image.Reader, () => ResourceIndex.HasStringsAccessor(reader));
        string assemblyName = ResourceIndex.AssemblyFullName(reader);
        byte[] index = ResourceIndex.Build(assemblyName, directory);
        Assert.NotEmpty(directory.Resources);
        foreach (ResourceIndex.Resource resource in directory.Resources)
            Assert.Equal((resource.Offset, (uint)resource.Length), Find(index, assemblyName, resource.Name));
        Assert.Equal(directory.Resources.Select(resource => resource.Name).Order(), Names(index, assemblyName).Order());
    }

    [Fact]
    public void EmptyMetadataIsWhatUpstreamsWriterWritesForNoScope()
    {
        var blob = new MemoryStream();
        new Internal.Metadata.NativeFormat.Writer.MetadataWriter().Write(blob);
        Assert.Equal(blob.ToArray(), ResourceIndex.EmptyMetadata.ToArray());
    }

    [Fact]
    public void BlocksStringsOnlyWhereSrReadsThem()
    {
        Assert.True(ResourceIndex.IsBlocked("Lib", "ILLink.Substitutions.xml", () => false));
        Assert.True(ResourceIndex.IsBlocked("Lib", "FxResources.Lib.SR.resources", () => true));
        Assert.True(ResourceIndex.IsBlocked("Lib", "Lib.Strings.resources", () => true));
        Assert.False(ResourceIndex.IsBlocked("Lib", "FxResources.Lib.SR.resources", () => false));
        Assert.False(ResourceIndex.IsBlocked("Lib", "FxResources.Other.SR.resources", () => true));
        Assert.False(ResourceIndex.IsBlocked("Lib", "Lib.CoreStrings.resources", () => true));
    }

    /// <summary>FindResourceWithName: the offset and length, or null.</summary>
    private static (uint Offset, uint Length)? Find(byte[] index, string assemblyName, string resourceName)
    {
        fixed (byte* start = index)
        {
            var table = new NativeHashtable(new NativeParser(new NativeReader(start, (uint)index.Length), 0));
            NativeHashtable.Enumerator lookup = table.Lookup(TypeHashingAlgorithms.ComputeNameHashCode(assemblyName));
            NativeParser entry;
            while (!(entry = lookup.GetNext()).IsNull)
            {
                bool match = entry.StringEquals(assemblyName);
                entry.SkipString();
                match &= entry.StringEquals(resourceName);
                entry.SkipString();
                uint offset = entry.GetUnsigned();
                uint length = entry.GetUnsigned();
                if (match)
                    return (offset, length);
            }
            return null;
        }
    }

    /// <summary>GetManifestResourceNames.</summary>
    private static List<string> Names(byte[] index, string assemblyName)
    {
        var names = new List<string>();
        fixed (byte* start = index)
        {
            var table = new NativeHashtable(new NativeParser(new NativeReader(start, (uint)index.Length), 0));
            NativeHashtable.Enumerator lookup = table.Lookup(TypeHashingAlgorithms.ComputeNameHashCode(assemblyName));
            NativeParser entry;
            while (!(entry = lookup.GetNext()).IsNull)
            {
                bool match = entry.StringEquals(assemblyName);
                entry.SkipString();
                string name = entry.GetString();
                if (match)
                    names.Add(name);
            }
        }
        return names;
    }

    /// <summary>An assembly's file, read into pinned memory as the kernel reads an image in place.</summary>
    private sealed class PinnedImage : IDisposable
    {
        private GCHandle _pin;

        public PEReader Reader { get; private init; }

        public static PinnedImage Of(Assembly assembly)
        {
            byte[] bytes = File.ReadAllBytes(assembly.Location);
            GCHandle pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            return new PinnedImage { _pin = pin, Reader = new PEReader((byte*)pin.AddrOfPinnedObject(), bytes.Length) };
        }

        public void Dispose()
        {
            Reader.Dispose();
            _pin.Free();
        }
    }
}
