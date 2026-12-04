using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace OsNet.Apps
{
    /// <summary>
    /// The system's settings (Desktop-Plan.md §3.4, DT6): named text values that every app reads and may change, kept by the
    /// host. A value set is persisted on the data disk (<c>/disk/config/settings.conf</c>) and read back at boot once the
    /// disk is mounted; a value not set is its default, the image definition's <c>config</c> under the same name (the
    /// kernel command line: <c>display.scale=150</c> is the default of <see cref="SettingKeys.DisplayScale"/>), else the
    /// built-in one <see cref="SettingKeys"/> documents. Readers follow changes by <see cref="Version"/> and
    /// <see cref="WaitForChangeAsync"/>, without polling; the host keeps nothing per caller.
    /// </summary>
    /// <remarks>
    /// <para>A key is lowercase words of letters, digits and '-', joined by '.', at most <see cref="MaximumKeyLength"/>
    /// characters; an app's own keys start with its name (<c>calculator.mode</c>). A value is text without control
    /// characters, at most <see cref="MaximumValueLength"/>. The keys <see cref="SettingKeys"/> documents take only the
    /// values it names, in the form it names (<c>"150%"</c> is stored as <c>"150"</c>).</para>
    /// <para>The typed contracts stay, over the same values: <c>IDisplaySettings.SetScale</c> and <c>IInput.SetLayout</c>
    /// set <see cref="SettingKeys.DisplayScale"/> and <see cref="SettingKeys.InputLayout"/>, and setting either key here
    /// applies it there at once.</para>
    /// <para>On a machine whose data disk is a RAM disk (the device's images), a value set lasts until the machine resets.</para>
    /// </remarks>
    public interface ISettingsStore
    {
        const int MaximumKeyLength = 64, MaximumValueLength = 256;

        /// <summary>The value of <paramref name="key"/>: set, else its default; null when it has neither, or is not a key.</summary>
        string Get(string key);

        /// <summary>Every documented key and every key set, by key.</summary>
        IReadOnlyList<Setting> List();

        /// <summary>Sets <paramref name="key"/> and persists it.</summary>
        /// <returns>False, and nothing changed, for a name that is not a key or a value a documented key does not take.</returns>
        bool Set(string key, string value);

        /// <summary>Forgets the value set for <paramref name="key"/>, which goes back to its default; false if it is not a key.</summary>
        bool Reset(string key);

        /// <summary>Counts the changes to any value.</summary>
        long Version { get; }

        /// <summary>Completes once <see cref="Version"/> is no longer <paramref name="version"/> (at once if it is not).</summary>
        /// <remarks>Waiting rather than an event, as <c>IAppManager.WaitForChangeAsync</c>: the host keeps no delegate of an app's past the wait.</remarks>
        Task WaitForChangeAsync(long version, CancellationToken cancellationToken = default);
    }

    /// <summary>One key of <see cref="ISettingsStore.List"/>.</summary>
    public sealed class Setting
    {
        public string Key { get; init; }

        /// <summary>What <see cref="ISettingsStore.Get"/> gives: set, else <see cref="Default"/>.</summary>
        public string Value { get; init; }

        /// <summary>The image's value, else the built-in one; null for a key with neither.</summary>
        public string Default { get; init; }

        /// <summary>Whether a value is set (and persisted), rather than the default.</summary>
        public bool IsSet { get; init; }
    }

    /// <summary>The settings the system defines (Desktop-Plan.md DT6), each with the values it takes and its built-in default.</summary>
    public static class SettingKeys
    {
        /// <summary>
        /// The display's scale (OS-Plan.md D73): <c>auto</c>, or 100 to 400 in steps of 25 (percent, without the sign).
        /// Built-in default <c>200</c>. The host applies it as <c>IDisplaySettings.ScalePercent</c>.
        /// </summary>
        public const string DisplayScale = "display.scale";

        /// <summary>The keyboard layout, one of <c>IInput.Layouts</c> (<c>us</c>, <c>de</c>). Built-in default <c>us</c>. The host applies it as <c>IInput.Layout</c>.</summary>
        public const string InputLayout = "input.layout";

        /// <summary>The desktop's and its views' colour scheme: <c>dark</c> or <c>light</c>. Built-in default <c>dark</c>. The desktop follows it.</summary>
        public const string DesktopTheme = "desktop.theme";

        /// <summary>
        /// The desktop's and its views' accent colour: <c>sky</c>, <c>indigo</c>, <c>violet</c>, <c>rose</c>, <c>amber</c> or
        /// <c>emerald</c>. Built-in default <c>sky</c>. The desktop follows it.
        /// </summary>
        public const string DesktopAccent = "desktop.accent";

        /// <summary>
        /// How the desktop can be reached from another machine (Desktop-Plan.md §4.6): <c>local</c> (nothing listens),
        /// <c>mirror</c> (a browser shows and drives the live desktop), <c>web</c> (a browser runs a desktop of its own
        /// against the machine's services) or <c>mirror+web</c>. Built-in default <c>local</c>. Whether a change applies at
        /// once or at the desktop's next start is DT7's.
        /// </summary>
        public const string RemoteMode = "remote.mode";

        /// <summary>The IPv4 address the mirror listens on; <c>0.0.0.0</c>, the built-in default, for every interface.</summary>
        public const string RemoteMirrorAddress = "remote.mirror.address";

        /// <summary>The mirror's TCP port, 1 to 65535. Built-in default <c>8082</c>, beside the admin service's 8081.</summary>
        public const string RemoteMirrorPort = "remote.mirror.port";

        /// <summary>The IPv4 address the web desktop service listens on; <c>0.0.0.0</c>, the built-in default, for every interface.</summary>
        public const string RemoteWebAddress = "remote.web.address";

        /// <summary>The web desktop service's TCP port, 1 to 65535. Built-in default <c>8083</c>.</summary>
        public const string RemoteWebPort = "remote.web.port";
    }
}
