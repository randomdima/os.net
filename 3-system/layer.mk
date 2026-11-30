# 3-system's build: os.net's framework assemblies, the system host and its assemblies, the slices' IL test fixtures.
# Included by the root Makefile.

BCL_DLL     := $(BUILD)/bin/Bcl/$(CONFIG)/net11.0/bcl.dll

NET_DLL     := $(BUILD)/bin/Net/$(CONFIG)/net11.0/net.dll

DISKBENCH_DLL := $(BUILD)/bin/DiskBench/$(CONFIG)/net11.0/diskbench.dll

# Apps on the data disk (/disk/apps), not in the ramdisk.
DISKHELLO_DLL := $(BUILD)/bin/DiskHello/$(CONFIG)/net11.0/diskhello.dll
# diskhello's private library, reached only by name (Tech-Debt L9).
DISKHELLO_LIB_DLL := $(BUILD)/bin/DiskHello/$(CONFIG)/net11.0/diskhellolib.dll
# Prints what the input port delivers (Input-Plan.md I1).
INPUTECHO_DLL := $(BUILD)/bin/InputEcho/$(CONFIG)/net11.0/inputecho.dll

# The SDK's ASP.NET Core shared framework.
ASPNET_DIR  := $(dir $(realpath $(shell command -v dotnet)))shared/Microsoft.AspNetCore.App/$(RUNTIME_VERSION)/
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

# os.net's own framework assemblies: the ports (OsNet.Abstractions), the app API, and replacements for the framework's
# by name (OS-Plan.md D6).
OSNET_ABSTRACTIONS_DLL := $(BUILD)/bin/OsNet.Abstractions/$(CONFIG)/net11.0/OsNet.Abstractions.dll
OSNET_RUNTIME_DLL := $(BUILD)/bin/OsNet.Runtime/$(CONFIG)/net11.0/OsNet.Runtime.dll

OSNET_FRAMEWORK   := $(OSNET_ABSTRACTIONS_DLL) $(OSNET_RUNTIME_DLL) $(OSNET_STACKTRACE_DLL)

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
SYSTEM_DLLS := $(OSNET_FRAMEWORK) $(HOST_DLL) $(STORAGE_DLL) $(NETWORK_DLL) $(PLATFORM_DLL) $(DRIVERS_DLL) $(VULKAN_DLL) $(HOST_FRAMEWORK) $(DEPENDENCY_MODEL)

# Keyboard layouts (Input-Plan.md I4), read by the host's KeyboardLayout from /system.
LAYOUT_FILES := $(wildcard 3-system/common/OsNet.Drivers/Input/*.kbd)

venus-protocol:
	python3 -I 3-system/graphics/tools/gen-venus/gen-venus.py
