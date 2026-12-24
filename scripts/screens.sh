#!/bin/sh
set -e
cd "$(dirname "$0")/.."
mkdir -p artifacts
if [ -x .dotnet/dotnet ]; then export DOTNET_ROOT="$PWD/.dotnet" PATH="$PWD/.dotnet:$PATH"; fi
dotnet build tests/Peekbus.UiTests -v q -nologo > artifacts/ui-build.log 2>&1 || { grep -E "error" artifacts/ui-build.log | sort -u | cut -c1-280; exit 1; }
rm -rf artifacts/screens
PEEKBUS_SHOTS="$PWD/artifacts/screens" perl -e 'alarm 90; exec @ARGV' dotnet tests/Peekbus.UiTests/bin/Debug/net10.0/Peekbus.UiTests.dll "$@" 2>&1 | grep -vE "^[[:space:]]+at (Xunit|System|Avalonia\.(Thre|Head))|^$|overing|overed|Starting" | cut -c1-240 | tail -60
ls artifacts/screens
