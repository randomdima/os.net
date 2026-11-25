# os.net build: C# -> IL (dotnet) -> x86_64 object (ILC, the boot-image writer) -> ELF (ld.lld) -> ISO (Limine).

ILC_VERSION    := 11.0.0
NUGET_PACKAGES ?= $(HOME)/.nuget/packages
ILC            := $(NUGET_PACKAGES)/runtime.linux-x64.microsoft.dotnet.ilcompiler/$(ILC_VERSION)/tools/ilc

CONFIG    := Release
BUILD     := build
IL_DIR    := $(BUILD)/bin/OsNet.Kernel/$(CONFIG)
OUT       := $(BUILD)/kernel
LIMINE    := $(BUILD)/deps/limine
ISO_ROOT  := $(BUILD)/iso_root

KERNEL_IL  := $(IL_DIR)/OsNet.Kernel.dll
CORELIB_IL := $(IL_DIR)/OsNet.CoreLib.dll
KERNEL_OBJ := $(OUT)/kernel.o
ENTRY_OBJ  := $(OUT)/entry.o
KERNEL_ELF := $(OUT)/osnet-kernel.elf
ISO        := $(BUILD)/osnet.iso

CS_SOURCES := $(shell find src -name '*.cs' -o -name '*.csproj' -o -name '*.props') Directory.Build.props global.json

# ISA floor: x86-64-v2, no AVX until context switches save AVX state (OS-Plan.md §5.3).
ILC_FLAGS := --systemmodule:OsNet.CoreLib --targetos:linux --targetarch:x64 \
             -O --nativelib --instruction-set:x86-64-v2 \
             --map:$(OUT)/kernel.map.xml

QEMU_TIMEOUT ?= 60

.PHONY: all iso run run-uefi test test-uefi check debug clean distclean

all: iso
iso: $(ISO)

$(ILC):
	dotnet restore tools/ilc-package -p:IlcVersion=$(ILC_VERSION) --nologo -v q

$(KERNEL_IL) $(CORELIB_IL) &: $(CS_SOURCES)
	dotnet build src/Kernel -c $(CONFIG) --nologo -v q

$(KERNEL_OBJ): $(KERNEL_IL) $(CORELIB_IL) | $(ILC)
	@mkdir -p $(OUT)
	$(ILC) $(KERNEL_IL) -r:$(CORELIB_IL) $(ILC_FLAGS) -o:$@

$(ENTRY_OBJ): boot/entry.S
	@mkdir -p $(OUT)
	clang --target=x86_64-elf -ffreestanding -mno-red-zone -c $< -o $@

$(KERNEL_ELF): $(ENTRY_OBJ) $(KERNEL_OBJ) boot/linker.ld
	ld.lld -T boot/linker.ld -nostdlib -static --no-pie -z max-page-size=0x1000 \
	       -Map=$(OUT)/kernel.map -o $@ $(ENTRY_OBJ) $(KERNEL_OBJ)

$(LIMINE)/limine: tools/fetch-limine.sh
	tools/fetch-limine.sh $(LIMINE)

$(ISO): $(KERNEL_ELF) boot/limine.conf $(LIMINE)/limine
	rm -rf $(ISO_ROOT)
	mkdir -p $(ISO_ROOT)/boot/limine $(ISO_ROOT)/EFI/BOOT
	cp $(KERNEL_ELF) $(ISO_ROOT)/boot/
	cp boot/limine.conf $(addprefix $(LIMINE)/,limine-bios.sys limine-bios-cd.bin limine-uefi-cd.bin) \
	   $(ISO_ROOT)/boot/limine/
	cp $(LIMINE)/BOOTX64.EFI $(ISO_ROOT)/EFI/BOOT/
	xorriso -as mkisofs -quiet -R -r -J -b boot/limine/limine-bios-cd.bin \
	        -no-emul-boot -boot-load-size 4 -boot-info-table -hfsplus \
	        -apm-block-size 2048 --efi-boot boot/limine/limine-uefi-cd.bin \
	        -efi-boot-part --efi-boot-image --protective-msdos-label \
	        $(ISO_ROOT) -o $@
	$(LIMINE)/limine bios-install $@ 2>/dev/null

run: $(ISO)
	tools/qemu.sh $(ISO)

run-uefi: $(ISO)
	tools/qemu.sh --uefi $(ISO)

debug: $(ISO)
	tools/qemu.sh --gdb $(ISO)

test: $(ISO)
	tools/qemu.sh --test --timeout=$(QEMU_TIMEOUT) --log=$(BUILD)/serial-bios.log $(ISO)

test-uefi: $(ISO)
	tools/qemu.sh --test --uefi --timeout=$(QEMU_TIMEOUT) --log=$(BUILD)/serial-uefi.log $(ISO)

check: test test-uefi

clean:
	rm -rf $(OUT) $(ISO_ROOT) $(ISO) $(BUILD)/bin $(BUILD)/obj $(BUILD)/*.log

distclean:
	rm -rf $(BUILD)
