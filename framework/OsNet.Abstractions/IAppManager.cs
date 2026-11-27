using System;
using System.Collections.Generic;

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

        /// <summary>Starts an app on a thread of its own.</summary>
        /// <param name="commandLine">The app's name, then its arguments, separated by spaces (no quoting).</param>
        /// <returns>The running app; null if there is no such app.</returns>
        IRunningApp Start(string commandLine);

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
}
