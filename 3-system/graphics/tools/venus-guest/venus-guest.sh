#!/usr/bin/env bash
# Boots a Fedora Cloud guest with QEMU's Venus device, the reference for the host side of Venus (GPU-Plan.md V0).
#
#   venus-guest.sh [--gtk] [--keep] [--timeout=SECONDS]
#
# On first use the Fedora Cloud image is downloaded into .tmp/venus/ and checked against Fedora's checksum file. Each
# run boots a fresh overlay with a cloud-init (NoCloud) seed: it installs the Vulkan driver and tools, prints
# `vulkaninfo --summary`, builds and runs 3-system/graphics/tools/venus-guest/hostvisible.c (maps host-visible memory, which maps a
# host-memory blob), and powers off. Its output goes to the serial console here and to .tmp/venus/serial.log.
#
#   --gtk      show the guest's screen in a GTK window with GL (default: egl-headless, no window)
#   --keep     keep the previous run's overlay: packages are installed already, the checks run again
#   --timeout  give up after this long (default 900 s)
set -euo pipefail

release=45 build=1.4 display=egl-headless keep=0 timeout_s=900
for arg in "$@"; do
    case "$arg" in
        --gtk) display=gtk,gl=on ;;
        --keep) keep=1 ;;
        --timeout=*) timeout_s=${arg#*=} ;;
        *) echo "unknown option: $arg" >&2; exit 2 ;;
    esac
done

root=$(git -C "$(dirname "$0")" rev-parse --show-toplevel)
work=$root/.tmp/venus
mkdir -p "$work/dl" "$work/seed"
base=$work/dl/fedora$release.qcow2
if [[ ! -f $base ]]; then
    url=https://dl.fedoraproject.org/pub/fedora/linux/releases/$release/Cloud/x86_64/images
    curl -fL -o "$base.part" "$url/Fedora-Cloud-Base-Generic-$release-$build.x86_64.qcow2"
    curl -fsL -o "$work/dl/CHECKSUM" "$url/Fedora-Cloud-$release-$build-x86_64-CHECKSUM"
    expected=$(sed -n "s/^SHA256 (Fedora-Cloud-Base-Generic-$release-$build.x86_64.qcow2) = //p" "$work/dl/CHECKSUM")
    [[ $(sha256sum < "$base.part" | cut -d' ' -f1) == "$expected" ]] || { echo "venus-guest.sh: checksum mismatch" >&2; exit 1; }
    mv "$base.part" "$base"
fi

overlay=$work/overlay.qcow2
if (( ! keep )) || [[ ! -f $overlay ]]; then
    rm -f "$overlay"
    qemu-img create -q -f qcow2 -F qcow2 -b "$base" "$overlay" 20G
fi

# A new instance-id makes cloud-init run the checks again on a kept overlay.
cat > "$work/seed/meta-data" <<EOF
instance-id: venus-$(date +%s)
local-hostname: venus
EOF
cat > "$work/seed/user-data" <<EOF
#cloud-config
packages: [mesa-vulkan-drivers, vulkan-tools, vulkan-loader-devel, gcc]
write_files:
  - path: /root/hostvisible.c
    encoding: b64
    content: $(base64 -w0 "$root/3-system/graphics/tools/venus-guest/hostvisible.c")
runcmd:
  - [sh, -c, 'exec > /dev/ttyS0 2>&1; echo VENUS-BEGIN; uname -r; dmesg | grep -i virtio.gpu; vulkaninfo --summary; gcc -O2 -o /root/hostvisible /root/hostvisible.c -lvulkan && /root/hostvisible; echo "VENUS-END status \$?"; poweroff']
EOF
xorriso -as mkisofs -quiet -V cidata -J -r -o "$work/seed.iso" "$work/seed"

# Venus needs: a GL display (egl-headless or gtk,gl=on), blob resources and a host-memory window for host-visible
# Vulkan memory, and guest RAM the render server can share (memfd).
args=(
    -machine q35,memory-backend=ram -accel kvm -cpu host -smp 4 -m 4G
    -object memory-backend-memfd,id=ram,size=4G
    -nodefaults -vga none -display "$display"
    -device virtio-gpu-gl-pci,blob=true,venus=true,hostmem=1G
    -drive file="$overlay",if=virtio,format=qcow2
    -drive file="$work/seed.iso",media=cdrom,format=raw
    -netdev user,id=net0 -device virtio-net-pci,netdev=net0
    -chardev stdio,id=serial0,logfile="$work/serial.log",signal=on -serial chardev:serial0
)
timeout "$timeout_s" qemu-system-x86_64 "${args[@]}"
