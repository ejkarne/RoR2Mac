#!/bin/bash
# Build all native plugin stubs for macOS arm64.
# These are no-op dylibs that prevent Mono from aborting on missing DLLImports.
# With crossplay off, the game uses Steam networking, so the Party/PlayFab/EOS paths are never hit.
set -euo pipefail
cd "$(dirname "$0")"
OUT="${1:-../build/plugins}"
mkdir -p "$OUT"

cc -shared -o "$OUT/libParty.dylib" party-stub.c -arch arm64
cc -shared -o "$OUT/libPlayFabMultiplayer.dylib" playfab-multiplayer-stub.c -arch arm64
cc -shared -o "$OUT/libRewired_DirectInput.dylib" rewired-stub.c -arch arm64
cp "$OUT/libRewired_DirectInput.dylib" "$OUT/libRewired_WindowsGamingInput.dylib"
cc -shared -o "$OUT/libAkSoundEngine.dylib" aksoundengine-stub.c -arch arm64
cc -shared -o "$OUT/libEOSSDK-Mac-Shipping.dylib" eossdk-stub.c -arch arm64
cc -shared -o "$OUT/libdiscord_game_sdk.dylib" discord-stub.c -arch arm64
cc -shared -o "$OUT/libxaudio2_stub.dylib" xaudio2-stub.c -arch arm64
cc -shared -o "$OUT/libBCrypt.dylib" bcrypt-stub.c -arch arm64
cc -shared -o "$OUT/libwin32compat.dylib" win32-stub.c -arch arm64
# Not a stub: MetalFX upscaling for resolution_scale < 1 (src/RoR2Mac/MacUpscale.cs)
clang -fobjc-arc -shared -arch arm64 -mmacosx-version-min=11.0 -framework Foundation -framework Metal -weak_framework MetalFX \
    -o "$OUT/libmacupscale.dylib" macupscale.m macfsr.m
# Not a stub: writes mods' MonoMod jumps into Mono's MAP_JIT code (mods/loader/MacJitPlatform.cs)
cc -O2 -shared -arch arm64 -o "$OUT/libror2macjit.dylib" ../mods/loader/macjit.c

# Without -install_name, each library records its absolute build path (e.g. /Volumes/.../build/...)
# as its install name, and macOS looks at that path when the game loads it. With the build folder on
# an external drive, every launch then asked for access to a removable volume. Make them relocatable.
for f in "$OUT"/lib{Party,PlayFabMultiplayer,Rewired_DirectInput,Rewired_WindowsGamingInput,AkSoundEngine,EOSSDK-Mac-Shipping,discord_game_sdk,xaudio2_stub,BCrypt,win32compat,macupscale,ror2macjit}.dylib; do
    install_name_tool -id "@rpath/$(basename "$f")" "$f"
done

echo "Built stubs in $OUT:"
ls -lh "$OUT"/*.dylib
