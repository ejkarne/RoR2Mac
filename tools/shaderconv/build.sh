#!/bin/bash
# Build the DXBC->Metal translator (HLSLcc + driver) and the runtime MSL checker.
#
# Does nothing when both are already built from the current sources. The toolchain ID (a hash of
# this script, which pins the HLSLcc commit and flags, the HLSLcc patch and both drivers) is written
# to .toolchain-id: convert.py makes it part of every shader cache key, so cached translations made
# with an older translator are never reused.
set -euo pipefail
cd "$(dirname "$0")"
HERE="$(pwd)"
SRC="$HERE/.hlslcc"
COMMIT=3ea1fcd

ID="$(cat build.sh hlslcc-unity-player.patch dxbc2msl.cpp mslcheck.m | shasum -a 256 | cut -c1-16)"
if [ -x dxbc2msl ] && [ -x mslcheck ] && [ "$(cat .toolchain-id 2>/dev/null)" = "$ID" ]; then
    exit 0
fi

# A checkout patched by an older version of the patch must not be reused
if [ -d "$SRC" ] && [ "$(cat "$SRC/.toolchain-id" 2>/dev/null)" != "$ID" ]; then
    rm -rf "$SRC"
fi
if [ ! -d "$SRC" ]; then
    git clone -q https://github.com/Unity-Technologies/HLSLcc.git "$SRC"
    git -C "$SRC" checkout -q "$COMMIT"
    git -C "$SRC" apply "$HERE/hlslcc-unity-player.patch"
    echo "$ID" > "$SRC/.toolchain-id"
fi
cmake -S "$SRC" -B "$SRC/build" -DHLSLCC_LIBRARY_SHARED=OFF -DCMAKE_BUILD_TYPE=Release \
    -DCMAKE_POLICY_VERSION_MINIMUM=3.5 >/dev/null
cmake --build "$SRC/build" -j8 >/dev/null
c++ -std=c++14 -O2 -I"$SRC/include" -I"$SRC/src/internal_includes" -I"$SRC/src/cbstring" -I"$SRC/src" \
    dxbc2msl.cpp "$SRC/build/libhlslcc.a" -o dxbc2msl
clang -fobjc-arc -O2 -Wno-deprecated-declarations mslcheck.m -framework Foundation -framework Metal -o mslcheck
echo "$ID" > .toolchain-id
echo "Built $HERE/dxbc2msl and $HERE/mslcheck (toolchain $ID)"
