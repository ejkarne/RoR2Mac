#!/bin/bash
# Move the built app into /Applications as "Risk of Rain 2.app", so it shows up in Launchpad.
#
#   tools/install-mac.sh
#
# Run it after every tools/build-mac.sh. Steam can stay open.
#
# The game keeps some of your data inside the app, as the Windows game does in its own folder:
# Contents/Config/config.cfg and Contents/RunReports (your run history). They are copied into the new
# app. The old app is only replaced once the new one is in place and its signature checks out; if
# anything fails, the old app stays as it was.
set -euo pipefail
REPO="$(cd "$(dirname "$0")/.." && pwd)"
SRC="${ROR2_BUILT_APP:-$REPO/build/Risk of Rain 2.app}"
APPS="${ROR2_INSTALL_DIR:-/Applications}"
DEST="$APPS/Risk of Rain 2.app"
STAGE="$APPS/.Risk of Rain 2.app.installing"
OLD="$APPS/.Risk of Rain 2.app.previous"
USER_DATA=(Config/config.cfg RunReports)

[ -d "$SRC" ] || { echo "No built app found. Run tools/build-mac.sh first."; exit 1; }
if pgrep -x RoR2 >/dev/null; then
    echo "Risk of Rain 2 is running. Quit the game first, then run this again."
    exit 1
fi
if [ -e "$DEST" ] && [ ! -f "$DEST/Contents/MacOS/RoR2" ]; then
    # Only replace an app built by this project, never anything else with the same name
    echo "$DEST already exists and was not built by this project. Not touching it."
    exit 1
fi
# An earlier install that was interrupted mid-swap left the working app here: put it back
if [ ! -e "$DEST" ] && [ -f "$OLD/Contents/MacOS/RoR2" ]; then
    echo "Restoring the app from an interrupted install..."
    mv "$OLD" "$DEST"
fi
rm -rf "$STAGE" "$OLD"

NEED_KB=$(( $(du -sk "$SRC" | cut -f1) + 512 * 1024 ))
FREE_KB=$(df -k "$APPS" | awk 'NR == 2 { print $4 }')
if [ "$FREE_KB" -lt "$NEED_KB" ]; then
    echo "Not enough free space: installing needs about $((NEED_KB / 1024 / 1024 + 1)) GB free on the disk with $APPS."
    exit 1
fi

# From here on, any failure leaves the installed app untouched (or puts it back)
cleanup() {
    rm -rf "$STAGE"
    if [ ! -e "$DEST" ] && [ -e "$OLD" ]; then mv "$OLD" "$DEST"; echo "Install failed: the previous app was put back."; fi
}
trap cleanup EXIT

echo "Copying the new app..."
cp -c -R "$SRC" "$STAGE" 2>/dev/null || { rm -rf "$STAGE"; cp -R "$SRC" "$STAGE"; }

if [ -e "$DEST" ]; then
    for item in "${USER_DATA[@]}"; do
        [ -e "$DEST/Contents/$item" ] || continue
        mkdir -p "$(dirname "$STAGE/Contents/$item")"
        rm -rf "${STAGE:?}/Contents/$item"
        cp -R "$DEST/Contents/$item" "$STAGE/Contents/$item"
        echo "Kept your $item"
    done
fi

# The kept files are new content in the bundle: sign again, then check the result
codesign --force --deep -s - "$STAGE" || { echo "ERROR: could not sign the new app"; exit 1; }
codesign --verify --deep --strict "$STAGE" || { echo "ERROR: the new app fails its signature check"; exit 1; }

[ -e "$DEST" ] && mv "$DEST" "$OLD"
mv "$STAGE" "$DEST"
rm -rf "$OLD"
trap - EXIT
rm -rf "$SRC"

# A moved app isn't always noticed by macOS: register it so it shows up in Launchpad and Spotlight
LSREGISTER=/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister
"$LSREGISTER" -u "$SRC" 2>/dev/null || true
touch "$DEST"
"$LSREGISTER" -f -R "$DEST" 2>/dev/null || true
mdimport "$DEST" 2>/dev/null || true
echo "Installed: $DEST"
echo "Play it from Steam (with the RoR2Mac compatibility tool), or open it from Launchpad while Steam is running."
