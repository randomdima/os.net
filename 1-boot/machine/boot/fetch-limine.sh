#!/usr/bin/env bash
# Fetches the pinned Limine binary release into $1 and builds its host tool.
set -euo pipefail

LIMINE_VERSION=12.11.1
LIMINE_SHA256=493312624a0a7a3afadcf8e9993f5418a87258d6b54f9d7ebb914037fe089220

dest=${1:?usage: fetch-limine.sh <dest-dir>}
# The stamp holds the version, so bumping LIMINE_VERSION refetches.
if [[ -x "$dest/limine" && "$(cat "$dest/.complete" 2>/dev/null)" == "$LIMINE_VERSION" ]]; then
    exit 0
fi

download=$(mktemp -d)
trap 'rm -rf "$download"' EXIT

curl -sSfL -o "$download/limine-binary.tar.xz" \
    "https://github.com/limine-bootloader/limine/releases/download/v${LIMINE_VERSION}/limine-binary.tar.xz"
echo "${LIMINE_SHA256}  $download/limine-binary.tar.xz" | sha256sum --check --quiet

rm -rf "$dest"
mkdir -p "$dest"
tar -xJf "$download/limine-binary.tar.xz" -C "$dest" --strip-components=1
clang -O2 -std=c99 -o "$dest/limine" "$dest/limine.c"
echo "$LIMINE_VERSION" > "$dest/.complete"
