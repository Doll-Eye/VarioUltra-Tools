#!/bin/sh
# Builds VarioLink.app (a background app, so macOS can ask for Bluetooth permission) and installs it:
#   ~/.local/lib/vario-link/VarioLink.app, ~/.local/bin/vario-link (link to its program),
#   ~/Library/LaunchAgents/com.oliverkennett.vario-link.plist (started at login, kept running).
# Usage: build.sh [--no-install]   (without install it only builds into a temporary folder and checks it)
set -e
here=$(cd "$(dirname "$0")" && pwd)
out=$(mktemp -d)
app="$out/VarioLink.app"
mkdir -p "$app/Contents/MacOS"
cp "$here/Info.plist" "$app/Contents/Info.plist"
swiftc -O -swift-version 5 -framework IOBluetooth -framework CoreBluetooth \
  -Xlinker -sectcreate -Xlinker __TEXT -Xlinker __info_plist -Xlinker "$here/Info.plist" \
  -o "$app/Contents/MacOS/vario-link" "$here/main.swift"
# Sign with the Apple Development certificate when there is one: its signature stays the same across
# rebuilds, so macOS asks for Bluetooth permission only once. An ad-hoc signature changes with every
# build, and each new build would ask again (and wait, doing nothing, until answered).
id=$(security find-identity -v -p codesigning 2>/dev/null | awk -F'"' '/Apple Development/ {print $2; exit}')
codesign --force --sign "${id:--}" --identifier com.oliverkennett.vario-link "$app"
echo "signed with ${id:-ad-hoc signature}"
if [ "$1" = "--no-install" ]; then echo "built $app"; exit 0; fi
dest="$HOME/.local/lib/vario-link"
agent="$HOME/Library/LaunchAgents/com.oliverkennett.vario-link.plist"
launchctl bootout "gui/$(id -u)/com.oliverkennett.vario-link" 2>/dev/null || true
n=0; while launchctl print "gui/$(id -u)/com.oliverkennett.vario-link" >/dev/null 2>&1 && [ $n -lt 20 ]; do sleep 0.5; n=$((n+1)); done
mkdir -p "$dest" "$HOME/.local/bin" "$HOME/.local/state/vario"
rm -rf "$dest/VarioLink.app"; mv "$app" "$dest/VarioLink.app"; rm -rf "$out"
ln -sf "$dest/VarioLink.app/Contents/MacOS/vario-link" "$HOME/.local/bin/vario-link"
sed "s#HOME#$HOME#g" "$here/com.oliverkennett.vario-link.plist" > "$agent"
launchctl bootstrap "gui/$(id -u)" "$agent"
echo "installed and started"
