using OsNet.Ui.App;
using OsNet.Ui.Platform;
using OsNet.Ui.Vulkan;
using Vortice.Vulkan;

namespace OsNet.Ui.Tests;

/// <summary>The startup check (Cross-Platform-Plan.md §9): what it makes of a machine's Vulkan, and the fixes it names.</summary>
public class SystemCheckTests
{
    private static readonly VulkanGpu Radeon = new("Radeon", new VkVersion(1, 4, 0), Software: false, Graphics: true, Swapchain: true);
    private static readonly VulkanGpu Llvmpipe = Radeon with { Name = "llvmpipe", Software = true };

    private static VulkanSupport Support(params VulkanGpu[] gpus) => new("libvulkan.so.1", new VkVersion(1, 4, 0), [], gpus, null);

    [Fact]
    public void AGpuWithVulkan11OrLaterIsUsed()
    {
        List<UiRequirement> needs = UiSystemCheck.Evaluate(Support(Llvmpipe, Radeon), present: true, windows: false, LinuxPackages.Family.Fedora);
        Assert.All(needs, n => Assert.Equal(UiRequirementState.Met, n.State));
        Assert.Contains(needs, n => n.Found == "Radeon (Vulkan 1.4.0)");
        Assert.Equal(UiRequirementState.Met, UiSystemCheck.Evaluate(Support(Radeon with { Api = new VkVersion(1, 1, 128) }), true, false, LinuxPackages.Family.Fedora)[^1].State);
    }

    [Fact]
    public void NoLoaderNamesThePackagesForTheDistribution()
    {
        var none = new VulkanSupport(null, default, [], [], null);
        UiRequirement fedora = Assert.Single(UiSystemCheck.Evaluate(none, true, false, LinuxPackages.Family.Fedora));
        Assert.Equal(UiRequirementState.Missing, fedora.State);
        Assert.Contains("sudo dnf install vulkan-loader", fedora.Fix);
        Assert.Contains("sudo apt install libvulkan1", UiSystemCheck.Evaluate(none, true, false, LinuxPackages.Family.Debian)[0].Fix);
        Assert.Contains("graphics driver", UiSystemCheck.Evaluate(none, true, true, LinuxPackages.Family.Unknown)[0].Fix);
    }

    [Fact]
    public void NoGpuOrAnOldOneIsMissingAndSoftwareOnlyAWarning()
    {
        UiRequirement noGpu = UiSystemCheck.Evaluate(Support(), true, false, LinuxPackages.Family.Arch)[^1];
        Assert.Equal(UiRequirementState.Missing, noGpu.State);
        Assert.Contains("sudo pacman -S vulkan-radeon vulkan-intel", noGpu.Fix);
        UiRequirement old = UiSystemCheck.Evaluate(Support(Radeon with { Api = new VkVersion(1, 0, 61) }), true, false, LinuxPackages.Family.Fedora)[^1];
        Assert.Equal(UiRequirementState.Missing, old.State);
        Assert.Contains("Vulkan 1.0.61, 1.1 is needed", old.Found);
        Assert.Equal(UiRequirementState.Warning, UiSystemCheck.Evaluate(Support(Llvmpipe), true, false, LinuxPackages.Family.Fedora)[^1].State);
    }

    [Fact]
    public void AGpuWithoutASwapchainDrawsOnlyOffTheScreen()
    {
        VulkanSupport support = Support(Radeon with { Swapchain = false });
        Assert.Equal(UiRequirementState.Missing, UiSystemCheck.Evaluate(support, present: true, false, LinuxPackages.Family.Fedora)[^1].State);
        Assert.Equal(UiRequirementState.Met, UiSystemCheck.Evaluate(support, present: false, false, LinuxPackages.Family.Fedora)[^1].State);
    }

    [Theory]
    [InlineData("NAME=\"Fedora Linux\"\nID=fedora\n", LinuxPackages.Family.Fedora)]
    [InlineData("ID=ubuntu\nID_LIKE=debian\n", LinuxPackages.Family.Debian)]
    [InlineData("ID=linuxmint\nID_LIKE=\"ubuntu debian\"\n", LinuxPackages.Family.Debian)]
    [InlineData("ID=endeavouros\nID_LIKE=arch\n", LinuxPackages.Family.Arch)]
    [InlineData("ID=\"opensuse-tumbleweed\"\nID_LIKE=\"opensuse suse\"\n", LinuxPackages.Family.Suse)]
    [InlineData("ID=nixos\n", LinuxPackages.Family.Unknown)]
    public void DistributionsAreKnownByTheirOsRelease(string osRelease, LinuxPackages.Family family) => Assert.Equal(family, LinuxPackages.FamilyOf(osRelease));

    [Fact]
    public void AnUnknownDistributionGetsEveryFamilysPackageName()
        => Assert.Equal("install your distribution's package for it (Fedora: libxkbcommon; Debian, Ubuntu: libxkbcommon0; Arch: libxkbcommon)",
            LinuxPackages.Install("xkbcommon", LinuxPackages.Family.Unknown));

    [Fact]
    public void MissingFontsAreMissing()
        => Assert.Equal(UiRequirementState.Missing, UiSystemCheck.Fonts(Path.Combine(Path.GetTempPath(), "no-fonts-here")).State);
}
