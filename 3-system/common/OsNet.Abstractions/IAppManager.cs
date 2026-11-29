using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace OsNet.Apps
{
    /// <summary>
    /// Starts, lists and stops apps (OS-Plan.md §3.7): IL assemblies in the ramdisk (<c>/apps</c>) and on the data disk
    /// (<c>/disk/apps</c>). Each runs in a scope of its own: a load context for its assemblies, a cancellation token, the
    /// descriptors it opens and the services it exports; stopping it releases all of them.
    /// </summary>
    public interface IAppManager
    {
        /// <summary><see cref="Run"/>'s result when there is no such app.</summary>
        const int NotFound = -1;

        /// <summary><see cref="RunImage"/>'s result when the image is invalid or its assembly name is taken.</summary>
        const int InvalidImage = -2;

        /// <summary>The exit code of an app that an exception nothing handled ended, on any of its threads.</summary>
        const int Crashed = 255;

        /// <summary>The exit code of an app stopped before it returned.</summary>
        const int StoppedExitCode = 143;

        /// <summary>The names of the apps that can be started, without ".dll".</summary>
        IReadOnlyList<string> List();

        /// <summary>The apps started and not yet unloaded, oldest first.</summary>
        IReadOnlyList<IRunningApp> Running { get; }

        /// <summary>Counts the changes to <see cref="Running"/>: an app started, changed <see cref="IRunningApp.State"/> or ended.</summary>
        long Version { get; }

        /// <summary>Completes once <see cref="Version"/> is no longer <paramref name="version"/> (at once if it is not).</summary>
        /// <remarks>
        /// Waiting rather than an event: the host keeps no delegate of the caller's past the wait, so an app that ends while
        /// it waits (its <paramref name="cancellationToken"/> its stop token) leaves nothing of its code behind.
        /// </remarks>
        Task WaitForChangeAsync(long version, CancellationToken cancellationToken = default);

        /// <summary>Starts an app on a thread of its own.</summary>
        /// <param name="commandLine">The app's name, then its arguments, separated by spaces (no quoting).</param>
        /// <returns>The running app; null if there is no such app.</returns>
        IRunningApp Start(string commandLine);

        /// <summary>Starts an app as <see cref="Start(string)"/> does, its standard output and error as <paramref name="options"/> say.</summary>
        IRunningApp Start(string commandLine, AppStartOptions options);

        /// <summary>Starts an app and waits for it to end.</summary>
        /// <returns>The app's exit code, <see cref="Crashed"/>, or <see cref="NotFound"/>.</returns>
        int Run(string commandLine);

        /// <summary>
        /// Loads the assembly in <paramref name="image"/> into the calling app's load context and runs its entry point with
        /// <paramref name="arguments"/> (separated by spaces) on the calling thread. Its name must be new in that context.
        /// </summary>
        /// <returns>The app's exit code, or <see cref="InvalidImage"/>.</returns>
        int RunImage(ReadOnlySpan<byte> image, string arguments = "");

        /// <summary>The running app with <paramref name="id"/>, or the oldest one named <paramref name="id"/>; null if none.</summary>
        IRunningApp Find(string id);
    }

    /// <summary>How an app is started (<see cref="IAppManager.Start(string, AppStartOptions)"/>).</summary>
    public sealed class AppStartOptions
    {
        /// <summary>
        /// Its standard output and error go to <see cref="IRunningApp.Output"/> (and the serial log) instead of the console,
        /// and its standard input is empty. Otherwise it shares the console, as apps the shell starts do.
        /// </summary>
        public bool CaptureOutput { get; init; }

        /// <summary>Characters of captured output kept: the newest, once more were written.</summary>
        public int OutputCapacity { get; init; } = 64 * 1024;

        /// <summary>Also given each captured write, on the writing app's thread: a shell's view of what it ran.</summary>
        public TextWriter ForwardOutput { get; init; }
    }

    /// <summary>An app's captured standard output and error, as one stream of text (<see cref="AppStartOptions.CaptureOutput"/>).</summary>
    public interface IAppOutput
    {
        /// <summary>Characters written so far: the position after the newest.</summary>
        long Written { get; }

        /// <summary>The position of the oldest character kept.</summary>
        long Oldest { get; }

        /// <summary>The text kept from <paramref name="position"/> (or from <see cref="Oldest"/>, if that is later) to <see cref="Written"/>.</summary>
        string Read(long position);

        /// <summary>Completes once <see cref="Written"/> passes <paramref name="position"/> (at once if it has).</summary>
        Task WaitForOutputAsync(long position, CancellationToken cancellationToken = default);
    }
}
