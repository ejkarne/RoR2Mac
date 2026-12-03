#!/bin/bash
# Build the RoR2Mac installer package (dist/RoR2Mac-<version>.pkg).
#
#   tools/package-pkg.sh [--sign "Developer ID Installer: <name> (<team>)"] [--notarize <notarytool profile>]
#
# The package installs the build kit (tools/package-kit.sh: the project's own files and prebuilt tools,
# no game, Unity, Audiokinetic or Valve files) into /Library/Application Support/RoR2Mac, owned by the
# system so no app or script running as the player can change what Steam starts. Its postinstall script
# (installer/scripts/postinstall -> installer/setup-user.sh) then sets Steam up for the person installing:
# the "Native (RoR2Mac)" compatibility tool and the NotProton plugin rows. Other users on the Mac run
# setup-user.sh once. installer/uninstall.sh removes it all.
#
# Installer pages: installer/resources/welcome.html, conclusion.html. The installer refuses to install
# on Intel Macs and before macOS 15 (NotProton's minimum); without NotProton in /Applications it only
# warns (NotProton picks up the plugin file whenever it's installed).
#
# Without --sign the package is unsigned: macOS then only opens it by right-click > Open (or System
# Settings > Privacy & Security). --notarize needs --sign and a stored notarytool profile
# (xcrun notarytool store-credentials).
set -euo pipefail
REPO="$(cd "$(dirname "$0")/.." && pwd)"
SIGN="" NOTARIZE=""
while [ $# -gt 0 ]; do
    case "$1" in
        --sign) SIGN="$2"; shift ;;
        --notarize) NOTARIZE="$2"; shift ;;
        *) echo "Unknown option: $1"; exit 2 ;;
    esac
    shift
done
[ -z "$NOTARIZE" ] || [ -n "$SIGN" ] || { echo "ERROR: --notarize needs --sign"; exit 2; }

ID=com.ror2mac.installer
VERSION="$(git -C "$REPO" describe --tags --always --dirty 2>/dev/null || echo 0)"
# Releases are numbered by their tag: .github/workflows/release.yml passes v1.2.0 as 1.2.0. Any other
# build is a test build, 0.0.<commits> (installer versions must be numeric), below every release.
PKG_VERSION="${RoR2_MAC_PKG_VERSION:-0.0.$(git -C "$REPO" rev-list --count HEAD)}"
OUT="$REPO/dist/RoR2Mac-$PKG_VERSION.pkg"
WORK="$(mktemp -d)"; trap 'rm -rf "$WORK"' EXIT
ROOT="$WORK/root"; SYS="$ROOT/Library/Application Support/RoR2Mac"
mkdir -p "$SYS"

"$REPO/tools/package-kit.sh" "$SYS/kit"
cp "$REPO/installer/setup-user.sh" "$REPO/installer/uninstall.sh" "$SYS/"
chmod 755 "$SYS/setup-user.sh" "$SYS/uninstall.sh" "$REPO/installer/scripts/"*
# (no extended attributes or Finder files in the payload)
find "$ROOT" -name .DS_Store -delete
xattr -cr "$ROOT"

echo "Building the package ($PKG_VERSION, source $VERSION)"
pkgbuild --root "$ROOT" --identifier "$ID" --version "$PKG_VERSION" --install-location / \
    --scripts "$REPO/installer/scripts" --ownership recommended "$WORK/ror2mac.pkg" >/dev/null

cat > "$WORK/distribution.xml" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<installer-gui-script minSpecVersion="2">
    <title>RoR2Mac</title>
    <welcome file="welcome.html" mime-type="text/html"/>
    <conclusion file="conclusion.html" mime-type="text/html"/>
    <options customize="never" require-scripts="false" hostArchitectures="arm64"/>
    <domains enable_localSystem="true" enable_anywhere="false" enable_currentUserHome="false"/>
    <volume-check>
        <allowed-os-versions><os-version min="15.0"/></allowed-os-versions>
    </volume-check>
    <installation-check script="ror2macCheck()"/>
    <script><![CDATA[
function ror2macCheck() {
    if (system.sysctl('hw.optional.arm64') != 1) {
        my.result.type = 'Fatal';
        my.result.title = 'Apple Silicon needed';
        my.result.message = 'RoR2Mac builds a version of Risk of Rain 2 for Apple Silicon Macs (M1 or newer).';
        return false;
    }
    if (!system.files.fileExistsAtPath('/Applications/NotProton.app')) {
        // (a warning, not a stop: NotProton reads RoR2Mac's plugin file and Steam finds RoR2Mac's
        // compatibility tool whenever they start, so NotProton can be installed afterwards)
        my.result.type = 'Warning';
        my.result.title = 'NotProton isn\'t installed yet';
        my.result.message = 'RoR2Mac can be installed now. Before you play, install NotProton (github.com/NotProtonNot/NotProton), which handles RoR2Mac\'s Steam integration.';
        return false;
    }
    return true;
}
    ]]></script>
    <choices-outline><line choice="default"/></choices-outline>
    <choice id="default" title="RoR2Mac"><pkg-ref id="$ID"/></choice>
    <pkg-ref id="$ID" version="$PKG_VERSION" onConclusion="none">ror2mac.pkg</pkg-ref>
</installer-gui-script>
EOF

mkdir -p "$REPO/dist"
productbuild --distribution "$WORK/distribution.xml" --resources "$REPO/installer/resources" \
    --package-path "$WORK" ${SIGN:+--sign "$SIGN"} "$OUT" >/dev/null
if [ -n "$NOTARIZE" ]; then
    echo "Notarizing (this waits for Apple's answer)..."
    xcrun notarytool submit "$OUT" --keychain-profile "$NOTARIZE" --wait
    xcrun stapler staple "$OUT"
fi
echo "Package: $OUT ($(du -h "$OUT" | cut -f1))${SIGN:+, signed}${NOTARIZE:+, notarized}"
