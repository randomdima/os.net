#!/usr/bin/env bash
# Resolves kernel panic stack frames in a serial log against the kernel ELF:
#   "in 0x..." exact instruction address, "at 0x..." return address.
#
#   symbolize.sh <serial.log> <osnet-kernel.elf>
set -euo pipefail

log=${1:?usage: symbolize.sh <serial.log> <kernel.elf>}
elf=${2:?usage: symbolize.sh <serial.log> <kernel.elf>}

# Return addresses point after the call; step back one byte so the lookup lands inside the call.
# One llvm-symbolizer for every frame: it answers each address on stdin with two lines (function, file:line).
kinds=() addresses=() lookups=()
while read -r kind address; do
    kinds+=("$kind") addresses+=("$address")
    if [[ $kind == at ]]; then lookups+=("$(printf '0x%x' $((address - 1)))"); else lookups+=("$address"); fi
done < <(grep -aoE '^\s+(in|at) 0x[0-9a-f]{16}' "$log")
(( ${#lookups[@]} )) || exit 0
mapfile -t names < <(printf '%s\n' "${lookups[@]}" \
    | llvm-symbolizer --obj="$elf" --functions=linkage --no-inlines --output-style=GNU | awk 'NR % 2 == 1')
for i in "${!kinds[@]}"; do
    printf '    %s %s  %s\n' "${kinds[i]}" "${addresses[i]}" "${names[i]}"
done
