# os.net build: C# -> IL -> x86_64 object (stock NativeAOT publish: ILC as the boot-image writer)
# -> ELF (ld.lld with the asm shim) -> ISO (Limine). The index: configuration here, each layer's rules in its layer.mk,
# the images and tests in common/build.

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

SDK_VERSION := $(shell dotnet --version)
# dotnet/runtime's release, from Directory.Build.props (OsNetRuntimeVersion).
RUNTIME_VERSION := $(shell sed -n 's:.*<OsNetRuntimeVersion>\(.*\)</OsNetRuntimeVersion>.*:\1:p' Directory.Build.props)
LAYER_MAKEFILES := 1-boot/layer.mk 2-runtime/layer.mk 3-system/layer.mk 4-apps/layer.mk
BUILD_FILES := Makefile $(LAYER_MAKEFILES) common/build/image.mk common/build/tests.mk
# What the images' rules take from the makefiles: their lines but comments and blank ones, rewritten only when those change,
# so editing a comment rebuilds nothing (Tech-Debt B9).
BUILD_FILES_STAMP := $(BUILD)/makefiles.stamp
HASH := \#
$(shell mkdir -p $(BUILD) && grep -hv '^[[:space:]]*\($(HASH)\|$$\)' $(BUILD_FILES) > $(BUILD_FILES_STAMP).new && { cmp -s $(BUILD_FILES_STAMP).new $(BUILD_FILES_STAMP) && rm $(BUILD_FILES_STAMP).new || mv $(BUILD_FILES_STAMP).new $(BUILD_FILES_STAMP); })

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

.PHONY: all il-build regen iso run run-uefi test test-uefi test-smp test-gcstress host-test venus-protocol system-test system-test-uefi gpu-test venus-test check net-bench debug clean distclean FORCE \
        unit kernel e2e matrix check-fast venus-run venus-kernel gpu-reference gpu-baseline tree-check

all: iso
iso: $(ISO) $(TEST_ISO)

$(RUNTIME_SRC)/.complete: common/build/fetch-runtime-sources.sh
	common/build/fetch-runtime-sources.sh $(RUNTIME_SRC) $(RUNTIME_VERSION)

include $(LAYER_MAKEFILES) common/build/image.mk common/build/tests.mk

# Every IL project, built as one graph by OsNet.proj (common/Build-Plan.md M1) on every make: MSBuild decides what is out of
# date, and an assembly it does not rewrite keeps its timestamp, so the rules that use it do not rerun.
IL_OUTPUTS := $(METADATA_GEN) $(APP_DLLS) $(DISK_APP_DLLS) $(DISK_LIB_DLLS) $(DISK_UI_DLLS) $(UI_FONTS) $(DISK_SHARED_DLLS) \
              $(OSNET_FRAMEWORK) $(HOST_DLL) $(STORAGE_DLL) $(NETWORK_DLL) $(PLATFORM_DLL) $(DRIVERS_DLL) $(VULKAN_DLL) \
              $(CSC_DLL) $(CSI_DLL) $(DISK_ASPNET_DLLS)

il-build: $(RUNTIME_SRC)/.complete
	dotnet build OsNet.proj -c $(CONFIG) --nologo -v q

$(sort $(IL_OUTPUTS)): il-build ;
# The kernel shares the type system's projects with MetadataGen: one build at a time writes their outputs.
$(KERNEL_OBJ): | il-build
