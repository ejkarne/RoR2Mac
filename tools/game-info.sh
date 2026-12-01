#!/bin/bash
# Check that the downloaded game files are a version this project can build, and print what they are.
#
#   tools/game-info.sh <game dir>
#
# Prints key=value lines (unity_version, steam_build_id). Exits nonzero if the game was made with a
# different Unity version than the Mac player this project uses: then every engine file, the class
# libraries and the shader format may differ, and the app would not start or would break in odd ways.
set -euo pipefail
GAME="${1:?usage: tools/game-info.sh <game dir>}"
EXPECTED_UNITY=2021.3.45f2   # same version as tools/extract-unity-player.sh and fetch-unity-classlibs.sh

GGM="$GAME/Risk of Rain 2_Data/globalgamemanagers"
[ -f "$GGM" ] || { echo "ERROR: $GGM not found" >&2; exit 1; }
# A Unity serialized file names the engine version that wrote it near the start of the file
UNITY="$(head -c 4096 "$GGM" | LC_ALL=C grep -a -o -E '20[0-9]{2}\.[0-9]+\.[0-9]+[abfp][0-9]+' | sed -n 1p || true)"
# Steam's build number: SteamCMD keeps the manifest in the game folder, Steam itself in the library's
# steamapps/ folder two levels up (steamapps/common/Risk of Rain 2)
BUILD_ID=""
for MANIFEST in "$GAME/steamapps/appmanifest_632360.acf" "$GAME/../../appmanifest_632360.acf"; do
    [ -f "$MANIFEST" ] && { BUILD_ID="$(awk -F'"' '/"buildid"/ { print $4; exit }' "$MANIFEST" || true)"; break; }
done

# The exact Unity build (changeset), named in the game's own player, e.g. "2021.3.45f2_88f88f591b2e":
# what Unity's download links need to fetch the matching Mac player
CHANGESET=""
if [ -n "$UNITY" ] && [ -f "$GAME/UnityPlayer.dll" ]; then
    CHANGESET="$(LC_ALL=C grep -a -o -m1 -E "${UNITY//./\\.}_[0-9a-f]{12}" "$GAME/UnityPlayer.dll" | sed -n 1p | sed 's/.*_//' || true)"
fi

echo "unity_version=${UNITY:-unknown}"
echo "unity_changeset=${CHANGESET:-unknown}"
echo "steam_build_id=${BUILD_ID:-unknown}"

if [ "$UNITY" != "$EXPECTED_UNITY" ]; then
    # --allow-untested: another 2021.3 release can be tried with its own Mac player (same file formats)
    if [ "${RoR2_MAC_ALLOW_UNTESTED:-0}" = 1 ] && [[ "$UNITY" == 2021.3.* ]] && [ -n "$CHANGESET" ]; then
        echo "WARNING: the game uses Unity $UNITY; this project was checked with $EXPECTED_UNITY. Trying its own Unity version (--allow-untested)." >&2
        exit 0
    fi
    {
        echo "ERROR: the game files were made with Unity ${UNITY:-(unknown)}, but this project builds with Unity $EXPECTED_UNITY."
        echo "The game has probably moved to a new Unity version. Update this project (git pull). If that"
        echo "doesn't help, the project needs a matching Mac player before it can build this game version."
        if [[ "$UNITY" == 2021.3.* ]]; then echo "To try anyway with that Unity version's own Mac player: tools/build-mac.sh --allow-untested"; fi
    } >&2
    exit 1
fi
