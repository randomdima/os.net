using System;
using System.Collections.Generic;

namespace OsNet.Apps
{
    /// <summary>Lists and runs apps: IL assemblies in the ramdisk (<c>/apps</c>) and on the data disk (<c>/disk/apps</c>).</summary>
    /// <remarks>Apps share the caller's domain for now; per-app scopes, stop and unload are P6.</remarks>
    public interface IAppManager
    {
        /// <summary><see cref="Run"/>'s result when there is no such app.</summary>
        const int NotFound = -1;

        /// <summary><see cref="RunImage"/>'s result when the image is invalid or its assembly name is taken.</summary>
        const int InvalidImage = -2;

        /// <summary>The names of the apps, without ".dll".</summary>
        IReadOnlyList<string> List();

        /// <summary>Runs an app's entry point to completion on the calling thread.</summary>
        /// <param name="commandLine">The app's name, then its arguments, separated by spaces (no quoting).</param>
        /// <returns>The app's exit code, 255 if it failed with an exception, or <see cref="NotFound"/>.</returns>
        int Run(string commandLine);

        /// <summary>
        /// Loads the assembly in <paramref name="image"/> and runs its entry point with <paramref name="arguments"/>
        /// (separated by spaces) on the calling thread. Assemblies are never unloaded, so each name runs once.
        /// </summary>
        /// <returns>The app's exit code, or <see cref="InvalidImage"/>.</returns>
        int RunImage(ReadOnlySpan<byte> image, string arguments = "");
    }
}
