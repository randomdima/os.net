using OsNet.Kernel.Boot;
using OsNet.Kernel.Execution;

namespace OsNet.Kernel.Testing
{
    /// <summary>
    /// Manifest resources (Tech-Debt E41): <c>resources.dll</c> reads its own and the framework's, once loaded in place
    /// from the ramdisk (aliased near the kernel) and once from a copy in the native heap, as a disk app is loaded; the
    /// later load's resources replace the first's in the index.
    /// </summary>
    internal static unsafe class ResourceTests
    {
        public static void Register(ref TestRun run)
        {
            run.Run("ee.resources_ramdisk", &FromRamdisk);
            run.Run("ee.resources_image", &FromImage);
        }

        private static void FromRamdisk() => Assert.Equal(0, (ulong)ExecutionEngine.Run("resources"), "resources.dll exit code");

        private static void FromImage()
        {
            LimineFile* file = BootModules.Find("resources.dll");
            Assert.True(file != null, "resources.dll is a boot module");
            if (file == null)
                return;
            int code = ExecutionEngine.RunImage(file->Address, (int)file->Size, null, 0);
            Assert.Equal(0, (ulong)code, "resources.dll exit code, from a copy");
        }
    }
}
