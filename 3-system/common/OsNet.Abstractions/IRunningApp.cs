using System;
using System.Threading;
using System.Threading.Tasks;

namespace OsNet.Apps
{
    public enum AppState
    {
        Running,
        /// <summary>Cancelled; its scope is being disposed.</summary>
        Stopping,
        /// <summary>Its scope is disposed; its load context waits until nothing references its code.</summary>
        Unloading,
        /// <summary>Its types, statics and code are reclaimed.</summary>
        Unloaded,
    }

    /// <summary>An app the app manager started.</summary>
    public interface IRunningApp
    {
        /// <summary>Unique for the host's lifetime.</summary>
        int Id { get; }

        string Name { get; }

        string CommandLine { get; }

        /// <summary>Whether it runs isolated: in a type universe of its own, reaching other apps' services by copy (OS-Plan.md §3.11).</summary>
        bool Isolated { get; }

        AppState State { get; }

        /// <summary>When it started, in <see cref="Environment.TickCount64"/> milliseconds.</summary>
        long StartedAt { get; }

        /// <summary>Descriptors it has open (files and sockets).</summary>
        int OpenDescriptors { get; }

        /// <summary>Its standard output and error, if started to capture them (<see cref="AppStartOptions.CaptureOutput"/>); null otherwise.</summary>
        IAppOutput Output { get; }

        /// <summary>The exit code once it ended: from its entry point, or <see cref="IAppManager.Crashed"/>, or <see cref="IAppManager.StoppedExitCode"/>.</summary>
        Task<int> Completion { get; }

        /// <summary>Cancels it, waits for it to end, then disposes its scope: its descriptors close and its exports are revoked.</summary>
        /// <returns>Its exit code.</returns>
        Task<int> StopAsync();
    }

    /// <summary>What an app sees of its own scope (<c>OsNet.Runtime.App.Current</c>).</summary>
    public interface IAppEnvironment
    {
        int Id { get; }

        string Name { get; }

        /// <summary>The directory its main assembly came from, with a trailing slash (<c>AppContext.BaseDirectory</c>).</summary>
        string BaseDirectory { get; }

        /// <summary>Signalled when the app is asked to stop.</summary>
        CancellationToken Stopping { get; }

        /// <summary>The services the app may use: app-facing host services, and those it registered itself.</summary>
        IServiceProvider Services { get; }
    }
}
