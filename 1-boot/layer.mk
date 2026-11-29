# 1-boot's build: the asm shim, upstream's standalone GC with its glue, Limine. Included by the root Makefile.

$(ENTRY_OBJ): 1-boot/machine/boot/entry.S common/third_party/fonts/terminus/ter-v16n.psf
	@mkdir -p $(OUT)
	clang --target=x86_64-elf -ffreestanding -mno-red-zone -c $< -o $@

# Upstream's standalone GC and its glue, from the same sources (1-boot/memory/gc-native, OS-Plan.md §3.9).
GC_LIB      := $(BUILD)/native/libosnet-gc.a

$(GC_LIB): $(RUNTIME_SRC)/.complete 1-boot/memory/gc-native/build-native-gc.sh $(wildcard 1-boot/memory/gc-native/*)
	1-boot/memory/gc-native/build-native-gc.sh $(RUNTIME_SRC) $(BUILD)/native

$(LIMINE)/limine: 1-boot/machine/boot/fetch-limine.sh
	1-boot/machine/boot/fetch-limine.sh $(LIMINE)
