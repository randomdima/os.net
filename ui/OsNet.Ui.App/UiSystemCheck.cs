using OsNet.Ui.Platform;
using OsNet.Ui.Vulkan;

namespace OsNet.Ui.App;

/// <summary>
/// The startup check of what an app's UI needs from the machine (Cross-Platform-Plan.md §9): a display (the platform's own
/// requirements), the fonts, and Vulkan with a GPU the renderer can use. What is missing is printed with how to get it,
/// for the OS and Linux distribution this runs on; with OSNET_UI_CHECK=1, everything found is printed too. os.net is the
/// system the UI is built for, and is not checked.
/// </summary>
public static class UiSystemCheck
{
    /// <summary>What the check allows: a window (or the screen), and Vulkan to draw with.</summary>
    public readonly record struct Result(bool Display, bool Vulkan);

    public static Result Run(string app, bool display = true)
    {
        if (AppContext.GetData(UiPlatform.OsNetSystemData) != null)
            return new Result(true, true);
        List<UiRequirement> displayNeeds = display ? DisplayRequirements() : [];
        UiSurface surface = display ? SurfaceOf(UiHost.DesktopPlatform) : null;
        List<UiRequirement> drawNeeds = [Fonts(UiHost.DefaultFonts), .. Evaluate(VulkanSupport.Probe(surface), surface != null, OperatingSystem.IsWindows(), LinuxPackages.Current)];
        bool verbose = Environment.GetEnvironmentVariable("OSNET_UI_CHECK") == "1";
        foreach (UiRequirement need in displayNeeds.Concat(drawNeeds))
        {
            if (need.State != UiRequirementState.Met)
                Console.WriteLine($"{app}: {(need.State == UiRequirementState.Missing ? "missing" : "warning")}: {need.What}: {need.Found}{(need.Fix != null ? "; to fix, " + need.Fix : "")}");
            else if (verbose)
                Console.WriteLine($"{app}: found {need.What}: {need.Found}");
        }
        return new Result(displayNeeds.All(n => n.State != UiRequirementState.Missing), drawNeeds.All(n => n.State != UiRequirementState.Missing));
    }

    private static List<UiRequirement> DisplayRequirements()
    {
        if (UiHost.DesktopPlatform == null)
        {
            bool x11 = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"));
            return
            [
                new UiRequirement("a Wayland session", UiRequirementState.Missing,
                    x11 ? "this is an X11 session, which the app does not support yet" : "no desktop session (WAYLAND_DISPLAY is not set)",
                    x11 ? "log out, and choose a Wayland session on the login screen (GNOME's default, or \"Plasma (Wayland)\")"
                        : "run the app from a terminal of a Wayland desktop session"),
            ];
        }
        using UiPlatform platform = UiHost.CreatePlatform(out string reason);
        return platform == null
            ? [new UiRequirement("the display platform", UiRequirementState.Missing, reason, "unpack the whole archive: every file must stay beside the app")]
            : [.. platform.Check()];
    }

    private static UiSurface SurfaceOf(string platform) => platform switch
    {
        "Wayland" => UiSurface.Wayland(0, 0),
        "Win32" => UiSurface.Win32(0, 0),
        _ => null,
    };

    public static UiRequirement Fonts(string directory)
        => Directory.Exists(directory) && Directory.EnumerateFiles(directory, "*.ttf").Any()
            ? UiRequirement.Met("fonts", directory)
            : new UiRequirement("fonts", UiRequirementState.Missing, $"no fonts in {directory}", "unpack the whole archive: the fonts folder must stay beside the app");

    /// <summary>What <paramref name="support"/> means for the renderer, with fixes for Windows or the Linux <paramref name="family"/>.</summary>
    public static List<UiRequirement> Evaluate(VulkanSupport support, bool present, bool windows, LinuxPackages.Family family)
    {
        string driver = windows
            ? "install the current graphics driver from your GPU's maker (AMD, NVIDIA or Intel); it brings Vulkan"
            : LinuxPackages.Install("vulkan-driver", family) + " (for NVIDIA, install NVIDIA's driver)";
        if (!support.LoaderFound)
        {
            return [new UiRequirement("Vulkan", UiRequirementState.Missing, $"{VulkanSupport.LoaderName} is not installed",
                windows ? driver : LinuxPackages.Install("vulkan-loader", family) + ", and your GPU's Vulkan driver")];
        }
        if (support.Problem != null)
            return [new UiRequirement("Vulkan", UiRequirementState.Missing, support.Problem, driver)];
        var needs = new List<UiRequirement>();
        string update = windows ? driver : LinuxPackages.Install("vulkan-loader", family).Replace("install it", "update it");
        if (!support.LoaderVulkan13)
            needs.Add(new UiRequirement("Vulkan 1.3", UiRequirementState.Missing, $"the Vulkan loader is {support.LoaderVersionText}", update));
        else
            needs.Add(UiRequirement.Met("Vulkan", support.LoaderVersionText));
        if (support.MissingExtensions.Count > 0)
            needs.Add(new UiRequirement("Vulkan for windows", UiRequirementState.Missing, $"the loader lacks {string.Join(", ", support.MissingExtensions)}", update));
        VulkanGpu gpu = support.Gpus.Where(g => g.Usable(present)).OrderBy(g => g.Software).FirstOrDefault();
        if (support.Gpus.Count == 0)
            needs.Add(new UiRequirement("a GPU", UiRequirementState.Missing, "Vulkan finds no GPU: no Vulkan driver is installed", driver));
        else if (gpu == null)
        {
            string reasons = string.Join("; ", support.Gpus.Select(g => $"{g.Name}: {Lacks(g, present)}"));
            needs.Add(new UiRequirement("a GPU", UiRequirementState.Missing, "no GPU can draw the UI (" + reasons + ")", driver.Replace("install the current", "update to the current")));
        }
        else if (gpu.Software)
            needs.Add(new UiRequirement("a GPU", UiRequirementState.Warning, $"only {gpu.Name}, which draws on the CPU: slow", driver));
        else
            needs.Add(UiRequirement.Met("a GPU", $"{gpu.Name} (Vulkan {gpu.Version})"));
        return needs;
    }

    private static string Lacks(VulkanGpu gpu, bool present)
    {
        var lacks = new List<string>();
        if (!gpu.Vulkan13)
            lacks.Add($"Vulkan {gpu.Version}, 1.3 is needed");
        else if (!gpu.DynamicRendering || !gpu.Synchronization2)
            lacks.Add("no dynamic rendering or synchronization2");
        if (!gpu.Graphics)
            lacks.Add("no graphics queue");
        if (present && !gpu.Swapchain)
            lacks.Add("no swapchain");
        return string.Join(", ", lacks);
    }
}
