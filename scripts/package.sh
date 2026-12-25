#!/usr/bin/env bash
set -euo pipefail
rid=$1
published=$2
out=$3
name=Peekbus-$rid
mkdir -p "$out"
out=$(cd "$out" && pwd)
stage=$(mktemp -d)
trap 'rm -rf "$stage"' EXIT
case $rid in
  osx-*)
    scripts/bundle-macos.sh "$published" "$stage/Peekbus.app"
    ditto -c -k --keepParent "$stage/Peekbus.app" "$out/$name.zip"
    ;;
  win-*)
    mkdir "$stage/Peekbus"
    find "$published" -maxdepth 1 -type f \( -name '*.exe' -o -name '*.dll' \) -exec cp {} "$stage/Peekbus/" \;
    cp LICENSE THIRD-PARTY-NOTICES.txt "$stage/Peekbus/"
    (cd "$stage" && 7z a -tzip "$name.zip" Peekbus > /dev/null)
    cp "$stage/$name.zip" "$out/"
    ;;
  linux-*)
    mkdir "$stage/Peekbus"
    find "$published" -maxdepth 1 -type f \( -name Peekbus -o -name '*.so' \) -exec cp {} "$stage/Peekbus/" \;
    cp LICENSE THIRD-PARTY-NOTICES.txt "$stage/Peekbus/"
    tar -czf "$out/$name.tar.gz" -C "$stage" Peekbus
    ;;
  *) echo "Unknown platform $rid"; exit 1 ;;
esac
ls -l "$out"
