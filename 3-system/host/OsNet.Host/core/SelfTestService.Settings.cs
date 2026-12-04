using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OsNet.Apps;
using OsNet.Devices;

namespace OsNet.Host
{
    /// <summary>The settings store (Desktop-Plan.md DT6) on the guest's data disk, and its bridge to the typed contracts.</summary>
    internal sealed partial class SelfTestService
    {
        /// <summary>
        /// The test image's <c>display.scale=100</c> is the scale's default; a value set is in the file and wakes a waiter;
        /// the scale and the layout set in the store apply to the typed contracts and the other way round; a store made
        /// afresh over the file reads back what was set, as the next boot does; a reset leaves the defaults applied and the
        /// file without the keys.
        /// </summary>
        private async Task<bool> SettingsStoreKept()
        {
            var store = services.GetRequiredService<SettingsStore>();
            ISettingsStore settings = store;
            var display = services.GetRequiredService<DisplaySettingsService>();
            var input = services.GetRequiredService<InputService>();
            bool defaults = settings.Get(SettingKeys.DisplayScale) == "100" && display.ScalePercent == 100
                && !settings.List().Single(setting => setting.Key == SettingKeys.DisplayScale).IsSet;

            long version = settings.Version;
            Task next = settings.WaitForChangeAsync(version);
            bool waited = !next.IsCompleted;
            bool themeSet = settings.Set(SettingKeys.DesktopTheme, "light");
            bool woke = await Task.WhenAny(next, Task.Delay(5000)) == next;
            bool refused = !settings.Set(SettingKeys.DesktopTheme, "blue") && !settings.Set("Not A Key", "1");

            bool scaleApplied = settings.Set(SettingKeys.DisplayScale, "150%") && display.ScalePercent == 150;
            display.SetScale(125);
            bool scaleRemembered = settings.Get(SettingKeys.DisplayScale) == "125";
            bool layoutApplied = settings.Set(SettingKeys.InputLayout, "de") && input.Layout == "de";
            input.SetLayout("us");
            bool layoutRemembered = settings.Get(SettingKeys.InputLayout) == "us";
            string written = File.ReadAllText(store.Path);

            var again = new SettingsStore(SettingsStore.SystemRules(OsNet.Drivers.Input.KeyboardLayout.Available), _ => null, store.Path, _ => { });
            again.Load();
            bool readBack = again.Get(SettingKeys.DesktopTheme) == "light" && again.Get(SettingKeys.DisplayScale) == "125";

            bool reset = settings.Reset(SettingKeys.DesktopTheme) && settings.Reset(SettingKeys.DisplayScale) && settings.Reset(SettingKeys.InputLayout)
                && display.ScalePercent == 100 && input.Layout == "us" && settings.Get(SettingKeys.DesktopTheme) == "dark";
            string after = File.ReadAllText(store.Path);
            logger.LogInformation("settings: defaults {Defaults}; waited {Waited}, woke {Woke}, refused {Refused}; scale applied {ScaleApplied}, remembered {ScaleRemembered}; " +
                "layout applied {LayoutApplied}, remembered {LayoutRemembered}; read back {ReadBack}; reset {Reset}; the file had {Written} and has {After}",
                defaults, waited, woke, refused, scaleApplied, scaleRemembered, layoutApplied, layoutRemembered, readBack, reset,
                written.Replace("\n", "|"), after.Replace("\n", "|"));
            return defaults && waited && woke && themeSet && refused && scaleApplied && scaleRemembered && layoutApplied && layoutRemembered
                && written.Contains("desktop.theme=light\n") && written.Contains("display.scale=125\n") && written.Contains("input.layout=us\n")
                && readBack && reset && !after.Split('\n').Any(line => line.Length > 0 && line[0] != '#');
        }
    }
}
