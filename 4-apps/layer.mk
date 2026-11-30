# 4-apps' build: the apps, the system UI on Blazor Native's packages, and the samples; the GPU references.
# Included by the root Makefile.

HTTPD_DLL   := $(BUILD)/bin/Httpd/$(CONFIG)/net11.0/httpd.dll

# Two apps sharing a service by reference through a contract assembly (OS-Plan.md §3.11).
GREETSERVER_DLL := $(BUILD)/bin/GreetServer/$(CONFIG)/net11.0/greetserver.dll
GREETCLIENT_DLL := $(BUILD)/bin/GreetClient/$(CONFIG)/net11.0/greetclient.dll
# An untrusted app that misbehaves on purpose, run isolated by the host's tests (OS-Plan.md P9).
HOSTILE_DLL := $(BUILD)/bin/Hostile/$(CONFIG)/net11.0/hostile.dll
# Vulkan through an unmodified binding (GPU-Plan.md V3): compute samples checked against the CPU, and the GPU's Mandelbrot
# zoom and ray-marched 3D text on the screen. Their binding, Vortice.Vulkan, is shared (/disk/shared); their shaders are SPIR-V in their IL.
VKCOMPUTE_DLL := $(BUILD)/bin/VulkanCompute/$(CONFIG)/net11.0/vkcompute.dll
MANDELBROT_DLL := $(BUILD)/bin/Mandelbrot/$(CONFIG)/net11.0/mandelbrot.dll
TEXT3D_DLL := $(BUILD)/bin/Text3D/$(CONFIG)/net11.0/text3d.dll
# Vulkan graphics presented through a swapchain (GPU-Plan.md V4), and depth, instancing and blending (V5). The samples
# share their Vulkan glue as source (4-apps/common/Vulkan).
TRIANGLE_DLL := $(BUILD)/bin/Triangle/$(CONFIG)/net11.0/triangle.dll
CUBES_DLL := $(BUILD)/bin/Cubes/$(CONFIG)/net11.0/cubes.dll
TEXTURES_DLL := $(BUILD)/bin/Textures/$(CONFIG)/net11.0/textures.dll
VORTICE_DLL := $(BUILD)/bin/VulkanCompute/$(CONFIG)/net11.0/Vortice.Vulkan.dll
# Blazor Native's sample apps, published, and its reference pages (4-apps/ui/samples): the viewer (htmlview) with the engine's
# assemblies beside it, the apps on the UI host (Components-Plan.md U4), the Razor ones (ASP.NET apps: Components comes
# with the shared framework's closure). The disk has the fonts beside the apps (/disk/apps/fonts) and the pages in /disk/pages.
BN_SAMPLES := $(BUILD)/bin/Samples/$(CONFIG)/net11.0
HTMLVIEW_DIR := $(BN_SAMPLES)/apps/HtmlView
HTMLVIEW_DLL := $(HTMLVIEW_DIR)/htmlview.dll
SETTINGS_DLL := $(BN_SAMPLES)/apps/Settings/settings.dll
TASKLIST_DLL := $(BN_SAMPLES)/apps/TaskList/tasklist.dll
RAZORTASKS_DLL := $(BN_SAMPLES)/apps/RazorTasks/razortasks.dll
RAZORSETTINGS_DLL := $(BN_SAMPLES)/apps/RazorSettings/razorsettings.dll
UIDEMO_DLL := $(BN_SAMPLES)/apps/UiDemo/uidemo.dll
UI_FONTS := $(addprefix $(HTMLVIEW_DIR)/fonts/,LiberationSans-Regular.ttf LiberationSans-Bold.ttf LiberationSans-Italic.ttf LiberationSans-BoldItalic.ttf LiberationMono-Regular.ttf LICENSE)
UI_PAGES_DIR := $(BN_SAMPLES)/pages
# Blazor Native's platform for os.net, found by name beside the apps.
OSNET_PLATFORM_DLL := $(BUILD)/bin/BlazorNative.Platform.OsNet/$(CONFIG)/net11.0/BlazorNative.Platform.OsNet.dll
DISK_UI_DLLS := $(addprefix $(HTMLVIEW_DIR)/,BlazorNative.dll BlazorNative.Text.dll BlazorNative.Vulkan.dll BlazorNative.App.dll BlazorNative.Platform.dll) \
    $(BN_SAMPLES)/apps/RazorTasks/BlazorNative.Components.dll $(OSNET_PLATFORM_DLL)
# The system UI (System-UI-Plan.md U5).
DESKTOP_DLL := $(BUILD)/bin/Desktop/$(CONFIG)/net11.0/desktop.dll

# Libraries every app shares (/disk/shared): loaded once, into the shared load context.
GREETING_DLL := $(BUILD)/bin/Greeting/$(CONFIG)/net11.0/OsNet.Samples.Greeting.dll
DISK_SHARED_DLLS := $(GREETING_DLL) $(VORTICE_DLL)
# The C# compiler: Roslyn from the SDK global.json selects and its host app, on the data disk. Their reflection
# metadata goes in the image like everyone's: Roslyn formats enums and finds its resources by type name.

ROSLYN_DIR  := $(dir $(realpath $(shell command -v dotnet)))sdk/$(SDK_VERSION)/Roslyn/bincore/
CSC_DLL     := $(BUILD)/bin/Csc/$(CONFIG)/net11.0/csc.dll
CSI_DLL     := $(BUILD)/bin/Csi/$(CONFIG)/net11.0/csi.dll
# ASP.NET Core: a Kestrel app and a Generic Host app on the data disk, with what they reference of the shared framework
# from the SDK installation (DISK_ASPNET_LIST) in /disk/shared/Microsoft.AspNetCore.App, loaded once for every app,
# except what the system host needs to start (HOST_FRAMEWORK, in the ramdisk): the disk is mounted by the host.

WEB_DLL     := $(BUILD)/bin/Web/$(CONFIG)/net11.0/web.dll
GENERICHOST_DLL := $(BUILD)/bin/GenericHost/$(CONFIG)/net11.0/generichost.dll
DISK_ASPNET_DLLS := $(WEB_DLL) $(GENERICHOST_DLL) $(RAZORTASKS_DLL) $(RAZORSETTINGS_DLL) $(DESKTOP_DLL) $(UIDEMO_DLL)
DISK_COMPILER_DLLS := $(CSC_DLL) $(CSI_DLL) $(ROSLYN_DIR)Microsoft.CodeAnalysis.dll $(ROSLYN_DIR)Microsoft.CodeAnalysis.CSharp.dll

# The harness's reference images (4-apps/graphics/tests/reference), rendered by the same app assemblies on stock .NET and the host's
# own Vulkan driver. Run on purpose when a scene changes (SCENES="cubes" for some), and look at the images before
# committing them.
SCENES ?=
gpu-reference: $(TRIANGLE_DLL) $(CUBES_DLL) $(MANDELBROT_DLL) $(TEXT3D_DLL) $(TEXTURES_DLL) $(HTMLVIEW_DLL)
	python3 -I 4-apps/graphics/tests/harness/gpu_harness.py references $(SCENES)

# Makes the last Venus run's measurements (build/gpu-harness/measured.json) the baseline (4-apps/graphics/tests/harness/gpu-baseline.json);
# refuses a run measured while the host was busy, unless FORCE=1.
gpu-baseline:
	python3 -I 4-apps/graphics/tests/harness/gpu_harness.py baseline record
