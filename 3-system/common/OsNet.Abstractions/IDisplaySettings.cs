using System.Threading;
using System.Threading.Tasks;

namespace OsNet.Devices
{
    /// <summary>
    /// The display's scale, the system's setting every UI follows (as Windows' 150 %): CSS px are this many percent of
    /// the display's px. Set from configuration at boot (<c>Display:Scale</c>, <c>display.scale=150</c> on the kernel command
    /// line), by the shell's <c>display scale</c> and by the system UI's settings. The settings store keeps it as
    /// <c>display.scale</c> (<c>OsNet.Apps.ISettingsStore</c>): a value set there is applied here, and one set here is
    /// persisted there.
    /// </summary>
    /// <remarks>
    /// <see cref="Auto"/> leaves the ratio to the UI engine's own rule over the display's size and resolution
    /// (<see cref="IScreen.Display"/>), so that rule stays in one place: the engine's.
    /// </remarks>
    public interface IDisplaySettings
    {
        /// <summary><see cref="ScalePercent"/>'s value for the display's own ratio.</summary>
        const int Auto = 0;

        const int MinimumPercent = 100, MaximumPercent = 400, StepPercent = 25;

        /// <summary>The scale in percent (100–400, steps of 25), or <see cref="Auto"/>; <see cref="DefaultPercent"/> until something sets it.</summary>
        int ScalePercent { get; }

        /// <summary>The scale with nothing set: the user's choice (2026-12-03), whatever the display.</summary>
        const int DefaultPercent = 200;

        /// <summary>
        /// The device pixel ratio the scale means on the screen now: <see cref="ScalePercent"/> / 100, or for
        /// <see cref="Auto"/> the display's own by Blazor Native's rule (<c>UiDisplay.RatioFor</c>), 1 without a screen or
        /// a size. What the system's own drawings (the pointer) follow.
        /// </summary>
        float Ratio { get; }

        /// <summary>Sets <see cref="ScalePercent"/>; false, and nothing changed, for a value that is neither <see cref="Auto"/> nor a step in range.</summary>
        bool SetScale(int percent);

        /// <summary>Counts the changes to <see cref="ScalePercent"/>.</summary>
        long Version { get; }

        /// <summary>Completes once <see cref="Version"/> is no longer <paramref name="version"/> (at once if it is not).</summary>
        /// <remarks>Waiting rather than an event, as <c>IAppManager.WaitForChangeAsync</c>: the host keeps no delegate of an app's past the wait.</remarks>
        Task WaitForChangeAsync(long version, CancellationToken cancellationToken = default);
    }
}
