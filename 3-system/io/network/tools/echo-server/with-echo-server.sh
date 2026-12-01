#!/usr/bin/env bash
# Runs a command with the echo server (EchoServer.csproj, built by `dotnet build`) listening on PORT (PORT + 1 for DNS,
# PORT + 2 for HTTP): with-echo-server.sh PORT command...
# The guest's port is fixed in the test image, so concurrent runs take turns on a lock.
set -uo pipefail

port=${1:?usage: with-echo-server.sh PORT command...}
shift
lock="build/echo-$port.lock"
server_dll=${ECHO_SERVER:-build/bin/EchoServer/Release/net11.0/echo-server.dll}

[[ -f $server_dll ]] || { echo "with-echo-server.sh: no $server_dll (dotnet build makes it)" >&2; exit 1; }
mkdir -p build
exec 9>"$lock"
flock 9
dotnet "$server_dll" "$port" &
server=$!
"$@"
status=$?
kill "$server"
exit $status
