# The images: the data disk, the reflection metadata, the boot image's JIT cache and the ISOs; running them.
# Included by the root Makefile, after the layers.

DISK_APP_DLLS := $(DISKHELLO_DLL) $(INPUTECHO_DLL) $(GREETSERVER_DLL) $(GREETCLIENT_DLL) $(HOSTILE_DLL) $(VKCOMPUTE_DLL) $(MANDELBROT_DLL) $(TEXT3D_DLL) $(TRIANGLE_DLL) $(CUBES_DLL) $(TEXTURES_DLL) $(HTMLVIEW_DLL) $(SETTINGS_DLL) $(TASKLIST_DLL)

# Libraries beside the disk's apps: in /disk/apps, without manifests of their own.
DISK_LIB_DLLS := $(DISKHELLO_LIB_DLL)

APP_DLLS    := $(SMOKE_DLL) $(OBJECTS_DLL) $(HELLO_DLL) $(THREADS_DLL) $(TASKS_DLL) $(FAULT_DLL) $(BCL_DLL) $(PRIMES_DLL) $(NET_DLL) $(HTTPD_DLL) $(MISSING_DLL) $(DISKBENCH_DLL) $(SCHEDBENCH_DLL) $(RUNTIMEBENCH_DLL) $(LEAKY_DLL) $(CHURN_DLL) $(JSON_DLL) $(DERIVED_DLL)

CONSOLE_FONT := common/third_party/fonts/terminus/ter-v16n.psf

# What the disk's ASP.NET Core apps reference of the shared framework, directly or not, beyond the ramdisk's; rewritten
# only when it changes. Static references only: an assembly an app loads by name alone would need adding.
DISK_ASPNET_LIST := $(BUILD)/disk-aspnet.list

# Data disk (virtio-blk): a FAT32 file system with files the storage tests read.
DISK_IMG := $(BUILD)/osnet-disk.img
DISK_FILES := $(wildcard 4-apps/dev/disk/*)

# What the host's app manager reads beside each disk app: its private assemblies and the shared frameworks it needs.
DISK_APP_MANIFESTS = $(foreach app,$(DISK_APP_DLLS) $(CSC_DLL) $(CSI_DLL) $(DISK_ASPNET_DLLS),$(app:.dll=.deps.json) $(app:.dll=.runtimeconfig.json))

$(DISK_IMG): $(DISK_FILES) $(DISK_APP_DLLS) $(DISK_LIB_DLLS) $(DISK_UI_DLLS) $(UI_FONTS) $(DISK_COMPILER_DLLS) $(DISK_ASPNET_DLLS) $(DISK_ASPNET_LIST) $(DISK_SHARED_DLLS) $(BUILD_FILES_STAMP)
	@mkdir -p $(BUILD)
	rm -f $@
	truncate -s 128M $@
	mkfs.fat -F 32 -n OSNET $@ >/dev/null
	mmd -i $@ ::/docs ::/apps ::/apps/fonts ::/shared ::/shared/Microsoft.AspNetCore.App ::/pages
	mcopy -i $@ $(DISK_APP_DLLS) $(DISK_LIB_DLLS) $(DISK_UI_DLLS) $(DISK_COMPILER_DLLS) $(DISK_ASPNET_DLLS) $(DISK_APP_MANIFESTS) ::/apps/
	mcopy -i $@ $(UI_FONTS) ::/apps/fonts/
	mcopy -i $@ $(UI_PAGES_DIR)/* ::/pages/
	mcopy -i $@ $$(cat $(DISK_ASPNET_LIST)) ::/shared/Microsoft.AspNetCore.App/
	$(if $(DISK_SHARED_DLLS),mcopy -i $@ $(DISK_SHARED_DLLS) ::/shared/)
	mcopy -i $@ $(DISK_FILES) ::/
	mcopy -i $@ 4-apps/dev/disk/readme.txt ::/docs/nested.txt
	for i in $$(seq 1280); do printf 0123456789abcdef; done > $(BUILD)/pattern.bin
	mcopy -i $@ $(BUILD)/pattern.bin "::/docs/A long file name.bin"
	for i in $$(seq 256); do cat $(BUILD)/pattern.bin $(BUILD)/pattern.bin $(BUILD)/pattern.bin $(BUILD)/pattern.bin $(BUILD)/pattern.bin; done | head -c 4194304 > $(BUILD)/bench.bin
	mcopy -i $@ $(BUILD)/bench.bin ::/bench.bin

IMAGE_METADATA := $(BUILD)/osnet.metadata

$(DISK_ASPNET_LIST): $(METADATA_GEN) $(DISK_ASPNET_DLLS) $(BUILD_FILES_STAMP)
	@dotnet $(METADATA_GEN) --closure-in=$(ASPNET_DIR) $(DISK_ASPNET_DLLS) | grep -vxF $(addprefix -e ,$(HOST_FRAMEWORK)) > $@.new
	@cmp -s $@.new $@ && rm $@.new || mv $@.new $@

$(IMAGE_METADATA): $(METADATA_GEN) $(FRAMEWORK_LIST) $(SYSTEM_DLLS) $(APP_DLLS) $(DISK_APP_DLLS) $(DISK_LIB_DLLS) $(DISK_UI_DLLS) $(DISK_SHARED_DLLS) $(DISK_COMPILER_DLLS) $(DISK_ASPNET_DLLS) $(DISK_ASPNET_LIST) $(BUILD_FILES_STAMP)
	@dotnet $(METADATA_GEN) --out=$@ --references=$(FRAMEWORK_PACK)/lib/net11.0 $$(cat $(FRAMEWORK_LIST)) $(SYSTEM_DLLS) $(APP_DLLS) $(DISK_APP_DLLS) $(DISK_LIB_DLLS) $(DISK_UI_DLLS) $(DISK_SHARED_DLLS) $(DISK_COMPILER_DLLS) $(DISK_ASPNET_DLLS) $$(cat $(DISK_ASPNET_LIST))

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

$(BUILD)/limine-train.conf: 1-boot/machine/boot/limine.conf $(BUILD_FILES_STAMP)
	@sed 's|^\(\s*path:.*\)$$|\1\n    cmdline: jitcache.train|' $< > $@

$(BUILD)/osnet-train.iso: $(KERNEL_ELF) $(APP_DLLS) $(SYSTEM_DLLS) $(CONSOLE_FONT) $(LAYOUT_FILES) $(IMAGE_METADATA) $(BUILD_FILES_STAMP) $(BUILD)/limine-train.conf $(LIMINE)/limine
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

$(ISO): $(KERNEL_ELF) $(APP_DLLS) $(SYSTEM_DLLS) $(CONSOLE_FONT) $(LAYOUT_FILES) $(IMAGE_METADATA) $(JITCACHE) $(BUILD_FILES_STAMP) $(BUILD)/limine-run.conf $(LIMINE)/limine
	$(call make-iso,$@,$(BUILD)/limine-run.conf,$(ISO_ROOT),$(JITCACHE))

# Same kernel; the `test` command-line flag makes it run the in-kernel suites and report to the host.
# `make test TESTS=ee.` runs only the tests whose names start with the prefix; `PROFILE=1` samples every CPU
# and reports at the end (common/tools/profile-report.py build/serial-bios.log build/kernel/osnet-kernel.elf); CMDLINE adds
# kernel command-line flags (e.g. `CMDLINE=eh-trace`).
TESTS ?=
$(BUILD)/limine-test.conf: 1-boot/machine/boot/limine.conf FORCE
	@sed 's|^\(\s*path:.*\)$$|\1\n    cmdline: test app.OsNet.Tests.Answer=42$(if $(TESTS), tests=$(TESTS))$(if $(PROFILE), profile)$(if $(CMDLINE), $(CMDLINE))|' $< > $@.new
	@cmp -s $@.new $@ && rm $@.new || mv $@.new $@

$(TEST_ISO): $(KERNEL_ELF) $(APP_DLLS) $(SYSTEM_DLLS) $(CONSOLE_FONT) $(LAYOUT_FILES) $(IMAGE_METADATA) $(JITCACHE) $(BUILD_FILES_STAMP) $(BUILD)/limine-test.conf $(LIMINE)/limine
	$(call make-iso,$@,$(BUILD)/limine-test.conf,$(ISO_ROOT)-test,$(JITCACHE))

run: $(ISO) $(DISK_IMG)
	common/tools/qemu.sh --smp=$(SMP) --disk=$(DISK_IMG) $(GPU_OPTION) $(ISO)

run-uefi: $(ISO) $(DISK_IMG)
	common/tools/qemu.sh --uefi --smp=$(SMP) --disk=$(DISK_IMG) $(GPU_OPTION) $(ISO)

debug: $(ISO) $(DISK_IMG)
	common/tools/qemu.sh --gdb --smp=$(SMP) --disk=$(DISK_IMG) $(GPU_OPTION) $(ISO)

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

$(BUILD)/osnet-system.iso: $(KERNEL_ELF) $(APP_DLLS) $(SYSTEM_DLLS) $(CONSOLE_FONT) $(LAYOUT_FILES) $(IMAGE_METADATA) $(JITCACHE) $(BUILD_FILES_STAMP) $(BUILD)/limine-system.conf $(LIMINE)/limine
	$(call make-iso,$@,$(BUILD)/limine-system.conf,$(ISO_ROOT)-system,$(JITCACHE))
