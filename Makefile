# os.net build: C# -> IL -> x86_64 object (stock NativeAOT publish: ILC as the boot-image writer)
# -> ELF (ld.lld with the asm shim) -> ISO (Limine).

CONFIG    := Release
BUILD     := build
OUT       := $(BUILD)/kernel
LIMINE    := $(BUILD)/deps/limine
ISO_ROOT  := $(BUILD)/iso_root

# Object file the NativeAOT pipeline produces for the static library (before archiving).
KERNEL_OBJ := $(BUILD)/obj/OsNet.Kernel/$(CONFIG)/net11.0/linux-x64/native/OsNet.Kernel.o
ENTRY_OBJ  := $(OUT)/entry.o
KERNEL_ELF := $(OUT)/osnet-kernel.elf
ISO        := $(BUILD)/osnet.iso
TEST_ISO   := $(BUILD)/osnet-test.iso

RUNTIME_SRC := $(BUILD)/deps/runtime
CS_SOURCES := $(shell find 1-boot 2-runtime -name '*.cs' -o -name '*.csproj' -o -name '*.props') Directory.Build.props global.json

QEMU_TIMEOUT ?= 900
# CPUs QEMU gives the guest (`make test SMP=8`).
SMP ?= 4
# Serial logs of runs on other CPU counts get their own names (build/serial-bios-smp8.log).
SMP_SUFFIX := $(if $(filter-out 4,$(SMP)),-smp$(SMP))
# Kernel command line for `make run*`/`make debug`, e.g. `make run CMDLINE=crash`.
CMDLINE ?=
# `make run GPU=2d`: virtio-vga instead of the standard VGA, for the host's virtio-gpu driver (common/tools/qemu.sh --gpu);
# `GPU=venus`: virtio-gpu-gl with Venus and a host-visible region (GPU-Plan.md V2; KVM, a GL display and a host GPU).
GPU ?=
GPU_OPTION := $(if $(GPU),--gpu=$(GPU))

.PHONY: all iso run run-uefi test test-uefi test-smp test-gcstress host-test venus-protocol system-test system-test-uefi gpu-test venus-test check net-bench debug clean distclean FORCE \
        unit kernel e2e matrix check-fast venus-run venus-kernel gpu-reference gpu-baseline ui-test ui-reference ui-reference-check window release sdk android tree-check

all: iso
iso: $(ISO) $(TEST_ISO)

$(KERNEL_OBJ): $(CS_SOURCES) $(RUNTIME_SRC)/.complete
	dotnet publish 2-runtime/OsNet.Kernel.csproj -c $(CONFIG) -o $(BUILD)/kernel-publish --nologo -v q

$(ENTRY_OBJ): 1-boot/machine/boot/entry.S common/third_party/fonts/terminus/ter-v16n.psf
	@mkdir -p $(OUT)
	clang --target=x86_64-elf -ffreestanding -mno-red-zone -c $< -o $@

# RyuJIT and its native support, from the pinned dotnet/runtime sources (2-runtime/code/jit-native/README.md).
JIT_LIB     := $(BUILD)/native/libosnet-jit.a

$(RUNTIME_SRC)/.complete: common/build/fetch-runtime-sources.sh
	common/build/fetch-runtime-sources.sh $(RUNTIME_SRC)

$(JIT_LIB): $(RUNTIME_SRC)/.complete 2-runtime/code/jit-native/build-native-jit.sh $(wildcard 2-runtime/code/jit-native/*)
	2-runtime/code/jit-native/build-native-jit.sh $(RUNTIME_SRC) $(BUILD)/native

# Upstream's standalone GC and its glue, from the same sources (1-boot/memory/gc-native, OS-Plan.md §3.9).
GC_LIB      := $(BUILD)/native/libosnet-gc.a

$(GC_LIB): $(RUNTIME_SRC)/.complete 1-boot/memory/gc-native/build-native-gc.sh $(wildcard 1-boot/memory/gc-native/*)
	1-boot/memory/gc-native/build-native-gc.sh $(RUNTIME_SRC) $(BUILD)/native

# musl's libm (MIT): the C math functions for RyuJIT's constant folding and app CoreLib's Math imports.
MUSL_SRC := $(BUILD)/deps/musl
LIBM_LIB := $(BUILD)/native/libosnet-m.a

$(MUSL_SRC)/.complete: 2-runtime/code/jit-native/fetch-musl.sh
	2-runtime/code/jit-native/fetch-musl.sh $(MUSL_SRC)

$(LIBM_LIB): $(MUSL_SRC)/.complete 2-runtime/code/jit-native/build-libm.sh
	2-runtime/code/jit-native/build-libm.sh $(MUSL_SRC) $(BUILD)/native

# The kernel's exported functions by name, for binding JIT-compiled app code to the kernel.
EXPORTS_OBJ := $(OUT)/exports.o

$(EXPORTS_OBJ): $(ENTRY_OBJ) $(KERNEL_OBJ) $(LIBM_LIB) 2-runtime/abi/exports/gen-export-table.sh
	2-runtime/abi/exports/gen-export-table.sh $(OUT)/exports.S $(ENTRY_OBJ) $(KERNEL_OBJ) $(LIBM_LIB)
	clang --target=x86_64-elf -c $(OUT)/exports.S -o $@

$(KERNEL_ELF): $(ENTRY_OBJ) $(KERNEL_OBJ) $(EXPORTS_OBJ) $(JIT_LIB) $(GC_LIB) $(LIBM_LIB) 1-boot/machine/boot/linker.ld
	ld.lld -T 1-boot/machine/boot/linker.ld -nostdlib -static --no-pie -z max-page-size=0x1000 --build-id=sha1 \
	       -Map=$(OUT)/kernel.map -o $@ $(ENTRY_OBJ) $(KERNEL_OBJ) $(EXPORTS_OBJ) $(JIT_LIB) $(GC_LIB) $(LIBM_LIB)

# IL apps for the ramdisk (Limine modules): plain IL assemblies, built by the stock SDK.
SMOKE_DLL   := $(BUILD)/bin/Smoke/$(CONFIG)/net11.0/smoke.dll
OBJECTS_DLL := $(BUILD)/bin/Objects/$(CONFIG)/net11.0/objects.dll
HELLO_DLL   := $(BUILD)/bin/Hello/$(CONFIG)/net11.0/hello.dll
THREADS_DLL := $(BUILD)/bin/Threads/$(CONFIG)/net11.0/threads.dll
TASKS_DLL   := $(BUILD)/bin/Tasks/$(CONFIG)/net11.0/tasks.dll
FAULT_DLL   := $(BUILD)/bin/Fault/$(CONFIG)/net11.0/fault.dll
BCL_DLL     := $(BUILD)/bin/Bcl/$(CONFIG)/net11.0/bcl.dll
PRIMES_DLL  := $(BUILD)/bin/Primes/$(CONFIG)/net11.0/primes.dll
NET_DLL     := $(BUILD)/bin/Net/$(CONFIG)/net11.0/net.dll
HTTPD_DLL   := $(BUILD)/bin/Httpd/$(CONFIG)/net11.0/httpd.dll
MISSING_DLL := $(BUILD)/bin/Missing/$(CONFIG)/net11.0/missing.dll
DISKBENCH_DLL := $(BUILD)/bin/DiskBench/$(CONFIG)/net11.0/diskbench.dll
SCHEDBENCH_DLL := $(BUILD)/bin/SchedBench/$(CONFIG)/net11.0/schedbench.dll
RUNTIMEBENCH_DLL := $(BUILD)/bin/RuntimeBench/$(CONFIG)/net11.0/runtimebench.dll
LEAKY_DLL   := $(BUILD)/bin/Leaky/$(CONFIG)/net11.0/leaky.dll
CHURN_DLL   := $(BUILD)/bin/Churn/$(CONFIG)/net11.0/churn.dll
DERIVED_DLL := $(BUILD)/bin/Derived/$(CONFIG)/net11.0/derived.dll
# Apps on the data disk (/disk/apps), not in the ramdisk.
DISKHELLO_DLL := $(BUILD)/bin/DiskHello/$(CONFIG)/net11.0/diskhello.dll
# Prints what the input port delivers (Input-Plan.md I1).
INPUTECHO_DLL := $(BUILD)/bin/InputEcho/$(CONFIG)/net11.0/inputecho.dll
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
DISK_APP_DLLS := $(DISKHELLO_DLL) $(INPUTECHO_DLL) $(GREETSERVER_DLL) $(GREETCLIENT_DLL) $(HOSTILE_DLL) $(VKCOMPUTE_DLL) $(MANDELBROT_DLL) $(TEXT3D_DLL) $(TRIANGLE_DLL) $(CUBES_DLL) $(TEXTURES_DLL) $(HTMLVIEW_DLL) $(SETTINGS_DLL) $(TASKLIST_DLL)
# Libraries every app shares (/disk/shared): loaded once, into the shared load context.
GREETING_DLL := $(BUILD)/bin/Greeting/$(CONFIG)/net11.0/OsNet.Samples.Greeting.dll
DISK_SHARED_DLLS := $(GREETING_DLL) $(VORTICE_DLL)
# The C# compiler: Roslyn from the SDK global.json selects and its host app, on the data disk. Their reflection
# metadata goes in the image like everyone's: Roslyn formats enums and finds its resources by type name.
SDK_VERSION := $(shell dotnet --version)
ROSLYN_DIR  := $(dir $(realpath $(shell command -v dotnet)))sdk/$(SDK_VERSION)/Roslyn/bincore/
CSC_DLL     := $(BUILD)/bin/Csc/$(CONFIG)/net11.0/csc.dll
CSI_DLL     := $(BUILD)/bin/Csi/$(CONFIG)/net11.0/csi.dll
# ASP.NET Core: a Kestrel app and a Generic Host app on the data disk, with what they reference of the shared framework
# from the SDK installation (DISK_ASPNET_LIST) in /disk/shared/Microsoft.AspNetCore.App, loaded once for every app,
# except what the system host needs to start (HOST_FRAMEWORK, in the ramdisk): the disk is mounted by the host.
ASPNET_DIR  := $(dir $(realpath $(shell command -v dotnet)))shared/Microsoft.AspNetCore.App/11.0.0/
# What the system host needs from the shared framework: the closure of Microsoft.Extensions.Hosting beyond the core
# framework, which has only the abstractions. It goes in the ramdisk.
HOST_ASPNET_LIBS := Microsoft.Extensions.Configuration Microsoft.Extensions.Configuration.Binder \
                    Microsoft.Extensions.Configuration.CommandLine Microsoft.Extensions.Configuration.EnvironmentVariables \
                    Microsoft.Extensions.Configuration.FileExtensions Microsoft.Extensions.Configuration.Json \
                    Microsoft.Extensions.Configuration.UserSecrets Microsoft.Extensions.DependencyInjection \
                    Microsoft.Extensions.Diagnostics Microsoft.Extensions.FileProviders.Physical Microsoft.Extensions.FileSystemGlobbing \
                    Microsoft.Extensions.Hosting Microsoft.Extensions.Logging Microsoft.Extensions.Logging.Configuration \
                    Microsoft.Extensions.Logging.Console Microsoft.Extensions.Logging.Debug Microsoft.Extensions.Logging.EventLog \
                    Microsoft.Extensions.Logging.EventSource Microsoft.Extensions.Options.ConfigurationExtensions System.Diagnostics.EventLog
HOST_FRAMEWORK := $(addprefix $(ASPNET_DIR),$(addsuffix .dll,$(HOST_ASPNET_LIBS)))
# The host reads apps' deps.json with Microsoft.Extensions.DependencyModel, which ships with the SDK, not a shared framework.
DEPENDENCY_MODEL := $(dir $(realpath $(shell command -v dotnet)))sdk/$(SDK_VERSION)/Microsoft.Extensions.DependencyModel.dll
WEB_DLL     := $(BUILD)/bin/Web/$(CONFIG)/net11.0/web.dll
GENERICHOST_DLL := $(BUILD)/bin/GenericHost/$(CONFIG)/net11.0/generichost.dll
DISK_ASPNET_DLLS := $(WEB_DLL) $(GENERICHOST_DLL) $(RAZORTASKS_DLL) $(RAZORSETTINGS_DLL) $(DESKTOP_DLL) $(UIDEMO_DLL)
DISK_COMPILER_DLLS := $(CSC_DLL) $(CSI_DLL) $(ROSLYN_DIR)Microsoft.CodeAnalysis.dll $(ROSLYN_DIR)Microsoft.CodeAnalysis.CSharp.dll
APP_DLLS    := $(SMOKE_DLL) $(OBJECTS_DLL) $(HELLO_DLL) $(THREADS_DLL) $(TASKS_DLL) $(FAULT_DLL) $(BCL_DLL) $(PRIMES_DLL) $(NET_DLL) $(HTTPD_DLL) $(MISSING_DLL) $(DISKBENCH_DLL) $(SCHEDBENCH_DLL) $(RUNTIMEBENCH_DLL) $(LEAKY_DLL) $(CHURN_DLL) $(DERIVED_DLL)

# os.net's own framework assemblies: the ports (OsNet.Abstractions), the app API, and replacements for the framework's
# by name (OS-Plan.md D6).
OSNET_ABSTRACTIONS_DLL := $(BUILD)/bin/OsNet.Abstractions/$(CONFIG)/net11.0/OsNet.Abstractions.dll
OSNET_RUNTIME_DLL := $(BUILD)/bin/OsNet.Runtime/$(CONFIG)/net11.0/OsNet.Runtime.dll
OSNET_STACKTRACE_DLL := $(BUILD)/bin/System.Private.StackTraceMetadata/$(CONFIG)/net11.0/System.Private.StackTraceMetadata.dll
OSNET_FRAMEWORK   := $(OSNET_ABSTRACTIONS_DLL) $(OSNET_RUNTIME_DLL) $(OSNET_STACKTRACE_DLL)
OSNET_FRAMEWORK_SOURCES := $(wildcard 3-system/common/OsNet.Abstractions/*.cs 3-system/common/OsNet.Abstractions/*.csproj 3-system/common/OsNet.Runtime/*.cs 3-system/common/OsNet.Runtime/*.csproj)

# The system host the nucleus starts at boot (OS-Plan.md §3.2), with what it needs, in the ramdisk's /system: its
# drivers, file systems, network stack and the BCL ABI adapters (system assemblies, which bind the nucleus's privileged entry points),
# and the console font its terminal draws with.
HOST_DLL     := $(BUILD)/bin/OsNet.Host/$(CONFIG)/net11.0/OsNet.Host.dll
STORAGE_DLL  := $(BUILD)/bin/OsNet.Storage/$(CONFIG)/net11.0/OsNet.Storage.dll
NETWORK_DLL  := $(BUILD)/bin/OsNet.Network/$(CONFIG)/net11.0/OsNet.Network.dll
PLATFORM_DLL := $(BUILD)/bin/OsNet.Platform/$(CONFIG)/net11.0/OsNet.Platform.dll
DRIVERS_DLL  := $(BUILD)/bin/OsNet.Drivers/$(CONFIG)/net11.0/OsNet.Drivers.dll
# The Vulkan front end with its Venus backend (GPU-Plan.md V3): not a system assembly, it binds no P/Invoke.
VULKAN_DLL   := $(BUILD)/bin/OsNet.Vulkan/$(CONFIG)/net11.0/OsNet.Vulkan.dll
HOST_SOURCES := $(shell find 3-system -name tests -prune -o \( -name '*.cs' -o -name '*.csproj' \) -print)
SYSTEM_DLLS := $(OSNET_FRAMEWORK) $(HOST_DLL) $(STORAGE_DLL) $(NETWORK_DLL) $(PLATFORM_DLL) $(DRIVERS_DLL) $(VULKAN_DLL) $(HOST_FRAMEWORK) $(DEPENDENCY_MODEL)
CONSOLE_FONT := common/third_party/fonts/terminus/ter-v16n.psf
# Keyboard layouts (Input-Plan.md I4), read by the host's KeyboardLayout from /system.
LAYOUT_FILES := $(wildcard 3-system/common/OsNet.Drivers/Input/*.kbd)

# The app world's framework: NativeAOT's CoreLib and facades as IL, from the runtime pack the kernel build restores
# (OS-Plan.md D4: each app domain loads its own CoreLib).
NUGET_PACKAGES  ?= $(HOME)/.nuget/packages
FRAMEWORK_PACK  := $(NUGET_PACKAGES)/microsoft.netcore.app.runtime.nativeaot.linux-x64/11.0.0/runtimes/linux-x64
# Framework assemblies for apps: every small one (facades into CoreLib, about 3 MiB in all), plus larger
# implementation assemblies apps commonly use. os.net's own replacements (OSNET_FRAMEWORK) override by name.
FRAMEWORK_LIBS  := System.Collections System.Collections.Concurrent System.Linq System.Runtime.InteropServices \
                   System.Private.Uri System.Runtime.Numerics System.Collections.Immutable System.Text.RegularExpressions \
                   System.Net.Primitives System.Net.Sockets System.Diagnostics.DiagnosticSource System.Net.NameResolution \
                   System.Net.Http System.Net.Security System.Threading.Channels System.Net.NetworkInformation \
                   System.Security.Cryptography System.IO.Compression System.Formats.Asn1 System.Net.Quic \
                   System.Reflection.Metadata System.Text.Encoding.CodePages System.Linq.Expressions System.Reflection.Emit \
                   System.Private.Xml System.Private.Xml.Linq System.Text.Json System.Text.Encodings.Web System.IO.Pipelines System.Console \
                   System.Net.WebSockets System.ComponentModel.TypeConverter System.ComponentModel.Annotations System.Diagnostics.Process \
                   System.Drawing.Primitives System.Runtime.Serialization.Formatters
# Microsoft.Extensions abstractions (dependency injection, options, logging, hosting) are part of the core
# framework in .NET 11; ASP.NET Core builds on them.
# NativeAOT's private libraries (CoreLib and the reflection stack) come from the pack's native/ directory.
FRAMEWORK_PRIVATE := System.Private.CoreLib System.Private.TypeLoader System.Private.Reflection.Execution
# The list is computed after the kernel publish has restored the pack (on a clean NuGet cache it does not exist when
# the Makefile is parsed), and rewritten only when it changes. Recipes read it with $$(cat $(FRAMEWORK_LIST)).
FRAMEWORK_LIST  := $(BUILD)/framework.list

$(FRAMEWORK_LIST): $(KERNEL_OBJ) Makefile
	@{ for lib in $(FRAMEWORK_PRIVATE); do echo $(FRAMEWORK_PACK)/native/$$lib.dll; done; \
	   { find $(FRAMEWORK_PACK)/lib/net11.0 -name '*.dll' -size -64k; \
	     ls $(FRAMEWORK_PACK)/lib/net11.0/Microsoft.Extensions.*.dll; \
	     for lib in $(FRAMEWORK_LIBS); do echo $(FRAMEWORK_PACK)/lib/net11.0/$$lib.dll; done; } | LC_ALL=C sort -u; } > $@.new
	@cmp -s $@.new $@ && rm $@.new || mv $@.new $@

# What the disk's ASP.NET Core apps reference of the shared framework, directly or not, beyond the ramdisk's; rewritten
# only when it changes. Static references only: an assembly an app loads by name alone would need adding.
DISK_ASPNET_LIST := $(BUILD)/disk-aspnet.list

# Data disk (virtio-blk): a FAT32 file system with files the storage tests read.
DISK_IMG := $(BUILD)/osnet-disk.img
DISK_FILES := $(wildcard 4-apps/dev/disk/*)

# What the host's app manager reads beside each disk app: its private assemblies and the shared frameworks it needs.
DISK_APP_MANIFESTS = $(foreach app,$(DISK_APP_DLLS) $(CSC_DLL) $(CSI_DLL) $(DISK_ASPNET_DLLS),$(app:.dll=.deps.json) $(app:.dll=.runtimeconfig.json))

$(DISK_IMG): $(DISK_FILES) $(DISK_APP_DLLS) $(DISK_UI_DLLS) $(UI_FONTS) $(UI_PAGES) $(UI_PAGE_IMAGES) $(DISK_COMPILER_DLLS) $(DISK_ASPNET_DLLS) $(DISK_ASPNET_LIST) $(DISK_SHARED_DLLS) Makefile
	@mkdir -p $(BUILD)
	rm -f $@
	truncate -s 128M $@
	mkfs.fat -F 32 -n OSNET $@ >/dev/null
	mmd -i $@ ::/docs ::/apps ::/shared ::/shared/Microsoft.AspNetCore.App ::/fonts ::/pages
	mcopy -i $@ $(DISK_APP_DLLS) $(DISK_UI_DLLS) $(DISK_COMPILER_DLLS) $(DISK_ASPNET_DLLS) $(DISK_APP_MANIFESTS) ::/apps/
	mcopy -i $@ $(UI_FONTS) ::/fonts/
	mcopy -i $@ $(UI_PAGES) ::/pages/
	mcopy -i $@ $(UI_PAGE_IMAGES) ::/pages/
	mcopy -i $@ $$(cat $(DISK_ASPNET_LIST)) ::/shared/Microsoft.AspNetCore.App/
	$(if $(DISK_SHARED_DLLS),mcopy -i $@ $(DISK_SHARED_DLLS) ::/shared/)
	mcopy -i $@ $(DISK_FILES) ::/
	mcopy -i $@ 4-apps/dev/disk/readme.txt ::/docs/nested.txt
	for i in $$(seq 1280); do printf 0123456789abcdef; done > $(BUILD)/pattern.bin
	mcopy -i $@ $(BUILD)/pattern.bin "::/docs/A long file name.bin"
	for i in $$(seq 256); do cat $(BUILD)/pattern.bin $(BUILD)/pattern.bin $(BUILD)/pattern.bin $(BUILD)/pattern.bin $(BUILD)/pattern.bin; done | head -c 4194304 > $(BUILD)/bench.bin
	mcopy -i $@ $(BUILD)/bench.bin ::/bench.bin

# Reflection metadata for every assembly in the image (and the data disk's apps), built on the host as ILC builds it into a NativeAOT app
# (2-runtime/types/tools/MetadataGen); the kernel serves it to the app world (2-runtime/types/reflection/AppReflection.cs).
METADATA_GEN   := $(BUILD)/bin/MetadataGen/$(CONFIG)/net11.0/metadata-gen.dll
IMAGE_METADATA := $(BUILD)/osnet.metadata

$(METADATA_GEN): $(RUNTIME_SRC)/.complete $(wildcard 2-runtime/types/tools/MetadataGen/*.cs 2-runtime/types/tools/MetadataGen/*.csproj) $(shell find 2-runtime/types/upstream/OsNet.TypeSystem 2-runtime/types/upstream/OsNet.MetadataTransform -name '*.cs' -o -name '*.csproj' -o -name '*.props')
	dotnet build 2-runtime/types/tools/MetadataGen -c $(CONFIG) --nologo -v q

$(DISK_ASPNET_LIST): $(METADATA_GEN) $(DISK_ASPNET_DLLS) Makefile
	@dotnet $(METADATA_GEN) --closure-in=$(ASPNET_DIR) $(DISK_ASPNET_DLLS) | grep -vxF $(addprefix -e ,$(HOST_FRAMEWORK)) > $@.new
	@cmp -s $@.new $@ && rm $@.new || mv $@.new $@

$(IMAGE_METADATA): $(METADATA_GEN) $(FRAMEWORK_LIST) $(SYSTEM_DLLS) $(APP_DLLS) $(DISK_APP_DLLS) $(DISK_UI_DLLS) $(DISK_SHARED_DLLS) $(DISK_COMPILER_DLLS) $(DISK_ASPNET_DLLS) $(DISK_ASPNET_LIST) Makefile
	@dotnet $(METADATA_GEN) --out=$@ --references=$(FRAMEWORK_PACK)/lib/net11.0 $$(cat $(FRAMEWORK_LIST)) $(SYSTEM_DLLS) $(APP_DLLS) $(DISK_APP_DLLS) $(DISK_UI_DLLS) $(DISK_SHARED_DLLS) $(DISK_COMPILER_DLLS) $(DISK_ASPNET_DLLS) $$(cat $(DISK_ASPNET_LIST))

$(SMOKE_DLL): $(wildcard 2-runtime/common/tests/apps/Smoke/*.cs 2-runtime/common/tests/apps/Smoke/*.csproj)
	dotnet build 2-runtime/common/tests/apps/Smoke -c $(CONFIG) --nologo -v q

$(OBJECTS_DLL): $(wildcard 2-runtime/code/tests/apps/Objects/*.cs 2-runtime/code/tests/apps/Objects/*.csproj)
	dotnet build 2-runtime/code/tests/apps/Objects -c $(CONFIG) --nologo -v q

$(HELLO_DLL): $(wildcard 2-runtime/common/tests/apps/Hello/*.cs 2-runtime/common/tests/apps/Hello/*.csproj)
	dotnet build 2-runtime/common/tests/apps/Hello -c $(CONFIG) --nologo -v q

$(THREADS_DLL): $(wildcard 2-runtime/threading/tests/apps/Threads/*.cs 2-runtime/threading/tests/apps/Threads/*.csproj)
	dotnet build 2-runtime/threading/tests/apps/Threads -c $(CONFIG) --nologo -v q

$(TASKS_DLL): $(wildcard 2-runtime/threading/tests/apps/Tasks/*.cs 2-runtime/threading/tests/apps/Tasks/*.csproj)
	dotnet build 2-runtime/threading/tests/apps/Tasks -c $(CONFIG) --nologo -v q

$(FAULT_DLL): $(wildcard 2-runtime/code/tests/apps/Fault/*.cs 2-runtime/code/tests/apps/Fault/*.csproj)
	dotnet build 2-runtime/code/tests/apps/Fault -c $(CONFIG) --nologo -v q

$(BCL_DLL): $(wildcard 3-system/io/storage/tests/apps/Bcl/*.cs 3-system/io/storage/tests/apps/Bcl/*.csproj)
	dotnet build 3-system/io/storage/tests/apps/Bcl -c $(CONFIG) --nologo -v q

$(NET_DLL): $(wildcard 3-system/io/network/tests/apps/Net/*.cs 3-system/io/network/tests/apps/Net/*.csproj)
	dotnet build 3-system/io/network/tests/apps/Net -c $(CONFIG) --nologo -v q

# Its dependency missinglib.dll is deliberately left out of the image.
$(MISSING_DLL): $(wildcard 2-runtime/contexts/tests/apps/Missing/*.cs 2-runtime/contexts/tests/apps/Missing/*.csproj 2-runtime/contexts/tests/apps/MissingLib/*)
	dotnet build 2-runtime/contexts/tests/apps/Missing -c $(CONFIG) --nologo -v q

$(HTTPD_DLL): $(wildcard 4-apps/web/Httpd/*.cs 4-apps/web/Httpd/*.csproj)
	dotnet build 4-apps/web/Httpd -c $(CONFIG) --nologo -v q

$(PRIMES_DLL): $(wildcard 2-runtime/common/tests/apps/Primes/*.cs 2-runtime/common/tests/apps/Primes/*.csproj)
	dotnet build 2-runtime/common/tests/apps/Primes -c $(CONFIG) --nologo -v q

$(DISKBENCH_DLL): $(wildcard 3-system/io/storage/tests/apps/DiskBench/*.cs 3-system/io/storage/tests/apps/DiskBench/*.csproj)
	dotnet build 3-system/io/storage/tests/apps/DiskBench -c $(CONFIG) --nologo -v q

$(SCHEDBENCH_DLL): $(wildcard 2-runtime/threading/tests/apps/SchedBench/*.cs 2-runtime/threading/tests/apps/SchedBench/*.csproj)
	dotnet build 2-runtime/threading/tests/apps/SchedBench -c $(CONFIG) --nologo -v q

$(RUNTIMEBENCH_DLL): $(wildcard 2-runtime/common/tests/apps/RuntimeBench/*.cs 2-runtime/common/tests/apps/RuntimeBench/*.csproj)
	dotnet build 2-runtime/common/tests/apps/RuntimeBench -c $(CONFIG) --nologo -v q

$(LEAKY_DLL): $(wildcard 2-runtime/contexts/tests/apps/Leaky/*.cs 2-runtime/contexts/tests/apps/Leaky/*.csproj)
	dotnet build 2-runtime/contexts/tests/apps/Leaky -c $(CONFIG) --nologo -v q

$(CHURN_DLL): $(wildcard 2-runtime/contexts/tests/apps/Churn/*.cs 2-runtime/contexts/tests/apps/Churn/*.csproj)
	dotnet build 2-runtime/contexts/tests/apps/Churn -c $(CONFIG) --nologo -v q

$(DERIVED_DLL): $(wildcard 2-runtime/code/tests/apps/Derived/*.cs 2-runtime/code/tests/apps/Derived/*.csproj) $(OBJECTS_DLL)
	dotnet build 2-runtime/code/tests/apps/Derived -c $(CONFIG) --nologo -v q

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

$(DISKHELLO_DLL): $(wildcard 3-system/io/storage/tests/apps/DiskHello/*.cs 3-system/io/storage/tests/apps/DiskHello/*.csproj)
	dotnet build 3-system/io/storage/tests/apps/DiskHello -c $(CONFIG) --nologo -v q

$(INPUTECHO_DLL): $(wildcard 3-system/input/tests/apps/InputEcho/*.cs 3-system/input/tests/apps/InputEcho/*.csproj) $(OSNET_FRAMEWORK_SOURCES)
	dotnet build 3-system/input/tests/apps/InputEcho -c $(CONFIG) --nologo -v q

$(OSNET_ABSTRACTIONS_DLL): $(wildcard 3-system/common/OsNet.Abstractions/*.cs 3-system/common/OsNet.Abstractions/*.csproj)
	dotnet build 3-system/common/OsNet.Abstractions -c $(CONFIG) --nologo -v q

$(OSNET_RUNTIME_DLL): $(OSNET_FRAMEWORK_SOURCES)
	dotnet build 3-system/common/OsNet.Runtime -c $(CONFIG) --nologo -v q

$(HOST_DLL) $(STORAGE_DLL) $(NETWORK_DLL) $(PLATFORM_DLL) $(DRIVERS_DLL) $(VULKAN_DLL) &: $(HOST_SOURCES) $(OSNET_FRAMEWORK_SOURCES)
	dotnet build 3-system/host/OsNet.Host -c $(CONFIG) --nologo -v q

$(OSNET_STACKTRACE_DLL): $(wildcard 2-runtime/common/System.Private.StackTraceMetadata/*.cs 2-runtime/common/System.Private.StackTraceMetadata/*.csproj)
	dotnet build 2-runtime/common/System.Private.StackTraceMetadata -c $(CONFIG) --nologo -v q


$(LIMINE)/limine: 1-boot/machine/boot/fetch-limine.sh
	1-boot/machine/boot/fetch-limine.sh $(LIMINE)

# $(call make-iso,<output.iso>,<limine.conf>,<staging dir>[,<more /system files>])
define make-iso
	rm -rf $(3)
	mkdir -p $(3)/boot/limine $(3)/EFI/BOOT $(3)/apps $(3)/system
	cp $(KERNEL_ELF) $(3)/boot/
	cp $(APP_DLLS) $(3)/apps/
	cp $$(cat $(FRAMEWORK_LIST)) $(SYSTEM_DLLS) $(IMAGE_METADATA) $(CONSOLE_FONT) $(LAYOUT_FILES) $(4) $(3)/system/
	cp $(2) $(3)/boot/limine/limine.conf
	for f in $(3)/system/*.dll $(3)/system/*.metadata $(3)/system/*.psf $(3)/system/*.kbd $(3)/system/*.jitcache $(3)/apps/*.dll; do \
	    if [ -e "$$f" ]; then echo "    module_path: boot():/$${f#$(3)/}"; fi; done >> $(3)/boot/limine/limine.conf
	cp $(addprefix $(LIMINE)/,limine-bios.sys limine-bios-cd.bin limine-uefi-cd.bin) $(3)/boot/limine/
	cp $(LIMINE)/BOOTX64.EFI $(3)/EFI/BOOT/
	xorriso -as mkisofs -quiet -R -r -J -b boot/limine/limine-bios-cd.bin \
	        -no-emul-boot -boot-load-size 4 -boot-info-table -hfsplus \
	        -apm-block-size 2048 --efi-boot boot/limine/limine-uefi-cd.bin \
	        -efi-boot-part --efi-boot-image --protective-msdos-label \
	        $(3) -o $(1)
	$(LIMINE)/limine bios-install $(1) 2>/dev/null
endef

# The boot image's JIT code cache (OS-Plan.md P8): an image without one boots once with `jitcache.train`, and its host
# writes the shared context's code, compiled without tiering, to a scratch disk; the images then carry it in /system.
JITCACHE := $(BUILD)/osnet.jitcache

$(BUILD)/limine-train.conf: 1-boot/machine/boot/limine.conf Makefile
	@sed 's|^\(\s*path:.*\)$$|\1\n    cmdline: jitcache.train|' $< > $@

$(BUILD)/osnet-train.iso: $(KERNEL_ELF) $(APP_DLLS) $(SYSTEM_DLLS) $(CONSOLE_FONT) $(LAYOUT_FILES) $(IMAGE_METADATA) Makefile $(BUILD)/limine-train.conf $(LIMINE)/limine
	$(call make-iso,$@,$(BUILD)/limine-train.conf,$(ISO_ROOT)-train)

$(JITCACHE): $(BUILD)/osnet-train.iso
	rm -f $(BUILD)/train-disk.img
	truncate -s 32M $(BUILD)/train-disk.img
	mkfs.fat -F 16 -n TRAIN $(BUILD)/train-disk.img >/dev/null
	common/tools/qemu.sh --test --smp=4 --timeout=$(QEMU_TIMEOUT) --log=$(BUILD)/serial-train.log --symbols=$(KERNEL_ELF) \
	    --disk=$(BUILD)/train-disk.img --keep-disk-writes $<
	mcopy -n -o -i $(BUILD)/train-disk.img ::/cache/boot.jitcache $@
	rm -f $(BUILD)/train-disk.img

# Rewritten only when CMDLINE changes, so the image is not rebuilt needlessly.
$(BUILD)/limine-run.conf: 1-boot/machine/boot/limine.conf FORCE
	@mkdir -p $(BUILD)
	@sed 's|^\(\s*path:.*\)$$|\1\n    cmdline: $(CMDLINE)|' $< > $@.new
	@cmp -s $@.new $@ && rm $@.new || mv $@.new $@

$(ISO): $(KERNEL_ELF) $(APP_DLLS) $(SYSTEM_DLLS) $(CONSOLE_FONT) $(LAYOUT_FILES) $(IMAGE_METADATA) $(JITCACHE) Makefile $(BUILD)/limine-run.conf $(LIMINE)/limine
	$(call make-iso,$@,$(BUILD)/limine-run.conf,$(ISO_ROOT),$(JITCACHE))

# Same kernel; the `test` command-line flag makes it run the in-kernel suites and report to the host.
# `make test TESTS=ee.` runs only the tests whose names start with the prefix; `PROFILE=1` samples every CPU
# and reports at the end (common/tools/profile-report.py build/serial-bios.log build/kernel/osnet-kernel.elf); CMDLINE adds
# kernel command-line flags (e.g. `CMDLINE=eh-trace`).
TESTS ?=
$(BUILD)/limine-test.conf: 1-boot/machine/boot/limine.conf FORCE
	@sed 's|^\(\s*path:.*\)$$|\1\n    cmdline: test app.OsNet.Tests.Answer=42$(if $(TESTS), tests=$(TESTS))$(if $(PROFILE), profile)$(if $(CMDLINE), $(CMDLINE))|' $< > $@.new
	@cmp -s $@.new $@ && rm $@.new || mv $@.new $@

$(TEST_ISO): $(KERNEL_ELF) $(APP_DLLS) $(SYSTEM_DLLS) $(CONSOLE_FONT) $(LAYOUT_FILES) $(IMAGE_METADATA) $(JITCACHE) Makefile $(BUILD)/limine-test.conf $(LIMINE)/limine
	$(call make-iso,$@,$(BUILD)/limine-test.conf,$(ISO_ROOT)-test,$(JITCACHE))

run: $(ISO) $(DISK_IMG)
	common/tools/qemu.sh --smp=$(SMP) --disk=$(DISK_IMG) $(GPU_OPTION) $(ISO)

run-uefi: $(ISO) $(DISK_IMG)
	common/tools/qemu.sh --uefi --smp=$(SMP) --disk=$(DISK_IMG) $(GPU_OPTION) $(ISO)

debug: $(ISO) $(DISK_IMG)
	common/tools/qemu.sh --gdb --smp=$(SMP) --disk=$(DISK_IMG) $(GPU_OPTION) $(ISO)

# Test runs boot from their own copies of the data disk, so they do not contend for QEMU's image lock with `make run`.
# The BIOS run keeps its writes, which fsck.fat then checks: the FAT driver must leave a consistent file system behind.
# The network tests talk to a UDP and TCP echo server on the host, which the guest reaches as 10.0.2.2:5555 (DNS on
# 5556). The port is fixed in the test image, so runs needing it take turns (3-system/io/network/tools/echo-server/with-echo-server.sh).
# The suites run with virtio-vga (--gpu=2d), so the host's virtio-gpu self-tests (host.virtio_gpu_*) run under both
# firmwares; the system test keeps the standard VGA, so the terminal on the firmware framebuffer stays covered.
WITH_ECHO := 3-system/io/network/tools/echo-server/with-echo-server.sh 5555

test: $(TEST_ISO) $(DISK_IMG)
	cp $(DISK_IMG) $(BUILD)/test-disk.img
	$(WITH_ECHO) common/tools/qemu.sh --test --gpu=2d --smp=$(SMP) --timeout=$(QEMU_TIMEOUT) --log=$(BUILD)/serial-bios$(SMP_SUFFIX).log --symbols=$(KERNEL_ELF) \
	    --disk=$(BUILD)/test-disk.img --keep-disk-writes $(TEST_ISO)
	fsck.fat -n $(BUILD)/test-disk.img

test-uefi: $(TEST_ISO) $(DISK_IMG)
	cp $(DISK_IMG) $(BUILD)/test-disk-uefi.img
	$(WITH_ECHO) common/tools/qemu.sh --test --uefi --gpu=2d --smp=$(SMP) --timeout=$(QEMU_TIMEOUT) --log=$(BUILD)/serial-uefi$(SMP_SUFFIX).log --symbols=$(KERNEL_ELF) \
	    --disk=$(BUILD)/test-disk-uefi.img $(TEST_ISO)

# The in-kernel suites on 1, 2, 4 and 8 CPUs (BIOS), one after another.
test-smp: $(TEST_ISO) $(DISK_IMG)
	for n in 1 2 4 8; do $(MAKE) --no-print-directory test SMP=$$n || exit 1; done

# GC stress (OS-Plan.md §7): a collection every GCSTRESS allocations, generations 0, 1 and 2 in turn, each followed by the
# GC's own heap verification, over the suites that exercise the runtime, the engine's apps and unloading.
GCSTRESS ?= 2000
GCSTRESS_TESTS := runtime.,gc.,threads.,smp.,exceptions.,types.,ee.run_hello,ee.run_objects,ee.run_threads,ee.run_tasks,ee.run_bcl,ee.unload,ee.binding
test-gcstress:
	$(MAKE) --no-print-directory test TESTS=$(GCSTRESS_TESTS) CMDLINE="gcstress=$(GCSTRESS) gc.HeapVerify=1 $(CMDLINE)"

# The generated Vulkan types and Venus encoder (3-system/graphics/OsNet.Vulkan/Generated) must match what 3-system/graphics/tools/gen-venus/gen-venus.py makes from
# 3-system/graphics/tools/venus-protocol; regenerate them with `make venus-protocol`. The GPU harness's image comparison and
# baseline rules are checked on synthetic data.
host-test:
	python3 -I 3-system/graphics/tools/gen-venus/gen-venus.py --check
	python3 -I 4-apps/graphics/tests/harness/gpu_harness.py self-test
	dotnet test 1-boot/common/tests --nologo -v q
	dotnet test 2-runtime/common/tests --nologo -v q
	dotnet test 3-system/common/tests --nologo -v q
	dotnet test 4-apps/common/tests --nologo -v q

venus-protocol:
	python3 -I 3-system/graphics/tools/gen-venus/gen-venus.py

# The normal image, driven through the host's shell and the recovery shell over serial. Its one kernel option
# reaches the host's configuration: the shell gives up after two failures instead of three. CMDLINE adds flags
# (`make net-bench CMDLINE="jitcache=off"`); the file is rewritten only when they change.
SYSTEM_TEST_CMDLINE := Shell.MaxFailures=2
# ONLY="run text3d" limits the system tests to the shell steps starting with it (comma-separated prefixes).
ONLY ?=
ONLY_OPTION = $(if $(ONLY),--only="$(ONLY)")
$(BUILD)/limine-system.conf: 1-boot/machine/boot/limine.conf FORCE
	@sed 's|^\(\s*path:.*\)$$|\1\n    cmdline: $(SYSTEM_TEST_CMDLINE)$(if $(CMDLINE), $(CMDLINE))|' $< > $@.new
	@cmp -s $@.new $@ && rm $@.new || mv $@.new $@

$(BUILD)/osnet-system.iso: $(KERNEL_ELF) $(APP_DLLS) $(SYSTEM_DLLS) $(CONSOLE_FONT) $(LAYOUT_FILES) $(IMAGE_METADATA) $(JITCACHE) Makefile $(BUILD)/limine-system.conf $(LIMINE)/limine
	$(call make-iso,$@,$(BUILD)/limine-system.conf,$(ISO_ROOT)-system,$(JITCACHE))

system-test: $(BUILD)/osnet-system.iso $(DISK_IMG)
	cp $(DISK_IMG) $(BUILD)/system-disk.img
	python3 -I common/tests/system-test.py $< --smp=$(SMP) --timeout=$(QEMU_TIMEOUT) --log=$(BUILD)/serial-system.log $(ONLY_OPTION) --disk=$(BUILD)/system-disk.img

system-test-uefi: $(BUILD)/osnet-system.iso $(DISK_IMG)
	cp $(DISK_IMG) $(BUILD)/system-disk-uefi.img
	python3 -I common/tests/system-test.py $< --uefi --smp=$(SMP) --timeout=$(QEMU_TIMEOUT) --log=$(BUILD)/serial-system-uefi.log $(ONLY_OPTION) --disk=$(BUILD)/system-disk-uefi.img

# The virtio-gpu driver on the normal image with virtio-vga (GPU-Plan.md V1, common/tests/system-test.py --gpu): the console and
# a test image checked through QEMU's screendump, the cursor, a mode change asked for through QEMU's VNC server, and
# present timings. QEMU's virtio-gpu 2D needs no host GPU, so it is part of `check`.
gpu-test: $(BUILD)/osnet-system.iso $(DISK_IMG)
	cp $(DISK_IMG) $(BUILD)/gpu-disk.img
	python3 -I common/tests/system-test.py $< --gpu --smp=$(SMP) --timeout=$(QEMU_TIMEOUT) --log=$(BUILD)/serial-gpu.log $(ONLY_OPTION) --disk=$(BUILD)/gpu-disk.img

# The Venus tier (GPU-Plan.md V2-V5), opt-in: it needs KVM, a host GPU's render node, and QEMU with Venus and
# egl-headless, and skips, saying which is missing (4-apps/graphics/tests/harness/gpu_harness.py preflight; then the guest's capsets). First the
# system test (common/tests/system-test.py --venus): the shell's `gpu` commands and timings, the Vulkan samples, each harness
# scene compared with its reference image off screen, from the swapchain and from the scanout (read through QEMU's VNC
# server; mismatches and difference maps go to build/gpu-harness), and the run's measurements judged against
# 4-apps/graphics/tests/harness/gpu-baseline.json. Then the in-kernel suites with the host's self-tests under virtio-gpu-gl (not with ONLY=).
venus-test:
	@status=0; python3 -I 4-apps/graphics/tests/harness/gpu_harness.py preflight || status=$$?; \
	if [ $$status -eq 0 ]; then $(MAKE) --no-print-directory venus-run; elif [ $$status -ne 77 ]; then exit $$status; fi

venus-run: $(TEST_ISO) $(BUILD)/osnet-system.iso $(DISK_IMG)
	cp $(DISK_IMG) $(BUILD)/venus-disk.img
	@status=0; python3 -I common/tests/system-test.py $(BUILD)/osnet-system.iso --venus --smp=$(SMP) --timeout=$(QEMU_TIMEOUT) \
	    --log=$(BUILD)/serial-venus-system.log $(ONLY_OPTION) --disk=$(BUILD)/venus-disk.img --keep-disk-writes || status=$$?; \
	if [ $$status -eq 77 ]; then exit 0; elif [ $$status -ne 0 ]; then exit $$status; fi; \
	$(if $(ONLY),true,$(MAKE) --no-print-directory venus-kernel)

venus-kernel: $(TEST_ISO) $(DISK_IMG)
	cp $(DISK_IMG) $(BUILD)/venus-test-disk.img
	$(WITH_ECHO) common/tools/qemu.sh --test --gpu=venus --smp=$(SMP) --timeout=$(QEMU_TIMEOUT) --log=$(BUILD)/serial-venus$(SMP_SUFFIX).log \
	    --symbols=$(KERNEL_ELF) --disk=$(BUILD)/venus-test-disk.img $(TEST_ISO)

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

# The repository's own rules (Restructure-Plan.md §4.1): folders, layer references, Markdown links.
tree-check:
	python3 -I common/build/check-structure.py
	python3 -I common/build/check-layers.py
	python3 -I common/build/check-links.py

# Test tiers (OS-Plan.md §7): run the tier a change touches; `check` is the full gate.
unit: tree-check host-test ui-test
kernel: test
e2e: system-test gpu-test
matrix: test-uefi system-test-uefi test-smp test-gcstress
check-fast: unit kernel
check: unit kernel e2e test-uefi system-test-uefi

# Network and HTTP measurements on the normal image: boot time to the host's shell, `net bench` against the echo
# server, and 4-apps/web/Web's latency and throughput through the port forward (common/tests/system-test.py --bench). `PROFILE=1`
# profiles 4-apps/web/Web's warmed-up load instead (common/tools/profile-report.py build/serial-bench.log build/kernel/osnet-kernel.elf).
net-bench: $(BUILD)/osnet-system.iso $(DISK_IMG)
	cp $(DISK_IMG) $(BUILD)/bench-disk.img
	$(WITH_ECHO) python3 -I common/tests/system-test.py $< --bench $(if $(PROFILE),--profile) --smp=$(SMP) --timeout=$(QEMU_TIMEOUT) --log=$(BUILD)/serial-bench.log --disk=$(BUILD)/bench-disk.img

clean:
	rm -rf $(OUT) $(BUILD)/kernel-publish $(ISO_ROOT) $(ISO_ROOT)-test $(ISO_ROOT)-system $(ISO_ROOT)-train $(ISO) $(TEST_ISO) $(BUILD)/osnet-system.iso \
	       $(BUILD)/osnet-train.iso $(JITCACHE) $(BUILD)/limine-test.conf $(BUILD)/limine-run.conf $(BUILD)/limine-system.conf $(BUILD)/limine-train.conf \
	       $(BUILD)/bin $(BUILD)/obj $(BUILD)/*.log

distclean:
	rm -rf $(BUILD)
