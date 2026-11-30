# os.net build: C# -> IL -> x86_64 object (stock NativeAOT publish: ILC as the boot-image writer)
# -> ELF (ld.lld with the asm shim) -> ISO (Limine). `dotnet build` (OsNet.proj) builds all of it; this file runs the
# images and the tests on top until Build-Plan.md M3 moves them too (common/build/tests.mk).

BUILD      := build
KERNEL_ELF := $(BUILD)/kernel/osnet-kernel.elf
ISO        := $(BUILD)/osnet.iso
TEST_ISO   := $(BUILD)/osnet-test.iso
SYSTEM_ISO := $(BUILD)/osnet-system.iso
DISK_IMG   := $(BUILD)/osnet-disk.img
RUNTIME_SRC := $(BUILD)/deps/runtime
# dotnet/runtime's release, from Directory.Build.props (OsNetRuntimeVersion).
RUNTIME_VERSION := $(shell sed -n 's:.*<OsNetRuntimeVersion>\(.*\)</OsNetRuntimeVersion>.*:\1:p' Directory.Build.props)

QEMU_TIMEOUT ?= 900
# CPUs QEMU gives the guest (`make test SMP=8`).
SMP ?= 4
# Serial logs of runs on other CPU counts get their own names (build/serial-bios-smp8.log).
SMP_SUFFIX := $(if $(filter-out 4,$(SMP)),-smp$(SMP))
# Kernel command-line words for every image, e.g. `make run CMDLINE=crash`.
CMDLINE ?=
# `make test TESTS=ee.` runs only the tests whose names start with the prefix; `PROFILE=1` samples every CPU and
# reports at the end (common/tools/profile-report.py build/serial-bios.log build/kernel/osnet-kernel.elf).
TESTS ?=
# `make run GPU=2d`: virtio-vga instead of the standard VGA, for the host's virtio-gpu driver (common/tools/qemu.sh --gpu);
# `GPU=venus`: virtio-gpu-gl with Venus and a host-visible region (GPU-Plan.md V2; KVM, a GL display and a host GPU).
GPU ?=
GPU_OPTION := $(if $(GPU),--gpu=$(GPU))
# ONLY="run text3d" limits the system tests to the shell steps starting with it (comma-separated prefixes).
ONLY ?=
ONLY_OPTION = $(if $(ONLY),--only="$(ONLY)")

# MSBuild splits -p: values at commas: they go escaped.
comma := ,
msbuild-escape = $(subst $(comma),%2C,$(1))
DOTNET_BUILD = dotnet build OsNet.proj --nologo -v q -p:QemuTimeout=$(QEMU_TIMEOUT) \
    $(if $(CMDLINE),"-p:Cmdline=$(call msbuild-escape,$(CMDLINE))") $(if $(TESTS),"-p:Tests=$(call msbuild-escape,$(TESTS))") \
    $(if $(PROFILE),-p:Profile=1)

.PHONY: all iso images system-image regen run run-uefi test test-uefi test-smp test-gcstress host-test venus-protocol system-test \
        system-test-uefi gpu-test venus-test check net-bench debug clean distclean unit kernel e2e matrix check-fast venus-run \
        venus-kernel gpu-reference gpu-baseline tree-check

all iso: images

# The kernel, the data disk and the run and test ISOs; MSBuild decides what is out of date.
images:
	$(DOTNET_BUILD)

# The same and the system test's ISO.
system-image:
	$(DOTNET_BUILD) -t:SystemIso

run: images
	common/tools/qemu.sh --smp=$(SMP) --disk=$(DISK_IMG) $(GPU_OPTION) $(ISO)

run-uefi: images
	common/tools/qemu.sh --uefi --smp=$(SMP) --disk=$(DISK_IMG) $(GPU_OPTION) $(ISO)

debug: images
	common/tools/qemu.sh --gdb --smp=$(SMP) --disk=$(DISK_IMG) $(GPU_OPTION) $(ISO)

# Sources generated from the pinned dotnet/runtime: rerun after OsNetRuntimeVersion moves (Directory.Build.props) and
# commit what changed. The JIT-EE callback table (its slot order is the JIT wrapper's ABI) and the type system's file list.
regen:
	common/build/fetch-runtime-sources.sh $(RUNTIME_SRC) $(RUNTIME_VERSION)
	python3 -I 2-runtime/code/jit/gen-jit-callbacks.py $(RUNTIME_SRC)
	python3 -I 2-runtime/types/tools/gen-typesystem-sources/gen-typesystem-sources.py $(RUNTIME_SRC)

venus-protocol:
	python3 -I 3-system/graphics/tools/gen-venus/gen-venus.py

include common/build/tests.mk
