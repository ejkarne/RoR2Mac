#!/bin/bash
# Download a file, reporting how far it is for the Steam tool's progress window.
#   tools/download.sh <url> <output file> <what, e.g. "the Unity Mac player">
# While it runs, prints "[detail] Downloading <what>: X of Y MB" about every 2 seconds on standard error
# (also inside $(...) captures, where standard output must stay clean). Exits with curl's status; the
# output file exists only after a complete download.
URL="$1"; OUT="$2"; WHAT="${3:-$(basename "$OUT")}"
TOTAL="$(curl -fsSIL "$URL" 2>/dev/null | tr -d '\r' | awk 'tolower($1)=="content-length:" {n=$2} END {print n+0}')"
rm -f "$OUT.part"
curl -fsSL -o "$OUT.part" "$URL" &
pid=$!
mb() { echo $(( ($1 + 524288) / 1048576 )); }
while kill -0 "$pid" 2>/dev/null; do
    have=$(stat -f %z "$OUT.part" 2>/dev/null || echo 0)
    if [ "${TOTAL:-0}" -gt 0 ]; then echo "[detail] Downloading $WHAT: $(mb "$have") of $(mb "$TOTAL") MB" >&2
    else echo "[detail] Downloading $WHAT: $(mb "$have") MB" >&2; fi
    sleep 2
done
# (only a finished download gets the name: an interrupted one is never taken for the file)
if wait "$pid"; then mv -f "$OUT.part" "$OUT"; else rc=$?; rm -f "$OUT.part"; exit $rc; fi
