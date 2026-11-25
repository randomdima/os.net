using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Internal.IL;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;
using OsNet.Kernel.Boot;
using OsNet.Kernel.Execution;

namespace OsNet.Kernel.Testing
{
    /// <summary>The execution engine for IL apps (OS-Plan.md M4), against the ramdisk's <c>smoke.dll</c>.</summary>
    internal static unsafe class ExecutionTests
    {
        public static void Register(ref TestRun run)
        {
            run.Run("ee.ramdisk_has_smoke", &RamdiskHasSmoke);
            run.Run("ee.metadata_entry_point", &ReadsEntryPointFromMetadata);
            run.Run("ee.type_system_loads_smoke", &TypeSystemLoadsSmoke);
        }

        private static void RamdiskHasSmoke()
        {
            LimineFile* file = BootModules.Find("smoke.dll");
            Assert.True(file != null, "smoke.dll is a boot module");
            if (file != null)
                Assert.True(file->Address[0] == (byte)'M' && file->Address[1] == (byte)'Z', "PE signature");
        }

        private static void ReadsEntryPointFromMetadata()
        {
            LimineFile* file = BootModules.Find("smoke.dll");
            if (file == null)
            {
                Assert.True(false, "smoke.dll is a boot module");
                return;
            }
            using var pe = new PEReader(file->Address, (int)file->Size);
            MetadataReader metadata = pe.GetMetadataReader();
            Assert.True(metadata.GetString(metadata.GetAssemblyDefinition().Name) == "smoke", "assembly name");

            var entryPoint = (MethodDefinitionHandle)MetadataTokens.EntityHandle(pe.PEHeaders.CorHeader.EntryPointTokenOrRelativeVirtualAddress);
            MethodDefinition method = metadata.GetMethodDefinition(entryPoint);
            TypeDefinition type = metadata.GetTypeDefinition(method.GetDeclaringType());
            Assert.True(metadata.GetString(method.Name) == "Main", "entry point name");
            Assert.True(metadata.GetString(type.Name) == "Program", "entry point type");

            MethodBodyBlock body = pe.GetMethodBody(method.RelativeVirtualAddress);
            Assert.True(body.Size > 0, "entry point has an IL body");
        }
    
        private static void TypeSystemLoadsSmoke()
        {
            var context = new AppTypeSystemContext();
            Assert.True(context.GetWellKnownType(WellKnownType.Int32).Name.StringEquals("Int32"), "CoreLib's Int32");

            EcmaModule smoke = context.LoadModule("smoke", throwIfNotFound: true);
            MethodDesc main = smoke.EntryPoint;
            Assert.True(main != null && main.Name.StringEquals("Main"), "entry point");
            if (main == null)
                return;
            Assert.True(main.Signature.IsStatic && main.Signature.Length == 0, "static, no parameters");
            Assert.True(main.Signature.ReturnType == context.GetWellKnownType(WellKnownType.Int32), "returns System.Int32, forwarded from System.Runtime");

            var program = (MetadataType)main.OwningType;
            MethodDesc fibonacci = program.GetMethod("Fibonacci"u8, null);
            Assert.True(fibonacci != null, "Fibonacci found by name");
            if (fibonacci == null)
                return;
            MethodIL il = EcmaMethodIL.Create((EcmaMethod)fibonacci);
            Assert.True(il.GetILBytes().Length > 0, "IL body");
            object callee = il.GetObject(CallTargetToken(il.GetILBytes()));
            Assert.True(callee == fibonacci, "the recursive call's token resolves to Fibonacci itself");
        }

        /// <summary>The token of the first <c>call</c> instruction in <paramref name="il"/>.</summary>
        private static int CallTargetToken(byte[] il)
        {
            for (int i = 0; i + 4 < il.Length; i++)
            {
                if (il[i] == 0x28)
                    return il[i + 1] | il[i + 2] << 8 | il[i + 3] << 16 | il[i + 4] << 24;
            }
            return 0;
        }
    }
}
