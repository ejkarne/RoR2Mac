#!/bin/bash
# Set Steam up to play Risk of Rain 2 through RoR2Mac, for the user running this (the installer runs it
# for the person installing; another user on the same Mac runs it once themselves):
#   - Steam's compatibility tool "Native (RoR2Mac)" (compatibilitytools.d/notproton-ror2mac)
#   - the RoR2Mac rows on NotProton's Compatibility tab (notproton/plugins/RoR2Mac.conf)
# The tool's script stays in /Library/Application Support/RoR2Mac (owned by the system); Steam's copy
# only starts it. Then: quit and reopen Steam, and in Risk of Rain 2 > Properties > Compatibility pick
# "Native (RoR2Mac)".
set -euo pipefail
SYS="${RoR2_MAC_SYS:-/Library/Application Support/RoR2Mac}"   # (override: testing)
SUPPORT="$HOME/Library/Application Support"
TOOL="$SUPPORT/Steam/compatibilitytools.d/notproton-ror2mac"
PLUGINS="$SUPPORT/notproton/plugins"
mkdir -p "$TOOL" "$PLUGINS" "$SUPPORT/RoR2Mac"
cat > "$TOOL/run" <<'EOF'
#!/bin/bash
# Steam compatibility tool "Native (RoR2Mac)": starts RoR2Mac's tool, installed by the RoR2Mac installer.
exec "/Library/Application Support/RoR2Mac/kit/notproton-plugin/tool/run" "$@"
EOF
chmod 755 "$TOOL/run"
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
cp "$SYS/kit/notproton-plugin/RoR2Mac.conf" "$PLUGINS/RoR2Mac.conf"
echo "RoR2Mac is set up for $(id -un): restart Steam, then pick \"Native (RoR2Mac)\" in Risk of Rain 2 > Properties > Compatibility."
