#!/usr/bin/env bash
# Fetches the dotnet/runtime sources the kernel's native JIT build needs, at the tag matching the pinned
# .NET SDK/ILCompiler (the JIT-EE interface version must match exactly).
set -euo pipefail

TAG=v11.0.0
COMMIT=deae2e32bf0e018e09d64597b7c59b62b73bb3ce
dest=${1:?usage: fetch-runtime-sources.sh <dest-dir>}

# The stamp holds the commit, so bumping TAG/COMMIT refetches.
if [[ "$(cat "$dest/.complete" 2>/dev/null)" == "$COMMIT" ]]; then
    exit 0
fi
rm -rf "$dest"
git clone -q --depth 1 --filter=blob:none --sparse --branch $TAG https://github.com/dotnet/runtime.git "$dest"
actual=$(git -C "$dest" rev-parse HEAD)
[[ $actual == "$COMMIT" ]] || { echo "fetch-runtime-sources: $TAG is $actual, expected $COMMIT" >&2; exit 1; }
git -C "$dest" sparse-checkout set \
    src/coreclr/jit src/coreclr/jitshared src/coreclr/inc src/coreclr/pal/inc src/coreclr/pal/prebuilt/inc \
    src/coreclr/minipal src/native/minipal src/coreclr/gcinfo src/coreclr/tools/aot/jitinterface \
    src/coreclr/tools/Common src/coreclr/tools/aot/ILCompiler.TypeSystem \
    src/coreclr/tools/aot/ILCompiler.Compiler src/coreclr/tools/aot/ILCompiler.MetadataTransform \
    src/libraries/Common/src/Internal src/libraries/Common/src/System/Text \
    src/coreclr/nativeaot/System.Private.CoreLib/src/System/Runtime
echo "$COMMIT" > "$dest/.complete"
