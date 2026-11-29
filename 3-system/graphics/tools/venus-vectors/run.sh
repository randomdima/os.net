#!/bin/sh
# Regenerates 3-system/graphics/tests/unit/VenusReferenceStreams.g.cs from venus-protocol's C encoder (vectors.c). Needs a C
# compiler and Python's mako for venus-protocol's own generator, which this installs into .tmp/venus-vectors/venv
# from the configured package index. Not part of the build: the generated file is checked in.
set -eu
root=$(git -C "$(dirname "$0")" rev-parse --show-toplevel)
work=$root/.tmp/venus-vectors
mkdir -p "$work/include"
[ -x "$work/venv/bin/python" ] || { python3 -m venv "$work/venv" && "$work/venv/bin/pip" install -q mako; }
# venus-protocol's templates and Vulkan headers are not vendored: they come from the checkout the XMLs were taken from.
src=${VENUS_PROTOCOL_SRC:?set VENUS_PROTOCOL_SRC to a venus-protocol checkout at the commit THIRD_PARTY_NOTICES.md names}
echo "/* reference */" > "$work/banner"
(cd "$src" && "$work/venv/bin/python" vn_protocol.py --outdir "$work/include" --banner "$work/banner")
cc -std=c11 -O1 -w -I "$root/3-system/graphics/tools/venus-vectors" -I "$work/include" -I "$src/include" \
   "$root/3-system/graphics/tools/venus-vectors/vectors.c" -o "$work/vectors"
"$work/vectors" > "$root/3-system/graphics/tests/unit/VenusReferenceStreams.g.cs"
