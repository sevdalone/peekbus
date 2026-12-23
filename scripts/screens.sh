#!/bin/sh
set -e
cd "$(dirname "$0")/.."
mkdir -p artifacts
export DOTNET_ROOT="$PWD/.dotnet"
.dotnet/dotnet build tests/Peekbus.UiTests -v q -nologo > artifacts/ui-build.log 2>&1 || { grep -E "error" artifacts/ui-build.log | sort -u | cut -c1-280; exit 1; }
rm -rf artifacts/screens
PEEKBUS_SHOTS="$PWD/artifacts/screens" perl -e 'alarm 90; exec @ARGV' ./tests/Peekbus.UiTests/bin/Debug/net10.0/Peekbus.UiTests "$@" 2>&1 | grep -vE "^[[:space:]]+at (Xunit|System|Avalonia\.(Thre|Head))|^$|overing|overed|Starting" | cut -c1-240 | tail -60
ls artifacts/screens
