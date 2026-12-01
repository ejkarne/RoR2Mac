#!/bin/bash
# Install the RoR2Mac compatibility tool and its NotProton plugin (options) for this user.
#
#   notproton-plugin/install.sh [--app-dir <folder with "Risk of Rain 2.app" | steam>] [--kit <build kit>]
#                               [--wwise <Wwise Mac Unity integration folder>]
#
# Also installs the "Native (RoR2Mac)" compatibility tool into Steam's
# compatibilitytools.d (notproton-ror2mac/): choosing it for Risk of Rain 2 starts the Mac app the way
# Steam starts native Mac games, without Wine. Steam lists it after a restart.
#
# Copies RoR2Mac.conf into ~/Library/Application Support/notproton/plugins/. --app-dir and --kit
# (a folder made by tools/package-kit.sh) go to ~/Library/Application Support/RoR2Mac/.
# The kit has none of Audiokinetic's files: with --kit, the Mac sound engine (--wwise, default this
# checkout's lib/wwise when it has one) is copied to ~/Library/Application Support/RoR2Mac/wwise, where
# the kit's builds find it, so rebuilds after game updates keep the sound.
# Then, in Steam (restarted once): Risk of Rain 2 > Properties > Compatibility: Native (RoR2Mac).
set -euo pipefail
HERE="$(cd "$(dirname "$0")" && pwd)"
PLUGINS="$HOME/Library/Application Support/notproton/plugins"
OWN="$HOME/Library/Application Support/RoR2Mac"
APP_DIR="" KIT="" WWISE=""
while [ $# -gt 0 ]; do
    case "$1" in
        --app-dir) APP_DIR="$2"; shift ;;
        --kit) KIT="$2"; shift ;;
        --wwise) WWISE="$2"; shift ;;
        *) echo "Unknown option: $1"; exit 2 ;;
    esac
    shift
done
mkdir -p "$PLUGINS" "$OWN"
# (earlier names: the prototype's library for NotProton's Wine tools, the options file)
cp "$HERE/RoR2Mac.conf" "$PLUGINS/RoR2Mac.conf"
TOOL="$HOME/Library/Application Support/Steam/compatibilitytools.d/notproton-ror2mac"
mkdir -p "$TOOL"
cp "$HERE/tool/run" "$TOOL/run"; chmod +x "$TOOL/run"
cat > "$TOOL/compatibilitytool.vdf" <<'VDF'
"compatibilitytools"
{
  "compat_tools"
  {
    "notproton-ror2mac"
    {
      "install_path" "."
      "display_name" "Native (RoR2Mac)"
      "from_oslist" "windows"
      "to_oslist" "macos"
    }
  }
}
VDF
cat > "$TOOL/toolmanifest.vdf" <<'VDF'
"manifest"
{
  "version" "2"
  "commandline" "/run %verb%"
}
VDF
if [ -n "$APP_DIR" ]; then
    if [ "$APP_DIR" != steam ]; then
        [ -f "$APP_DIR/Risk of Rain 2.app/Contents/MacOS/RoR2" ] || echo "Note: no RoR2Mac app in $APP_DIR yet"
    fi
    echo "$APP_DIR" > "$OWN/app-dir"
fi
if [ -n "$KIT" ]; then
    [ -x "$KIT/ror2mac-build" ] || { echo "ERROR: $KIT is not a RoR2Mac build kit"; exit 1; }
    rm -rf "$OWN/kit"; cp -R "$KIT" "$OWN/kit"
    [ -z "$WWISE" ] && [ -d "$HERE/../lib/wwise" ] && WWISE="$HERE/../lib/wwise"
fi
if [ -n "$WWISE" ]; then
    [ -n "$(find "$WWISE" -path '*Mac*Release*AkSoundEngine.bundle/Contents/MacOS/AkSoundEngine' -print -quit 2>/dev/null)" ] \
        || { echo "ERROR: $WWISE has no Mac Wwise sound engine (the Wwise 2023.1 Unity integration for Mac)"; exit 1; }
    mkdir -p "$OWN/wwise"; rsync -a --delete "$WWISE/" "$OWN/wwise/"
fi
echo "Installed: $PLUGINS/RoR2Mac.conf"
echo "Compatibility tool: $TOOL (restart Steam to see it)"
echo "App folder: $(cat "$OWN/app-dir" 2>/dev/null || echo /Applications)"
[ -d "$OWN/kit" ] && echo "Build kit: $OWN/kit" || echo "No build kit (rebuilding after updates is off until one is installed with --kit)"
[ -d "$OWN/wwise" ] && echo "Sound engine for rebuilds: $OWN/wwise" || echo "No sound engine for rebuilds (--wwise): rebuilt apps would have no sound"
