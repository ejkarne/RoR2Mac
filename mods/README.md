# Mods on the Mac version (experimental)

Risk of Rain 2 mods are BepInEx plugins (Thunderstore, r2modman). The Mac version runs them from the
same mod folder as Windows: copy `BepInEx/`, `winhttp.dll` and `doorstop_config.ini` from a Windows
Risk of Rain 2 folder into Steam's Mac game folder (next to `Risk of Rain 2.app`) and press Play with the
RoR2Mac tool. Experimental, tested with the game's 1.5.1 update; without those files nothing changes.

## What works

Tested with RoR2's own BepInExPack (5.4.2122) and 18 plugins at once: RoR2BepInExPack, R2API (Core,
ContentManagement, Language, DamageType, Director, Prefab, RecalculateStats, Sound, Addressables),
HookGenPatcher, MiscFixes, SeekersPatcher, ProperSave, ScrollableLobbyUI, Risk Of Options, LookingGlass,
MonoDetour and the Enforcer character mod. They load and the game keeps running.

All the ways mods change the game's code work: Harmony patches, MonoMod hooks and IL hooks (`On.` /
`IL.` through HookGenPatcher's MMHOOK_RoR2.dll, which is generated at start from the Mac build's
RoR2.dll), and MonoDetour.

## How it works

On Windows, BepInEx is started by Unity Doorstop through the `winhttp.dll` next to the game's exe, which
reads `doorstop_config.ini`. On the Mac, Doorstop is `libdoorstop.dylib` (from BepInEx's official macOS
release, pinned; downloaded by the build into the app's `Contents/PlugIns`), inserted with
`DYLD_INSERT_LIBRARIES` the same way Steam inserts its overlay. The RoR2Mac tool
(`notproton-plugin/tool/run`) does that when the game folder has `winhttp.dll`, reading
`doorstop_config.ini` (`enabled`, target) and mod managers' `--doorstop-enable[d]` /
`--doorstop-target[-assembly]` launch options as Windows' Doorstop does, so an r2modman profile folder
should work too (untested). **Start without mods** on the Compatibility tab turns it off. Before starting, the tool runs
`convert-bundles.sh` from the build kit (below).

Three things the Mac needs on top, all in `loader/`:

1. **Detours on Apple Silicon** (`MacJitPlatform.cs`, `macjit.c`). Every mod hook ends in MonoMod 22
   writing a jump into the compiled code of a game method. Mono keeps that code in `MAP_JIT` memory,
   which a thread may write only after `pthread_jit_write_protect_np(0)` and can't run code from
   meanwhile. MonoMod instead asks `mprotect` for read+write+execute, macOS refuses, MonoMod's self-test
   fails and every hook throws. `MacJitPlatform` replaces MonoMod's native backend: MonoMod's own ARM64
   code builds the jump (`LDR X16, #8; BR X16; <address>`, position independent) in a scratch buffer,
   and `libror2macjit.dylib` copies it into place in one native call (write mode on, copy, write mode
   off, instruction cache flush). The same file explains why the "Harmony can't detour on arm64 Mono"
   note elsewhere in this project was only true of MonoMod's default backend.
2. **The loader** (`ModLoader.cs`, built into the app as `Data/Managed/RoR2Mac.ModLoader.dll` against
   `MonoModRef.cs`, a stand-in for BepInEx's MonoMod). Doorstop starts it, which installs the backend
   into BepInEx's MonoMod and then starts BepInEx's own preloader, unchanged (so updates of RoR2's
   BepInExPack keep working). It also skips Windows-only code that stops common libraries:
   RoR2BepInExPack patches the Windows `mono-2.0-bdwgc.dll` at a fixed offset at start, which threw on
   the Mac and switched off the whole pack.
3. **Bundles on long paths** (in the normal build: `src/RoR2Mac/MacPaths.cs`, `PatchShortPaths` in
   `src/ILPatcher`). Mods load the game's asset bundles while they start, before the game's own setup;
   three DLC bundles are past Unity's path length limit in Steam's folder. Addressables'
   `ResourceManager.TransformInternalId` now does the short-path mapping itself, from the first load.

## Mod shaders

Asset bundles that mods ship carry their shaders for Direct3D 11 only: Unity logs "Desired shader
compiler platform 14 is not available in shader blob" and draws them pink or not at all.
`convert-bundles.sh` runs the build's shader converter over every bundle under `BepInEx/plugins`, both
bundle files and bundles embedded in mod DLLs (`tools/ResBundle.cs`), in place. The RoR2Mac tool runs it
from the build kit before every modded start (it needs no Homebrew, Mono or Xcode tools there); files it
has looked at are remembered by path, size and date in `~/Library/Caches/RoR2Mac/mods/`, so it only
takes time when mods are new or updated (a progress window shows it; output in
`~/Library/Logs/RoR2Mac/mods.log`). Converted bundles keep
their original compression layout (`RoR2_MAC_BUNDLE_KEEP_LAYOUT=1`): Risk Of Options loads its bundle
from a stream and closes the stream at once, and with the converter's usual LZ4 layout Unity read the
closed stream later and crashed. Enforcer's and Risk Of Options' bundles convert completely (no shader
errors left); a bundle built with an older Unity (Enforcer's VR bundle) has shaders the converter
doesn't read yet, which are left as they were.

Converted files keep their Direct3D 11 shaders and get Metal ones next to them
(`RoR2_MAC_SHADER_KEEP_D3D11=1`, as a bundle built by Unity for both Windows and Mac has them), so the
same mod folder still works in the Windows game: shared with a Windows PC, or with the compatibility
tool switched to a Wine/Rosetta one if the Mac version ever stops working. The Direct3D 11 programs are
kept byte for byte; only their parameter entries take in the shared "common parameters", which the
Metal programs can't use. A shader with geometry or tessellation stages is left as it was (pink on the
Mac, unchanged on Windows). Not covered yet: bundles a mod downloads or builds at run time.

## Mods' own serialized types (FixPluginTypesSerialization on Windows)

Unity reads the serialized fields of script types only for assemblies in its script assembly list
(`Data/ScriptingAssemblies.json`). Content mods keep their own types in their asset bundles
(ScriptableObjects, components): without help that data loads empty, e.g. Starstorm 2 stopped loading
at 56% on an empty MoonstormSharedUtils `UberSkinDef`. On Windows, RoR2's BepInExPack brings
FixPluginTypesSerialization, which patches Windows' `UnityPlayer.dll` and fails on the Mac (it logs
errors there and changes nothing). `loader/MacPluginTypes.cs` does the same on the Mac, in the same
Unity functions: every .NET assembly under `BepInEx/plugins` joins Unity's list
(`MonoManager::AwakeFromLoad`, `IsAssemblyCreated`), Unity loads them from their plugin folders
(`ConvertSeparatorsToPlatform`, the path every assembly load goes through) and gets its own list back
at shutdown (`~ScriptingManager`). Nothing in it is specific to a mod.

The functions are found by name in the Unity player's debug symbols at build time
(`tools/unity-hooks.py` writes `Data/ror2mac-unity-hooks.txt` with the player's UUID). At start the loader
checks that the loaded player is that build, that each function's first instructions can be moved into a
trampoline (`ror2mac_hook` in `loader/macjit.c`; a function that is a single `ret`, as
`ConvertSeparatorsToPlatform` is on the Mac, gets a 4-byte branch instead) and that Unity's list reads as
expected; otherwise mods start without it and `~/Library/Logs/RoR2Mac/mod-loader.log` says why.
`RoR2_MAC_PLUGIN_TYPES=0` turns it off. Tested with Starstorm 2 (and its MoonstormSharedUtils, R2API,
LocationsOfPrecipitation): it loads, its survivors and difficulty are in the lobby, runs start, and the
game quits cleanly.

## The game's shaders stay usable by mods

Mods may draw with the game's own shaders. Starstorm 2's fog, rain and outline effects use Hopoo's
post-process shaders the way the game does on Windows. The Mac version's speed-ups that make a shader
read its own pixel (fog, outline, PPv2's Uber) only do so when this project's code binds its 1x1 marker
texture; called any other way, the shader behaves as on Windows (before, the fog rewrite did it always,
and Starstorm 2's title screen was drawn in blocks of uninitialized memory).

## Not working yet

- **BepInEx.GUI** (log window) is a Windows program; it fails to start, harmlessly.
- Mods with Windows-only native libraries.
- Mod shaders with geometry or tessellation stages stay as they were (none in the 14 popular mods checked).
- r2modman's own launching (it starts the game with Doorstop options for a profile folder) is untested.
- Mods behind the current game version fail as they would on Windows (Enforcer 3.11.10's
  `MapZone.TryZoneStart` hook after 1.5.1).

## Windows-only code in mods

Mods and mod libraries sometimes patch a Windows library in memory, which throws on the Mac and can stop
the whole plugin (RoR2BepInExPack's stack overflow fix looks up `mono-2.0-bdwgc.dll`, and its failure
stopped every fix the pack brings). `MacModFixes` in `loader/ModLoader.cs` finds such code by what it
does, not by name: a method that searches `Process.Modules` (the loaded native libraries) for a Windows
`.dll` name, itself or in a lambda it creates, and returns nothing, becomes a no-op when its assembly
loads. That covers the pack's fix and FixPluginTypesSerialization's Windows setup (whose work
`MacPluginTypes` does on the Mac), and keeps covering them when they are renamed or moved. Assemblies are
read as files with BepInEx's own Mono.Cecil, never through reflection: Unity loads plugin assemblies
before BepInEx can resolve their references, and Mono would remember a failed lookup. A byte search
first skips files that don't mention `get_Modules` and `.dll` (66 plugin and patcher assemblies take
about a second). Any failure leaves that assembly as it is; the log says so.

## What a mod or game update can still need

- RoR2's BepInExPack moving to a new major MonoMod (BepInEx 6's): `MacJitPlatform` implements MonoMod 22's
  native detour interface (`MonoModRef.cs`). Hooks would then fail with a message in BepInEx's log.
- A game update to another Unity version: the build takes the player's function addresses from its symbols
  every time, and the loader checks the running player and Unity's data before changing anything; if
  something doesn't match, mods' own types stop loading (as before the port) and
  `~/Library/Logs/RoR2Mac/mod-loader.log` says why.

Modded games mark themselves as modded (RoR2BepInExPack sets `RoR2Application.isModded`), as on Windows.

## Trying it

Copy a Windows mod setup (`BepInEx/`, `winhttp.dll`, `doorstop_config.ini`) into Steam's Risk of Rain 2
folder and press Play (RoR2Mac tool, with its build kit installed by `notproton-plugin/install.sh --kit`).
Without a Windows PC, `tools/tsinstall.py` installs Thunderstore packages with their dependencies the way
r2modman lays them out:

```bash
mods/tools/tsinstall.py "$HOME/Library/Application Support/Steam/steamapps/common/Risk of Rain 2/BepInEx" bbepis-BepInExPack RiskofThunder-RoR2BepInExPack
```

(`bbepis-BepInExPack` puts `winhttp.dll`, `doorstop_config.ini` and `BepInEx/core` in the game folder.)
`mods/run.sh` starts the modded game outside Steam's Play button. BepInEx writes its log to
`BepInEx/LogOutput.log`; the tool's own lines are in `~/Library/Logs/RoR2Mac/steam-tool.log` and
`mods.log`. `tools/HookTest.cs` is the plugin used to test Harmony and MonoMod hooks.
