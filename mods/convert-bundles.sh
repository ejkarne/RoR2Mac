#!/bin/bash
# Translate the Direct3D 11 shaders in mods' asset bundles to Metal (see mods/README.md). The RoR2Mac
# tool runs this from the build kit before a modded start; it can also be run by hand.
#
#   mods/convert-bundles.sh [<BepInEx folder>]   (default: Steam's game folder/BepInEx)
#   RoR2_MAC_APP=<Risk of Rain 2.app>            (default: next to the BepInEx folder; its Mono runs the
#                                                 embedded-bundle tool when no Mono is installed)
#
# Mod asset bundles carry their shaders for Direct3D 11 only ("Desired shader compiler platform 14 is
# not available"): what draws with them is pink or invisible on the Mac. This runs the build's shader
# converter (tools/shaderconv/convert.py) over every bundle under BepInEx/plugins, both bundle files and
# bundles embedded in mod DLLs, in place, keeping each bundle's compression layout (mods that load a
# bundle from a stream need it) and its Direct3D 11 shaders (Metal is added next to them, so the files
# still work in the Windows game). Files already looked at are remembered by path, size and modification
# time in ~/Library/Caches/RoR2Mac/mods/ (nothing is added to the BepInEx folder): a mod update or a
# copy from Windows brings new files and they are looked at again.
# (MMHOOK_*.dll, which HookGenPatcher generates at the first start, has no bundles.)
# Prints "new files: <n>" before it starts on files it hasn't seen, then a line per converted file, with
# "[progress] N% ..." / "[detail] ..." lines for the Steam tool's progress window.
set -euo pipefail
REPO="$(cd "$(dirname "$0")/.." && pwd)"
. "$REPO/tools/paths.sh"
BEP="${1:-$HOME/Library/Application Support/Steam/steamapps/common/Risk of Rain 2/BepInEx}"
BEP="$(cd "$BEP" && pwd)"
APP="${RoR2_MAC_APP:-$(dirname "$BEP")/Risk of Rain 2.app}"
[ -d "$BEP/plugins" ] || { echo "No $BEP/plugins"; exit 0; }
STATE="$HOME/Library/Caches/RoR2Mac/mods"
DONE="$STATE/bundles-$(printf '%s' "$BEP" | shasum -a 256 | cut -c1-16).txt"
mkdir -p "$STATE"; touch "$DONE"

key() { printf '%s %s\n' "$(stat -f '%z %m' "$1")" "${1#$BEP/}"; }
NEW=()
while IFS= read -r -d '' f; do
    grep -qxF "$(key "$f")" "$DONE" || NEW+=("$f")
done < <(find "$BEP/plugins" -type f ! -name '*.pdb' ! -name '*.md' ! -name '*.png' ! -name '*.json' ! -name '*.txt' ! -name '*.xml' ! -name '*.cfg' ! -name 'MMHOOK_*' -print0)
[ ${#NEW[@]} -eq 0 ] && exit 0
echo "new files: ${#NEW[@]}"

TMP="$(mktemp -d)"; trap 'rm -rf "$TMP"' EXIT
PY="$("$REPO/tools/fetch-python.sh")"
if [ -n "$PREBUILT" ]; then
    SHADER_TOOLS=(--translator "$PREBUILT/shaderconv/dxbc2msl" --mslcheck "$PREBUILT/shaderconv/mslcheck")
else
    SHADER_TOOLS=()
fi

# Embedded bundles: a small Cecil tool lists, extracts and replaces them. It runs on an installed Mono,
# or else on the game's own Mono through monohost (as the kit's build runs its .NET tools).
if [ -n "$PREBUILT" ]; then
    RB="$PREBUILT/ilpatcher/ResBundle.exe"
else
    CEC="$WORK/ilpatcher/Mono.Cecil.dll"
    [ -f "$CEC" ] || { echo "Build the app once in this checkout first (tools/build-mac.sh)"; exit 1; }
    RB="$WORK/mods/ResBundle.exe"
    if [ ! -f "$RB" ] || [ "$REPO/mods/tools/ResBundle.cs" -nt "$RB" ]; then
        mkdir -p "$WORK/mods"
        mcs -out:"$RB" -r:"$CEC" "$REPO/mods/tools/ResBundle.cs" >/dev/null
        cp "$CEC" "$WORK/mods/"
    fi
fi
if [ -z "$PREBUILT" ] && command -v mono >/dev/null; then
    resbundle() { mono "$RB" "$@"; }
else
    MONOHOST="${PREBUILT:+$PREBUILT/bin/monohost}"; MONOHOST="${MONOHOST:-$WORK/monohost/monohost}"
    # (Mono wants its native helper in <class libraries>/../lib, which the signed app doesn't have: the
    # class libraries are linked file by file into a folder that has it; a linked folder would resolve
    # back into the app)
    RT="$TMP/mono"; mkdir -p "$RT/Managed" "$RT/lib"
    ln -s "$APP/Contents/Resources/Data/Managed/"* "$RT/Managed/"
    ln -s "$APP/Contents/Frameworks/libmono-native.dylib" "$RT/lib/"
    resbundle() { "$MONOHOST" "$APP/Contents/Frameworks/libmonobdwgc-2.0.dylib" "$RT/Managed" \
        "$APP/Contents/MonoBleedingEdge/etc" "$RB" "$@"; }
fi

convert() {   # <in> <out> <name>: 0 if <out> was written (the bundle had shaders)
    rm -f "$2"
    # (RoR2_MAC_SHADER_STRICT=0: a shader that can't be translated stays as it was, the rest is converted)
    RoR2_MAC_SHADER_KEEP_D3D11=1 RoR2_MAC_BUNDLE_KEEP_LAYOUT=1 RoR2_MAC_SHADER_STRICT=0 "$PY" "$REPO/tools/shaderconv/convert.py" --work "$WORK/shaders" \
        ${SHADER_TOOLS[@]+"${SHADER_TOOLS[@]}"} --report "$TMP/report.json" "$1" "$2" > "$TMP/convert.log" 2>&1 \
        || { echo "  could not convert $3:"; sed 's/^/    /' "$TMP/convert.log" | tail -5; return 2; }
    grep "FAILED shader" "$TMP/convert.log" | sed "s|^ *|  $3: left as it was: |" || true
    [ -f "$2" ]
}

n=0; i=0
for f in "${NEW[@]}"; do
    i=$((i + 1))
    # (the Steam tool's progress window: tool/run)
    echo "[progress] $(( (i - 1) * 100 / ${#NEW[@]} ))% Converting graphics for Metal"
    echo "[detail] $(basename "$f") · $i of ${#NEW[@]}"
    case "$f" in
    *.dll)
        # (the list is read whole first: grep -q stopping early would fail the pipe under pipefail)
        # (a DLL it couldn't read is tried again next time)
        list="$(resbundle list "$f" 2>"$TMP/rb.err")" || { echo "  could not read $f:"; tail -3 "$TMP/rb.err" | sed 's/^/    /'; continue; }
        if grep -q '^bundle ' <<< "$list"; then
            rm -rf "$TMP/in" "$TMP/out"; mkdir -p "$TMP/out"
            resbundle extract "$f" "$TMP/in"
            changed=0
            for b in "$TMP/in"/*; do
                if convert "$b" "$TMP/out/$(basename "$b")" "${f#$BEP/} ($(basename "$b"))"; then changed=1; fi
            done
            if [ "$changed" = 1 ]; then
                resbundle replace "$f" "$TMP/out" "$TMP/new.dll" >/dev/null
                cp "$TMP/new.dll" "$f"; n=$((n + 1)); echo "converted (embedded): ${f#$BEP/}"
            fi
        fi ;;
    *)
        if [ "$(head -c 7 "$f")" = UnityFS ]; then
            if convert "$f" "$TMP/bundle" "${f#$BEP/}"; then cp "$TMP/bundle" "$f"; n=$((n + 1)); echo "converted: ${f#$BEP/}"; fi
        fi ;;
    esac
    key "$f" >> "$DONE"
done
echo "$n file(s) converted"
