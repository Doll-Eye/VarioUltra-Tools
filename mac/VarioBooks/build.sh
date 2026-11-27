#!/bin/zsh
# Builds Vario Books with swiftc into .build and, with "install", puts it in /Applications (ad-hoc signed).
set -e
cd "${0:A:h}"
APP=".build/Vario Books.app"
rm -rf "$APP"; mkdir -p "$APP/Contents/MacOS" ".build/mod"
swiftc -O -swift-version 5 -module-cache-path .build/mod -o "$APP/Contents/MacOS/Vario Books" src/*.swift 2>&1 | tail -40
cat > "$APP/Contents/Info.plist" <<'P'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
<key>CFBundleName</key><string>Vario Books</string>
<key>CFBundleDisplayName</key><string>Vario Books</string>
<key>CFBundleIdentifier</key><string>com.oliverkennett.vario-books</string>
<key>CFBundleExecutable</key><string>Vario Books</string>
<key>CFBundlePackageType</key><string>APPL</string>
<key>CFBundleShortVersionString</key><string>0.1</string>
<key>CFBundleVersion</key><string>1</string>
<key>LSMinimumSystemVersion</key><string>14.0</string>
<key>NSHighResolutionCapable</key><true/>
<key>NSPrincipalClass</key><string>NSApplication</string>
<key>NSAppleEventsUsageDescription</key><string>Vario Books reads the address of the page in front in Safari, so it can send that page to the VarioUltra.</string>
<key>NSServices</key><array>
<dict>
<key>NSMenuItem</key><dict><key>default</key><string>Send to VarioUltra</string></dict>
<key>NSMessage</key><string>sendToVarioUltra</string>
<key>NSPortName</key><string>Vario Books</string>
<key>NSKeyEquivalent</key><dict><key>default</key><string>@~^v</string></dict>
<key>NSSendTypes</key><array><string>public.url</string><string>public.utf8-plain-text</string><string>NSStringPboardType</string></array>
<key>NSSendFileTypes</key><array><string>public.item</string></array>
</dict>
<dict>
<key>NSMenuItem</key><dict><key>default</key><string>Send Safari's Page to VarioUltra</string></dict>
<key>NSMessage</key><string>sendSafariPage</string>
<key>NSPortName</key><string>Vario Books</string>
<key>NSKeyEquivalent</key><dict><key>default</key><string>@~^p</string></dict>
</dict>
</array>
<key>NSAppTransportSecurity</key><dict><key>NSAllowsArbitraryLoads</key><false/></dict>
</dict></plist>
P
xattr -cr "$APP"; codesign --force --sign - "$APP" 2>/dev/null || true   # the copy in Desktop may carry iCloud tags; the installed copy is what is signed
if [ "$1" = install ]; then
  rm -rf "/Applications/Vario Books.app"; ditto --norsrc --noextattr --noqtn "$APP" "/Applications/Vario Books.app"
  xattr -cr "/Applications/Vario Books.app"; codesign --force --sign - "/Applications/Vario Books.app"; echo installed
fi
