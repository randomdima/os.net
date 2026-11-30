using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OsNet.Power;
using OsNet.Runtime;
using OsNet.Storage;

namespace OsNet.Host
{
    /// <summary>
    /// The disk side of the JIT code cache (OS-Plan.md P8): the shared context's code beyond the boot image's
    /// (<c>/disk/cache/shared.jitcache</c>, written when the host stops) and each app's (<c>/disk/cache/apps/NAME.jitcache</c>,
    /// written when it ends). The engine checks what it is given and compiles whatever an image cannot supply; a write that
    /// fails or is cut short costs a later boot that cache, nothing else.
    /// </summary>
    /// <remarks>
    /// <para>With <c>jitcache.train</c> on the kernel command line the host instead writes the shared context's code to
    /// <c>/disk/cache/boot.jitcache</c> once it has started and settled, and powers off: the image build puts that file in
    /// the ramdisk (<c>make</c>), so the boot itself does not compile what it always compiles.</para>
    /// <para>Images are trusted once their checksum holds, so only the host writes them (OS-Plan.md D43, Tech-Debt E26):
    /// <c>/disk/cache</c> is private to the host's own code; apps, trusted or isolated, cannot open anything under it. An
    /// isolated app's code is cached under <c>isolated/</c>, keyed to isolated universes.</para>
    /// </remarks>
    internal sealed class CodeCacheService(IConfiguration configuration, IHostApplicationLifetime lifetime, IPowerControl power,
        Vfs files, ILogger<CodeCacheService> logger) : IHostedService
    {
        public const string Directory = "/disk/cache";
        private const string SharedFile = Directory + "/shared.jitcache";
        private const string BootFile = Directory + "/boot.jitcache";
        private const string AppDirectory = Directory + "/apps";
        private const int SharedContext = 0;
        private const int ScopeAll = 0, ScopeBeyondBootImage = 1;
        /// <summary>How long the training boot lets background start-up work (DHCP, the first prompt) finish before exporting.</summary>
        private static readonly TimeSpan TrainingSettle = TimeSpan.FromSeconds(3);

        private static CodeCacheService s_instance;

        /// <summary>Held while a unit is read or written: a read never meets the rename that replaces its file.</summary>
        private readonly SemaphoreSlim _writing = new SemaphoreSlim(1, 1);
        /// <summary>
        /// Set while this thread does the cache's own file I/O, which then may enter <c>/disk/cache</c> whatever
        /// <see cref="App.CurrentId"/> says: off an app's scope that comes from a conservative scan of the stack, which can
        /// find a pool worker's stale return address into an app's code (Tech-Debt C35).
        /// </summary>
        [ThreadStatic] private static bool t_ownIo;
        /// <summary>App images read but not yet written.</summary>
        private int _pending;
        private volatile bool _stopping;
        /// <summary>How long stopping waits for app images still being written.</summary>
        private static readonly TimeSpan PendingTimeout = TimeSpan.FromSeconds(60);
        private bool Training => configuration.GetValue<bool>("jitcache:train");

        public Task StartAsync(CancellationToken cancellationToken)
        {
            s_instance = this;
            Protect();
            if (Training)
                lifetime.ApplicationStarted.Register(() => _ = Task.Run(TrainAsync));
            else
                Import(SharedContext, "shared", SharedFile);
            return Task.CompletedTask;
        }

        /// <summary>Creates the cache directory if need be, and makes it private to the host.</summary>
        private void Protect()
        {
            try
            {
                System.IO.Directory.CreateDirectory(AppDirectory);
                System.IO.Directory.CreateDirectory(AppDirectory + "/isolated");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning("Cannot create {Path}: {Message}", AppDirectory, e.Message);
                return;
            }
            files.MayEnterPrivate = static () => t_ownIo || App.CurrentId == 0;
            if (files.Resolve(Directory, out _) is { } directory)
                files.MakePrivate(directory);
        }

        /// <summary>The host is stopping, perhaps to power off: the shared code compiled since boot goes to the disk first.</summary>
        public async Task StopAsync(CancellationToken cancellationToken)
        {
            _stopping = true;
            for (var waited = TimeSpan.Zero; Volatile.Read(ref _pending) != 0 && waited < PendingTimeout; waited += TimeSpan.FromMilliseconds(50))
                await Task.Delay(50);
            if (!Training)
                Export(SharedContext, ScopeBeyondBootImage, ifChanged: true, SharedFile);
        }

        /// <summary>Before app <paramref name="name"/> runs in context <paramref name="context"/>: its code from an earlier run.</summary>
        /// <remarks>Read outside the caller, which may be an app starting another: the cache is the host's.</remarks>
        public static void BeforeApp(string name, int context)
        {
            if (s_instance is not { } service)
                return;
            using (ExecutionContext.SuppressFlow())
                Task.Run(() => service.Import(context, name, AppFile(name))).GetAwaiter().GetResult();
        }

        /// <summary>
        /// Once app <paramref name="name"/> ended, before its context is collected: its code, for its next run. Read now, written
        /// to the disk in the background and outside the app (the file is the host's).
        /// </summary>
        public static void AfterApp(string name, int context)
        {
            if (s_instance is not { Training: false, _stopping: false } service)
                return;
            Interlocked.Increment(ref service._pending);           // from the read on: stopping waits for the write
            Nucleus.CodeImage image = Nucleus.ExportCode(context, ScopeAll, ifChanged: false);
            if (image == null)
            {
                Interlocked.Decrement(ref service._pending);
                return;
            }
            using (ExecutionContext.SuppressFlow())
            {
                _ = Task.Run(() =>
                {
                    try
                    {
                        service.Write(AppFile(name), image);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref service._pending);
                    }
                });
            }
        }

        private static string AppFile(string name) => AppDirectory + "/" + name + ".jitcache";

        /// <summary>Waits until the app images being written are written (tests), at most <paramref name="timeout"/>.</summary>
        public static async Task SettleAsync(TimeSpan timeout)
        {
            for (var waited = TimeSpan.Zero; s_instance != null && Volatile.Read(ref s_instance._pending) != 0 && waited < timeout; waited += TimeSpan.FromMilliseconds(50))
                await Task.Delay(50);
        }

        /// <remarks>Read into native memory, as exports are written from it: the GC heap is every app's.</remarks>
        private unsafe void Import(int context, string name, string path)
        {
            byte* image = null;
            int length;
            _writing.Wait();
            BeginOwnIo(path);
            try
            {
                if (!File.Exists(path))
                    return;
                using FileStream input = File.OpenRead(path);
                if (input.Length is 0 or > int.MaxValue)
                    return;
                length = (int)input.Length;
                image = (byte*)System.Runtime.InteropServices.NativeMemory.Alloc((nuint)length);
                input.ReadExactly(new Span<byte>(image, length));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or OutOfMemoryException)
            {
                logger.LogWarning("Cannot read {Path}: {Message}", path, e.Message);
                System.Runtime.InteropServices.NativeMemory.Free(image);
                return;
            }
            finally
            {
                t_ownIo = false;
                _writing.Release();
            }
            int methods = Nucleus.ImportCode(context, name, image, length);
            System.Runtime.InteropServices.NativeMemory.Free(image);
            if (methods < 0)
                logger.LogInformation("{Path} not used ({Reason})", path, methods == -1 ? "refused by the engine" : "caching is off");
            else
                logger.LogDebug("{Path}: {Count} methods", path, methods);
        }

        private bool Export(int context, int scope, bool ifChanged, string path)
        {
            Nucleus.CodeImage image = Nucleus.ExportCode(context, scope, ifChanged);
            return image != null && Write(path, image);
        }

        /// <remarks>
        /// Written under a temporary name and renamed over <paramref name="path"/>, so an app starting meanwhile reads the
        /// previous image whole, not this one half written (Tech-Debt E39). An interrupted write leaves only the temporary
        /// file. Frees the image.
        /// </remarks>
        private bool Write(string path, Nucleus.CodeImage image)
        {
            using Nucleus.CodeImage owned = image;
            _writing.Wait();
            BeginOwnIo(path);
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path));
                string written = path + ".new";
                using (FileStream output = File.Create(written))
                    output.Write(image.Bytes);
                File.Move(written, path, overwrite: true);
                logger.Log(path.StartsWith(AppDirectory, StringComparison.Ordinal) ? LogLevel.Debug : LogLevel.Information,
                    "Wrote {Path} ({Size} KiB) in {Milliseconds:F0} ms", path, image.Length / 1024,
                    System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning("Cannot write {Path}: {Message}", path, e.Message);
                return false;
            }
            finally
            {
                t_ownIo = false;
                _writing.Release();
            }
        }

        /// <summary>Marks this thread's cache I/O as the host's; logs when the stack scan would have named an app (C35's trap).</summary>
        private void BeginOwnIo(string path)
        {
            if (App.Current == null && App.CurrentId is var attributed and not 0)
                logger.LogInformation("{Path}: the calling thread's stack names app context {Context}; the cache's own I/O goes ahead", path, attributed);
            t_ownIo = true;
        }

        private async Task TrainAsync()
        {
            await Task.Delay(TrainingSettle);
            bool written = Export(SharedContext, ScopeAll, ifChanged: false, BootFile);
            logger.LogInformation(written ? "Wrote the boot image's code cache to {Path}" : "No code to write to {Path}", BootFile);
            power.Request(PowerAction.PowerOff);
        }
    }
}
