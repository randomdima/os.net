#!/usr/bin/env bash
# Fetches the dotnet/runtime sources the kernel's native JIT and GC builds and the managed tools need, at the tag
# matching the pinned .NET SDK/ILCompiler (the JIT-EE interface version must match exactly).
set -euo pipefail

dest=${1:?usage: fetch-runtime-sources.sh <dest-dir> <runtime-version>}
TAG=v${2:?usage: fetch-runtime-sources.sh <dest-dir> <runtime-version>}
# The tag's commit: a version bump must update it too, or the fetch stops below.
COMMIT=deae2e32bf0e018e09d64597b7c59b62b73bb3ce

paths=(
    src/coreclr/jit src/coreclr/jitshared src/coreclr/inc src/coreclr/pal/inc src/coreclr/pal/prebuilt/inc
    src/coreclr/minipal src/native/minipal src/coreclr/gcinfo src/coreclr/tools/aot/jitinterface
    src/coreclr/tools/Common src/coreclr/tools/aot/ILCompiler.TypeSystem
    src/coreclr/tools/aot/ILCompiler.Compiler src/coreclr/tools/aot/ILCompiler.MetadataTransform
    src/libraries/Common/src/Internal src/libraries/Common/src/System/Text
    src/coreclr/gc
)
# The stamp holds the commit and the paths: bumping TAG/COMMIT refetches, adding a path widens the checkout.
stamp="$COMMIT $(printf '%s\n' "${paths[@]}" | sha256sum | cut -c1-16)"
current=$(cat "$dest/.complete" 2>/dev/null || true)
if [[ "$current" == "$stamp" ]]; then
    exit 0
fi
if [[ "${current%% *}" != "$COMMIT" ]]; then
    rm -rf "$dest"
    git clone -q --depth 1 --filter=blob:none --sparse --branch $TAG https://github.com/dotnet/runtime.git "$dest"
fi
actual=$(git -C "$dest" rev-parse HEAD)
[[ $actual == "$COMMIT" ]] || { echo "fetch-runtime-sources: $TAG is $actual, expected $COMMIT" >&2; exit 1; }
git -C "$dest" sparse-checkout set "${paths[@]}"
echo "$stamp" > "$dest/.complete"
