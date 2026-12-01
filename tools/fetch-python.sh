#!/bin/bash
# Print the path of a Python with the build's packages (tools/requirements.txt), setting it up first if
# needed.
#
#   PYTHON="$(tools/fetch-python.sh)"
#
# A checkout uses .venv/ made from the system's python3 (as before). A packaged build kit, or a Mac
# without Python 3.9+ (no Xcode command-line tools, no Homebrew), gets a self-contained CPython from
# Astral's python-build-standalone (pinned release, checksum checked) in the cache (tools/paths.sh).
# Messages go to stderr; stdout is only the path.
set -euo pipefail
REPO="$(cd "$(dirname "$0")/.." && pwd)"
. "$REPO/tools/paths.sh"
REQ="$REPO/tools/requirements.txt"

PBS_TAG=20261110
PBS_FILE="cpython-3.13.18+${PBS_TAG}-aarch64-apple-darwin-install_only.tar.gz"
PBS_SHA256=1afd3983237c2a10277345f235be730e9cb49a123e0574ed252dbf3a841a24e4

# The installed packages are recorded next to the interpreter, so a changed requirements file reinstalls
ensure_packages() {
    local py="$1" stamp="$2" want
    want="$(shasum -a 256 "$REQ" | cut -c1-16)"
    if [ "$(cat "$stamp" 2>/dev/null)" != "$want" ]; then
        echo "Installing the build's Python packages..." >&2
        # (independent of this Mac's own pip settings; RoR2_MAC_PIP_INDEX selects another package index)
        "$py" -m pip --isolated install -q --disable-pip-version-check \
            --index-url "${RoR2_MAC_PIP_INDEX:-https://pypi.org/simple}" -r "$REQ" >&2
        echo "$want" > "$stamp"
    fi
}

system_python() {
    # (only a real Python: without the command-line tools /usr/bin/python3 is a stub that opens an
    # install dialog)
    local p
    for p in python3.14 python3.13 python3.12 python3.11 python3.10 python3; do
        p="$(command -v "$p" 2>/dev/null)" || continue
        [ "$p" = /usr/bin/python3 ] && [ "$HAVE_CLT" = 0 ] && continue
        "$p" -c 'import sys; sys.exit(sys.version_info < (3, 9))' 2>/dev/null && { echo "$p"; return 0; }
    done
    return 1
}

if [ -z "$PREBUILT" ] && [ -z "${RoR2_MAC_CACHE:-}" ] && BASE="$(system_python)"; then
    VENV="$REPO/.venv"
    if [ ! -x "$VENV/bin/python" ]; then
        "$BASE" -m venv "$VENV" >&2
        "$VENV/bin/python" -m pip install -q -r "$REQ" >&2   # (as before: first run installs)
        shasum -a 256 "$REQ" | cut -c1-16 > "$VENV/.ror2mac-requirements"
    fi
    echo "$VENV/bin/python"
    exit 0
fi

DIR="$LIB/python"
PY="$DIR/bin/python3"
if [ ! -x "$PY" ]; then
    echo "Downloading Python 3.13 (python-build-standalone $PBS_TAG, 25 MB)..." >&2
    TMP="$(mktemp -d)"
    trap 'rm -rf "$TMP"' EXIT
    "$REPO/tools/download.sh" "https://github.com/astral-sh/python-build-standalone/releases/download/$PBS_TAG/${PBS_FILE//+/%2B}" \
        "$TMP/py.tar.gz" "Python"
    echo "$PBS_SHA256  $TMP/py.tar.gz" | shasum -a 256 -c - >/dev/null \
        || { echo "ERROR: Python download checksum mismatch" >&2; exit 1; }
    mkdir -p "$TMP/x"
    tar -xzf "$TMP/py.tar.gz" -C "$TMP/x"
    rm -rf "$DIR"; mkdir -p "$(dirname "$DIR")"
    mv "$TMP/x/python" "$DIR"
fi
ensure_packages "$PY" "$DIR/.ror2mac-requirements"
echo "$PY"
