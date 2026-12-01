#!/bin/bash
# Build RoR2Mac's progress window and alert helper (progress.m) as "<out>/Risk of Rain 2.app".
#   native-stubs/progress/build.sh <out dir>
# Run by tools/package-kit.sh (the kit ships it ready-built; players need no Xcode tools).
set -euo pipefail
HERE="$(cd "$(dirname "$0")" && pwd)"
OUT="${1:?usage: build.sh <out dir>}"
APP="$OUT/Risk of Rain 2.app"
rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS"
clang -fobjc-arc -O2 -arch arm64 -mmacosx-version-min=12.0 -framework AppKit -o "$APP/Contents/MacOS/ror2mac-progress" "$HERE/progress.m"
cat > "$APP/Contents/Info.plist" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key><string>Risk of Rain 2</string>
  <key>CFBundleDisplayName</key><string>Risk of Rain 2</string>
  <key>CFBundleIdentifier</key><string>com.ror2mac.progress</string>
  <key>CFBundleExecutable</key><string>ror2mac-progress</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>1.0</string>
  <key>LSMinimumSystemVersion</key><string>12.0</string>
  <key>NSHighResolutionCapable</key><true/>
</dict>
</plist>
PLIST
codesign --force -s - "$APP" >/dev/null 2>&1
echo "$APP"
