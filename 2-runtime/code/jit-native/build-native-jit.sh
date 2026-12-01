#!/usr/bin/env bash
# Builds RyuJIT and its kernel support into one static library for the kernel image.
#
#   build-native-jit.sh <runtime-sources> <out-dir>
#
# Compiles, with the kernel's code-generation flags (see 2-runtime/code/jit-native/S1-Spike.md):
#   - the x64 JIT (JIT_SOURCES + JIT_NATIVE_TARGET_SOURCES + JIT_AMD64_SOURCES of jit/CMakeLists.txt),
#   - the GC-info encoder (gcinfo/) and the JIT-EE interface wrapper (tools/aot/jitinterface) from dotnet/runtime,
#   - 2-runtime/code/jit-native (os.net's C/C++ runtime, PAL and host glue).
# Objects are rebuilt only when their source is newer. Produces <out-dir>/libosnet-jit.a.
set -euo pipefail

src=${1:?usage: build-native-jit.sh <runtime-sources> <out-dir>}/src
out=${2:?usage: build-native-jit.sh <runtime-sources> <out-dir>}
here=$(git -C "$(dirname "$0")" rev-parse --show-toplevel)
mkdir -p "$out/obj"

# -fstack-clash-protection: frames larger than a page probe each page, so overflow hits the stack's guard
# page instead of skipping over it into neighbouring memory (RyuJIT has multi-KiB frames).
codegen=(-O2 -fno-pic -mcmodel=kernel -mno-red-zone -fno-stack-protector -fstack-clash-protection -fno-omit-frame-pointer -ffunction-sections)
defines=(-DTARGET_AMD64 -DTARGET_64BIT -DTARGET_UNIX -DUNIX_AMD64_ABI -DHOST_AMD64 -DHOST_64BIT -DHOST_UNIX
         -DFEATURE_NO_HOST -DSELF_NO_HOST -DFEATURE_SIMD -DFEATURE_HW_INTRINSICS -DFEATURE_MASKED_HW_INTRINSICS
         -DFEATURE_READYTORUN -DFEATURE_CFI_SUPPORT -DJIT_BUILD -DNDEBUG -D_FILE_OFFSET_BITS=64 -D__STDC_FORMAT_MACROS -DPAL_STDCPP_COMPAT)
includes=(-I"$src/coreclr/jit" -I"$src/coreclr/jit/jitstd" -I"$src/coreclr/inc" -I"$src/coreclr/jitshared"
          -I"$src/coreclr/pal/inc" -I"$src/coreclr/pal/inc/rt" -I"$src/native" -I"$src/coreclr"
          -I"$src/coreclr/pal/prebuilt/inc" -I"$src/coreclr/minipal" -I"$src/coreclr/tools/aot/jitinterface"
          -I"$here/2-runtime/code/jit-native")
warnings=(-Wno-invalid-offsetof -Wno-unused-parameter -Wno-unknown-pragmas -Wno-unused-variable -Wno-unused-value
          -Wno-unused-function -Wno-tautological-compare -Wno-unused-but-set-variable -Wno-unknown-warning-option
          -Wno-null-conversion -Wno-return-type)
shim=(clang++ -std=c++17 -fno-rtti -fexceptions "${codegen[@]}" "${defines[@]}" "${includes[@]}" "${warnings[@]}")
cxx=("${shim[@]}" -include jitpch.h)   # the JIT's precompiled header, implicit in every JIT translation unit
# C++ uses the host's standard headers (declarations only; nothing from libstdc++ is linked). C is freestanding.
cc=(clang -std=c11 -ffreestanding "${codegen[@]}" -I"$here/2-runtime/code/jit-native" -Wno-unused-parameter)

# The .cpp files of CMake `set(NAME ...)` lists, prefixed: cmake_sources CMAKELISTS PREFIX NAME...
cmake_sources() {
    local text re name token
    local -a tokens
    text=$(<"$1")
    for name in "${@:3}"; do
        re="set[[:space:]]*\([[:space:]]*$name[[:space:]]([^)]*)\)"
        [[ $text =~ $re ]] || { echo "${0##*/}: no set($name ...) in $1" >&2; return 1; }
        read -r -d '' -a tokens <<< "${BASH_REMATCH[1]}" || true
        for token in "${tokens[@]}"; do
            if [[ $token == *.cpp ]]; then echo "$2$token"; fi
        done
    done
}

jit_sources=$(cmake_sources "$src/coreclr/jit/CMakeLists.txt" coreclr/jit/ JIT_SOURCES JIT_NATIVE_TARGET_SOURCES JIT_AMD64_SOURCES)

jobs=()
add() { jobs+=("$1|$2"); }
for f in $jit_sources; do add "$src/$f" cxx; done
# The GC-info encoder is its own library upstream (gcinfo/), built without the JIT's precompiled header.
for f in gcinfoencoder.cpp arraylist.cpp simplerhash.cpp; do add "$src/coreclr/gcinfo/$f" shim; done
# The JIT-EE wrapper is built like upstream's jitinterface library: its own headers, no JIT PAL.
for f in jitwrapper.cpp jitinterface.cpp corinfoexception.cpp; do add "$src/coreclr/tools/aot/jitinterface/$f" shim; done
for f in "$here"/2-runtime/code/jit-native/*.cpp; do add "$f" cxx; done
for f in "$here"/2-runtime/code/jit-native/*.c; do add "$f" cc; done

# Objects are reused only when built with the same command lines.
signature=$(printf '%s\n' "${cxx[@]}" "${shim[@]}" "${cc[@]}" | sha256sum | cut -d' ' -f1)
if [[ "$(cat "$out/obj/.flags" 2>/dev/null)" != "$signature" ]]; then
    rm -rf "$out/obj"
    mkdir -p "$out/obj"
    echo "$signature" > "$out/obj/.flags"
fi

object_of() { echo "$out/obj/$(echo "${1#"$src/"}" | sed "s|^$here/||; s|/|_|g").o"; }

export src out here
# Compiler command lines are spliced into the parallel workers.
printf '%s\0' "${jobs[@]}" | xargs -0 -P "$(nproc)" -I{} bash -c '
    cxx=('"$(printf '%q ' "${cxx[@]}")"'); shim=('"$(printf '%q ' "${shim[@]}")"'); cc=('"$(printf '%q ' "${cc[@]}")"')
    source=${1%%|*}; kind=${1##*|}
    object="$out/obj/$(echo "${source#"$src/"}" | sed "s|^$here/||; s|/|_|g").o"
    # Up to date when newer than the source and every header it included (the compiler'"'"'s depfile).
    if [[ -f $object && -f $object.d ]]; then
        stale=0
        for dependency in $(sed -e "1s/^[^:]*://" -e "s/\\\\$//" "$object.d"); do
            [[ $object -nt $dependency ]] || { stale=1; break; }
        done
        (( stale )) || exit 0
    fi
    case $kind in
        cxx) compiler=("${cxx[@]}") ;;
        shim) compiler=("${shim[@]}") ;;
        *) compiler=("${cc[@]}") ;;
    esac
    "${compiler[@]}" -MMD -MF "$object.d" -c "$source" -o "$object" 2>"$object.err" || { cat "$object.err"; exit 1; }
' _ {}

# Exactly the current sources' objects: a removed source must not linger in the archive.
objects=()
for job in "${jobs[@]}"; do objects+=("$(object_of "${job%%|*}")"); done
rm -f "$out/libosnet-jit.a"
llvm-ar rcs "$out/libosnet-jit.a" "${objects[@]}"
