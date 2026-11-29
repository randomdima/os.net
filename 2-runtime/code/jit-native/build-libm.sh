#!/usr/bin/env bash
# Builds musl's libm (src/math) with the kernel's code-generation flags into <out-dir>/libosnet-m.a.
# It provides the C math functions RyuJIT calls (constant folding) and app CoreLib's Math imports bind to,
# so both get the same results.
#
#   build-libm.sh <musl-source> <out-dir>
set -euo pipefail

musl=${1:?usage: build-libm.sh <musl-source> <out-dir>}
out=${2:?usage: build-libm.sh <musl-source> <out-dir>}
obj="$out/libm-obj"
rm -rf "$obj"
mkdir -p "$obj/include/bits"

# Generated headers, as musl's Makefile makes them.
sed -f "$musl/tools/mkalltypes.sed" "$musl/arch/x86_64/bits/alltypes.h.in" "$musl/include/alltypes.h.in" \
    > "$obj/include/bits/alltypes.h"
sed -n -e 's/__NR_/SYS_/p' < "$musl/arch/x86_64/bits/syscall.h.in" | cat "$musl/arch/x86_64/bits/syscall.h.in" - \
    > "$obj/include/bits/syscall.h"

flags=(-std=c99 -ffreestanding -nostdinc -fno-builtin -O2 -fno-pic -mcmodel=kernel -mno-red-zone
       -fno-stack-protector -fno-omit-frame-pointer -ffunction-sections -D_XOPEN_SOURCE=700
       -Wno-everything
       -I"$musl/arch/x86_64" -I"$musl/arch/generic" -I"$musl/src/include" -I"$musl/src/internal"
       -I"$obj/include" -I"$musl/include")

# Every src/math and src/fenv source, with the x86_64 directory's file replacing the generic one of the same
# name (fenv is x86_64 asm only). The linker pulls in only what is referenced.
objects=()
for dir in math fenv; do
    for generic in "$musl"/src/$dir/*.c; do
        name=$(basename "$generic" .c)
        source=$generic
        for arch in "$musl/src/$dir/x86_64/$name.c" "$musl/src/$dir/x86_64/$name.s" "$musl/src/$dir/x86_64/$name.S"; do
            [[ -f $arch ]] && source=$arch
        done
        clang --target=x86_64-elf "${flags[@]}" -c "$source" -o "$obj/$dir-$name.o"
        objects+=("$obj/$dir-$name.o")
    done
done
rm -f "$out/libosnet-m.a"
llvm-ar rcs "$out/libosnet-m.a" "${objects[@]}"
echo "build-libm: ${#objects[@]} objects"
