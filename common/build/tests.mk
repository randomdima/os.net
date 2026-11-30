# The test targets and tiers, measurements and cleaning. Included by the root Makefile, last.

# Test runs boot from their own copies of the data disk, so they do not contend for QEMU's image lock with `make run`.
# The BIOS run keeps its writes, which fsck.fat then checks: the FAT driver must leave a consistent file system behind.
# The network tests talk to a UDP and TCP echo server on the host, which the guest reaches as 10.0.2.2:5555 (DNS on
# 5556). The port is fixed in the test image, so runs needing it take turns (3-system/io/network/tools/echo-server/with-echo-server.sh).
# The suites run with virtio-vga (--gpu=2d), so the host's virtio-gpu self-tests (host.virtio_gpu_*) run under both
# firmwares; the system test keeps the standard VGA, so the terminal on the firmware framebuffer stays covered.
WITH_ECHO := 3-system/io/network/tools/echo-server/with-echo-server.sh 5555

test: images
	cp $(DISK_IMG) $(BUILD)/test-disk.img
	$(WITH_ECHO) common/tools/qemu.sh --test --gpu=2d --smp=$(SMP) --timeout=$(QEMU_TIMEOUT) --log=$(BUILD)/serial-bios$(SMP_SUFFIX).log --symbols=$(KERNEL_ELF) \
	    --disk=$(BUILD)/test-disk.img --keep-disk-writes $(TEST_ISO)
	fsck.fat -n $(BUILD)/test-disk.img

test-uefi: images
	cp $(DISK_IMG) $(BUILD)/test-disk-uefi.img
	$(WITH_ECHO) common/tools/qemu.sh --test --uefi --gpu=2d --smp=$(SMP) --timeout=$(QEMU_TIMEOUT) --log=$(BUILD)/serial-uefi$(SMP_SUFFIX).log --symbols=$(KERNEL_ELF) \
	    --disk=$(BUILD)/test-disk-uefi.img $(TEST_ISO)

# The in-kernel suites on 1, 2, 4 and 8 CPUs (BIOS), one after another.
test-smp: images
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

system-test: system-image
	cp $(DISK_IMG) $(BUILD)/system-disk.img
	python3 -I common/tests/system-test.py $(SYSTEM_ISO) --smp=$(SMP) --timeout=$(QEMU_TIMEOUT) --log=$(BUILD)/serial-system.log $(ONLY_OPTION) --disk=$(BUILD)/system-disk.img

system-test-uefi: system-image
	cp $(DISK_IMG) $(BUILD)/system-disk-uefi.img
	python3 -I common/tests/system-test.py $(SYSTEM_ISO) --uefi --smp=$(SMP) --timeout=$(QEMU_TIMEOUT) --log=$(BUILD)/serial-system-uefi.log $(ONLY_OPTION) --disk=$(BUILD)/system-disk-uefi.img

# The virtio-gpu driver on the normal image with virtio-vga (GPU-Plan.md V1, common/tests/system-test.py --gpu): the console and
# a test image checked through QEMU's screendump, the cursor, a mode change asked for through QEMU's VNC server, and
# present timings. QEMU's virtio-gpu 2D needs no host GPU, so it is part of `check`.
gpu-test: system-image
	cp $(DISK_IMG) $(BUILD)/gpu-disk.img
	python3 -I common/tests/system-test.py $(SYSTEM_ISO) --gpu --smp=$(SMP) --timeout=$(QEMU_TIMEOUT) --log=$(BUILD)/serial-gpu.log $(ONLY_OPTION) --disk=$(BUILD)/gpu-disk.img

# The Venus tier (GPU-Plan.md V2-V5), opt-in: it needs KVM, a host GPU's render node, and QEMU with Venus and
# egl-headless, and skips, saying which is missing (4-apps/graphics/tests/harness/gpu_harness.py preflight; then the guest's capsets). First the
# system test (common/tests/system-test.py --venus): the shell's `gpu` commands and timings, the Vulkan samples, each harness
# scene compared with its reference image off screen, from the swapchain and from the scanout (read through QEMU's VNC
# server; mismatches and difference maps go to build/gpu-harness), and the run's measurements judged against
# 4-apps/graphics/tests/harness/gpu-baseline.json. Then the in-kernel suites with the host's self-tests under virtio-gpu-gl (not with ONLY=).
venus-test:
	@status=0; python3 -I 4-apps/graphics/tests/harness/gpu_harness.py preflight || status=$$?; \
	if [ $$status -eq 0 ]; then $(MAKE) --no-print-directory venus-run; elif [ $$status -ne 77 ]; then exit $$status; fi

venus-run: system-image
	cp $(DISK_IMG) $(BUILD)/venus-disk.img
	@status=0; python3 -I common/tests/system-test.py $(SYSTEM_ISO) --venus --smp=$(SMP) --timeout=$(QEMU_TIMEOUT) \
	    --log=$(BUILD)/serial-venus-system.log $(ONLY_OPTION) --disk=$(BUILD)/venus-disk.img --keep-disk-writes || status=$$?; \
	if [ $$status -eq 77 ]; then exit 0; elif [ $$status -ne 0 ]; then exit $$status; fi; \
	$(if $(ONLY),true,$(MAKE) --no-print-directory venus-kernel)

venus-kernel: images
	cp $(DISK_IMG) $(BUILD)/venus-test-disk.img
	$(WITH_ECHO) common/tools/qemu.sh --test --gpu=venus --smp=$(SMP) --timeout=$(QEMU_TIMEOUT) --log=$(BUILD)/serial-venus$(SMP_SUFFIX).log \
	    --symbols=$(KERNEL_ELF) --disk=$(BUILD)/venus-test-disk.img $(TEST_ISO)

# The repository's own rules (Restructure-Plan.md §4.1): folders, layer references, Markdown links.
tree-check:
	python3 -I common/build/check-structure.py
	python3 -I common/build/check-layers.py
	python3 -I common/build/check-links.py

# The harness's reference images (4-apps/graphics/tests/reference), rendered by the same app assemblies on stock .NET and the host's
# own Vulkan driver. Run on purpose when a scene changes (SCENES="cubes" for some), and look at the images before
# committing them.
SCENES ?=
gpu-reference: images
	python3 -I 4-apps/graphics/tests/harness/gpu_harness.py references $(SCENES)

# Makes the last Venus run's measurements (build/gpu-harness/measured.json) the baseline (4-apps/graphics/tests/harness/gpu-baseline.json);
# refuses a run measured while the host was busy, unless FORCE=1.
gpu-baseline:
	python3 -I 4-apps/graphics/tests/harness/gpu_harness.py baseline record

# Test tiers (OS-Plan.md §7): run the tier a change touches; `check` is the full gate.
unit: tree-check host-test
kernel: test
e2e: system-test gpu-test
matrix: test-uefi system-test-uefi test-smp test-gcstress
check-fast: unit kernel
check: unit kernel e2e test-uefi system-test-uefi

# Network and HTTP measurements on the normal image: boot time to the host's shell, `net bench` against the echo
# server, and 4-apps/web/Web's latency and throughput through the port forward (common/tests/system-test.py --bench). `PROFILE=1`
# profiles 4-apps/web/Web's warmed-up load instead (common/tools/profile-report.py build/serial-bench.log build/kernel/osnet-kernel.elf).
net-bench: system-image
	cp $(DISK_IMG) $(BUILD)/bench-disk.img
	$(WITH_ECHO) python3 -I common/tests/system-test.py $(SYSTEM_ISO) --bench $(if $(PROFILE),--profile) --smp=$(SMP) --timeout=$(QEMU_TIMEOUT) --log=$(BUILD)/serial-bench.log --disk=$(BUILD)/bench-disk.img

clean:
	rm -rf $(BUILD)/kernel $(BUILD)/kernel-publish $(BUILD)/iso_root* $(BUILD)/*.iso $(BUILD)/osnet.jitcache $(BUILD)/limine-*.conf \
	       $(BUILD)/bin $(BUILD)/obj $(BUILD)/*.log

distclean:
	rm -rf $(BUILD)
