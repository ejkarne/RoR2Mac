#!/bin/bash
# Download Valve's macOS libsteam_api.dylib (the redistributable shipped in a pinned, checksummed
# Steamworks.NET release) into lib/steamworks/ (see tools/paths.sh).
set -euo pipefail
REPO="$(cd "$(dirname "$0")/.." && pwd)"
. "$REPO/tools/paths.sh"
OUT="$LIB/steamworks/libsteam_api.dylib"
SHA=9b86dda48b257013a350c8fea87edf3ab3f6f8fd6a812563fddec73fb1189fee
# (the stamp holds the pinned download's checksum, so a new pin replaces a copy cached by an older one)
STAMP="$LIB/steamworks/.ror2mac-pin"
[ -f "$OUT" ] && [ "$(cat "$STAMP" 2>/dev/null)" = "$SHA" ] && exit 0
echo "Downloading libsteam_api.dylib (Steamworks.NET 2025.165.0)..."
TMP="$(mktemp -d)"
curl -fsSL -o "$TMP/s.zip" \
    "https://github.com/rlabrecque/Steamworks.NET/releases/download/2025.165.0/Steamworks.NET-Standalone_2025.165.0.zip"
echo "$SHA  $TMP/s.zip" | shasum -a 256 -c - >/dev/null \
    || { echo "ERROR: Steamworks.NET download checksum mismatch"; exit 1; }
mkdir -p "$(dirname "$OUT")"
unzip -q -o -j "$TMP/s.zip" "OSX-Linux-x64/steam_api.bundle/Contents/MacOS/libsteam_api.dylib" -d "$(dirname "$OUT")"
rm -rf "$TMP"
echo "$SHA" > "$STAMP"
