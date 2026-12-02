using OsNet.Kernel.Boot;
using OsNet.Kernel.Execution;

namespace OsNet.Kernel.Testing
{
    /// <summary>
    /// Manifest resources (Tech-Debt E41, E42): <c>resources.dll</c> reads its own and the framework's, once loaded in place
    /// from the ramdisk and once from a copy in the native heap, as a disk app is loaded, each load with a resource module
    /// of its own; once both contexts are reclaimed, the assembly's resource module is gone, and a new load gets one again.
    /// </summary>
    internal static unsafe class ResourceTests
    {
        public static void Register(ref TestRun run)
        {
            run.Run("ee.resources_ramdisk", &FromRamdisk);
            run.Run("ee.resources_image", &FromImage);
            run.Run("ee.resources_unloaded", &Unloaded);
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

        private static void Unloaded()
        {
            Assert.Equal(0, (ulong)RunOnThread(), "resources.dll exit code");
            for (int i = 0; i < 100 && (ContextCollector.Remains("resources") || ContextCollector.Remains("image")); i++)
            {
                Runtime.GcEnvironment.Collect();
                Runtime.Finalization.WaitForPending();
                Threading.Scheduler.Sleep(100);
            }
            Assert.False(ContextCollector.Remains("resources") || ContextCollector.Remains("image"), "resources.dll's contexts reclaimed");
            Assert.False(AppResources.HasModule(ExecutionEngine.Context, "resources"), "resources.dll's resource module dropped with its context");
            Assert.Equal(0, (ulong)RunOnThread(), "resources.dll exit code, loaded again");
            AppResources.Statistics(ExecutionEngine.Context, out int modules, out long indexBytes);
            Diagnostics.Log.WriteLine("resources: " + modules.ToString() + " resource modules, " + indexBytes.ToString() + " bytes of index");
        }

        /// <summary>Runs resources.dll on a thread of its own: stale words on the test thread's stack would keep its context.</summary>
        private static int RunOnThread()
        {
            Threading.Scheduler.Join(Threading.Scheduler.Create(&Run, null, joinable: true, 1024 * 1024));
            return s_exitCode;
        }

        private static int s_exitCode;

        private static void Run(void* argument) => s_exitCode = ExecutionEngine.Run("resources");
    }
}
