# 4-apps' build: the apps, the system UI on Native Blazor's packages, and the samples; the GPU references.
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
# Native Blazor (the UI engine, a project of its own) as packages, from NuGet.config's source: the version
# Directory.Build.props pins, rebuilt here when a pack there replaces it (NATIVE_BLAZOR_PACKAGES).
NATIVE_BLAZOR_VERSION := $(shell sed -n 's:.*<NativeBlazorVersion>\(.*\)</NativeBlazorVersion>.*:\1:p' Directory.Build.props)
NATIVE_BLAZOR_PACKAGES ?= ../native-blazor/build/packages
NATIVE_BLAZOR_PACKED = $(wildcard $(NATIVE_BLAZOR_PACKAGES)/$(1).$(NATIVE_BLAZOR_VERSION).nupkg)
# Its sample apps, published, and its reference pages (4-apps/ui/samples): the viewer (htmlview) with the engine's
# assemblies beside it, the apps on the UI host (Components-Plan.md U4), the Razor ones (ASP.NET apps: Components comes
# with the shared framework's closure). The disk has the fonts beside the apps (/disk/apps/fonts) and the pages in /disk/pages.
NB_SAMPLES := $(BUILD)/bin/Samples/$(CONFIG)/net11.0
HTMLVIEW_DIR := $(NB_SAMPLES)/apps/HtmlView
HTMLVIEW_DLL := $(HTMLVIEW_DIR)/htmlview.dll
SETTINGS_DLL := $(NB_SAMPLES)/apps/Settings/settings.dll
TASKLIST_DLL := $(NB_SAMPLES)/apps/TaskList/tasklist.dll
RAZORTASKS_DLL := $(NB_SAMPLES)/apps/RazorTasks/razortasks.dll
RAZORSETTINGS_DLL := $(NB_SAMPLES)/apps/RazorSettings/razorsettings.dll
UIDEMO_DLL := $(NB_SAMPLES)/apps/UiDemo/uidemo.dll
UI_FONTS := $(addprefix $(HTMLVIEW_DIR)/fonts/,LiberationSans-Regular.ttf LiberationSans-Bold.ttf LiberationSans-Italic.ttf LiberationSans-BoldItalic.ttf LiberationMono-Regular.ttf LICENSE)
UI_PAGES_DIR := $(NB_SAMPLES)/pages
# Native Blazor's platform for os.net, found by name beside the apps.
OSNET_PLATFORM_DLL := $(BUILD)/bin/NativeBlazor.Platform.OsNet/$(CONFIG)/net11.0/NativeBlazor.Platform.OsNet.dll
DISK_UI_DLLS := $(addprefix $(HTMLVIEW_DIR)/,NativeBlazor.dll NativeBlazor.Text.dll NativeBlazor.Vulkan.dll NativeBlazor.App.dll NativeBlazor.Platform.dll) \
    $(NB_SAMPLES)/apps/RazorTasks/NativeBlazor.Components.dll $(OSNET_PLATFORM_DLL)
# The system UI (System-UI-Plan.md U5).
DESKTOP_DLL := $(BUILD)/bin/Desktop/$(CONFIG)/net11.0/desktop.dll
VULKAN_SAMPLE_SOURCES := $(wildcard 4-apps/common/Vulkan/*.cs 4-apps/common/Vulkan/*.targets 4-apps/graphics/compute/VulkanCompute/*.cs 4-apps/graphics/compute/VulkanCompute/*.csproj 4-apps/graphics/compute/VulkanCompute/*.comp) 4-apps/common/Vulkan/spirv-cs.py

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

$(HTTPD_DLL): $(wildcard 4-apps/web/Httpd/*.cs 4-apps/web/Httpd/*.csproj)
	dotnet build 4-apps/web/Httpd -c $(CONFIG) --nologo -v q

GENERATOR_SOURCES := $(wildcard 4-apps/common/OsNet.Generators/*.cs 4-apps/common/OsNet.Generators/*.csproj)

$(GREETING_DLL): $(wildcard 4-apps/ipc/Greeting/*.cs 4-apps/ipc/Greeting/*.csproj) $(GENERATOR_SOURCES) $(OSNET_FRAMEWORK_SOURCES)
	dotnet build 4-apps/ipc/Greeting -c $(CONFIG) --nologo -v q

$(GREETSERVER_DLL): $(wildcard 4-apps/ipc/GreetServer/*.cs 4-apps/ipc/GreetServer/*.csproj) $(GREETING_DLL)
	dotnet build 4-apps/ipc/GreetServer -c $(CONFIG) --nologo -v q

$(GREETCLIENT_DLL): $(wildcard 4-apps/ipc/GreetClient/*.cs 4-apps/ipc/GreetClient/*.csproj) $(GREETING_DLL)
	dotnet build 4-apps/ipc/GreetClient -c $(CONFIG) --nologo -v q

$(HOSTILE_DLL): $(wildcard 4-apps/ipc/tests/Hostile/*.cs 4-apps/ipc/tests/Hostile/*.csproj) $(GREETING_DLL)
	dotnet build 4-apps/ipc/tests/Hostile -c $(CONFIG) --nologo -v q

$(VKCOMPUTE_DLL) $(VORTICE_DLL) &: $(VULKAN_SAMPLE_SOURCES)
	dotnet build 4-apps/graphics/compute/VulkanCompute -c $(CONFIG) --nologo -v q

$(MANDELBROT_DLL): $(wildcard 4-apps/graphics/compute/Mandelbrot/*.cs 4-apps/graphics/compute/Mandelbrot/*.csproj) $(VULKAN_SAMPLE_SOURCES) $(OSNET_FRAMEWORK_SOURCES)
	dotnet build 4-apps/graphics/compute/Mandelbrot -c $(CONFIG) --nologo -v q

$(TEXT3D_DLL): $(wildcard 4-apps/graphics/compute/Text3D/*.cs 4-apps/graphics/compute/Text3D/*.csproj 4-apps/graphics/compute/Text3D/*.comp) $(VULKAN_SAMPLE_SOURCES) $(OSNET_FRAMEWORK_SOURCES)
	dotnet build 4-apps/graphics/compute/Text3D -c $(CONFIG) --nologo -v q

$(TRIANGLE_DLL): $(wildcard 4-apps/graphics/raster/Triangle/*.cs 4-apps/graphics/raster/Triangle/*.csproj 4-apps/graphics/raster/Triangle/*) $(VULKAN_SAMPLE_SOURCES) $(OSNET_FRAMEWORK_SOURCES)
	dotnet build 4-apps/graphics/raster/Triangle -c $(CONFIG) --nologo -v q

$(CUBES_DLL): $(wildcard 4-apps/graphics/raster/Cubes/*.cs 4-apps/graphics/raster/Cubes/*.csproj 4-apps/graphics/raster/Cubes/*) $(VULKAN_SAMPLE_SOURCES) $(OSNET_FRAMEWORK_SOURCES)
	dotnet build 4-apps/graphics/raster/Cubes -c $(CONFIG) --nologo -v q

$(TEXTURES_DLL): $(wildcard 4-apps/graphics/raster/Textures/*.cs 4-apps/graphics/raster/Textures/*.csproj 4-apps/graphics/raster/Textures/*) $(VULKAN_SAMPLE_SOURCES) $(OSNET_FRAMEWORK_SOURCES)
	dotnet build 4-apps/graphics/raster/Textures -c $(CONFIG) --nologo -v q

$(HTMLVIEW_DLL) $(SETTINGS_DLL) $(TASKLIST_DLL) $(RAZORTASKS_DLL) $(RAZORSETTINGS_DLL) $(UIDEMO_DLL) $(UI_FONTS) $(filter-out $(OSNET_PLATFORM_DLL),$(DISK_UI_DLLS)) &: \
        4-apps/ui/samples/Samples.csproj Directory.Build.props NuGet.config $(call NATIVE_BLAZOR_PACKED,NativeBlazor.Samples)
	dotnet build 4-apps/ui/samples -c $(CONFIG) --nologo -v q

$(OSNET_PLATFORM_DLL): $(wildcard 4-apps/ui/platforms/NativeBlazor.Platform.OsNet/*.cs 4-apps/ui/platforms/NativeBlazor.Platform.OsNet/*.csproj) Directory.Build.props $(call NATIVE_BLAZOR_PACKED,NativeBlazor.Platform) $(OSNET_FRAMEWORK_SOURCES)
	dotnet build 4-apps/ui/platforms/NativeBlazor.Platform.OsNet -c $(CONFIG) --nologo -v q

$(DESKTOP_DLL): $(wildcard 4-apps/ui/apps/Desktop/*.cs 4-apps/ui/apps/Desktop/*.razor 4-apps/ui/apps/Desktop/*.csproj) Directory.Build.props $(call NATIVE_BLAZOR_PACKED,NativeBlazor.Components) $(OSNET_FRAMEWORK_SOURCES)
	dotnet build 4-apps/ui/apps/Desktop -c $(CONFIG) --nologo -v q

$(CSC_DLL): $(wildcard 4-apps/dev/Csc/*.cs 4-apps/dev/Csc/*.csproj)
	dotnet build 4-apps/dev/Csc -c $(CONFIG) --nologo -v q -p:RoslynDir=$(ROSLYN_DIR)

$(WEB_DLL): $(wildcard 4-apps/web/Web/*.cs 4-apps/web/Web/*.csproj) $(OSNET_FRAMEWORK_SOURCES)
	dotnet build 4-apps/web/Web -c $(CONFIG) --nologo -v q

$(GENERICHOST_DLL): $(wildcard 4-apps/web/GenericHost/*.cs 4-apps/web/GenericHost/*.csproj) $(OSNET_FRAMEWORK_SOURCES)
	dotnet build 4-apps/web/GenericHost -c $(CONFIG) --nologo -v q

$(CSI_DLL): $(wildcard 4-apps/dev/Csi/*.cs 4-apps/dev/Csi/*.csproj 4-apps/dev/Csc/CSharpCompiler.cs) $(OSNET_FRAMEWORK_SOURCES)
	dotnet build 4-apps/dev/Csi -c $(CONFIG) --nologo -v q -p:RoslynDir=$(ROSLYN_DIR)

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
