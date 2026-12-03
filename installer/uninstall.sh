#!/bin/bash
# Remove RoR2Mac: the build kit (needs an administrator password) and, for the user running this, the
# Steam compatibility tool, the NotProton plugin rows and RoR2Mac's caches and logs.
#   "/Library/Application Support/RoR2Mac/uninstall.sh"
# The Mac version of the game in Steam's game folder ("Risk of Rain 2.app", with your settings and run
# reports inside) and Audiokinetic's sound engine (~/Library/Application Support/RoR2Mac/wwise) are left
# in place; delete them yourself if you want them gone. Steam's own Windows game files are untouched.
set -euo pipefail
SUPPORT="$HOME/Library/Application Support"
echo "Removing the RoR2Mac compatibility tool and plugin rows for $(id -un)..."
rm -rf "$SUPPORT/Steam/compatibilitytools.d/notproton-ror2mac"
rm -f "$SUPPORT/notproton/plugins/RoR2Mac.conf"
rm -rf "$HOME/Library/Caches/RoR2Mac" "$HOME/Library/Logs/RoR2Mac"
echo "Removing the build kit (administrator password)..."
sudo rm -rf "/Library/Application Support/RoR2Mac"
sudo pkgutil --forget com.ror2mac.installer >/dev/null 2>&1 || true
echo "Done. In Steam, set Risk of Rain 2 back to another compatibility tool (or none)."
echo "Left in place: the Mac app in Steam's Risk of Rain 2 folder and $SUPPORT/RoR2Mac (sound engine)."
