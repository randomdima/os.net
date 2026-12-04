using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using OsNet.Devices;

namespace OsNet.Host
{
    /// <summary>
    /// <see cref="IDisplaySettings"/>: the display's scale, from configuration (<c>Display:Scale</c>: <c>auto</c> or a
    /// percentage; <see cref="IDisplaySettings.DefaultPercent"/> without one) until the settings store, the shell or an app
    /// sets it. The settings store keeps it (<c>display.scale</c>): it applies a persisted value once the disk is mounted,
    /// and persists each change through <see cref="ScaleSet"/>.
    /// </summary>
    internal sealed class DisplaySettingsService : IDisplaySettings
    {
        private readonly Lock _lock = new Lock();
        private int _percent = IDisplaySettings.DefaultPercent;
        private long _version;
        private TaskCompletionSource _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly Action<string> _log;
        private readonly Func<IScreen> _screen;

        /// <param name="configured">Configuration's <c>Display:Scale</c>; the default when unset or not a scale (logged).</param>
        /// <param name="log">A line to the nucleus log, in the host.</param>
        /// <param name="screen">The screen whose display <see cref="IDisplaySettings.Auto"/> follows; null for none.</param>
        public DisplaySettingsService(string configured, Action<string> log, Func<IScreen> screen = null)
        {
            _log = log;
            _screen = screen ?? (() => null);
            if (configured != null && !(TryParse(configured, out int percent) && SetScale(percent)))
                _log($"display: Display:Scale={configured} is not auto or {IDisplaySettings.MinimumPercent}-{IDisplaySettings.MaximumPercent} in steps of {IDisplaySettings.StepPercent}: {Describe(ScalePercent)}");
        }

        public int ScalePercent => Volatile.Read(ref _percent);

        /// <summary>The host's: called after each change, outside the lock, with the new scale (the settings store's bridge).</summary>
        public Action<int> ScaleSet { get; set; }

        public long Version => Interlocked.Read(ref _version);

        public float Ratio
            => ScalePercent is var percent and > IDisplaySettings.Auto ? percent / 100f
               : _screen() is { Mode: { Width: > 0 } mode, Display: { } display } ? AutoRatio(mode.Width, mode.Height, display.WidthMillimetres, display.HeightMillimetres) : 1;

        /// <summary>
        /// Blazor Native's ratio for a display (<c>UiDisplay.RatioFor</c>, its HiDPI-Plan §3.2), repeated here for the system's
        /// own drawings: the density against CSS's 96 dpi, 2 % allowance for an EDID's whole centimetres, rounded down to a
        /// quarter, 1–4; 1 for no size, an aspect ratio in place of a size, a size not the shape of the pixels (by more than
        /// 1.2), or above 600 dpi. The UI's own ratio stays the engine's: a change there is to be made here too.
        /// </summary>
        public static float AutoRatio(int width, int height, int widthMillimetres, int heightMillimetres)
        {
            if (width <= 0 || height <= 0 || widthMillimetres <= 0 || heightMillimetres <= 0)
                return 1;
            for (int unit = 1; unit <= 100; unit *= 10)
            {
                if (widthMillimetres == 16 * unit && (heightMillimetres == 9 * unit || heightMillimetres == 10 * unit))
                    return 1;
            }
            double pixels = width / (double)height, millimetres = widthMillimetres / (double)heightMillimetres;
            if (Math.Max(pixels, millimetres) / Math.Min(pixels, millimetres) > 1.2)
                return 1;
            double dpi = OsNet.Drivers.Display.Edid.Dpi(width, height, widthMillimetres, heightMillimetres);
            if (dpi > 600)
                return 1;
            return Math.Clamp((float)(Math.Floor(dpi / 96 * 1.02 * 4) / 4), 1, 4);
        }

        public static bool IsScale(int percent)
            => percent == IDisplaySettings.Auto
               || (percent is >= IDisplaySettings.MinimumPercent and <= IDisplaySettings.MaximumPercent && percent % IDisplaySettings.StepPercent == 0);

        /// <summary><c>auto</c>, or a whole percentage with or without its sign (<c>150</c>, <c>150%</c>).</summary>
        public static bool TryParse(string text, out int percent)
        {
            text = text.Trim();
            if (string.Equals(text, "auto", StringComparison.OrdinalIgnoreCase))
            {
                percent = IDisplaySettings.Auto;
                return true;
            }
            return int.TryParse(text.TrimEnd('%'), NumberStyles.None, CultureInfo.InvariantCulture, out percent) && percent != IDisplaySettings.Auto && IsScale(percent);
        }

        public static string Describe(int percent) => percent == IDisplaySettings.Auto ? "auto" : $"{percent} %";

        public bool SetScale(int percent)
        {
            if (!IsScale(percent))
                return false;
            TaskCompletionSource previous;
            lock (_lock)
            {
                if (_percent == percent)
                    return true;
                Volatile.Write(ref _percent, percent);
                Interlocked.Increment(ref _version);
                previous = _changed;
                _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            _log($"display: scale {Describe(percent)}");
            previous.TrySetResult();
            ScaleSet?.Invoke(percent);
            return true;
        }

        public Task WaitForChangeAsync(long version, CancellationToken cancellationToken = default)
        {
            Task changed;
            lock (_lock)
                changed = _changed.Task;
            return Version != version ? Task.CompletedTask : changed.WaitAsync(cancellationToken);
        }
    }
}
