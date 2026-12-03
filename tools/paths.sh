# shellcheck shell=bash disable=SC2034
# Shared locations for the build tools (sourced, not run). Set REPO before sourcing.
#
# A git checkout keeps downloads in lib/, work files in .work/ and its Python in .venv/, as always.
# A packaged build kit (tools/package-kit.sh; it has a prebuilt/ folder) never writes into its own
# folder: everything goes to ~/Library/Caches/RoR2Mac. RoR2_MAC_CACHE=<dir> overrides both
# (lib/, work/ and python/ inside it).
#
#   LIB       downloaded parts (Unity player, class libraries, Steam library, Mono.Cecil, Python)
#   WORK      work files (shader cache, Wwise glue, the IL patcher, mod loader parts)
#   PREBUILT  the kit's ready-built tools and native libraries, or empty in a checkout
#   HAVE_CLT  1 when Xcode's command-line tools are installed (git, clang, lipo, strings)
if [ -d "$REPO/prebuilt" ]; then PREBUILT="$REPO/prebuilt"; else PREBUILT=""; fi
if [ -n "${RoR2_MAC_CACHE:-}" ]; then
    LIB="$RoR2_MAC_CACHE/lib"; WORK="$RoR2_MAC_CACHE/work"
elif [ -n "$PREBUILT" ]; then
    export RoR2_MAC_CACHE="$HOME/Library/Caches/RoR2Mac"
    LIB="$RoR2_MAC_CACHE/lib"; WORK="$RoR2_MAC_CACHE/work"
else
    LIB="$REPO/lib"; WORK="$REPO/.work"
fi
# (without the command-line tools, /usr/bin/git, clang etc. are stubs that open an install dialog)
if DEV="$(xcode-select -p 2>/dev/null)" && [ -d "$DEV" ]; then HAVE_CLT=1; else HAVE_CLT=0; fi
