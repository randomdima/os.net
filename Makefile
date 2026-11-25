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

CS_SOURCES := $(shell find src -name '*.cs' -o -name '*.csproj' -o -name '*.props') Directory.Build.props global.json

QEMU_TIMEOUT ?= 180
# Kernel command line for `make run*`/`make debug`, e.g. `make run CMDLINE=crash`.
CMDLINE ?=

.PHONY: all iso run run-uefi test test-uefi host-test system-test system-test-uefi check debug clean distclean FORCE

all: iso
iso: $(ISO) $(TEST_ISO)

$(KERNEL_OBJ): $(CS_SOURCES)
	dotnet publish src/Kernel -c $(CONFIG) -o $(BUILD)/kernel-publish --nologo -v q

$(ENTRY_OBJ): boot/entry.S third_party/fonts/terminus/ter-v16n.psf
	@mkdir -p $(OUT)
	clang --target=x86_64-elf -ffreestanding -mno-red-zone -c $< -o $@

# RyuJIT and its native support, from the pinned dotnet/runtime sources (native/jit/README.md).
RUNTIME_SRC := $(BUILD)/deps/runtime
JIT_LIB     := $(BUILD)/native/libosnet-jit.a

$(RUNTIME_SRC)/.complete: tools/fetch-runtime-sources.sh
	tools/fetch-runtime-sources.sh $(RUNTIME_SRC)

$(JIT_LIB): $(RUNTIME_SRC)/.complete tools/build-native-jit.sh $(wildcard native/jit/*)
	tools/build-native-jit.sh $(RUNTIME_SRC) $(BUILD)/native

$(KERNEL_ELF): $(ENTRY_OBJ) $(KERNEL_OBJ) $(JIT_LIB) boot/linker.ld
	ld.lld -T boot/linker.ld -nostdlib -static --no-pie -z max-page-size=0x1000 \
	       -Map=$(OUT)/kernel.map -o $@ $(ENTRY_OBJ) $(KERNEL_OBJ) $(JIT_LIB)

$(LIMINE)/limine: tools/fetch-limine.sh
	tools/fetch-limine.sh $(LIMINE)

# $(call make-iso,<output.iso>,<limine.conf>,<staging dir>)
define make-iso
	rm -rf $(3)
	mkdir -p $(3)/boot/limine $(3)/EFI/BOOT
	cp $(KERNEL_ELF) $(3)/boot/
	cp $(2) $(3)/boot/limine/limine.conf
	cp $(addprefix $(LIMINE)/,limine-bios.sys limine-bios-cd.bin limine-uefi-cd.bin) $(3)/boot/limine/
	cp $(LIMINE)/BOOTX64.EFI $(3)/EFI/BOOT/
	xorriso -as mkisofs -quiet -R -r -J -b boot/limine/limine-bios-cd.bin \
	        -no-emul-boot -boot-load-size 4 -boot-info-table -hfsplus \
	        -apm-block-size 2048 --efi-boot boot/limine/limine-uefi-cd.bin \
	        -efi-boot-part --efi-boot-image --protective-msdos-label \
	        $(3) -o $(1)
	$(LIMINE)/limine bios-install $(1) 2>/dev/null
endef

# Rewritten only when CMDLINE changes, so the image is not rebuilt needlessly.
$(BUILD)/limine-run.conf: boot/limine.conf FORCE
	@mkdir -p $(BUILD)
	@sed 's|^\(\s*path:.*\)$$|\1\n    cmdline: $(CMDLINE)|' $< > $@.new
	@cmp -s $@.new $@ && rm $@.new || mv $@.new $@

$(ISO): $(KERNEL_ELF) $(BUILD)/limine-run.conf $(LIMINE)/limine
	$(call make-iso,$@,$(BUILD)/limine-run.conf,$(ISO_ROOT))

# Same kernel; the `test` command-line flag makes it run the in-kernel suites and report to the host.
$(BUILD)/limine-test.conf: boot/limine.conf
	sed 's|^\(\s*path:.*\)$$|\1\n    cmdline: test|' $< > $@

$(TEST_ISO): $(KERNEL_ELF) $(BUILD)/limine-test.conf $(LIMINE)/limine
	$(call make-iso,$@,$(BUILD)/limine-test.conf,$(ISO_ROOT)-test)

run: $(ISO)
	tools/qemu.sh $(ISO)

run-uefi: $(ISO)
	tools/qemu.sh --uefi $(ISO)

debug: $(ISO)
	tools/qemu.sh --gdb $(ISO)

test: $(TEST_ISO)
	tools/qemu.sh --test --timeout=$(QEMU_TIMEOUT) --log=$(BUILD)/serial-bios.log --symbols=$(KERNEL_ELF) $(TEST_ISO)

test-uefi: $(TEST_ISO)
	tools/qemu.sh --test --uefi --timeout=$(QEMU_TIMEOUT) --log=$(BUILD)/serial-uefi.log --symbols=$(KERNEL_ELF) $(TEST_ISO)

host-test:
	dotnet test tests/HostTests --nologo -v q

# The normal image (no kernel command line), driven through the kernel shell over serial.
$(BUILD)/osnet-system.iso: $(KERNEL_ELF) boot/limine.conf $(LIMINE)/limine
	$(call make-iso,$@,boot/limine.conf,$(ISO_ROOT)-system)

system-test: $(BUILD)/osnet-system.iso
	python3 -I tools/system-test.py $< --timeout=$(QEMU_TIMEOUT) --log=$(BUILD)/serial-system.log

system-test-uefi: $(BUILD)/osnet-system.iso
	python3 -I tools/system-test.py $< --uefi --timeout=$(QEMU_TIMEOUT) --log=$(BUILD)/serial-system-uefi.log

check: host-test test test-uefi system-test system-test-uefi

clean:
	rm -rf $(OUT) $(BUILD)/kernel-publish $(ISO_ROOT) $(ISO_ROOT)-test $(ISO_ROOT)-system $(ISO) $(TEST_ISO) $(BUILD)/osnet-system.iso $(BUILD)/limine-test.conf $(BUILD)/limine-run.conf $(BUILD)/bin $(BUILD)/obj $(BUILD)/*.log

distclean:
	rm -rf $(BUILD)
