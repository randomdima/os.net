#!/usr/bin/env bash
# Boots an os.net image in QEMU.
#
#   qemu.sh [--test] [--uefi] [--gdb] [--smp=N] [--timeout=SECONDS] [--log=FILE] [--symbols=ELF] [--disk=FILE]
#           [--keep-disk-writes] [--gpu=2d|venus] [--hostmem=SIZE] [--tcg] [<image.iso>]
#
#   Without an image, the normal image `dotnet build` built (build/osnet.iso) with its data disk (build/osnet-disk.img)
#   unless --disk names another: `dotnet build && common/tools/qemu.sh --gpu=venus`.
#
#   --test     headless; exit 0 iff the kernel reports success through isa-debug-exit
#   --uefi     boot through OVMF instead of SeaBIOS
#   --gdb      wait for a debugger on tcp::1234 before the first instruction
#   --tcg      QEMU's emulator even where KVM is available (timing bounds that only TCG stretches, Tech-Debt T5)
#   --smp      number of CPUs (default 4)
#   --log      also copy serial output to FILE
#   --symbols  kernel ELF; on a failed test, panic stack frames from the log are symbolised against it
#   --disk     raw disk image attached as a virtio-blk device (modern transport only); with --test, writes are
#              discarded (snapshot) unless --keep-disk-writes
#   --gpu=2d   virtio-vga instead of the standard VGA: the host's virtio-gpu driver (GPU-Plan.md V1) shows the console
#              on its scanout, and resizing QEMU's window changes the mode; boot, panics and the recovery shell use
#              its VGA side, as with the standard VGA
#   --gpu=venus  virtio-gpu-gl-pci with blob resources, Venus and a host-visible region of --hostmem (default 1G) in a
#              64-bit prefetchable BAR (GPU-Plan.md V2); guest RAM comes from a memfd the render server can share.
#              Needs KVM, a GL display and a host GPU's render node: a GTK window with GL, or egl-headless with --test.
#              There is no VGA: boot and the nucleus's log are on serial until the host's driver shows the console
set -euo pipefail

test_mode=0 uefi=0 gdb=0 smp=4 timeout_s=60 log="" symbols="" disk="" keep_disk_writes=0 gpu="" hostmem=1G image="" tcg=0
for arg in "$@"; do
    case "$arg" in
        --test) test_mode=1 ;;
        --uefi) uefi=1 ;;
        --gdb) gdb=1 ;;
        --smp=*) smp=${arg#*=} ;;
        --timeout=*) timeout_s=${arg#*=} ;;
        --log=*) log=${arg#*=} ;;
        --symbols=*) symbols=${arg#*=} ;;
        --disk=*) disk=${arg#*=} ;;
        --keep-disk-writes) keep_disk_writes=1 ;;
        --gpu=2d) gpu=2d ;;
        --gpu=venus) gpu=venus ;;
        --hostmem=*) hostmem=${arg#*=} ;;
        --tcg) tcg=1 ;;
        -*) echo "unknown option: $arg" >&2; exit 2 ;;
        *) image=$arg ;;
    esac
done
if [[ -z "$image" ]]; then
    root=$(cd "$(dirname "$0")/../.." && pwd)
    image=$root/build/osnet.iso
    disk=${disk:-$root/build/osnet-disk.img}
fi
[[ -f "$image" ]] || { echo "qemu.sh: no $image (dotnet build makes it)" >&2; exit 2; }

# x86-64-v2 is the kernel's ISA floor (see 1-boot/machine/boot/entry.S); TCG's default qemu64 model lacks it. host-cache-info shows the
# host's caches in CPUID instead of QEMU's made-up ones (a 16 MiB L3): the GC caps gen0 at the L3 (Tech-Debt R40).
memory=512M
machine=q35
if [[ $gpu == venus ]]; then
    machine+=",memory-backend=ram"
fi
args=(
    -machine "$machine" -cpu max,host-cache-info=on -m "$memory" -smp "$smp"
    -cdrom "$image" -boot order=d       # the CD first: a data disk is not bootable
    -no-reboot
    -device isa-debug-exit,iobase=0xf4,iosize=0x04
    -device virtio-net-pci,netdev=net0,disable-legacy=on
    # Input (Input-Plan.md I0): a virtio keyboard, mouse and tablet beside q35's PS/2 keyboard.
    -device virtio-keyboard-pci,disable-legacy=on
    -device virtio-mouse-pci,disable-legacy=on
    -device virtio-tablet-pci,disable-legacy=on
)
# QEMU's user-mode network: DHCP, gateway 10.0.2.2. Interactive runs forward host port $OSNET_HTTP_PORT
# (default 8080) to the guest's 8080, where `run httpd` listens.
netdev="user,id=net0"
(( test_mode )) || netdev+=",hostfwd=tcp:127.0.0.1:${OSNET_HTTP_PORT:-8080}-:8080"
args+=(-netdev "$netdev")
if [[ -e /dev/kvm && -w /dev/kvm ]] && (( ! tcg )); then
    args+=(-accel kvm)
else
    args+=(-accel tcg)
fi
if [[ -n "$disk" ]]; then
    drive="file=$disk,if=none,id=disk0,format=raw"
    (( test_mode && ! keep_disk_writes )) && drive+=",snapshot=on"
    args+=(-drive "$drive" -device virtio-blk-pci,drive=disk0,disable-legacy=on)
fi
if [[ $gpu == 2d ]]; then
    args+=(-vga none -device virtio-vga,disable-legacy=on)
elif [[ $gpu == venus ]]; then
    args+=(-object "memory-backend-memfd,id=ram,size=$memory" -vga none
           -device "virtio-gpu-gl-pci,blob=true,venus=true,hostmem=$hostmem")
fi
if (( uefi )); then
    # Stateless (no NVRAM) firmware image; location differs per distro. Override with $OVMF.
    ovmf=${OVMF:-}
    for candidate in /usr/share/edk2/ovmf/OVMF.stateless.fd /usr/share/ovmf/OVMF.fd /usr/share/qemu/OVMF.fd; do
        [[ -z "$ovmf" && -f "$candidate" ]] && ovmf=$candidate
    done
    [[ -n "$ovmf" ]] || { echo "qemu.sh: no OVMF firmware found; set OVMF=<path>" >&2; exit 2; }
    args+=(-bios "$ovmf")
fi
if (( gdb )); then
    args+=(-s -S)
fi
if (( test_mode )); then
    if [[ $gpu == venus ]]; then
        args+=(-display egl-headless)
    else
        args+=(-display none)
    fi
    # A run that times out gets an NMI first: every CPU prints its state and every thread's stack (Tech-Debt T20).
    monitor="${image%.iso}.monitor"
    args+=(-monitor "unix:$monitor,server=on,wait=off" -d guest_errors,cpu_reset -D "${image%.iso}.qemu.log")
fi

if [[ -n "$log" ]]; then
    args+=(-chardev "stdio,id=serial0,logfile=$log,signal=on" -serial chardev:serial0)
else
    args+=(-serial stdio)
fi

if (( ! test_mode )); then
    # A QEMU without its GUI modules (e.g. Fedora's qemu-system-x86-core alone, as in a Toolbx) falls back to VNC silently.
    if ! qemu-system-x86_64 -display help 2>/dev/null | grep -qxE 'gtk|sdl'; then
        echo "qemu.sh: no gtk/sdl display in this QEMU (install qemu-ui-gtk); screen on VNC localhost:5900, serial console here" >&2
        if [[ $gpu == venus ]]; then
            args+=(-display egl-headless -vnc 127.0.0.1:0)
        else
            args+=(-display none -vnc 127.0.0.1:0)
        fi
    elif [[ $gpu == venus ]]; then
        args+=(-display gtk,gl=on)
    fi
    exec qemu-system-x86_64 "${args[@]}"
fi

send_nmi() {
    python3 -I - "$1" <<'PYTHON'
import socket, sys, time
monitor = socket.socket(socket.AF_UNIX)
monitor.settimeout(5)
monitor.connect(sys.argv[1])
monitor.recv(4096)
monitor.sendall(b"nmi\n")
time.sleep(0.5)
PYTHON
}

# QEMU stays in this script's process group (no job control), so its stdio serial keeps the terminal (VS Code's
# included) and Ctrl+C reaches it; `<&0` keeps stdin, which a background command would otherwise lose.
status=0
timed_out="${image%.iso}.timed-out"
rm -f "$timed_out"
qemu-system-x86_64 "${args[@]}" <&0 &
qemu_pid=$!
(
    trap 'kill "$sleeper" 2>/dev/null; exit 0' TERM
    sleep "$timeout_s" &
    sleeper=$!
    wait "$sleeper"
    touch "$timed_out"
    send_nmi "$monitor" >/dev/null 2>&1 || true
    sleep 10                            # the dump goes out over serial at 115200 baud
    kill "$qemu_pid" 2>/dev/null || true
) &
watchdog_pid=$!
wait "$qemu_pid" || status=$?
kill "$watchdog_pid" 2>/dev/null || true
wait "$watchdog_pid" 2>/dev/null || true
if [[ -e "$timed_out" ]]; then
    status=124
    rm -f "$timed_out"
fi
rm -f "$monitor"

# isa-debug-exit: QEMU status = (value << 1) | 1; values are OsNet.Kernel.Platform.QemuDebugExit.
# Host Mesa's GL driver crashes destroying QEMU's virgl context at exit once the device was reset (GPU-Plan.md V2): a
# Venus run whose log shows the kernel's own verdict passed is judged by that verdict.
if [[ $gpu == venus && $status == 139 && -n "$log" ]] && grep -aqE '^\[test\] summary: [0-9]+ passed, 0 failed' "$log"; then
    echo "qemu: QEMU crashed at exit (SIGSEGV) after the tests passed: the known virgl teardown crash"
    status=33
fi
case $status in
    33) echo "qemu: PASS"; exit 0 ;;
    35) echo "qemu: FAIL (kernel reported failure)" ;;
    124) echo "qemu: FAIL (timeout after ${timeout_s}s)" ;;
    *) echo "qemu: FAIL (exit status $status)" ;;
esac
if [[ -n "$log" && -n "$symbols" ]] && grep -aqE '^\s+(in|at) 0x' "$log"; then
    echo "symbolised stack:"
    "$(dirname "$0")/symbolize.sh" "$log" "$symbols"
fi
exit 1
