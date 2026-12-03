#!/bin/bash
# Build Risk of Rain 2 for native macOS (Apple Silicon) from your own copy of the game.
#
# Prerequisites:
#   - Game files: tools/fetch-ror2.sh <steam-username>   (downloads into game/; or set ROR2_GAME_DIR)
#   - Unity player: tools/extract-unity-player.sh        (into lib/unity/)
#   - Optional audio: macOS Wwise 2023.1.x Unity integration in lib/wwise/ (see README)
#
#   tools/build-mac.sh [--allow-untested] [--game <dir>] [--out <path to .app>]
#
# --game: the Windows game folder (the one with "Risk of Rain 2.exe"). Default: ROR2_GAME_DIR, then
#         game/ in a checkout, then Steam's own install of the game on this Mac.
# --out:  where to write the app. Default: build/Risk of Rain 2.app (a packaged kit: in its cache).
# Downloads and work files go to lib/ and .work/ in a checkout, or to ~/Library/Caches/RoR2Mac for a
# packaged build kit (tools/package-kit.sh), or to RoR2_MAC_CACHE (see tools/paths.sh). The build
# prints "[progress] <percent>% <step>" lines for front ends.
#
# --allow-untested (or RoR2_MAC_ALLOW_UNTESTED=1): try a game version this project hasn't been checked
# against, without waiting for a project update. Speed-ups that no longer match the game are left out
# (the build restarts with their off switches set, so every part of a feature goes together), shader
# problems become warnings, and another Unity 2021.3 release gets its own Mac player. What the game
# needs to run (Steam, settings, audio, depth) must still match. The result is noted in the app's
# Contents/Resources/ror2mac-build.txt.
#
# The .app it produces contains the game files: it is for the Steam account that owns this copy.
set -euo pipefail

ORIG_ARGS=("$@")
OUT_APP=""
while [ $# -gt 0 ]; do
    case "$1" in
        --allow-untested) export RoR2_MAC_ALLOW_UNTESTED=1 ;;
        --game) [ $# -ge 2 ] || { echo "--game needs a folder"; exit 2; }; export ROR2_GAME_DIR="$2"; shift ;;
        --out) [ $# -ge 2 ] || { echo "--out needs a path"; exit 2; }; OUT_APP="$2"; shift ;;
        -h|--help) sed -n '2,30p' "$0"; exit 0 ;;
        *) echo "Unknown option: $1 (see tools/build-mac.sh --help)"; exit 2 ;;
    esac
    shift
done
progress() { echo "[progress] $1% $2"; }
UNTESTED="${RoR2_MAC_ALLOW_UNTESTED:-0}"
# (an untested game version: a shader that can't be converted is a warning, not the end of the build)
[ "$UNTESTED" = 1 ] && export RoR2_MAC_SHADER_STRICT=0

REPO="$(cd "$(dirname "$0")/.." && pwd)"
. "$REPO/tools/paths.sh"
mkdir -p "$WORK"
progress 0 "Checking game files"

# The game: --game / ROR2_GAME_DIR, else game/ (tools/fetch-ror2.sh), else Steam's own install
steam_game_dir() {
    local vdf="$HOME/Library/Application Support/Steam/steamapps/libraryfolders.vdf" lib libs
    libs="$HOME/Library/Application Support/Steam"
    [ -f "$vdf" ] && libs="$libs"$'\n'"$(sed -n 's/^[[:space:]]*"path"[[:space:]]*"\(.*\)"$/\1/p' "$vdf")"
    while read -r lib; do
        if [ -f "$lib/steamapps/common/Risk of Rain 2/Risk of Rain 2.exe" ]; then echo "$lib/steamapps/common/Risk of Rain 2"; return 0; fi
    done <<< "$libs"
    return 0
}
if [ -n "${ROR2_GAME_DIR:-}" ]; then GAME_SRC="$ROR2_GAME_DIR"
elif [ -f "$REPO/game/Risk of Rain 2.exe" ]; then GAME_SRC="$REPO/game"
else GAME_SRC="$(steam_game_dir)"; GAME_SRC="${GAME_SRC:-$REPO/game}"
fi
if [ -n "$OUT_APP" ]; then APP="$OUT_APP"
elif [ -n "$PREBUILT" ]; then APP="$RoR2_MAC_CACHE/build/Risk of Rain 2.app"
else APP="$REPO/build/Risk of Rain 2.app"
fi
case "$APP" in /*) ;; *) APP="$PWD/$APP" ;; esac
BUILD="$(dirname "$APP")"

if [ ! -f "$GAME_SRC/Risk of Rain 2.exe" ]; then
    echo "ERROR: Game files not found at $GAME_SRC"
    echo "Install Risk of Rain 2 (the Windows version) in Steam, pass --game <folder>, or run: tools/fetch-ror2.sh <steam-username>"
    exit 1
fi

# Which game version this is; stops on a Unity version the Mac player doesn't match (another 2021.3
# release is allowed with --allow-untested)
GAME_INFO="$("$REPO/tools/game-info.sh" "$GAME_SRC")" || exit 1
UNITY_VERSION="$(echo "$GAME_INFO" | sed -n 's/^unity_version=//p')"
UNITY_CHANGESET="$(echo "$GAME_INFO" | sed -n 's/^unity_changeset=//p')"
export RoR2_UNITY_VERSION="$UNITY_VERSION" RoR2_UNITY_CHANGESET="$UNITY_CHANGESET"
if [ "$UNITY_VERSION" = 2021.3.45f2 ]; then UNITY_ROOT="$LIB/unity"; else UNITY_ROOT="$LIB/unity/$UNITY_VERSION"; fi
PLAYER="$UNITY_ROOT/player"

# Unity's Mac player for that version (downloaded from Unity on first use)
progress 3 "Getting the Unity player"
TEMPLATE="$PLAYER/UnityPlayer.app"
[ -d "$TEMPLATE" ] || "$REPO/tools/extract-unity-player.sh"
[ -d "$TEMPLATE" ] || { echo "ERROR: Unity Mac player not found at $TEMPLATE"; exit 1; }

# Python tooling (UnityPy etc.): .venv/ in a checkout, a self-contained Python in a kit's cache
PYTHON="$("$REPO/tools/fetch-python.sh")"
export PYTHON

echo "=== Building Risk of Rain 2 for macOS (arm64) ==="
echo "$GAME_INFO" | sed 's/^/  game: /'
[ "$UNTESTED" = 1 ] && echo "  untested game versions allowed${RoR2_MAC_FEATURES_OFF:+; speed-ups off for this game version: $RoR2_MAC_FEATURES_OFF}"

# --allow-untested: optional speed-ups that don't match the game are reported in this file (by the IL
# patcher or the shader converter) by their off switch; the build then starts over with them off, so
# every part of a feature (patch, shader, runtime code) stays together
SKIPPED_FILE="$WORK/skipped-features.txt"
export RoR2_MAC_SKIPPED_FILE="$SKIPPED_FILE"
restart_without() {
    local env
    while read -r env; do
        [ -n "$env" ] || continue
        if [ "${!env:-1}" = 0 ]; then echo "ERROR: $env is already off, but the build still fails on it"; exit 1; fi
        export "$env=0"
        export RoR2_MAC_FEATURES_OFF="${RoR2_MAC_FEATURES_OFF:+$RoR2_MAC_FEATURES_OFF }$env"
    done < "$1"
    echo ""
    echo "=== Starting over with these speed-ups off for this game version: $RoR2_MAC_FEATURES_OFF ==="
    exec "$0" ${ORIG_ARGS[@]+"${ORIG_ARGS[@]}"}
}

rm -rf "$APP"
mkdir -p "$BUILD"

# Step 1: Copy the Unity player template
progress 8 "Copying game files"
echo "Copying Unity player template..."
cp -R "$TEMPLATE" "$APP"

CONTENTS="$APP/Contents"

# Rename the executable
mv "$CONTENTS/MacOS/UnityPlayer" "$CONTENTS/MacOS/RoR2"

# Step 2: Set up Data directory with game content
DATA_DIR="$CONTENTS/Resources/Data"
mkdir -p "$DATA_DIR/Managed"

echo "Copying managed assemblies..."
cp "$GAME_SRC/Risk of Rain 2_Data/Managed/"*.dll "$DATA_DIR/Managed/"

# The game ships Windows builds of the UnityEngine modules and the Mono class
# libraries (mscorlib & co. P/Invoke kernel32). Swap in the macOS builds of the
# same Unity version for every assembly the game has.
swap_assemblies() {
    local from="$1" label="$2" n=0
    for f in "$DATA_DIR/Managed/"*.dll; do
        local name; name="$(basename "$f")"
        local src; src="$(find "$from" -name "$name" -print -quit)"
        if [ -n "$src" ]; then cp "$src" "$f"; n=$((n + 1)); fi
    done
    echo "  replaced $n $label"
}
swap_assemblies "$PLAYER/Managed" "engine modules with macOS builds"
CLASSLIBS="$UNITY_ROOT/classlibs"
[ -f "$CLASSLIBS/mscorlib.dll" ] || "$REPO/tools/fetch-unity-classlibs.sh"
swap_assemblies "$CLASSLIBS" "class libraries with unityjit-macos builds"

echo "Copying game assets..."
for item in Resources StreamingAssets Licenses \
    globalgamemanagers globalgamemanagers.assets resources.assets resources.assets.resS \
    boot.config app.info ScriptingAssemblies.json RuntimeInitializeOnLoads.json; do
    src="$GAME_SRC/Risk of Rain 2_Data/$item"
    if [ -e "$src" ]; then
        cp -R "$src" "$DATA_DIR/"
    fi
done
# RoR2 reads and writes Config/ under Application.dataPath, which is Contents/ on macOS
cp -R "$GAME_SRC/Risk of Rain 2_Data/Config" "$CONTENTS/Config"

# Copy level and shared assets files
for f in "$GAME_SRC/Risk of Rain 2_Data/"level* "$GAME_SRC/Risk of Rain 2_Data/"sharedassets*; do
    [ -e "$f" ] && cp -R "$f" "$DATA_DIR/"
done

# C# compiler and .NET runtime for the Mac code and the IL patcher. A checkout with Homebrew's Mono
# uses it. Otherwise (a packaged kit, no Mono installed, or RoR2_MAC_UNITY_MONO=1) Unity's own Mono
# runtime from the Mac player runs the Mono C# compiler (mcs.exe) and the patcher, through
# native-stubs/monohost.
progress 15 "Compiling Mac code"
if [ -z "$PREBUILT" ] && [ "${RoR2_MAC_UNITY_MONO:-0}" != 1 ] && command -v mono >/dev/null && command -v mcs >/dev/null; then
    run_mono() { mono "$@"; }
    run_mcs() { mcs "$@"; }
else
    if [ -n "$PREBUILT" ]; then
        MONOHOST="$PREBUILT/bin/monohost"; MCS_EXE="$PREBUILT/mcs/mcs.exe"
    else
        MONOHOST="$WORK/monohost/monohost"
        if [ ! -x "$MONOHOST" ] || [ "$REPO/native-stubs/monohost/monohost.c" -nt "$MONOHOST" ]; then
            [ "$HAVE_CLT" = 1 ] || { echo "ERROR: Mono is required (brew install mono), or Xcode's command-line tools"; exit 1; }
            mkdir -p "$(dirname "$MONOHOST")"
            cc -O2 -arch arm64 -o "$MONOHOST" "$REPO/native-stubs/monohost/monohost.c"
        fi
        MCS_EXE="$(ls /opt/homebrew/lib/mono/4.5/mcs.exe /usr/local/lib/mono/4.5/mcs.exe 2>/dev/null | head -1 || true)"
    fi
    [ -f "${MCS_EXE:-}" ] || { echo "ERROR: the Mono C# compiler (mcs.exe) was not found"; exit 1; }
    MONO_RT="$PLAYER/UnityPlayer.app/Contents/Frameworks"
    # (Mono looks for its native helpers next to the class libraries, in <class libraries>/../lib)
    mkdir -p "$(dirname "$CLASSLIBS")/lib"
    for f in libmono-native.dylib libMonoPosixHelper.dylib; do
        [ -f "$(dirname "$CLASSLIBS")/lib/$f" ] || cp "$MONO_RT/$f" "$(dirname "$CLASSLIBS")/lib/"
    done
    run_mono() { "$MONOHOST" "$MONO_RT/libmonobdwgc-2.0.dylib" "$CLASSLIBS" "$PLAYER/MonoBleedingEdge/etc" "$@"; }
    run_mcs() { run_mono "$MCS_EXE" "$@"; }
fi

# Step 2a: Build-time IL patches (Harmony can't detour on arm64 Mono, so patch RoR2.dll directly)
if [ -n "$PREBUILT" ]; then
    ILPATCHER="$PREBUILT/ilpatcher/ILPatcher.exe"   # (with Mono.Cecil.dll next to it)
else
    # Mono.Cecil for the IL patcher (NuGet, MIT)
    CECIL="$LIB/cecil/Mono.Cecil.dll"
    if [ ! -f "$CECIL" ]; then
        echo "Downloading Mono.Cecil..."
        TMP="$(mktemp -d)"
        curl -fsSL -o "$TMP/cecil.nupkg" "https://www.nuget.org/api/v2/package/Mono.Cecil/0.11.6"
        # (checksum-pinned, the same file tools/package-kit.sh puts in the kit)
        echo "d2a23832aaa948ba9a01acc42b5726e34c5f995958f1b30d45c0e7c70b3a72d5  $TMP/cecil.nupkg" | shasum -a 256 -c - >/dev/null \
            || { echo "ERROR: Mono.Cecil download checksum mismatch"; exit 1; }
        mkdir -p "$(dirname "$CECIL")"
        unzip -q -o -j "$TMP/cecil.nupkg" "lib/net40/Mono.Cecil.dll" -d "$(dirname "$CECIL")"
        rm -rf "$TMP"
    fi
    ILPATCHER="$WORK/ilpatcher/ILPatcher.exe"
    mkdir -p "$(dirname "$ILPATCHER")"
    run_mcs -out:"$ILPATCHER" -r:"$CECIL" "$REPO/src/ILPatcher/ILPatcher.cs"
    cp "$CECIL" "$(dirname "$ILPATCHER")/"
fi
DIAG_FLAG=""
if [ "${RoR2_MAC_DIAG:-0}" = "1" ]; then
    M="$DATA_DIR/Managed"
    run_mcs -target:library -out:"$M/MacDiag.dll" -nostdlib -r:"$M/mscorlib.dll" -r:"$M/System.dll" \
        -r:"$M/System.Core.dll" -r:"$M/netstandard.dll" -r:"$M/UnityEngine.dll" -r:"$M/UnityEngine.CoreModule.dll" \
        -r:"$M/UnityEngine.ImageConversionModule.dll" -r:"$M/UnityEngine.ScreenCaptureModule.dll" \
        -r:"$M/UnityEngine.InputLegacyModule.dll" -r:"$M/UnityEngine.UI.dll" -r:"$M/UnityEngine.UIModule.dll" -r:"$M/UnityEngine.AnimationModule.dll" -r:"$M/UnityEngine.DirectorModule.dll" "$REPO/src/MacDiag/MacDiag.cs" "$REPO/src/MacDiag/MacBench.cs"
    DIAG_FLAG="--diag"
fi
M="$DATA_DIR/Managed"
MAC_DEFINES=""; [ "${RoR2_MAC_OUTLINE_INPLACE:-1}" != 0 ] && MAC_DEFINES="-define:ROR2MAC_OUTLINE_INPLACE"   # (outline drawn in place: src/RoR2Mac/MacOutline.cs)
run_mcs -target:library -out:"$M/RoR2Mac.dll" -nostdlib $MAC_DEFINES -r:"$M/mscorlib.dll" -r:"$M/System.dll" -r:"$M/System.Core.dll" \
    -r:"$M/netstandard.dll" -r:"$M/UnityEngine.dll" -r:"$M/UnityEngine.CoreModule.dll" -r:"$M/UnityEngine.InputLegacyModule.dll" -r:"$M/UnityEngine.TextRenderingModule.dll" -r:"$M/UnityEngine.UI.dll" -r:"$M/UnityEngine.UIModule.dll" -r:"$M/RoR2.dll" -r:"$M/Rewired_Core.dll" -r:"$M/Zio.dll" -r:"$M/com.unity.multiplayer-hlapi.Runtime.dll" -r:"$M/Decalicious.dll" -r:"$M/Unity.Postprocessing.Runtime.dll" \
    "$REPO/src/RoR2Mac/MacSettings.cs" "$REPO/src/RoR2Mac/MacFps.cs" "$REPO/src/RoR2Mac/MacDisplaySync.cs" "$REPO/src/RoR2Mac/MacUpscale.cs" "$REPO/src/RoR2Mac/MacCrtCulling.cs" "$REPO/src/RoR2Mac/MacHardShadows.cs" "$REPO/src/RoR2Mac/MacShadowResolution.cs" "$REPO/src/RoR2Mac/MacGc.cs" "$REPO/src/RoR2Mac/MacIdleEffects.cs" "$REPO/src/RoR2Mac/MacRampFog.cs" "$REPO/src/RoR2Mac/MacColorGrading.cs" "$REPO/src/RoR2Mac/MacOutline.cs" "$REPO/src/RoR2Mac/MacUber.cs" "$REPO/src/RoR2Mac/MacSteamP2P.cs" "$REPO/src/RoR2Mac/MacFrameRate.cs" "$REPO/src/RoR2Mac/MacPaths.cs" "$REPO/src/RoR2Mac/MacControllerMaps.cs" "$REPO/src/RoR2Mac/MacGlyphs.cs"
# Mods (BepInEx, as on Windows; mods/README.md): the Doorstop entry the RoR2Mac tool starts when the game
# folder has a BepInEx install. Built against a stand-in for BepInEx's MonoMod (mods/loader/MonoModRef.cs).
mkdir -p "$WORK/modloader"
run_mcs -target:library -out:"$WORK/modloader/MonoMod.RuntimeDetour.dll" -nostdlib -r:"$M/mscorlib.dll" "$REPO/mods/loader/MonoModRef.cs"
run_mcs -target:library -out:"$M/RoR2Mac.ModLoader.dll" -nostdlib -r:"$M/mscorlib.dll" -r:"$M/System.dll" -r:"$M/System.Core.dll" \
    -r:"$WORK/modloader/MonoMod.RuntimeDetour.dll" "$REPO/mods/loader/ModLoader.cs" "$REPO/mods/loader/MacJitPlatform.cs" "$REPO/mods/loader/MacPluginTypes.cs" -unsafe
# ... and where its plugin type fix hooks Unity's player, from the player's debug symbols
rm -f "$DATA_DIR/ror2mac-unity-hooks.txt"
if [ -d "$UNITY_ROOT/symbols/UnityPlayer.dSYM" ]; then
    "$PYTHON" "$REPO/tools/unity-hooks.py" "$CONTENTS/Frameworks/UnityPlayer.dylib" "$UNITY_ROOT/symbols/UnityPlayer.dSYM" "$DATA_DIR/ror2mac-unity-hooks.txt" \
        || echo "WARNING: mods' own serialized types won't load (no Unity player offsets for the mod loader)"
else
    echo "WARNING: no Unity player symbols in $UNITY_ROOT/symbols: mods' own serialized types won't load"
fi
# Audio: real Wwise when the macOS Wwise 2023.1.x Unity integration is present (see README),
# otherwise a silent stub. A build kit (whose lib/ is in the cache) also finds the copy that
# notproton-plugin/install.sh keeps in ~/Library/Application Support/RoR2Mac/wwise.
WWISE_DIR="${RoR2_WWISE_DIR:-$LIB/wwise}"
if [ -z "${RoR2_WWISE_DIR:-}" ] && [ ! -d "$WWISE_DIR" ] && [ -d "$HOME/Library/Application Support/RoR2Mac/wwise" ]; then
    WWISE_DIR="$HOME/Library/Application Support/RoR2Mac/wwise"
fi
AK_BIN=""
if [ -d "$WWISE_DIR" ]; then
    AK_BIN="$(find "$WWISE_DIR" -type f -path '*Mac*Release*AkSoundEngine.bundle/Contents/MacOS/AkSoundEngine' | head -1)"
fi
WWISE_FLAG=()   # (an array: the Wwise folder may have spaces in its path)
WWISE_WORK="$WORK/wwise"
if [ -n "$AK_BIN" ]; then
    echo "Wwise: using $AK_BIN"
    [[ "$(file "$AK_BIN")" == *arm64* ]] || { echo "ERROR: $AK_BIN has no arm64 code"; exit 1; }
    AK_VERSION="$(LC_ALL=C grep -a -o -m1 'wwise_v20[0-9][0-9]\.[0-9]*\.[0-9]*' "$AK_BIN" | sed -n 1p || true)"   # (-o prints every match on that line)
    case "$AK_VERSION" in
        wwise_v2023.1.*) echo "Wwise: engine ${AK_VERSION#wwise_v}" ;;
        *) echo "WARNING: $AK_BIN is '${AK_VERSION:-unknown}', not Wwise 2023.1.x (the game's banks are 2023.1 format)" ;;
    esac
    # Audiokinetic's generated Mac bindings tell ILPatcher how each P/Invoke is declared on macOS
    AK_MAC_PINVOKE="$(find "$WWISE_DIR" -name 'AkSoundEnginePINVOKE_Mac.cs' | head -1)"
    [ -n "$AK_MAC_PINVOKE" ] || { echo "ERROR: AkSoundEnginePINVOKE_Mac.cs not found in $WWISE_DIR"; exit 1; }
    mkdir -p "$WWISE_WORK"
    "$PYTHON" "$REPO/tools/wwise-compat.py" exports "$AK_BIN" "$WWISE_WORK/exports.txt"
    WWISE_FLAG=(--wwise-mac "$AK_MAC_PINVOKE" --wwise-exports "$WWISE_WORK/exports.txt" --wwise-unmatched "$WWISE_WORK/unmatched.txt")
    # (a kit can't compile the per-build stub library: unmatched entry points share one prebuilt stub)
    [ -n "$PREBUILT" ] && export RoR2_MAC_AK_COMPAT_ENTRY=ror2mac_ak_zero
else
    echo "Wwise: macOS integration not found in $WWISE_DIR -- building without audio"
fi
rm -f "$SKIPPED_FILE"
ILP_RC=0
progress 22 "Patching the game"
run_mono "$ILPATCHER" "$DATA_DIR/Managed" $DIAG_FLAG ${WWISE_FLAG[@]+"${WWISE_FLAG[@]}"} || ILP_RC=$?
if [ "$ILP_RC" = 4 ]; then restart_without "$SKIPPED_FILE"; fi
[ "$ILP_RC" = 0 ] || exit "$ILP_RC"
[ -n "$AK_BIN" ] && [ -z "$PREBUILT" ] && "$PYTHON" "$REPO/tools/wwise-compat.py" compat "$WWISE_WORK/unmatched.txt" "$WWISE_WORK"

# Step 2b: Patch graphics API from D3D11 to Metal
progress 26 "Patching game data"
echo "Patching graphics API..."
"$PYTHON" "$REPO/tools/patch-graphics-api.py" "$DATA_DIR/globalgamemanagers"
"$PYTHON" "$REPO/tools/patch-player-settings.py" "$DATA_DIR/globalgamemanagers"

# Step 2c: Addressables catalog uses Windows path separators
"$PYTHON" "$REPO/tools/patch-catalog.py" "$DATA_DIR/StreamingAssets/aa/catalog.json"

# Step 2d: Translate every shader from D3D11 bytecode to Metal
progress 30 "Converting graphics for Metal"
SHADERCONV="$REPO/tools/shaderconv"
if [ -n "$PREBUILT" ]; then
    SHADER_TOOLS=(--translator "$PREBUILT/shaderconv/dxbc2msl" --mslcheck "$PREBUILT/shaderconv/mslcheck")
else
    "$SHADERCONV/build.sh"   # no-op unless the translator sources changed
    SHADER_TOOLS=()
fi
rm -f "$SKIPPED_FILE"
RoR2_MAC_PROGRESS_SPAN="30 90" "$PYTHON" "$SHADERCONV/convert.py" --work "$WORK/shaders" ${SHADER_TOOLS[@]+"${SHADER_TOOLS[@]}"} --data "$DATA_DIR"
REWRITES_LEFT_OUT=""
if [ -s "$SKIPPED_FILE" ]; then
    # Rewrites that only work together with an IL patch and runtime code: start over with the feature off
    if grep -q -E '^RoR2_MAC_(RAMPFOG|UBER|OUTLINE)_INPLACE$' "$SKIPPED_FILE"; then
        grep -E '^RoR2_MAC_(RAMPFOG|UBER|OUTLINE)_INPLACE$' "$SKIPPED_FILE" > "$SKIPPED_FILE.linked"
        restart_without "$SKIPPED_FILE.linked"
    fi
    # Shader-only speed-ups: the programs they didn't match keep the plain translation
    REWRITES_LEFT_OUT="$(tr '\n' ' ' < "$SKIPPED_FILE" | sed 's/ $//')"
fi

# Step 3: Set up native plugins
# Unity on macOS loads native plugins from Contents/PlugIns
PLUGIN_DIR="$CONTENTS/PlugIns"
mkdir -p "$PLUGIN_DIR"

progress 90 "Adding libraries"
if [ -n "$PREBUILT" ]; then
    cp "$PREBUILT/plugins/"*.dylib "$PLUGIN_DIR/"
else
    echo "Building native stubs..."
    "$REPO/native-stubs/build-stubs.sh" "$PLUGIN_DIR"
fi
# Unity Doorstop for macOS, which starts BepInEx mods (inserted by the RoR2Mac tool only when the game
# folder has BepInEx; mods/README.md): from BepInEx's official macOS release (LGPL-2.1), pinned. A build
# without it (offline) is a normal build without mod support.
DOORSTOP="$LIB/doorstop/libdoorstop.dylib"
if [ ! -f "$DOORSTOP" ]; then
    TMP="$(mktemp -d)"
    if curl -fsSL -o "$TMP/bepinex.zip" https://github.com/BepInEx/BepInEx/releases/download/v5.4.23.6/BepInEx_macos_universal_5.4.23.6.zip \
        && echo "2e711e21f6570da964fce4654b1976500dbe043f61778bce0008500078564638  $TMP/bepinex.zip" | shasum -a 256 -c - >/dev/null \
        && unzip -q -o "$TMP/bepinex.zip" libdoorstop.dylib -d "$TMP"; then
        mkdir -p "$(dirname "$DOORSTOP")"; cp "$TMP/libdoorstop.dylib" "$DOORSTOP"
    else
        echo "WARNING: Unity Doorstop could not be downloaded; this build can't start mods"
    fi
    rm -rf "$TMP"
fi
[ -f "$DOORSTOP" ] && cp "$DOORSTOP" "$PLUGIN_DIR/"
# SDL2 for controller input (Rewired's macOS SDL2 input source, see PatchRewiredSdl2 in src/ILPatcher):
# the official libsdl.org release (zlib license), pinned. Without it Rewired uses Unity's joystick input.
SDL2="$LIB/sdl2/libSDL2.dylib"
if [ ! -f "$SDL2" ]; then
    TMP="$(mktemp -d)"
    if curl -fsSL -o "$TMP/SDL2.dmg" https://github.com/libsdl-org/SDL/releases/download/release-2.32.10/SDL2-2.32.10.dmg \
        && echo "4a7ac31640d70214e848f994be8a12849c0f97918a7e6c2e27a40036166d1a7f  $TMP/SDL2.dmg" | shasum -a 256 -c - >/dev/null \
        && hdiutil attach -nobrowse -readonly -noautoopen -mountpoint "$TMP/mnt" "$TMP/SDL2.dmg" >/dev/null; then
        mkdir -p "$(dirname "$SDL2")"
        cp "$TMP/mnt/SDL2.framework/Versions/A/SDL2" "$SDL2"
        cp "$TMP/mnt/License.txt" "$(dirname "$SDL2")/LICENSE.txt" 2>/dev/null || true
        hdiutil detach "$TMP/mnt" >/dev/null 2>&1 || true
    else
        echo "WARNING: SDL2 could not be downloaded; controllers use Unity's joystick input"
    fi
    rm -rf "$TMP"
fi
[ -f "$SDL2" ] && cp "$SDL2" "$PLUGIN_DIR/libSDL2.dylib"
if [ -n "$AK_BIN" ]; then
    # Replace the silent stub with the real engine (a loadable bundle binary; dlopen takes it as is)
    { [ "$HAVE_CLT" = 1 ] && lipo -thin arm64 "$AK_BIN" -output "$PLUGIN_DIR/libAkSoundEngine.dylib" 2>/dev/null; } || cp "$AK_BIN" "$PLUGIN_DIR/libAkSoundEngine.dylib"
    if [ -n "$PREBUILT" ]; then cp "$PREBUILT/wwise/libAkSoundEngineCompat.dylib" "$PLUGIN_DIR/"
    else cp "$WWISE_WORK/libAkSoundEngineCompat.dylib" "$PLUGIN_DIR/"; fi
    # Effect plug-ins shipped as separate bundles (Plugins/Mac/DSP, e.g. libAkMeter.bundle)
    find "$WWISE_DIR" -path '*API/Runtime/Plugins/Mac/DSP/*' \( -name '*.bundle' -o -name '*.dylib' \) -prune \
        -exec cp -R {} "$PLUGIN_DIR/" \;
fi

# Step 4: Steamworks. The game's Facepunch.Steamworks speaks the SDK 1.42 flat API; the shim wraps a
# current macOS libsteam_api.dylib (Valve's redistributable, as shipped in Steamworks.NET releases).
progress 93 "Setting up Steam"
STEAM_DYLIB="${RoR2_STEAM_API:-$LIB/steamworks/libsteam_api.dylib}"
# (run every time: it returns at once unless the cached copy is missing or from an older pin)
[ -n "${RoR2_STEAM_API:-}" ] || "$REPO/tools/fetch-steam-api.sh"
echo "Building Steamworks 1.42 shim..."
if [ -n "$PREBUILT" ]; then
    cp "$PREBUILT/steamshim/libsteam_api.dylib" "$PLUGIN_DIR/libsteam_api.dylib"
    cp "$STEAM_DYLIB" "$PLUGIN_DIR/libsteam_api_real.dylib"
else
    SHIM_CFLAGS="${SHIM_CFLAGS:-}" PYTHON="$PYTHON" "$REPO/native-stubs/steamshim/build.sh" "$STEAM_DYLIB" "$PLUGIN_DIR"
fi

# Step 5: Set up Mono runtime and DLL mapping
# Copy MonoBleedingEdge etc from the player support (has the mono config)
if [ -d "$PLAYER/MonoBleedingEdge" ]; then
    cp -R "$PLAYER/MonoBleedingEdge" "$CONTENTS/"
fi

MONO_CONFIG="$CONTENTS/MonoBleedingEdge/etc/mono/config"
if [ -f "$MONO_CONFIG" ]; then
    # Add game-specific DLL mappings before closing tag
    "$PYTHON" -c "
import sys
config = open(sys.argv[1]).read()
mappings = '''
\t<!-- RoR2 macOS native plugin mappings -->
\t<dllmap dll=\"PartyWin32\" target=\"libParty.dylib\"/>
\t<dllmap dll=\"PlayFabMultiplayerWin\" target=\"libPlayFabMultiplayer.dylib\"/>
\t<dllmap dll=\"PlayFabMultiplayerGDK\" target=\"libPlayFabMultiplayer.dylib\"/>
\t<dllmap dll=\"PartyXboxLiveWin32\" target=\"libParty.dylib\"/>
\t<dllmap dll=\"Rewired_DirectInput\" target=\"libRewired_DirectInput.dylib\"/>
\t<dllmap dll=\"Rewired_WindowsGamingInput\" target=\"libRewired_WindowsGamingInput.dylib\"/>
\t<dllmap dll=\"EOSSDK-Win64-Shipping\" target=\"libEOSSDK-Mac-Shipping.dylib\"/>
\t<dllmap dll=\"EOSSDK-Win32-Shipping\" target=\"libEOSSDK-Mac-Shipping.dylib\"/>
\t<dllmap dll=\"discord_game_sdk\" target=\"libdiscord_game_sdk.dylib\"/>
\t<dllmap dll=\"SDL2\" target=\"libSDL2.dylib\"/>
\t<dllmap dll=\"libSDL2-2.0.so.0\" target=\"libSDL2.dylib\"/>
\t<dllmap dll=\"AkSoundEngine\" target=\"libAkSoundEngine.dylib\"/>
\t<dllmap dll=\"AkSoundEngineCompat\" target=\"libAkSoundEngineCompat.dylib\"/>
\t<dllmap dll=\"xaudio2_9redist\" target=\"libxaudio2_stub.dylib\"/>
\t<dllmap dll=\"steam_api64\" target=\"libsteam_api.dylib\"/>
\t<dllmap dll=\"BCrypt\" target=\"libBCrypt.dylib\"/>
\t<dllmap dll=\"macupscale\" target=\"libmacupscale.dylib\"/>
\t<dllmap dll=\"kernel32\" target=\"libwin32compat.dylib\"/>
\t<dllmap dll=\"kernel32.dll\" target=\"libwin32compat.dylib\"/>
\t<dllmap dll=\"user32\" target=\"libwin32compat.dylib\"/>
\t<dllmap dll=\"user32.dll\" target=\"libwin32compat.dylib\"/>
\t<dllmap dll=\"ntdll\" target=\"libwin32compat.dylib\"/>
\t<dllmap dll=\"ntdll.dll\" target=\"libwin32compat.dylib\"/>
\t<dllmap dll=\"xinput1_1.dll\" target=\"libwin32compat.dylib\"/>
\t<dllmap dll=\"xinput1_2.dll\" target=\"libwin32compat.dylib\"/>
\t<dllmap dll=\"xinput1_3.dll\" target=\"libwin32compat.dylib\"/>
\t<dllmap dll=\"xinput1_4.dll\" target=\"libwin32compat.dylib\"/>
\t<dllmap dll=\"xinput9_1_0.dll\" target=\"libwin32compat.dylib\"/>
'''
config = config.replace('</configuration>', mappings + '</configuration>')
open(sys.argv[1], 'w').write(config)
" "$MONO_CONFIG"
    echo "DLL mappings added to Mono config"
fi

# Step 6: Info.plist from Unity's player template, plus MainMenu.nib.
# NSPrincipalClass=PlayerApplication and the nib are what create Unity's app
# delegate; without them the player idles in the event loop and never starts.
cp -R "$PLAYER/MainMenu.nib" "$CONTENTS/Resources/"
sed -e 's/UnityPlayerExec/RoR2/' \
    -e 's/UNITY_BUNDLE_IDENTIFIER/com.hopoo.riskofrain2/' \
    -e 's/UNITY_APPLICATION_CATEGORY/public.app-category.games/' \
    -e 's/UNITY_PLAYER_BUNDLE_NAME/Risk of Rain 2/' \
    -e 's/UNITY_PLAYER_BUNDLE_VERSION/1.0/' \
    -e 's/UNITY_PLAYER_BUILD_NUMBER/1/' \
    -e "s/DEVELOPMENT_VERSION_WITH_BUILD_NUMBER/$UNITY_VERSION/" \
    -e 's/ DEVELOPMENT_COPYRIGHT//' \
    -e "s/DEVELOPMENT_BUILD_NUMBER/$UNITY_CHANGESET/" \
    -e 's/10\.13\.0/12.0/' \
    "$PLAYER/Info.plist.template" > "$CONTENTS/Info.plist"
# App icon: the game's own icon, extracted from the Windows executable
"$PYTHON" "$REPO/tools/make-icon.py" "$GAME_SRC/Risk of Rain 2.exe" "$CONTENTS/Resources/AppIcon.icns"
/usr/libexec/PlistBuddy -c "Set :CFBundleIconFile AppIcon" "$CONTENTS/Info.plist"
# The game's version: on macOS Unity's Application.version (the game's build ID, which every multiplayer
# check compares with Windows players') is the bundle's version, so it has to be the Windows game's own
# (PlayerSettings.bundleVersion, e.g. 1.5.1). Unity's template says 1.0, which kept Mac and Windows
# players out of each other's lobbies.
GAME_VERSION="$("$PYTHON" "$REPO/tools/game-version.py" "$DATA_DIR/globalgamemanagers")"
/usr/libexec/PlistBuddy -c "Set :CFBundleShortVersionString $GAME_VERSION" -c "Set :CFBundleVersion $GAME_VERSION" "$CONTENTS/Info.plist"
echo "Game version: $GAME_VERSION"
/usr/libexec/PlistBuddy -c "Add :NSHighResolutionCapable bool true" "$CONTENTS/Info.plist"
# Let macOS Game Mode prioritise the game (CPU scheduling on performance cores, GPU priority)
/usr/libexec/PlistBuddy -c "Add :LSSupportsGameMode bool true" "$CONTENTS/Info.plist"
# Nintendo controllers' face buttons by position, as the Windows game reads them (Rewired's Switch Pro
# controls there: Jump on the bottom button); SDL2 otherwise names them by label (A on the right). For
# starts from Launchpad; the RoR2Mac tool sets the same for Steam starts.
/usr/libexec/PlistBuddy -c "Add :LSEnvironment dict" -c "Add :LSEnvironment:SDL_GAMECONTROLLER_USE_BUTTON_LABELS string 0" "$CONTENTS/Info.plist"
/usr/libexec/PlistBuddy -c "Add :NSMicrophoneUsageDescription string Voice chat" "$CONTENTS/Info.plist"

# Step 7: steam_appid.txt next to the executable (a Steam install has none; SteamCMD's download does)
if [ -f "$GAME_SRC/steam_appid.txt" ]; then cp "$GAME_SRC/steam_appid.txt" "$CONTENTS/MacOS/"
else printf 632360 > "$CONTENTS/MacOS/steam_appid.txt"; fi

# Step 7b: record what this app was built from (no account or personal details), to tell builds apart
# after game updates: Contents/Resources/ror2mac-build.txt
{
    if [ -f "$REPO/VERSION" ]; then echo "source_commit=$(cat "$REPO/VERSION")"
    elif [ "$HAVE_CLT" = 1 ]; then echo "source_commit=$(git -C "$REPO" describe --always --dirty 2>/dev/null || echo unknown)"
    else echo "source_commit=unknown"; fi
    echo "$GAME_INFO"
    echo "wwise=${AK_VERSION:-none}"
    echo "diag=${RoR2_MAC_DIAG:-0}"
    echo "shader_chunks=${RoR2_MAC_SHADER_CHUNKS:-0}"
    echo "untested_allowed=$UNTESTED"
    echo "features_off=${RoR2_MAC_FEATURES_OFF:-}"
    echo "rewrites_partly_left_out=$REWRITES_LEFT_OUT"
    echo "built=$(date -u +%Y-%m-%dT%H:%M:%SZ)"
} > "$CONTENTS/Resources/ror2mac-build.txt"

# Step 8: Ad-hoc sign
progress 97 "Signing"
echo "Signing bundle..."
codesign --force --deep -s - "$APP" || { echo "ERROR: signing the app failed (see the message above)"; exit 1; }
codesign --verify --deep --strict "$APP" || { echo "ERROR: the signed app fails its signature check"; exit 1; }

progress 100 "Finishing up"
echo ""
echo "=== Build complete ==="
echo "App bundle: $APP"
du -sh "$APP"
echo ""
echo "To play: start Steam and log in, then open '$APP'"
[ -n "$AK_BIN" ] || echo "Audio: off (no macOS Wwise engine in $WWISE_DIR; see README)"
if [ -n "${RoR2_MAC_FEATURES_OFF:-}$REWRITES_LEFT_OUT" ]; then
    echo "Untested game version: built without some speed-ups that no longer match it"
    [ -n "${RoR2_MAC_FEATURES_OFF:-}" ] && echo "  off: $RoR2_MAC_FEATURES_OFF"
    [ -n "$REWRITES_LEFT_OUT" ] && echo "  shader speed-ups left out where they didn't match: $REWRITES_LEFT_OUT"
fi
