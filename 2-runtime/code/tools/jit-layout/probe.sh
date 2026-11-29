#!/usr/bin/env bash
# Compiles and runs probe.cpp on the host against the pinned dotnet/runtime headers.
set -euo pipefail
src=${1:-build/deps/runtime}/src
out=$(mktemp -d)
trap 'rm -rf "$out"' EXIT
clang++ -std=c++17 -fno-rtti -w -DTARGET_AMD64 -DTARGET_64BIT -DTARGET_UNIX -DUNIX_AMD64_ABI -DHOST_AMD64 -DHOST_64BIT \
    -DHOST_UNIX -DFEATURE_NO_HOST -DSELF_NO_HOST -DFEATURE_SIMD -DFEATURE_HW_INTRINSICS -DFEATURE_MASKED_HW_INTRINSICS \
    -DFEATURE_READYTORUN -DJIT_BUILD -DNDEBUG -DPAL_STDCPP_COMPAT \
    -I"$src/coreclr/jit" -I"$src/coreclr/jit/jitstd" -I"$src/coreclr/inc" -I"$src/coreclr/jitshared" \
    -I"$src/coreclr/pal/inc" -I"$src/coreclr/pal/inc/rt" -I"$src/native" -I"$src/coreclr" \
    -I"$src/coreclr/pal/prebuilt/inc" -I"$src/coreclr/minipal" \
    "$(dirname "$0")/probe.cpp" -o "$out/probe"
"$out/probe"
