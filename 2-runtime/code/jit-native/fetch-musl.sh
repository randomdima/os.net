#!/usr/bin/env bash
# Fetches the pinned musl release source (MIT) into $1, for its libm (2-runtime/code/jit-native/build-libm.sh).
set -euo pipefail

MUSL_VERSION=1.2.5
MUSL_SHA256=a9a118bbe84d8764da0ea0d28b3ab3fae8477fc7e4085d90102b8596fc7c75e4

dest=${1:?usage: fetch-musl.sh <dest-dir>}
# The stamp holds the version, so bumping MUSL_VERSION refetches.
if [[ "$(cat "$dest/.complete" 2>/dev/null)" == "$MUSL_VERSION" ]]; then
    touch "$dest/.complete"     # newer than this script, or make runs it every time
    exit 0
fi

download=$(mktemp -d)
trap 'rm -rf "$download"' EXIT

curl -sSfL -o "$download/musl.tar.gz" "https://musl.libc.org/releases/musl-${MUSL_VERSION}.tar.gz"
echo "${MUSL_SHA256}  $download/musl.tar.gz" | sha256sum --check --quiet

rm -rf "$dest"
mkdir -p "$dest"
tar -xzf "$download/musl.tar.gz" -C "$dest" --strip-components=1
echo "$MUSL_VERSION" > "$dest/.complete"
