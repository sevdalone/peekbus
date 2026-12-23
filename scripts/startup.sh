#!/usr/bin/env bash
set -euo pipefail
app=$1
limit=$2
home=$(mktemp -d)
trap 'rm -rf "$home"' EXIT
echo '[{"Id":"sample","Name":"Sample shop","Kind":"Sample","Host":"sample data"}]' > "$home/connections.json"
export PEEKBUS_HOME="$home"
if command -v cygpath > /dev/null; then PEEKBUS_HOME=$(cygpath -w "$home"); fi
"$app" --measure-startup > /dev/null
times=$(for _ in 1 2 3 4 5 6 7; do "$app" --measure-startup | tr -d '\r' | awk '/^startup-ms/ {print $2}'; done | sort -n)
median=$(echo "$times" | sed -n 4p)
echo "Startup, 7 runs: $(echo $times) ms. Median $median ms, limit $limit ms."
[ -n "$median" ] && [ "$median" -le "$limit" ]
