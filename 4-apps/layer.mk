# 4-apps' build: the apps, the UI and the samples; window, release, sdk and android; the UI and GPU references.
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
# The UI engine's viewer (UI-Engine-Plan.md U1.9) with the engine's assemblies beside it, the vendored fonts (/disk/fonts)
# and the reference pages (/disk/pages).
HTMLVIEW_DIR := $(BUILD)/bin/HtmlView/$(CONFIG)/net11.0
HTMLVIEW_DLL := $(HTMLVIEW_DIR)/htmlview.dll
DISK_UI_DLLS := $(HTMLVIEW_DIR)/OsNet.Ui.dll $(HTMLVIEW_DIR)/OsNet.Ui.Text.dll $(HTMLVIEW_DIR)/OsNet.Ui.Vulkan.dll $(HTMLVIEW_DIR)/OsNet.Ui.App.dll \
    $(HTMLVIEW_DIR)/OsNet.Ui.Platform.dll $(HTMLVIEW_DIR)/OsNet.Ui.Platform.OsNet.dll \
    $(BUILD)/bin/RazorTasks/$(CONFIG)/net11.0/OsNet.Ui.Components.dll
# Apps on the UI host (Components-Plan.md U4): the engine's assemblies come with htmlview's.
SETTINGS_DLL := $(BUILD)/bin/Settings/$(CONFIG)/net11.0/settings.dll
TASKLIST_DLL := $(BUILD)/bin/TaskList/$(CONFIG)/net11.0/tasklist.dll
# The Razor spike (Components-Plan.md U4.3): an ASP.NET app (Components comes with the shared framework's closure) and the renderer.
RAZORTASKS_DIR := $(BUILD)/bin/RazorTasks/$(CONFIG)/net11.0
RAZORTASKS_DLL := $(RAZORTASKS_DIR)/razortasks.dll
RAZORSETTINGS_DLL := $(BUILD)/bin/RazorSettings/$(CONFIG)/net11.0/razorsettings.dll
# The system UI (System-UI-Plan.md U5).
DESKTOP_DLL := $(BUILD)/bin/Desktop/$(CONFIG)/net11.0/desktop.dll
UIDEMO_DLL := $(BUILD)/bin/UiDemo/$(CONFIG)/net11.0/uidemo.dll
UI_SOURCES := $(shell find 4-apps/ui/engine 4-apps/ui/framework 4-apps/ui/platforms -name '*.cs' -o -name '*.csproj' -o -name '*.vert' -o -name '*.frag' \
    -o -name '*.glsl' -o -name properties.txt)
UI_FONTS := $(wildcard 4-apps/ui/engine/fonts/*.ttf)
UI_PAGES := $(wildcard 4-apps/ui/tests/reference/pages/*.html) $(wildcard 4-apps/ui/tests/motion/*.html)
UI_PAGE_IMAGES := $(wildcard 4-apps/ui/tests/reference/pages/*.png)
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

$(HTMLVIEW_DLL): $(wildcard 4-apps/ui/apps/HtmlView/*.cs 4-apps/ui/apps/HtmlView/*.csproj) $(UI_SOURCES) $(VULKAN_SAMPLE_SOURCES) $(OSNET_FRAMEWORK_SOURCES)
	dotnet build 4-apps/ui/apps/HtmlView -c $(CONFIG) --nologo -v q

$(DISK_UI_DLLS): $(HTMLVIEW_DLL) $(RAZORTASKS_DLL) ;

$(SETTINGS_DLL): $(wildcard 4-apps/ui/apps/settings/Settings/*.cs 4-apps/ui/apps/settings/Settings/*.csproj) $(UI_SOURCES) $(VULKAN_SAMPLE_SOURCES) $(OSNET_FRAMEWORK_SOURCES)
	dotnet build 4-apps/ui/apps/settings/Settings -c $(CONFIG) --nologo -v q

$(TASKLIST_DLL): $(wildcard 4-apps/ui/apps/tasks/TaskList/*.cs 4-apps/ui/apps/tasks/TaskList/*.csproj) $(UI_SOURCES) $(VULKAN_SAMPLE_SOURCES) $(OSNET_FRAMEWORK_SOURCES)
	dotnet build 4-apps/ui/apps/tasks/TaskList -c $(CONFIG) --nologo -v q

$(RAZORTASKS_DLL): $(wildcard 4-apps/ui/apps/tasks/RazorTasks/*.cs 4-apps/ui/apps/tasks/RazorTasks/*.razor 4-apps/ui/apps/tasks/RazorTasks/*.csproj) $(UI_SOURCES) $(VULKAN_SAMPLE_SOURCES) $(OSNET_FRAMEWORK_SOURCES)
	dotnet build 4-apps/ui/apps/tasks/RazorTasks -c $(CONFIG) --nologo -v q

$(RAZORSETTINGS_DLL): $(wildcard 4-apps/ui/apps/settings/RazorSettings/*.cs 4-apps/ui/apps/settings/RazorSettings/*.razor 4-apps/ui/apps/settings/RazorSettings/*.csproj) $(UI_SOURCES) $(VULKAN_SAMPLE_SOURCES) $(OSNET_FRAMEWORK_SOURCES)
	dotnet build 4-apps/ui/apps/settings/RazorSettings -c $(CONFIG) --nologo -v q

$(DESKTOP_DLL): $(wildcard 4-apps/ui/apps/Desktop/*.cs 4-apps/ui/apps/Desktop/*.razor 4-apps/ui/apps/Desktop/*.csproj) $(UI_SOURCES) $(VULKAN_SAMPLE_SOURCES) $(OSNET_FRAMEWORK_SOURCES)
	dotnet build 4-apps/ui/apps/Desktop -c $(CONFIG) --nologo -v q

$(UIDEMO_DLL): $(wildcard 4-apps/ui/apps/UiDemo/*.cs 4-apps/ui/apps/UiDemo/*.razor 4-apps/ui/apps/UiDemo/*.csproj) $(UI_SOURCES) $(VULKAN_SAMPLE_SOURCES) $(OSNET_FRAMEWORK_SOURCES)
	dotnet build 4-apps/ui/apps/UiDemo -c $(CONFIG) --nologo -v q

$(CSC_DLL): $(wildcard 4-apps/dev/Csc/*.cs 4-apps/dev/Csc/*.csproj)
	dotnet build 4-apps/dev/Csc -c $(CONFIG) --nologo -v q -p:RoslynDir=$(ROSLYN_DIR)

$(WEB_DLL): $(wildcard 4-apps/web/Web/*.cs 4-apps/web/Web/*.csproj) $(OSNET_FRAMEWORK_SOURCES)
	dotnet build 4-apps/web/Web -c $(CONFIG) --nologo -v q

$(GENERICHOST_DLL): $(wildcard 4-apps/web/GenericHost/*.cs 4-apps/web/GenericHost/*.csproj) $(OSNET_FRAMEWORK_SOURCES)
	dotnet build 4-apps/web/GenericHost -c $(CONFIG) --nologo -v q

$(CSI_DLL): $(wildcard 4-apps/dev/Csi/*.cs 4-apps/dev/Csi/*.csproj 4-apps/dev/Csc/CSharpCompiler.cs) $(OSNET_FRAMEWORK_SOURCES)
	dotnet build 4-apps/dev/Csi -c $(CONFIG) --nologo -v q -p:RoslynDir=$(ROSLYN_DIR)

# A UI app in a window on this machine's desktop, on stock .NET (Cross-Platform-Plan.md X1, X2): Wayland on Linux,
# Win32 on Windows. APP is its project's name (UiDemo, RazorSettings, RazorTasks, Settings, TaskList, HtmlView), ARGS
# its arguments: `make window APP=HtmlView ARGS="4-apps/ui/tests/reference/pages/08-states.html"`.
APP ?= UiDemo
ARGS ?=
# The folder of APP's project, wherever its slice keeps it.
APP_DIR = $(patsubst %/,%,$(dir $(firstword $(shell git ls-files '*/$(APP)/$(APP).csproj'))))
window:
	dotnet run --project $(APP_DIR) -c $(CONFIG) -- $(ARGS)

# A UI app as customers get it (Cross-Platform-Plan.md §9): one framework-dependent build for Linux and Windows, without
# debug symbols, with its README ($(APP_DIR)/README.md) and the fonts' licence, zipped as build/release/<app>-<date>-<commit>.zip.
RELEASE_NAME = $(shell echo $(APP) | tr A-Z a-z)-$(shell date +%Y-%m-%d)-$(shell git rev-parse --short HEAD)
release:
	rm -rf $(BUILD)/release/$(RELEASE_NAME) $(BUILD)/release/$(RELEASE_NAME).zip
	dotnet publish $(APP_DIR) -c Release -o $(BUILD)/release/$(RELEASE_NAME) -p:DebugType=none -p:DebugSymbols=false -p:StaticWebAssetsEnabled=false
	cp $(APP_DIR)/README.md $(BUILD)/release/$(RELEASE_NAME)/
	cd $(BUILD)/release && zip -qr $(RELEASE_NAME).zip $(RELEASE_NAME)
	@echo "release: $(BUILD)/release/$(RELEASE_NAME).zip"

# The UI SDK for app developers outside this repository (4-apps/ui/framework/sdk/README.md): 4-apps/ui/apps/UiDemo as a standalone project, with the
# UI assemblies and their XML docs, Vortice.Vulkan and the fonts in its lib/ beside an MSBuild import that references them;
# zipped as build/release/osnet-ui-sdk-<date>-<commit>.zip. Doc-comment warnings stay warnings here: the repository's
# builds do not generate docs, so nothing else checks them.
SDK_NAME = osnet-ui-sdk-$(shell date +%Y-%m-%d)-$(shell git rev-parse --short HEAD)
SDK_DIR = $(BUILD)/release/$(SDK_NAME)
SDK_NOWARN = BL0006%3BCS1591%3BCS1573%3BCS1734%3BCS0419%3BCS1574%3BCS1572%3BCS1570%3BCS1571%3BCS1580%3BCS1584%3BCS1587%3BCS1658
sdk:
	rm -rf $(SDK_DIR) $(SDK_DIR).zip $(BUILD)/sdk-publish
	dotnet publish 4-apps/ui/apps/UiDemo -c Release -o $(BUILD)/sdk-publish --nologo -v q -p:DebugType=none -p:DebugSymbols=false \
		-p:StaticWebAssetsEnabled=false -p:GenerateDocumentationFile=true -p:TreatWarningsAsErrors=false "-p:NoWarn=$(SDK_NOWARN)"
	mkdir -p $(SDK_DIR)
	cp -r 4-apps/ui/framework/sdk/. $(SDK_DIR)/
	mv $(SDK_DIR)/template/UiDemo.csproj.template $(SDK_DIR)/UiDemo.csproj
	rmdir $(SDK_DIR)/template
	cp $(BUILD)/sdk-publish/OsNet.Ui*.dll $(BUILD)/sdk-publish/OsNet.Ui*.xml $(BUILD)/sdk-publish/Vortice.Vulkan.dll $(SDK_DIR)/lib/
	cp -r $(BUILD)/sdk-publish/fonts $(SDK_DIR)/lib/
	cp 4-apps/ui/apps/UiDemo/*.cs 4-apps/ui/apps/UiDemo/*.razor $(SDK_DIR)/
	cd $(BUILD)/release && zip -qr $(SDK_NAME).zip $(SDK_NAME)
	@echo "sdk: $(SDK_DIR).zip"

# A UI app as an Android APK (4-apps/ui/platforms/android/AndroidHost): APP's project with the Android platform, the class library trimmed to
# what it uses, arm64, signed with this machine's debug key, as build/release/<app>-<date>-<commit>.apk. Needs the android
# workload and SDK (dev-toolbox README "Android").
ANDROID_HOME ?= $(HOME)/.local/share/android-sdk
android:
	dotnet build 4-apps/ui/platforms/android/AndroidHost -c Release --nologo -v q -p:OsNetApp=$(APP) -p:OsNetAppProject=$(abspath $(APP_DIR))/$(APP).csproj -p:AndroidSdkDirectory=$(ANDROID_HOME)
	mkdir -p $(BUILD)/release
	cp $(BUILD)/bin/AndroidHost-$(APP)/Release/net11.0-android/android-arm64/net.osnet.$(shell echo $(APP) | tr A-Z a-z)-Signed.apk $(BUILD)/release/$(RELEASE_NAME).apk
	@echo "android: $(BUILD)/release/$(RELEASE_NAME).apk"

# The UI engine's tests on stock .NET (UI-Engine-Plan.md §9): its layers, the vendored fonts, the reference set.
ui-test:
	python3 -I 4-apps/ui/engine/tools/gen-entities.py --check
	python3 -I 4-apps/ui/engine/tools/gen-css-properties.py --check
	dotnet test 4-apps/ui/tests/UiTests --nologo -v q

# The UI engine's Chromium references (4-apps/ui/tests/reference/expected): screenshots and geometry of 4-apps/ui/tests/reference/pages, rendered
# with the vendored fonts only. Run on purpose (PAGES="02-text" for some) and look at them before committing; the check
# renders again and reports drift, as after a Chromium update.
PAGES ?=
ui-reference:
	python3 -I 4-apps/ui/tests/tools/ui_reference.py references $(PAGES)

ui-reference-check:
	python3 -I 4-apps/ui/tests/tools/ui_reference.py check $(PAGES)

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
