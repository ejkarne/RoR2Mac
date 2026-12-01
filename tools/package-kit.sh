#!/bin/bash
# Package a relocatable build kit: a folder that builds the Mac app on any Apple Silicon Mac without
# Homebrew, Mono or Xcode's command-line tools (for a NotProton plugin or another front end).
#
#   tools/package-kit.sh [<output folder>]        default: dist/RoR2Mac-kit
#
# Run it on a development Mac (Xcode command-line tools, cmake, Homebrew Mono). The kit holds the
# project's tracked files and prebuilt/:
#   bin/monohost                       runs .NET programs on Unity's Mono
#   mcs/mcs.exe                        the Mono C# compiler (MIT/X11), run by monohost
#   ilpatcher/ILPatcher.exe            the IL patcher, with Mono.Cecil.dll (MIT)
#   shaderconv/dxbc2msl, mslcheck      the shader translator (HLSLcc, MIT) and Metal compile check
#   progress/Risk of Rain 2.app       the Steam tool's progress window and alerts (native-stubs/progress)
#   plugins/*.dylib                    the stand-ins for Windows-only libraries, MetalFX upscaling
#   steamshim/                         the Steamworks 1.42 shim
#   wwise/libAkSoundEngineCompat.dylib one shared stub for Wwise calls without a macOS counterpart
# No game, Unity, Wwise or Valve files are included: the kit downloads Unity's player and class
# libraries, Valve's libsteam_api.dylib and a Python into ~/Library/Caches/RoR2Mac on first use.
#
# Use: <kit>/ror2mac-build [--game <Windows game folder>] [--out <app>] [--allow-untested]
set -euo pipefail
REPO="$(cd "$(dirname "$0")/.." && pwd)"
. "$REPO/tools/paths.sh"
KIT="${1:-$REPO/dist/RoR2Mac-kit}"
case "$KIT" in /*) ;; *) KIT="$PWD/$KIT" ;; esac
[ "$HAVE_CLT" = 1 ] || { echo "ERROR: needs Xcode's command-line tools (xcode-select --install)"; exit 1; }
command -v mcs >/dev/null || { echo "ERROR: needs Mono (brew install mono)"; exit 1; }
MCS_EXE="$(ls /opt/homebrew/lib/mono/4.5/mcs.exe /usr/local/lib/mono/4.5/mcs.exe 2>/dev/null | head -1 || true)"
[ -f "$MCS_EXE" ] || { echo "ERROR: mcs.exe not found in Homebrew's Mono"; exit 1; }

echo "Packaging build kit into $KIT"
rm -rf "$KIT"; mkdir -p "$KIT"
# Only the project's own tracked files (never game files, downloads or work files)
git -C "$REPO" ls-files -z | (cd "$REPO" && xargs -0 tar -cf -) | (cd "$KIT" && tar -xf -)
git -C "$REPO" describe --always --dirty > "$KIT/VERSION"
P="$KIT/prebuilt"
mkdir -p "$P/bin" "$P/mcs" "$P/ilpatcher" "$P/shaderconv" "$P/plugins" "$P/steamshim" "$P/wwise"

echo "  native helpers"
cc -O2 -arch arm64 -mmacosx-version-min=12.0 -o "$P/bin/monohost" "$REPO/native-stubs/monohost/monohost.c"
clang -arch arm64 -shared -install_name @rpath/libAkSoundEngineCompat.dylib \
    "$REPO/native-stubs/akcompat-zero.s" -o "$P/wwise/libAkSoundEngineCompat.dylib"

echo "  C# compiler and IL patcher"
cp "$MCS_EXE" "$P/mcs/"
cat > "$P/mcs/LICENSE.txt" <<'EOF'
mcs.exe is the Mono C# compiler from the Mono project (https://www.mono-project.com),
licensed under the MIT/X11 license. Copied from a Mono installation by tools/package-kit.sh.
EOF
CECIL="$LIB/cecil/Mono.Cecil.dll"
[ -f "$CECIL" ] || { echo "ERROR: $CECIL missing (run tools/build-mac.sh once)"; exit 1; }
mcs -out:"$P/ilpatcher/ILPatcher.exe" -r:"$CECIL" "$REPO/src/ILPatcher/ILPatcher.cs" >/dev/null
cp "$CECIL" "$P/ilpatcher/"
# (mods/convert-bundles.sh: lists and replaces asset bundles embedded in mod DLLs)
mcs -out:"$P/ilpatcher/ResBundle.exe" -r:"$CECIL" "$REPO/mods/tools/ResBundle.cs" >/dev/null

echo "  shader translator"
"$REPO/tools/shaderconv/build.sh"
cp "$REPO/tools/shaderconv/dxbc2msl" "$REPO/tools/shaderconv/mslcheck" "$REPO/tools/shaderconv/.toolchain-id" "$P/shaderconv/"

echo "  progress window"
mkdir -p "$P/progress"
"$REPO/native-stubs/progress/build.sh" "$P/progress" >/dev/null

echo "  native libraries"
"$REPO/native-stubs/build-stubs.sh" "$P/plugins" >/dev/null

echo "  Steam shim"
"$REPO/tools/fetch-steam-api.sh"
PYTHON="$("$REPO/tools/fetch-python.sh")"
TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT
PYTHON="$PYTHON" "$REPO/native-stubs/steamshim/build.sh" "$LIB/steamworks/libsteam_api.dylib" "$TMP/shim" >/dev/null
cp "$TMP/shim/libsteam_api.dylib" "$P/steamshim/"

cat > "$KIT/ror2mac-build" <<'EOF'
#!/bin/bash
# Build Risk of Rain 2 for macOS from the Windows game (Steam's own install by default).
#   ror2mac-build [--game <Windows game folder>] [--out <app>] [--allow-untested]
exec "$(cd "$(dirname "$0")" && pwd)/tools/build-mac.sh" "$@"
EOF
chmod +x "$KIT/ror2mac-build"
echo "Kit ready: $KIT ($(du -sh "$KIT" | cut -f1))"
echo "Build with: \"$KIT/ror2mac-build\""
