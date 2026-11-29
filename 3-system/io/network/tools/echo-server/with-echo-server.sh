#!/usr/bin/env bash
# Runs a command with 3-system/io/network/tools/echo-server/echo-server.py listening on PORT (and PORT + 1 for DNS): with-echo-server.sh PORT cmd...
# The guest's port is fixed in the test image, so concurrent runs (make -j test test-uefi) take turns on a lock.
set -uo pipefail

port=${1:?usage: with-echo-server.sh PORT command...}
shift
lock="build/echo-$port.lock"

mkdir -p build
exec 9>"$lock"
flock 9
python3 -I "$(dirname "$0")/echo-server.py" "$port" &
server=$!
"$@"
status=$?
kill "$server"
exit $status
