#!/usr/bin/env bash
# Spike S1 (OS-Plan.md section 6): compiles RyuJIT for x64 from dotnet/runtime v11.0.0 with kernel code-generation
# flags and lists the symbols it imports, i.e. what the kernel must provide to host the JIT.
#
#   2-runtime/code/tools/s1-clrjit/build.sh [work-dir]      (default: .tmp/s1)
set -euo pipefail

TAG=v11.0.0
work=${1:-.tmp/s1}
src=$work/runtime
mkdir -p "$work/obj"

if [[ ! -d $src ]]; then
    git clone -q --depth 1 --filter=blob:none --sparse --branch $TAG https://github.com/dotnet/runtime.git "$src"
    git -C "$src" sparse-checkout set src/coreclr/jit src/coreclr/jitshared src/coreclr/inc src/coreclr/pal/inc \
        src/coreclr/pal/prebuilt/inc src/coreclr/minipal src/native/minipal src/coreclr/gcinfo
fi
r=$src/src

flags=(
    -std=c++17 -fno-rtti -fexceptions -O2
    # Kernel code model: higher-half, no red zone (interrupts use thread stacks), no TLS-based stack protector.
    -fno-pic -mcmodel=kernel -mno-red-zone -fno-stack-protector -fno-omit-frame-pointer -ffunction-sections
    -Wno-invalid-offsetof -Wno-unused-parameter -Wno-unknown-pragmas -Wno-unused-variable -Wno-unused-value
    -Wno-unused-function -Wno-tautological-compare -Wno-unused-but-set-variable -Wno-unknown-warning-option
    -Wno-null-conversion
    # Definitions upstream's CMake applies to clrjit_unix_x64_x64 (configurecompiler.cmake, clrdefinitions.cmake, jit/CMakeLists.txt).
    -DTARGET_AMD64 -DTARGET_64BIT -DTARGET_UNIX -DUNIX_AMD64_ABI -DHOST_AMD64 -DHOST_64BIT -DHOST_UNIX
    -DFEATURE_NO_HOST -DSELF_NO_HOST -DFEATURE_SIMD -DFEATURE_HW_INTRINSICS -DFEATURE_MASKED_HW_INTRINSICS
    -DFEATURE_READYTORUN -DJIT_BUILD -DNDEBUG -D_FILE_OFFSET_BITS=64 -D__STDC_FORMAT_MACROS -DPAL_STDCPP_COMPAT
    -I$r/coreclr/jit -I$r/coreclr/jit/jitstd -I$r/coreclr/inc -I$r/coreclr/jitshared -I$r/coreclr/pal/inc
    -I$r/coreclr/pal/inc/rt -I$r/native -I$r/coreclr -I$r/coreclr/pal/prebuilt/inc -I$r/coreclr/minipal
    -include jitpch.h                                   # upstream's precompiled header, implicit in every TU
)

# JIT_SOURCES + JIT_NATIVE_TARGET_SOURCES + JIT_AMD64_SOURCES from jit/CMakeLists.txt.
sources=$(python3 -I - "$r/coreclr/jit/CMakeLists.txt" <<'PY'
import re, sys
text = open(sys.argv[1]).read()
for name in ("JIT_SOURCES", "JIT_NATIVE_TARGET_SOURCES", "JIT_AMD64_SOURCES"):
    block = re.search(r"set\s*\(\s*" + name + r"\s(.*?)\)", text, re.S).group(1)
    print("\n".join(t for t in block.split() if t.endswith(".cpp")))
PY
)

echo "$sources" | xargs -P "$(nproc)" -I{} sh -c 'clang++ "$@" -c '"$r"'/coreclr/jit/{} -o '"$work"'/obj/{}.o' _ "${flags[@]}"
ld.lld -r "$work"/obj/*.o -o "$work/clrjit-kernel.o"
llvm-nm -u "$work/clrjit-kernel.o" | awk '{print $2}' | sort | llvm-cxxfilt > "$work/imports.txt"
echo "objects: $(ls "$work"/obj/*.o | wc -l), imports: $(wc -l < "$work/imports.txt") (see $work/imports.txt)"
