using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;
using ILCompiler.Metadata;
using Internal.Metadata.NativeFormat.Writer;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace OsNet.Tools.MetadataGen
{
    /// <summary>
    /// <c>metadata-gen --out=FILE [--references=DIR] ASSEMBLY...</c>: NativeAOT reflection metadata for the given
    /// assemblies (references they need that are not in the image resolve from DIR, without metadata), as ILC's
    /// MetadataManager.ComputeMetadata produces it, plus the map from each assembly's type definitions to their
    /// metadata handles that the kernel needs to build the type map for MethodTables it creates at run time.
    /// <c>metadata-gen --closure-in=DIR ASSEMBLY...</c> instead lists the assemblies in DIR that the given ones
    /// reference, directly or through each other: what of a shared framework a set of apps needs.
    /// </summary>
    /// <remarks>
    /// Output (little endian): "OSNETRM4"; uint32 module count; per module: uint16 name length, UTF-8 simple name, the
    /// module's MVID (16 bytes, as <see cref="Guid.ToByteArray()"/>), uint32 TypeDef row count, uint32 handle per row
    /// (0: none), uint32 MethodDef row count, uint32 handle per row, uint32 FieldDef row count, uint32 handle per row; zero
    /// padding to 16 bytes; uint32 metadata length; the metadata blob. The kernel serves an assembly's handles only to a
    /// loaded assembly with the same MVID: the rows are another build's otherwise.
    /// </remarks>
    public static class Program
    {
        public static int Main(string[] args)
        {
            string output = null;
            string references = null;
            string closureDirectory = null;
            var inputs = new List<string>();
            foreach (string arg in args)
            {
                if (arg.StartsWith("--out=", StringComparison.Ordinal))
                    output = arg.Substring("--out=".Length);
                else if (arg.StartsWith("--references=", StringComparison.Ordinal))
                    references = arg.Substring("--references=".Length);
                else if (arg.StartsWith("--closure-in=", StringComparison.Ordinal))
                    closureDirectory = arg.Substring("--closure-in=".Length);
                else
                    inputs.Add(arg);
            }
            if (closureDirectory != null && inputs.Count != 0)
            {
                foreach (string path in Closure(inputs, closureDirectory))
                    Console.WriteLine(path);
                return 0;
            }
            if (output == null || inputs.Count == 0)
            {
                Console.Error.WriteLine("usage: metadata-gen --out=FILE [--references=DIR] ASSEMBLY... | --closure-in=DIR ASSEMBLY...");
                return 2;
            }

            var context = new ImageTypeSystemContext(inputs, references);
            var modules = new List<ModuleDesc>(context.AllModules());
            MetadataTransformResult<CompletePolicy> transformed = MetadataTransform.Run(default(CompletePolicy), modules);
            var writer = new MetadataWriter();
            writer.ScopeDefinitions.AddRange(transformed.Scopes);
            var metadata = new MemoryStream();
            writer.Write(metadata);

            using var file = new BinaryWriter(File.Create(output));
            file.Write(Encoding.ASCII.GetBytes("OSNETRM4"));
            file.Write(modules.Count);
            foreach (EcmaModule module in modules)
            {
                MetadataReader reader = module.MetadataReader;
                byte[] name = Encoding.UTF8.GetBytes(reader.GetString(reader.GetAssemblyDefinition().Name));
                file.Write((ushort)name.Length);
                file.Write(name);
                file.Write(reader.GetGuid(reader.GetModuleDefinition().Mvid).ToByteArray());
                file.Write(reader.TypeDefinitions.Count);
                foreach (TypeDefinitionHandle handle in reader.TypeDefinitions)
                {
                    var type = (MetadataType)module.GetType(handle);
                    MetadataRecord record = (MetadataRecord)transformed.GetTransformedTypeDefinition(type)
                        ?? transformed.GetTransformedTypeReference(type);
                    file.Write(record == null ? 0 : writer.GetRecordHandle(record));
                }
                file.Write(reader.MethodDefinitions.Count);
                foreach (MethodDefinitionHandle handle in reader.MethodDefinitions)
                {
                    Method record = transformed.GetTransformedMethodDefinition(module.GetMethod(handle));
                    file.Write(record == null ? 0 : writer.GetRecordHandle(record));
                }
                file.Write(reader.FieldDefinitions.Count);
                foreach (FieldDefinitionHandle handle in reader.FieldDefinitions)
                {
                    Field record = transformed.GetTransformedFieldDefinition(module.GetField(handle));
                    file.Write(record == null ? 0 : writer.GetRecordHandle(record));
                }
            }
            while (file.BaseStream.Position % 16 != 0)
                file.Write((byte)0);
            file.Write((int)metadata.Length);
            file.Write(metadata.GetBuffer(), 0, (int)metadata.Length);
            Console.WriteLine($"metadata-gen: {modules.Count} assemblies, {metadata.Length / 1024} KiB of metadata");
            return 0;
        }

        /// <summary>The assemblies in <paramref name="directory"/> that <paramref name="roots"/> reference, transitively, sorted.</summary>
        private static SortedSet<string> Closure(IEnumerable<string> roots, string directory)
        {
            var found = new SortedSet<string>(StringComparer.Ordinal);
            var pending = new Stack<string>(roots);
            while (pending.Count != 0)
            {
                using var image = new PEReader(File.OpenRead(pending.Pop()));
                MetadataReader reader = image.GetMetadataReader();
                foreach (AssemblyReferenceHandle handle in reader.AssemblyReferences)
                {
                    string path = Path.Combine(directory, reader.GetString(reader.GetAssemblyReference(handle).Name) + ".dll");
                    if (File.Exists(path) && found.Add(path))
                        pending.Push(path);
                }
            }
            return found;
        }

        /// <summary>Everything, as ILC's complete-metadata mode: every type, member, parameter and attribute.</summary>
        private struct CompletePolicy : IMetadataPolicy
        {
            public bool GeneratesMetadata(MetadataType typeDef) => true;
            public bool GeneratesMetadata(MethodDesc methodDef) => true;
            public bool GeneratesMetadata(FieldDesc fieldDef) => true;
            public bool GeneratesMetadata(EcmaModule module, CustomAttributeHandle customAttribute) => true;
            public bool GeneratesMetadata(EcmaModule module, ParameterHandle parameter) => true;
            public bool GeneratesMetadata(EcmaModule module, ExportedTypeHandle exportedType) => true;
            public bool GeneratesInterfaceImpl(MetadataType typeDef, MetadataType interfaceImpl) => true;
            public bool IsBlocked(MetadataType typeDef) => false;
            public bool IsBlocked(MethodDesc methodDef) => false;
        }
    }

    /// <summary>The image's assemblies, and reference assemblies outside it, by simple name; CoreLib is the system module.</summary>
    internal sealed class ImageTypeSystemContext : MetadataTypeSystemContext
    {
        private readonly Dictionary<string, string> _imagePaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _referencePaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, EcmaModule> _modules = new Dictionary<string, EcmaModule>(StringComparer.OrdinalIgnoreCase);

        public ImageTypeSystemContext(IEnumerable<string> imagePaths, string referenceDirectory)
            : base(new TargetDetails(TargetArchitecture.X64, TargetOS.Linux, TargetAbi.NativeAot))
        {
            foreach (string path in imagePaths)
                _imagePaths[Path.GetFileNameWithoutExtension(path)] = path;
            if (referenceDirectory != null)
            {
                foreach (string path in Directory.GetFiles(referenceDirectory, "*.dll"))
                    _referencePaths[Path.GetFileNameWithoutExtension(path)] = path;
            }
            SetSystemModule(Load("System.Private.CoreLib", throwIfNotFound: true));
        }

        public override bool SupportsCanon => false;
        public override bool SupportsUniversalCanon => false;

        /// <summary>The image's modules, in command-line order.</summary>
        public IEnumerable<EcmaModule> AllModules()
        {
            foreach (string name in _imagePaths.Keys)
                yield return Load(name, throwIfNotFound: true);
        }

        public override ModuleDesc ResolveAssembly(System.Reflection.Metadata.AssemblyNameInfo name, bool throwIfNotFound = true)
            => Load(name.Name, throwIfNotFound);

        private EcmaModule Load(string simpleName, bool throwIfNotFound)
        {
            if (_modules.TryGetValue(simpleName, out EcmaModule module))
                return module;
            if (!_imagePaths.TryGetValue(simpleName, out string path) && !_referencePaths.TryGetValue(simpleName, out path))
            {
                if (throwIfNotFound)
                    throw new FileNotFoundException("assembly not in the image: " + simpleName);
                return null;
            }
            module = EcmaModule.Create(this, new PEReader(ImmutableArray.Create(File.ReadAllBytes(path))), containingAssembly: null);
            _modules.Add(simpleName, module);
            return module;
        }
    }
}
