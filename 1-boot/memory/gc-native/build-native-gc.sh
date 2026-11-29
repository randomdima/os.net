#!/usr/bin/env bash
# Builds upstream's standalone GC and its os.net glue into one static library for the kernel image.
#
#   build-native-gc.sh <runtime-sources> <out-dir>
#
# Compiles, with the kernel's code-generation flags:
#   - the GC of dotnet/runtime src/coreclr/gc (GC_SOURCES and GC_WKS_SVR_SOURCES of gc/CMakeLists.txt), as its
#     standalone build (clrgcexp: BUILD_AS_STANDALONE, regions, conservative mode) configures it, workstation only;
#   - 1-boot/memory/gc-native (GCToOSInterface, IGCToCLR and the minipal pieces over the kernel's C# exports).
# Objects are rebuilt only when their source or an included header is newer. Produces <out-dir>/libosnet-gc.a.
set -euo pipefail

src=${1:?usage: build-native-gc.sh <runtime-sources> <out-dir>}/src
out=${2:?usage: build-native-gc.sh <runtime-sources> <out-dir>}
here=$(git -C "$(dirname "$0")" rev-parse --show-toplevel)
mkdir -p "$out/gc-obj"

codegen=(-O2 -fno-pic -mcmodel=kernel -mno-red-zone -fno-stack-protector -fstack-clash-protection -fno-omit-frame-pointer
         -ffunction-sections -fno-strict-aliasing)
defines=(-DTARGET_AMD64 -DTARGET_64BIT -DTARGET_UNIX -DHOST_AMD64 -DHOST_64BIT -DHOST_UNIX -DUNIX_AMD64_ABI
         -DBUILD_AS_STANDALONE -DFEATURE_CONSERVATIVE_GC -DUSE_REGIONS -DVERIFY_HEAP -DGC_CONFIG_DRIVEN
         -DFEATURE_COLLECTIBLE_TYPES -DFEATURE_USE_SOFTWARE_WRITE_WATCH_FOR_GC_HEAP -DFEATURE_MANUALLY_MANAGED_CARD_BUNDLES -DNDEBUG -D_FILE_OFFSET_BITS=64)
includes=(-I"$here/1-boot/memory/gc-native" -I"$src/coreclr/gc" -I"$src/coreclr/gc/env" -I"$src/native" -I"$src/coreclr/inc")
warnings=(-Wno-invalid-offsetof -Wno-unused-parameter -Wno-unknown-pragmas -Wno-unused-variable -Wno-unused-value
          -Wno-unused-function -Wno-tautological-compare -Wno-unused-but-set-variable -Wno-unknown-warning-option
          -Wno-null-conversion -Wno-return-type -Wno-switch -Wno-unused-private-field)
cxx=(clang++ -std=c++17 -fno-rtti -fno-exceptions "${codegen[@]}" "${defines[@]}" "${includes[@]}" "${warnings[@]}")

gc_sources=$(python3 -I - "$src/coreclr/gc/CMakeLists.txt" <<'PY'
import re, sys
text = open(sys.argv[1]).read()
for name in ("GC_SOURCES", "GC_WKS_SVR_SOURCES"):
    block = re.search(r"set\s*\(\s*" + name + r"\s(.*?)\)", text, re.S).group(1)
    print("\n".join("coreclr/gc/" + t for t in block.split() if t.endswith(".cpp")))
PY
)

jobs=()
for f in $gc_sources; do jobs+=("$src/$f"); done
for f in "$here"/1-boot/memory/gc-native/*.cpp; do jobs+=("$f"); done

signature=$(printf '%s\n' "${cxx[@]}" | sha256sum | cut -d' ' -f1)
if [[ "$(cat "$out/gc-obj/.flags" 2>/dev/null)" != "$signature" ]]; then
    rm -rf "$out/gc-obj"
    mkdir -p "$out/gc-obj"
    echo "$signature" > "$out/gc-obj/.flags"
fi

object_of() { echo "$out/gc-obj/$(echo "${1#"$src/"}" | sed "s|^$here/||; s|/|_|g").o"; }

export src out here
printf '%s\0' "${jobs[@]}" | xargs -0 -P "$(nproc)" -I{} bash -c '
    cxx=('"$(printf '%q ' "${cxx[@]}")"')
    source=$1
    object="$out/gc-obj/$(echo "${source#"$src/"}" | sed "s|^$here/||; s|/|_|g").o"
    if [[ -f $object && -f $object.d ]]; then
        stale=0
        for dependency in $(sed -e "1s/^[^:]*://" -e "s/\\\\$//" "$object.d"); do
            [[ $object -nt $dependency ]] || { stale=1; break; }
        done
        (( stale )) || exit 0
    fi
    "${cxx[@]}" -MMD -MF "$object.d" -c "$source" -o "$object" 2>"$object.err" || { cat "$object.err"; exit 1; }
' _ {}

objects=()
for job in "${jobs[@]}"; do objects+=("$(object_of "$job")"); done
rm -f "$out/libosnet-gc.a"
llvm-ar rcs "$out/libosnet-gc.a" "${objects[@]}"
