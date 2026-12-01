#!/usr/bin/env bash
# Runs a command with echo-server.cs listening on PORT (PORT + 1 for DNS, PORT + 2 for HTTP): with-echo-server.sh PORT command...
# The guest's port is fixed in the test image, so concurrent runs take turns on a lock. The command starts once the
# server says it is listening (its first run compiles it first).
set -uo pipefail

port=${1:?usage: with-echo-server.sh PORT command...}
shift
lock="build/echo-$port.lock"
ready="build/echo-$port.out"

mkdir -p build
exec 9>"$lock"
flock 9
rm -f "$ready"
"$(dirname "$0")/echo-server.cs" "$port" >"$ready" &
server=$!
until grep -q '^echo-server: listening' "$ready" 2>/dev/null; do
    kill -0 "$server" 2>/dev/null || { cat "$ready" >&2; echo "with-echo-server.sh: the echo server did not start" >&2; exit 1; }
    sleep 0.1
done
"$@"
status=$?
kill "$server"
exit $status
