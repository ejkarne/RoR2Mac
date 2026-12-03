#!/bin/bash
# Start the Mac version with the BepInEx mods in its folder outside Steam's Play button (testing; the
# RoR2Mac tool does the same, see notproton-plugin/tool/run). Steam must be running.
#   mods/run.sh [<Risk of Rain 2 folder>] [-- game options]
GAME="$HOME/Library/Application Support/Steam/steamapps/common/Risk of Rain 2"
if [ $# -gt 0 ] && [ "$1" != -- ]; then GAME="$1"; shift; fi
[ "${1:-}" = -- ] && shift
APP="$GAME/Risk of Rain 2.app"
LOADER="$APP/Contents/Resources/Data/Managed/RoR2Mac.ModLoader.dll"
[ -f "$LOADER" ] || { echo "$APP was built without mod support"; exit 1; }
RoR2_MAC_APP="$APP" "$(dirname "$0")/convert-bundles.sh" "$GAME/BepInEx"
cd "$GAME" || exit 1
export DOORSTOP_ENABLED=1 DOORSTOP_TARGET_ASSEMBLY="$LOADER" DOORSTOP_IGNORE_DISABLED_ENV=0
export DOORSTOP_MONO_DEBUG_ENABLED=0 DOORSTOP_MONO_DLL_SEARCH_PATH_OVERRIDE="" DOORSTOP_BOOT_CONFIG_OVERRIDE=""
export RoR2MAC_BEPINEX_PRELOADER="$GAME/BepInEx/core/BepInEx.Preloader.dll"
export DYLD_INSERT_LIBRARIES="$APP/Contents/PlugIns/libdoorstop.dylib"
exec "$APP/Contents/MacOS/RoR2" "$@"
