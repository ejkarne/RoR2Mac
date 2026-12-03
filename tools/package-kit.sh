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
if [ ! -f "$CECIL" ]; then
    # (Mono.Cecil 0.11.6 from NuGet, MIT, checksum-pinned: the same one tools/build-mac.sh fetches)
    CTMP="$(mktemp -d)"
    "$REPO/tools/download.sh" "https://www.nuget.org/api/v2/package/Mono.Cecil/0.11.6" "$CTMP/cecil.nupkg" "Mono.Cecil" >/dev/null
    echo "d2a23832aaa948ba9a01acc42b5726e34c5f995958f1b30d45c0e7c70b3a72d5  $CTMP/cecil.nupkg" | shasum -a 256 -c - >/dev/null \
        || { echo "ERROR: Mono.Cecil download checksum mismatch"; exit 1; }
    mkdir -p "$(dirname "$CECIL")"
    unzip -q -o -j "$CTMP/cecil.nupkg" "lib/net40/Mono.Cecil.dll" -d "$(dirname "$CECIL")"
    rm -rf "$CTMP"
fi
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

echo "  Python packages"
# (wheels for the kit's own Python 3.13, so the kit's first build needs no package index; without
# fmod_toolkit, which contains FMOD's proprietary library, and pyfmodex: UnityPy only needs them to
# export audio, which the build doesn't do)
KPY="$(RoR2_MAC_CACHE="$HOME/Library/Caches/RoR2Mac" "$REPO/tools/fetch-python.sh")"
mkdir -p "$P/wheels"
PIP_CONFIG_FILE=/dev/null "$KPY" -m pip --isolated wheel -q --disable-pip-version-check \
    --index-url https://pypi.org/simple -r "$REPO/tools/requirements.txt" -w "$P/wheels" >/dev/null
rm -f "$P/wheels/"fmod_toolkit-*.whl "$P/wheels/"pyfmodex-*.whl
cat > "$P/wheels/README.txt" <<'EOF'
Python packages for the build kit's own Python (tools/fetch-python.sh installs them offline):
UnityPy (MIT) and its dependencies, lz4 (BSD), pefile (MIT), dnfile (MIT), each under its own license
(see the METADATA in each wheel). Made by tools/package-kit.sh.
EOF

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
