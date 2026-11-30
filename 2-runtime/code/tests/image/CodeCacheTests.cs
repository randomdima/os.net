using System;
using OsNet.Kernel.Boot;
using OsNet.Kernel.Execution;
using OsNet.Kernel.Execution.Caching;

namespace OsNet.Kernel.Testing
{
    /// <summary>
    /// The JIT code cache (OS-Plan.md P8): the boot image's unit serves the shared context, an app's exported code runs
    /// again from its image, and a damaged or stale image costs a compilation, never a crash.
    /// </summary>
    internal static unsafe class CodeCacheTests
    {
        public static void Register(ref TestRun run)
        {
            run.Run("ee.cache_boot_image_links", &BootImageLinks);
            run.Run("ee.cache_app_round_trip", &AppRoundTrip);
            run.Run("ee.cache_refuses_damaged_images", &RefusesDamagedImages);
            run.Run("ee.cache_skips_changed_modules", &SkipsChangedModules);
            run.Run("ee.tier0_code_reclaimed", &Tier0CodeReclaimed);
        }

        private const int HeaderChecksum = 56;
        private const int HeaderEngine = 16;

        private static void BootImageLinks()
        {
            Boot.LimineFile* file = BootModules.Find(CodeCache.BootImageName);
            if (file == null || !CodeCache.Enabled)
                return;                 // an image built without one, or `jitcache=off`
            if (!CacheImage.MadeForThisMachine(file->Address, (long)file->Size))
            {
                // Trained where the CPU had other instruction sets (KVM's host model, here TCG's): refused whole (Tech-Debt E37).
                Diagnostics.Log.WriteLine("    the boot image's cache was trained for another instruction set: not judged");
                return;
            }
            CacheUnit boot = null;
            foreach (CacheUnit unit in ExecutionEngine.Context.Shared.Cache.Units)
                boot = unit.Name == "boot" ? unit : boot;
            Assert.True(boot != null, "the boot image's unit is attached to the shared context");
            Assert.True(boot != null && boot.Linked > 500, "the boot set's methods were linked, not compiled");
            Assert.Equal(0, (ulong)(boot?.Rejected ?? 0), "boot unit methods refused");
        }

        /// <summary>Runs <paramref name="app"/> in a context of its own, with <paramref name="image"/> attached if given; its exported code.</summary>
        private static byte[] Run(string app, byte[] image, out int exitCode, out CacheUnit unit)
        {
            LoadContext context = LoadContext.Create(app);
            unit = null;
            try
            {
                if (image != null)
                    unit = CodeCache.Attach(context, app, image);
                exitCode = ExecutionEngine.RunIn(context, app, Array.Empty<string>());
                return CodeCache.Export(context, CodeCache.Scope.All, ifChanged: false);
            }
            finally
            {
                context.RequestUnload();
            }
        }

        /// <summary>
        /// Collects for a while, so an earlier run of <paramref name="app"/> is usually gone: reflection finds a private assembly
        /// by name, preferring a live context's, then one not yet collected (stale stack words can keep one, Tech-Debt C31).
        /// </summary>
        private static void WaitUnloaded(string app)
        {
            for (int i = 0; i < 50 && ContextCollector.Remains(app); i++)
            {
                Runtime.GcEnvironment.Collect();
                Runtime.Finalization.WaitForPending();
                Threading.Scheduler.Sleep(100);
            }
        }

        /// <summary>
        /// 3-system/io/storage/tests/apps/Bcl's code, exported after one run, serves a later one: exceptions, generics, reflection, LINQ from the cache.
        /// A repeated run, compiled and cached, fails none of its checks: reflection serves each run its own types (Tech-Debt
        /// S33, fixed by AppTypeLoader's named-type key).
        /// </summary>
        private static void AppRoundTrip()
        {
            SystemHostTests.Ensure();           // its file checks read /disk
            WaitUnloaded("bcl");
            byte[] image = Run("bcl", null, out _, out _);
            Assert.True(image != null && image.Length > CacheImage.HeaderBytes, "the app's code exported");
            if (image == null)
                return;
            WaitUnloaded("bcl");
            Run("bcl", null, out int compiled, out _);
            WaitUnloaded("bcl");
            Run("bcl", image, out int cached, out CacheUnit unit);
            Assert.Equal(0, (ulong)compiled, "failed checks of a repeated run");
            Assert.Equal(0, (ulong)cached, "failed checks of a run from the cache");
            Assert.True(unit != null && unit.Linked > 100, "the app's methods were linked");
            Assert.Equal(0, (ulong)(unit?.Rejected ?? 0), "methods refused");
        }

        private static void RefusesDamagedImages()
        {
            byte[] image = Run("hello", null, out int exitCode, out _);
            Assert.Equal(0, (ulong)exitCode, "hello exit code");
            if (image == null)
            {
                Assert.True(false, "hello's code exported");
                return;
            }
            LoadContext probe = LoadContext.Create("probe");
            try
            {
                byte[] flipped = (byte[])image.Clone();
                flipped[flipped.Length / 2] ^= 0x40;
                Assert.True(CodeCache.Attach(probe, "flipped", flipped) == null, "a flipped payload byte is refused");
                byte[] foreign = (byte[])image.Clone();
                foreign[HeaderEngine] ^= 1;
                Assert.True(CodeCache.Attach(probe, "foreign", foreign) == null, "another engine's image is refused");
                Assert.True(CodeCache.Attach(probe, "truncated", image.AsSpan(0, image.Length - 7)) == null, "a truncated image is refused");
                Assert.True(CodeCache.Attach(probe, "empty", ReadOnlySpan<byte>.Empty) == null, "an empty image is refused");
                Assert.True(CodeCache.Attach(probe, "intact", image) != null, "the intact image is taken");
            }
            finally
            {
                probe.RequestUnload();
            }
            // The app still runs with an intact image attached after the refused ones.
            Run("hello", image, out exitCode, out CacheUnit unit);
            Assert.Equal(0, (ulong)exitCode, "hello from the cache");
            Assert.True(unit != null && unit.Linked > 0, "hello's methods linked");
        }

        /// <summary>An image whose app module has another MVID (the app was rebuilt) links none of its methods; the JIT runs it.</summary>
        private static void SkipsChangedModules()
        {
            byte[] image = Run("hello", null, out _, out _);
            if (image == null)
            {
                Assert.True(false, "hello's code exported");
                return;
            }
            fixed (byte* start = image)
            {
                var payload = new ByteReader(start + CacheImage.HeaderBytes, image.Length - CacheImage.HeaderBytes);
                int modules = payload.Count(4096);
                bool found = false;
                for (int i = 0; i < modules; i++)
                {
                    string name = payload.String();
                    byte* mvid = payload.Bytes(16);
                    if (name == "hello")
                    {
                        mvid[0] ^= 0xFF;
                        found = true;
                    }
                }
                Assert.True(found, "hello is in its image's module table");
                *(ulong*)(start + HeaderChecksum) = Fnv.Hash(start + CacheImage.HeaderBytes, image.Length - CacheImage.HeaderBytes);
            }
            Run("hello", image, out int exitCode, out CacheUnit unit);
            Assert.Equal(0, (ulong)exitCode, "hello compiled afresh");
            Assert.True(unit != null, "the image itself is well formed");
            Assert.Equal(0, (ulong)(unit?.Linked ?? -1), "methods linked against a changed module");
        }

        /// <summary>Shared tier-0 code replaced by optimized code is freed once a collection finds no stack holding it.</summary>
        private static void Tier0CodeReclaimed()
        {
            if (!MethodEntryPoints.TieringEnabled)
                return;
            for (int i = 0; i < 50 && RetiredCode.FreedMethods == 0; i++)
            {
                Runtime.GcEnvironment.Collect();
                Threading.Scheduler.Sleep(100);
            }
            Assert.True(RetiredCode.FreedMethods > 0, "tier-0 code freed");
        }
    }
}
