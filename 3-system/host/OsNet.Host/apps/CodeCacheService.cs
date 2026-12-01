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
    /// (<c>/disk/cache/shared.jitcache</c>, written once the engine has been quiet a while and when the host stops) and each app's (<c>/disk/cache/apps/NAME.jitcache</c>,
    /// written when it ends). The engine checks what it is given and compiles whatever an image cannot supply; a write that
    /// fails or is cut short costs a later boot that cache, nothing else.
    /// </summary>
    /// <remarks>
    /// <para>With <c>jitcache.train</c> on the kernel command line the host instead writes the shared context's code to
    /// <c>/disk/cache/boot.jitcache</c> once it has started and settled, and powers off: the image build puts that file in
    /// the ramdisk (<c>dotnet build</c>), so the boot itself does not compile what it always compiles.</para>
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
        /// <summary>
        /// How long the engine links and compiles nothing before the shared context's code is written: a machine that then
        /// loses power keeps it (Tech-Debt E26).
        /// </summary>
        private static readonly TimeSpan QuietPeriod = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan QuietCheck = TimeSpan.FromSeconds(5);
        private readonly CancellationTokenSource _quietWritesEnd = new CancellationTokenSource();
        private Task _quietWrites = Task.CompletedTask;

        private static CodeCacheService s_instance;

        /// <summary>Held while a unit is read or written: a read never meets the rename that replaces its file.</summary>
        private readonly SemaphoreSlim _writing = new SemaphoreSlim(1, 1);
        /// <summary>App images read but not yet written.</summary>
        private int _pending;
        private volatile bool _stopping;
        /// <summary>False when <c>/disk/cache</c> cannot be made (no disk, or a read-only one): nothing is read or written.</summary>
        private bool _persists;
        /// <summary>How long stopping waits for app images still being written.</summary>
        private static readonly TimeSpan PendingTimeout = TimeSpan.FromSeconds(60);
        private bool Training => configuration.GetValue<bool>("jitcache:train");

        /// <summary>
        /// A boot running the kernel suites (<c>test</c>) does not read the shared context's file: the suites count what the
        /// shared context compiles (<c>ee.devirt_*</c>, <c>ee.comparers_*</c>), and a reloaded suites boot finds the RAM disk
        /// an earlier suites boot wrote that code to (Remote-Diagnostics-Plan.md A5).
        /// </summary>
        private bool TestBoot => configuration.GetValue<bool>("test");

        public Task StartAsync(CancellationToken cancellationToken)
        {
            s_instance = this;
            _persists = Protect();
            if (Training)
                lifetime.ApplicationStarted.Register(() => _ = Task.Run(TrainAsync));
            else if (_persists)
            {
                if (!TestBoot)
                    Import(SharedContext, "shared", SharedFile);
                _quietWrites = Task.Run(() => WriteWhenQuietAsync(_quietWritesEnd.Token));
            }
            return Task.CompletedTask;
        }

        /// <summary>Writes the shared context's code each time the engine falls quiet after linking or compiling something.</summary>
        private async Task WriteWhenQuietAsync(CancellationToken stopping)
        {
            long seen = Nucleus.CodeActivity(), written = -1, quietSince = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                while (true)
                {
                    await Task.Delay(QuietCheck, stopping);
                    long now = Nucleus.CodeActivity();
                    if (now != seen)
                    {
                        seen = now;
                        quietSince = System.Diagnostics.Stopwatch.GetTimestamp();
                    }
                    else if (now != written && System.Diagnostics.Stopwatch.GetElapsedTime(quietSince) >= QuietPeriod)
                    {
                        written = now;
                        Export(SharedContext, ScopeBeyondBootImage, ifChanged: true, SharedFile);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        /// <summary>Creates the cache directory if need be, and makes it private to the host; false when it cannot.</summary>
        private bool Protect()
        {
            try
            {
                System.IO.Directory.CreateDirectory(AppDirectory);
                System.IO.Directory.CreateDirectory(AppDirectory + "/isolated");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                logger.LogInformation("Code compiled this boot is not kept: cannot create {Path} ({Message})", AppDirectory, e.Message);
                return false;
            }
            files.MayEnterPrivate = static () => App.CurrentId == 0;
            if (files.Resolve(Directory, out _) is { } directory)
                files.MakePrivate(directory);
            return true;
        }

        /// <summary>The host is stopping, perhaps to power off: the shared code compiled since boot goes to the disk first.</summary>
        public async Task StopAsync(CancellationToken cancellationToken)
        {
            _stopping = true;
            _quietWritesEnd.Cancel();
            await _quietWrites;
            for (var waited = TimeSpan.Zero; Volatile.Read(ref _pending) != 0 && waited < PendingTimeout; waited += TimeSpan.FromMilliseconds(50))
                await Task.Delay(50);
            if (_persists && !Training)
                Export(SharedContext, ScopeBeyondBootImage, ifChanged: true, SharedFile);
        }

        /// <summary>Before app <paramref name="name"/> runs in context <paramref name="context"/>: its code from an earlier run.</summary>
        /// <remarks>Read outside the caller, which may be an app starting another: the cache is the host's.</remarks>
        public static void BeforeApp(string name, int context)
        {
            if (s_instance is not { _persists: true } service)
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
            if (s_instance is not { _persists: true, Training: false, _stopping: false } service)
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
            int length = -1;
            FileStream input = null;
            _writing.Wait();
            try
            {
                if (!File.Exists(path))
                    return;
                input = File.OpenRead(path);
                if (input.Length is 0 or > int.MaxValue)
                    return;
                length = (int)input.Length;
                image = (byte*)System.Runtime.InteropServices.NativeMemory.Alloc((nuint)length);
                input.ReadExactly(new Span<byte>(image, length));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or OutOfMemoryException)
            {
                // E39's trap: a short read names the length the file had when opened and how far the read got.
                logger.LogWarning("Cannot read {Path}: {Message} ({Length} bytes at open, read to {Position}, {Now} now)", path, e.Message,
                    length, input?.Position ?? -1, File.Exists(path) ? new FileInfo(path).Length : -1);
                System.Runtime.InteropServices.NativeMemory.Free(image);
                return;
            }
            finally
            {
                input?.Dispose();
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
                _writing.Release();
            }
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
