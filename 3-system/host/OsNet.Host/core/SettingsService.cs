using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using OsNet.Apps;

namespace OsNet.Host
{
    /// <summary>
    /// Reads the settings store's file once the disk is mounted (it starts after <see cref="StorageService"/>), and keeps
    /// the typed contracts and the store one: a change of <c>display.scale</c> or <c>input.layout</c> in the store applies
    /// to <see cref="DisplaySettingsService"/> and <see cref="InputService"/>, and a change made there is set in the store,
    /// and so persisted.
    /// </summary>
    internal sealed class SettingsService(SettingsStore store, DisplaySettingsService display, InputService input) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            store.Changed = Apply;
            store.Load();
            Apply(SettingKeys.DisplayScale, store.Get(SettingKeys.DisplayScale));
            Apply(SettingKeys.InputLayout, store.Get(SettingKeys.InputLayout));
            display.ScaleSet = percent => Remember(SettingKeys.DisplayScale, percent == OsNet.Devices.IDisplaySettings.Auto ? "auto" : percent.ToString(System.Globalization.CultureInfo.InvariantCulture));
            input.LayoutSet = name => Remember(SettingKeys.InputLayout, name);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            display.ScaleSet = null;
            input.LayoutSet = null;
            store.Changed = null;
            return Task.CompletedTask;
        }

        private void Apply(string key, string value)
        {
            if (key == SettingKeys.DisplayScale && DisplaySettingsService.TryParse(value, out int percent))
                display.SetScale(percent);
            else if (key == SettingKeys.InputLayout && value != null)
                input.SetLayout(value);
        }

        /// <summary>A change made through a typed contract; nothing when the store already says so (one it applied, or a reset to the default).</summary>
        private void Remember(string key, string value)
        {
            if (store.Get(key) != value)
                store.Set(key, value);
        }
    }
}
