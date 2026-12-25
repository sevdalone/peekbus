#!/usr/bin/env bash
set -euo pipefail
published=${1:-artifacts/osx-arm64}
app=${2:-artifacts/Peekbus.app}
version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props)
[ "${app##*.}" = app ] || { echo "The second argument must end in .app"; exit 1; }
rm -rf "$app"
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"
find "$published" -maxdepth 1 -type f \( -name Peekbus -o -name '*.dylib' \) -exec cp {} "$app/Contents/MacOS/" \;
cp design/icon/peekbus.icns LICENSE THIRD-PARTY-NOTICES.txt "$app/Contents/Resources/"
cat > "$app/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>CFBundleName</key><string>Peekbus</string>
  <key>CFBundleDisplayName</key><string>Peekbus</string>
  <key>CFBundleIdentifier</key><string>io.github.sevdalone.peekbus</string>
  <key>CFBundleExecutable</key><string>Peekbus</string>
  <key>CFBundleIconFile</key><string>peekbus</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>$version</string>
  <key>CFBundleVersion</key><string>$version</string>
  <key>LSMinimumSystemVersion</key><string>12.0</string>
  <key>NSHighResolutionCapable</key><true/>
</dict></plist>
PLIST
codesign --force --deep --sign - "$app"
echo "$app"
