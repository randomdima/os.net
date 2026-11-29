using System.Runtime.InteropServices;

namespace OsNet.Ui.Platform;

/// <summary>
/// Something an app's UI needs from the machine, as a startup check found it: met, or missing (the app cannot show its UI),
/// or a warning (it can, worse); with what to do about it.
/// </summary>
public sealed record UiRequirement(string What, UiRequirementState State, string Found, string Fix = null)
{
    public static UiRequirement Met(string what, string found) => new UiRequirement(what, UiRequirementState.Met, found);
}

public enum UiRequirementState
{
    Met,
    Warning,
    Missing,
}

/// <summary>
/// The commands that install a Linux library or driver, for the distribution this runs on (by /etc/os-release); the
/// common distributions' package names where it is not one of them.
/// </summary>
public static class LinuxPackages
{
    public enum Family
    {
        Unknown,
        Fedora,
        Debian,
        Arch,
        Suse,
    }

    /// <summary>What the startup checks ask for, by the package each family calls it.</summary>
    private static readonly Dictionary<string, (string Fedora, string Debian, string Arch, string Suse)> s_packages = new()
    {
        ["vulkan-loader"] = ("vulkan-loader", "libvulkan1", "vulkan-icd-loader", "libvulkan1"),
        ["vulkan-driver"] = ("mesa-vulkan-drivers", "mesa-vulkan-drivers", "vulkan-radeon vulkan-intel", "libvulkan_radeon libvulkan_intel"),
        ["wayland-client"] = ("libwayland-client", "libwayland-client0", "wayland", "libwayland-client0"),
        ["xkbcommon"] = ("libxkbcommon", "libxkbcommon0", "libxkbcommon", "libxkbcommon0"),
        ["xcb"] = ("libxcb", "libxcb1", "libxcb", "libxcb1"),
    };

    /// <summary>The family of the distribution an os-release file describes, by its ID and ID_LIKE.</summary>
    public static Family FamilyOf(string osRelease)
    {
        string ids = "";
        foreach (string line in (osRelease ?? "").Split('\n'))
        {
            if (line.StartsWith("ID=", StringComparison.Ordinal) || line.StartsWith("ID_LIKE=", StringComparison.Ordinal))
                ids += " " + line[(line.IndexOf('=') + 1)..].Trim('"', ' ', '\r');
        }
        string[] words = ids.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Any(w => w is "fedora" or "rhel" or "centos"))
            return Family.Fedora;
        if (words.Any(w => w is "debian" or "ubuntu"))
            return Family.Debian;
        if (words.Any(w => w is "arch"))
            return Family.Arch;
        if (words.Any(w => w.StartsWith("opensuse", StringComparison.Ordinal) || w == "suse"))
            return Family.Suse;
        return Family.Unknown;
    }

    /// <summary>This machine's family; unknown off Linux.</summary>
    public static Family Current
    {
        get
        {
            try
            {
                return OperatingSystem.IsLinux() && File.Exists("/etc/os-release") ? FamilyOf(File.ReadAllText("/etc/os-release")) : Family.Unknown;
            }
            catch (IOException)
            {
                return Family.Unknown;
            }
        }
    }

    /// <summary>How to install <paramref name="what"/> (a key of the table) on <paramref name="family"/>.</summary>
    public static string Install(string what, Family family)
    {
        (string fedora, string debian, string arch, string suse) = s_packages[what];
        return family switch
        {
            Family.Fedora => $"install it: sudo dnf install {fedora}",
            Family.Debian => $"install it: sudo apt install {debian}",
            Family.Arch => $"install it: sudo pacman -S {arch}",
            Family.Suse => $"install it: sudo zypper install {suse}",
            _ => $"install your distribution's package for it (Fedora: {fedora}; Debian, Ubuntu: {debian}; Arch: {arch})",
        };
    }

    /// <summary>Whether the shared library <paramref name="name"/> can be loaded.</summary>
    public static bool Loads(string name)
    {
        if (!NativeLibrary.TryLoad(name, out nint handle))
            return false;
        NativeLibrary.Free(handle);
        return true;
    }
}
