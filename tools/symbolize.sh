#!/usr/bin/env bash
# Resolves kernel panic stack frames in a serial log against the kernel ELF:
#   "in 0x..." exact instruction address, "at 0x..." return address.
#
#   symbolize.sh <serial.log> <osnet-kernel.elf>
set -euo pipefail

log=${1:?usage: symbolize.sh <serial.log> <kernel.elf>}
elf=${2:?usage: symbolize.sh <serial.log> <kernel.elf>}

# Return addresses point after the call; step back one byte so the lookup lands inside the call.
grep -aoE '^\s+(in|at) 0x[0-9a-f]{16}' "$log" | while read -r kind address; do
    lookup=$address
    [[ $kind == at ]] && lookup=$(printf '0x%x' $((address - 1)))
    printf '    %s %s  ' "$kind" "$address"
    llvm-symbolizer --obj="$elf" --functions=linkage --no-inlines --output-style=GNU "$lookup" | head -1
done
