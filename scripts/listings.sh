#!/usr/bin/env bash
set -euo pipefail
version=${1:?Give the released version, such as 0.10.0}
out=${2:-artifacts/listings}
date=${3:-$(gh release view "v$version" --json publishedAt -q '.publishedAt[:10]')}
files=https://github.com/sevdalone/peekbus/releases/download/v$version
sums=$(curl -fsSL "$files/SHA256SUMS.txt")
sum() { awk -v f="$1" '$2==f{print $1; found=1} END{exit !found}' <<< "$sums"; }
mac=$(sum Peekbus-osx-arm64.zip)
windows=$(sum Peekbus-win-x64.zip | tr a-f A-F)
rm -rf "$out"
mkdir -p "$out/Casks" "$out/winget"
cat > "$out/Casks/peekbus.rb" <<CASK
cask "peekbus" do
  version "$version"
  sha256 "$mac"

  url "https://github.com/sevdalone/peekbus/releases/download/v#{version}/Peekbus-osx-arm64.zip"
  name "Peekbus"
  desc "Browse, fix and send Azure Service Bus and RabbitMQ messages"
  homepage "https://sevdalone.github.io/peekbus/"

  livecheck do
    url :url
    strategy :github_latest
  end

  depends_on arch: :arm64
  depends_on macos: :monterey

  app "Peekbus.app"
  binary "#{appdir}/Peekbus.app/Contents/MacOS/Peekbus", target: "peekbus"

  zap trash: "~/Library/Application Support/Peekbus"

  caveats <<~EOS
    Peekbus isn't signed by Apple yet. Open it once, then choose Open Anyway
    in System Settings, Privacy & Security.
  EOS
end
CASK
id=sevdalone.Peekbus
schema=1.28.0
head() { printf '# yaml-language-server: $schema=https://aka.ms/winget-manifest.%s.%s.schema.json\n\nPackageIdentifier: %s\nPackageVersion: %s\n' "$1" "$schema" "$id" "$version"; }
tail() { printf 'ManifestType: %s\nManifestVersion: %s\n' "$1" "$schema"; }
{
  head version
  echo "DefaultLocale: en-US"
  tail version
} > "$out/winget/$id.yaml"
{
  head installer
  cat <<YAML
InstallerType: zip
NestedInstallerType: portable
NestedInstallerFiles:
- RelativeFilePath: Peekbus\\Peekbus.exe
  PortableCommandAlias: peekbus
ArchiveBinariesDependOnPath: true
ReleaseDate: $date
Installers:
- Architecture: x64
  InstallerUrl: $files/Peekbus-win-x64.zip
  InstallerSha256: $windows
YAML
  tail installer
} > "$out/winget/$id.installer.yaml"
{
  head defaultLocale
  cat <<YAML
PackageLocale: en-US
Publisher: sevdalone
PublisherUrl: https://github.com/sevdalone
PublisherSupportUrl: https://github.com/sevdalone/peekbus/issues
PackageName: Peekbus
PackageUrl: https://sevdalone.github.io/peekbus/
License: MIT
LicenseUrl: https://github.com/sevdalone/peekbus/blob/main/LICENSE
ShortDescription: Browse, fix and send Azure Service Bus and RabbitMQ messages.
Moniker: peekbus
Tags:
- azure-service-bus
- dead-letter
- messaging
- rabbitmq
- service-bus
ReleaseNotesUrl: https://github.com/sevdalone/peekbus/releases/tag/v$version
YAML
  tail defaultLocale
} > "$out/winget/$id.locale.en-US.yaml"
echo "$out"
