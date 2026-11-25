using System.Collections.Generic;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;
using OsNet.Kernel.Boot;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// One app domain's type universe (OS-Plan.md §4.4 A): its own System.Private.CoreLib and assemblies, loaded
    /// as IL from the ramdisk and described by ILC's type system.
    /// </summary>
    internal sealed unsafe class AppTypeSystemContext : MetadataTypeSystemContext
    {
        public const string SystemModuleName = "System.Private.CoreLib";

        private readonly Dictionary<string, EcmaModule> _modules = new Dictionary<string, EcmaModule>();

        public AppTypeSystemContext()
            : base(new TargetDetails(TargetArchitecture.X64, TargetOS.Linux, TargetAbi.NativeAot))
        {
            SetSystemModule(LoadModule(SystemModuleName, throwIfNotFound: true));
        }

        /// <summary>The ramdisk assembly <paramref name="simpleName"/><c>.dll</c>, loaded on first use.</summary>
        public EcmaModule LoadModule(string simpleName, bool throwIfNotFound)
        {
            if (_modules.TryGetValue(simpleName, out EcmaModule module))
                return module;
            LimineFile* file = BootModules.Find(simpleName + ".dll");
            if (file == null)
            {
                if (throwIfNotFound)
                    ThrowHelper.ThrowFileNotFoundException(ExceptionStringID.FileLoadErrorGeneric, simpleName);
                return null;
            }
            // The PEReader reads the module in place: boot-module memory is never freed.
            module = EcmaModule.Create(this, new PEReader(file->Address, (int)file->Size), containingAssembly: null);
            _modules.Add(simpleName, module);
            return module;
        }

        /// <summary>Shared generics over <c>__Canon</c>, as NativeAOT compiles them; no universal canonical form.</summary>
        public override bool SupportsCanon => true;
        public override bool SupportsUniversalCanon => false;

        public override ModuleDesc ResolveAssembly(AssemblyNameInfo name, bool throwIfNotFound = true)
            => LoadModule(name.Name, throwIfNotFound);
    }
}
