#!/bin/bash
# Extract the macOS arm64 Mono standalone player from Unity's Mac Build Support pkg.
#
#   tools/extract-unity-player.sh [path-to-pkg]
#
# Output (lib/unity/player/):
#   UnityPlayer.app/       arm64 non-development player (executable, UnityPlayer.dylib, Mono)
#   MonoBleedingEdge/      Mono runtime config
#   Managed/               macOS builds of the UnityEngine.* engine modules
#   MainMenu.nib           player menu nib (required: it wires up PlayerAppDelegate)
#   Info.plist.template    Unity's player Info.plist template
#
# Also keeps the player's debug symbols (lib/unity/symbols/UnityPlayer.dSYM, ~270 MB, same installer):
# tools/bench.sh symbolicates CPU profiles (--trace time) with them.
set -euo pipefail
REPO="$(cd "$(dirname "$0")/.." && pwd)"
. "$REPO/tools/paths.sh"
# Unity version: the one this project is checked against, or (tools/build-mac.sh --allow-untested) the
# game's own 2021.3 version, passed as RoR2_UNITY_VERSION / RoR2_UNITY_CHANGESET (from tools/game-info.sh).
UNITY_VERSION="${RoR2_UNITY_VERSION:-2021.3.45f2}"
UNITY_CHANGESET="${RoR2_UNITY_CHANGESET:-88f88f591b2e}"
if [ "$UNITY_VERSION" = 2021.3.45f2 ]; then UNITY_ROOT="$LIB/unity"; else UNITY_ROOT="$LIB/unity/$UNITY_VERSION"; fi
PKG="${1:-$UNITY_ROOT/UnitySetup-Mac-Mono-Support.pkg}"
OUT="$UNITY_ROOT/player"
VARIATION=macos_arm64_player_nondevelopment_mono

if [ ! -f "$PKG" ]; then
    echo "Downloading Unity $UNITY_VERSION Mac Mono Build Support..."
    mkdir -p "$(dirname "$PKG")"
    "$(dirname "$0")/download.sh" \
        "https://download.unity3d.com/download_unity/$UNITY_CHANGESET/MacEditorTargetInstaller/UnitySetup-Mac-Mono-Support-for-Editor-$UNITY_VERSION.pkg" \
        "$PKG" "the Unity Mac player"
fi

WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

echo "Extracting package..."
pkgutil --expand "$PKG" "$WORK/expanded"
mkdir -p "$WORK/content"
for payload in "$WORK"/expanded/*/Payload; do
    ( cd "$WORK/content" && { gunzip -c "$payload" 2>/dev/null | cpio -idm 2>/dev/null || cpio -idm < "$payload" 2>/dev/null; } )
done

C="$WORK/content"
ENTRY="$C/Source/Player/MacPlayer/MacPlayerEntryPoint"
[ -d "$C/Variations/$VARIATION/UnityPlayer.app" ] || { echo "Player variation $VARIATION not found"; exit 1; }

rm -rf "$OUT"
mkdir -p "$OUT"
cp -R "$C/Variations/$VARIATION/UnityPlayer.app" "$OUT/"
cp -R "$C/MonoBleedingEdge" "$OUT/"
mkdir -p "$OUT/Managed"
cp "$C/Variations/mono/Managed/"*.dll "$OUT/Managed/"
cp -R "$ENTRY/Resources/MainMenu.nib" "$OUT/"
cp "$ENTRY/Info.plist" "$OUT/Info.plist.template"
rm -rf "$UNITY_ROOT/symbols"; mkdir -p "$UNITY_ROOT/symbols"
[ -d "$C/Variations/$VARIATION/UnityPlayer.dSYM" ] && cp -R "$C/Variations/$VARIATION/UnityPlayer.dSYM" "$UNITY_ROOT/symbols/"

# The installer is only needed for this step
[ "$PKG" = "$UNITY_ROOT/UnitySetup-Mac-Mono-Support.pkg" ] && rm -f "$PKG"
echo "Mac standalone player extracted to: $OUT"
ls "$OUT"
