using System.IO;
using OsNet.Devices;
using OsNet.Drivers.Display;
using OsNet.Drivers.Virtio;

namespace OsNet.Host
{
    internal sealed partial class GpuCommands
    {
        public static void DisplayHelp(TextWriter output)
        {
            output.WriteLine("  display     the screen's display: what its EDID says (name, size, every timing and rate, what arrived), the mode shown, the scale");
            output.WriteLine("  display scale auto|PERCENT   the UI's scale, 100-400 in steps of 25 (auto: from the display's size)");
            output.WriteLine("  display save PATH            the EDID's bytes as they arrived, to a file (they hold the monitor's serial number: never commit one)");
        }

        /// <summary>The shell's <c>display</c>: the monitor and everything its EDID offers, the mode shown and the scale; or <c>display scale</c>, <c>display save</c>.</summary>
        public void Display(string argument, TextWriter output)
        {
            var settings = (DisplaySettingsService)services.GetService(typeof(DisplaySettingsService));
            string[] words = argument.Split(' ', System.StringSplitOptions.RemoveEmptyEntries);
            if (words is ["save", var path])
            {
                byte[] edid = EdidBytes();
                File.WriteAllBytes(path, edid);
                output.WriteLine($"display: {edid.Length} bytes of EDID written to {path}");
                return;
            }
            if (words is ["scale", var value])
            {
                if (!DisplaySettingsService.TryParse(value, out int percent) || !settings.SetScale(percent))
                {
                    output.WriteLine($"display: not a scale: {value} (auto, or {IDisplaySettings.MinimumPercent}-{IDisplaySettings.MaximumPercent} in steps of {IDisplaySettings.StepPercent})");
                    return;
                }
            }
            else if (words.Length != 0)
            {
                output.WriteLine("display: usage: display [scale auto|PERCENT | save PATH]");
                return;
            }
            var screen = (ScreenService)services.GetService(typeof(ScreenService));
            EdidInfo monitor = screen.Monitor;
            (int width, int height) = screen.Mode;
            output.WriteLine(monitor != null ? $"  monitor: {monitor.Describe()}" : "  monitor: no EDID");
            if (monitor != null)
            {
                foreach (string line in monitor.DescribeAll())
                    output.WriteLine("  " + line);
            }
            output.WriteLine(width > 0 ? $"  mode: {width}x{height} at {screen.RefreshMillihertz / 1000.0:F3} Hz, the one mode os.net shows (the firmware's: no mode is set)" : "  mode: no screen to lend (no GPU display)");
            DisplayIdentity identity = monitor?.Identity();
            string density = identity is { WidthMillimetres: > 0, HeightMillimetres: > 0 } && width > 0
                ? $"{Edid.Dpi(width, height, identity.WidthMillimetres, identity.HeightMillimetres):F0} dpi at this mode"
                : "no density (the display gives no size)";
            output.WriteLine($"  scale: {DisplaySettingsService.Describe(settings.ScalePercent)}" +
                (settings.ScalePercent == IDisplaySettings.Auto ? $", the UI's own ratio for {density}" : $"; {density}"));
        }

        /// <summary>The EDID as it arrived: virtio-gpu's for its scanout, else the firmware's (the nucleus's copy of Limine's).</summary>
        private byte[] EdidBytes()
            => services.GetService(typeof(VirtioGpu)) is VirtioGpu { HasEdid: true } gpu ? gpu.GetEdid(gpu.Scanout?.Index ?? 0) : FirmwareFramebuffer.ReadEdid();
    }
}
