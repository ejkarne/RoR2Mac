# RoR2Mac

![RoR2Mac: Risk of Rain 2, native on Apple Silicon](docs/images/banner.svg)

RoR2Mac turns your Steam copy of Risk of Rain 2 into a native Mac version for Apple Silicon. It doesn't
use Wine, CrossOver or Rosetta: the game runs on Unity's own Mac player, with its graphics converted to
Metal. Because RoR2Mac integrates with NotProton, the game is managed directly through Steam the same
way it is on Windows, with all your saves and achievements there.

> RoR2Mac is an **unofficial**, free fan project, not made by or connected to Hopoo Games, Gearbox,
> Unity, Audiokinetic or Valve. Nothing from the game is in this project: the Mac version is built on
> your Mac from your own game files. Don't sell RoR2Mac or bundle it with anything paid.

## Features

- **Plays from your Steam library.** You press Play on Risk of Rain 2 itself: Steam's overlay,
  invites, "Join Game", playtime and achievements work as in any Mac game.
- **Builds and updates itself.** The first Play builds the Mac version from your own game files. After
  a game update or a new RoR2Mac, the next Play rebuilds it by itself. If you like, it can also free
  the 4 GB of Windows game files Steam keeps.
- **Simple to set up.** One installer, no Unity Editor or developer tools. The only extra download is
  the free sound engine (it needs a free Audiokinetic account), which the first start asks for.
- **Fast, with the same picture.** About 20 changes under the hood make the game do less work without
  changing how it looks (see [Performance](#performance)). Optional MetalFX and AMD FSR upscaling and
  shadow settings give more FPS when you want it, and the game's Hard shadow setting can finally
  draw hard shadows.
- **Mods** (experimental): BepInEx mods made for the Windows game.
- **Controllers** with or without Steam Input, with the game's own controls and button pictures:
  Xbox, PlayStation, Switch Pro and many more.
- **Plays together with Windows.** The same game version and Steam lobbies as Windows players, and
  your settings follow you through Steam Cloud.
- **The whole game.** Every one of its shaders runs on Metal, the tessellated water included.

## What you need

- An Apple Silicon Mac (M1 or newer) with macOS 15 or newer
- Risk of Rain 2 in your Steam library
- [NotProton](https://github.com/NotProtonNot/NotProton), which handles RoR2Mac's Steam integration.
  Install it before or after RoR2Mac, but before you play.
- About 10 GB of free disk space: Steam's Windows copy of the game (4 GB, which the **Remove Windows
  game files** option can free again), the Mac version (4 GB) and RoR2Mac's tools (1.5 GB)

## Install

1. Download `RoR2Mac-<version>.pkg` from the newest [release](https://github.com/ejkarne/RoR2Mac/releases/latest).
2. Double-click it. The installer isn't signed by Apple, so the first time macOS says it can't be
   opened: click **Done**, then open **System Settings › Privacy & Security**, and next to *"RoR2Mac…"
   was blocked* click **Open Anyway**. Then follow the installer (it asks for your Mac password).
3. Start Steam, or restart it if it was open.
4. Open Risk of Rain 2's **Properties** in Steam. On the **Compatibility** tab, select **Native
   (RoR2Mac)** as the compatibility tool. If the game isn't installed yet, Steam installs it now.
5. Press **Play**. RoR2Mac builds the Mac version from your game files, with a progress window. The
   first time takes about 25 minutes on an M2 MacBook Air (longer on an M1 or a slow connection): it
   downloads Unity's Mac player and converts every shader once. After that, Play starts the game right
   away.

   <img src="docs/images/progress.png" width="450" alt="RoR2Mac's progress window: Setting up Risk of Rain 2, Converting graphics for Metal, File 512 of 1,284">

   The same window shows during updates. Its stop button cancels: during an update your previous Mac
   version starts instead, and the next Play tries again.

## Sound

The game's sound engine, Audiokinetic Wwise, has a Mac version that only Audiokinetic may give out. It's
free with an Audiokinetic account. Until you add it, the game plays without sound and RoR2Mac asks for
it at every start:

1. Install the [Wwise Launcher](https://www.audiokinetic.com/download/) and sign in.
2. On the **Unity** tab choose **Download Unity offline integration files**, pick the newest
   **2023.1.x** (2023.1.19 is tested; 2024.1 and newer can't read the game's sound files) and tick
   **Mac**.
3. Press Play. When RoR2Mac asks about sound, click **Choose File…** and pick the `Unity.Mac.tar.xz`
   you downloaded. RoR2Mac adds it and rebuilds (a few minutes). It only reads the file you pick.

## Updates

- **Game updates:** the next Play rebuilds the Mac version first (a few minutes). This keeps you on the
  same game version as Windows players.
- **New game versions:** RoR2Mac by default builds new game versions it hasn't yet been tested with,
  leaving out any tweaks that may no longer work. If something the game needs has changed, the build
  stops with a message and your current Mac version starts instead until RoR2Mac is updated.
- **RoR2Mac updates:** open the newer `.pkg` from [Releases](https://github.com/ejkarne/RoR2Mac/releases).
  The next Play rebuilds with it.
- To keep the Mac version you have, turn on **Don't rebuild after updates**; to wait for RoR2Mac to be
  tested with a new game version, turn on **Don't build untested game versions**.

Your settings and run reports are kept when the Mac version is rebuilt.

## Options

RoR2Mac's options are found on Risk of Rain 2's **Compatibility** tab within Steam, under the
**RoR2Mac** heading. They apply the next time you press Play and don't change your saved game settings.

<img src="docs/images/steam-compatibility.png" width="550" alt="Risk of Rain 2's Compatibility tab in Steam, with Native (RoR2Mac) selected and RoR2Mac's options below">

**Display**

| Option | What it does |
|---|---|
| **FPS counter** | Shows the game's own FPS counter in the top-right corner from the start. Press F10 in the game to show or hide it at any time |
| **Metal performance HUD** | Apple's performance overlay, drawn by macOS over the game: frame rate, a graph of frame times, how long the graphics chip works on each frame, and memory. It also sits in the top-right corner, so use one or the other |
| **Render scale** | Renders the 3D world at a lower resolution and scales it up to fill the screen, for more FPS. The menus and HUD stay sharp. 0.75 means 75% of the width and height |
| **Upscaler** | How the picture is scaled up when the render scale is below 1 (see below) |
| **Sharpening**, **Sharpening strength** | Adds a sharpening step after AMD FSR 1 or MetalFX Quality. Strength 0 is the sharpest, 2 the softest (default 0.2) |

**Shadows**

| Option | What it does |
|---|---|
| **Fix hard shadows** | The game's Hard shadow setting doesn't work in any version of the game: it still draws soft shadows. With this on, Hard shadows really are hard, and about 3-5% faster |
| **Force shadow resolution** | The game leaves the size of its shadows to Unity, which works it out from your screen size and caps it, so on large screens Medium and High look the same. This gives each setting its own size: Low 1024, Medium 2048, High 4096 |
| **Fewer soft shadow samples** | With Soft shadows, uses 2 samples for each shadow edge instead of the game's 4 and 8: about 3-6% more FPS, with slightly grainier shadow edges |

**Performance**

| Option | What it does |
|---|---|
| **Half-resolution ambient occlusion** | Draws ambient occlusion (the soft shading where objects meet) at half resolution: about 7% more FPS, with very slightly softer shading |
| **Fewer memory clean-ups** | The game pauses briefly to clean up memory, more often the longer a run goes. This makes those pauses about three times rarer, for about 150 MB more memory. Best with 16 GB or more |

**Mods**

| Option | What it does |
|---|---|
| **Start without mods** | Starts the game without the mods in its folder, without removing them |

**Updates**

| Option | What it does |
|---|---|
| **Don't rebuild after updates** | Keeps the Mac version you have when the game or RoR2Mac updates. Mac and Windows players need the same game version to play together |
| **Don't build untested game versions** | Waits for a RoR2Mac update instead of building a game version RoR2Mac hasn't been tested with yet |
| **Remove Windows game files** | Deletes Steam's Windows copy of the game data (about 4 GB) once the Mac version works. When a rebuild needs those files, RoR2Mac has Steam download them again first: press Play again when the download is done. To go back to a Windows compatibility tool, use Steam's **Verify integrity of game files** |

**Upscalers** at render scale 0.75 / 0.5 on an M2 at 2560x1440 (full resolution: 98 fps):

| Upscaler | What it does | FPS |
|---|---|---|
| None (default) | A plain stretch, as on Windows: blurry, but the fastest | 142 / 237 |
| **MetalFX Quality** | Apple's temporal upscaler: the closest to full resolution, and smooths edges itself. Slow on an M2 | 91 / 127 |
| **MetalFX Performance** | Apple's spatial upscaler: sharp, and the fastest good-looking option | 114 / 164 |
| **AMD FSR 1** | About as sharp as MetalFX Performance, a slightly different look | 107 / 149 |

## Mods (experimental)

RoR2Mac runs BepInEx mods made for Risk of Rain 2. Install them the way you would on Windows, into the
game's folder:

1. In Steam, right-click Risk of Rain 2 › **Manage** › **Browse local files**.
2. Put RoR2's BepInExPack there (from [Thunderstore](https://thunderstore.io/c/riskofrain2/): its
   `BepInEx` folder, `winhttp.dll` and `doorstop_config.ini`), and your mods in `BepInEx/plugins`.
   A mod setup copied from another computer works too.
3. Press Play. After new or updated mods, RoR2Mac first converts their graphics for Metal, with a
   progress window. The converted files still work in the Windows game.

To play without mods, turn on **Start without mods**.

**How it works:** RoR2Mac starts BepInEx the same way the Windows game does, so mods load unchanged. On
top of that it lets mods hook into the game's code on Apple Silicon (Harmony and MonoMod, which most
mods use), loads the custom content mods bring along, converts their shaders to Metal, and skips the few
parts of mods that only make sense on Windows. Nothing in it is specific to one mod.

**What may not work:** mods that bring their own Windows programs or Windows libraries (such as BepInEx's
log window), mods whose graphics need geometry or tessellation shaders, and mods that change
Windows-only parts of the game. Mod support is new and tested with a limited set of mods (including
Starstorm 2), so try new mods in a separate run first, and report problems on the
[Issues](https://github.com/ejkarne/RoR2Mac/issues) page with `BepInEx/LogOutput.log`.
[mods/README.md](mods/README.md) has the technical details.

## Performance

Measured on an M2 MacBook Air at 2560x1440 with VSync off and the same settings in each, RoR2Mac without
any of its optional settings (so the picture is the same as in the Windows game). Frames per second,
higher is better.

**In real stages** (the drop pod at the start of a run, Medium settings, 8 runs each on random stages):

| | Windows game in CrossOver (Rosetta) | ror2-silicon-macos | RoR2Mac |
|---|---|---|---|
| Average | 167 | 167 | **187** |
| Slowest 1% of frames | 22 ms | 15 ms | **13 ms** |

**On the title screen** (the same scene for all three):

| Settings | CrossOver | ror2-silicon-macos | RoR2Mac |
|---|---|---|---|
| Low (no shadows, no effects) | 147 | 161 | **189** |
| Medium (soft shadows, FXAA, bloom) | 136 | 139 | **153** |
| Max (sharpest shadows, SMAA, ambient occlusion) | 128 | 129 | **137** |

What RoR2Mac changes to get there is in [docs/performance.md](docs/performance.md).

## Good to know

- **Multiplayer:** Mac and Windows players share Steam lobbies and the same game version, so they can
  play together. Invites, "Join Game" and the Steam overlay (Shift+Tab) work as on Windows. Crossplay
  with the Epic Games Store version stays off, as with the Windows game's `--disableCrossplay`.
- **Controllers** work through SDL2, with or without Steam Input: Xbox, PlayStation, Switch Pro and
  many more, with the game's own controls and button pictures. Nintendo face buttons work by position,
  as on Windows (Jump on the bottom button).
- **Settings** are saved as on Windows, in Steam Cloud, so your screen and quality settings follow you
  between a Windows PC and the Mac.
- **Discord** doesn't recognise the Mac version by itself: add it once under Settings › Registered
  Games (Activity) › "Add it!" while the game runs.

## Common Issues

- **"Native (RoR2Mac)" isn't in the list:** check that NotProton is installed, then quit Steam
  completely and open it again.
- **The Mac version didn't build:** the message has a **Show Log** button. After a brand-new game update
  it may need a RoR2Mac update.
- **The game closes at start:** make sure Steam is logged in with the account that owns the game.
- **Logs:** `~/Library/Logs/RoR2Mac` (`steam-tool.log`, `build.log`, `mods.log`), the game's own
  `~/Library/Logs/Hopoo Games, LLC/Risk of Rain 2/Player.log`, and for mods `BepInEx/LogOutput.log` in
  the game's folder.

Please report problems on the [Issues](https://github.com/ejkarne/RoR2Mac/issues) page, with those logs.

## Uninstall

In Terminal, run:

```bash
"/Library/Application Support/RoR2Mac/uninstall.sh"
```

It removes RoR2Mac's tools (it asks for your Mac password), the compatibility tool, the option rows, and
RoR2Mac's caches and logs. Then pick another compatibility tool for Risk of Rain 2 in Steam, or none.
It leaves the Mac version of the game in Steam's game folder (with your settings and run reports in it)
and the sound engine in `~/Library/Application Support/RoR2Mac`: delete those yourself if you want them
gone. Steam's Windows copy of the game isn't touched.

## Legal

- This project and its installer contain only build scripts, converters, small stand-in libraries and
  patch code: no files from Risk of Rain 2, Unity, Audiokinetic or Valve. You need your own copy of the
  game on Steam.
- Unity's Mac player, Valve's Steam library, SDL2, BepInEx's Doorstop and a standalone Python are
  downloaded from their official releases on the first build; the sound engine comes from
  Audiokinetic. Their own licenses apply.
- RoR2Mac's code is under the MIT license (see `LICENSE`). It grew out of
  [ror2-silicon-macos](https://github.com/wisnuub/ror2-silicon-macos) by wisnuub.

---

# For developers

## Build it yourself

You need Xcode's command-line tools and [Homebrew](https://brew.sh), and Risk of Rain 2 installed by
Steam (or downloaded with `tools/fetch-ror2.sh <steam username>`, which uses Valve's SteamCMD).

```bash
xcode-select --install
brew install cmake mono python@3.13
git clone https://github.com/ejkarne/RoR2Mac.git
cd RoR2Mac
tools/extract-unity-player.sh
tools/build-mac.sh
```

The first build takes about 40 minutes on an M1 (it converts every shader); later builds take a few
minutes. The app is `build/Risk of Rain 2.app`. For sound, unpack Audiokinetic's `Unity.Mac.tar.xz`
(see [Sound](#sound)) into `lib/wwise/` before building.

To play your own build from Steam like the installer's:

```bash
ROR2_INSTALL_DIR="$HOME/Library/Application Support/Steam/steamapps/common/Risk of Rain 2" tools/install-mac.sh
tools/package-kit.sh
notproton-plugin/install.sh --app-dir steam --kit dist/RoR2Mac-kit
```

Then follow steps 3 to 5 of [Install](#install). The kit and the sound engine from
`lib/wwise` go to `~/Library/Application Support/RoR2Mac`, where they take the place of an installed
RoR2Mac's for your account.

- **`tools/build-mac.sh --allow-untested`** tries a game version this project hasn't been checked
  against (what the Steam tool does unless **Don't build untested game versions** is on).
- **`tools/package-kit.sh`** makes the build kit (about 12 MB): it builds the app on any Apple Silicon
  Mac without Homebrew, Mono or Xcode's tools (`<kit>/ror2mac-build`), downloading Unity's player,
  Valve's Steam library and Python into `~/Library/Caches/RoR2Mac`.
- **`tools/package-pkg.sh`** makes the installer (`dist/RoR2Mac-<version>.pkg`) from the kit;
  `--sign` and `--notarize` for a Developer ID release. See `notproton-plugin/README.md`.
- **`RoR2_MAC_DIAG=1 tools/build-mac.sh`** adds a test tool that writes performance numbers to the
  log, saves screenshots and runs automatic tests; `tools/bench.sh` benchmarks with it (see
  [docs/performance.md](docs/performance.md)).

## How it works

Risk of Rain 2 is a Unity 2021.3.45f2 game that uses **Mono**. That means most of the game's
code is portable and can run on a Mac. The work is in everything around that code:

1. **Unity Mac player.** The build uses Unity's official arm64 Mac player, with Unity's own
   `Info.plist` and `MainMenu.nib`. Without the nib, the player never starts.
2. **Mac libraries.** The game comes with Windows versions of the UnityEngine modules and the
   Mono class libraries. The build swaps in the Mac versions from the same Unity release. The
   class libraries only come inside the Unity Editor installer, so
   `tools/fetch-unity-classlibs.sh` downloads just that part of it.
3. **Shaders, from D3D11 to Metal** (`tools/shaderconv/`). The game only has compiled D3D11
   shaders (DXBC). For each one, the converter:
   - rebuilds the reflection data (`RDEF`) that Unity removes from game builds, using Unity's
     own parameter data;
   - translates it to Metal with a patched [HLSLcc](https://github.com/Unity-Technologies/HLSLcc).
     The patch keeps positions invariant, reads buffer strides from the shader code, and keeps
     constant buffers at their D3D11 offsets, because Unity fills its own buffers that way;
   - writes Unity's Metal shader data and marks the shader as Metal;
   - fixes a few shaders where Apple GPUs behave differently from D3D. For example, the health
     bar shader divides by zero. On D3D this gives a value that still shows the bar. On Metal the
     bar came out empty.

   The water shader (CalmWater) uses tessellation. Metal has no separate hull and domain stages, so
   the converter combines the vertex, hull and domain programs into the single tessellation program
   Unity's Mac player expects. The Solus wireframe's geometry stage only adds barycentric
   coordinates, which Metal gives directly.

   The reflection data must list buffer variables in offset order. If it doesn't, HLSLcc reads
   the wrong values and models look "exploded". Compute shaders are converted the same way.
   Every shader is checked with Apple's Metal compiler (`mslcheck`), and a shader that can't be
   converted stops the build.
4. **Patches to the game code** (`src/ILPatcher/`, using Mono.Cecil). The build edits the game's
   files directly, and stops with a message when the game no longer has what a patch needs:
   - The Steam library check looks for the Windows `steam_api64.dll`, so it is told the Mac
     library is fine, and the Steam app ID is set inside the game.
   - Without the Mac sound engine, sound files never finish loading, so the game does not wait
     for them. With it, the sound engine calls are matched to the Mac engine (see below).
   - Crossplay (Epic's services, which have no Mac libraries) is off at every start.
   - Unity's Post-processing Stack sets its render targets with "don't keep" load actions. Windows
     ignores them, but Apple GPUs really throw the depth buffer away, so clouds, water and zone
     effects drew through walls. The build changes those calls to keep the depth buffer.
   - Controllers: the game's input library (Rewired) is switched to its SDL2 input, and SDL2 pads
     get the game's own controls and button pictures (`src/RoR2Mac/MacControllerMaps.cs`,
     `MacGlyphs.cs`).
   - The FPS counter, render scale and upscalers, the game's VSync setting on Metal, and the
     speed-ups in [docs/performance.md](docs/performance.md) (`src/RoR2Mac/`).
5. **Steam layer** (`native-stubs/steamshim/`). The game's Steam code (Facepunch.Steamworks) was
   written for an old Steam SDK, version 1.42. Only new versions of `libsteam_api.dylib` exist
   for arm64. The layer gives the game the old 1.42 functions (696 of them, generated) and
   passes them to Valve's current library, from a fixed Steamworks.NET release.
6. **Stand-in libraries** for Windows-only parts (EOS, PlayFab Party, Discord, Rewired
   DirectInput, XAudio2, BCrypt, and a small kernel32/user32/ntdll library).
7. **Data fixes.** The graphics setting changes from D3D11 to Metal in `globalgamemanagers`, and
   the Addressables catalog paths change from `\` to `/`. Asset bundles on long paths (Steam's own
   game folder) load through a short link (`src/RoR2Mac/MacPaths.cs`).
8. **Steam's Play button** (`notproton-plugin/`). Steam on the Mac only plays Risk of Rain 2 through
   a compatibility tool. "Native (RoR2Mac)" (`notproton-plugin/tool/run`) builds the Mac version when
   needed (first start, game or RoR2Mac update, sound added) with the build kit, then starts it the way
   Steam starts a native Mac game, with Steam's overlay, its launch options and the Compatibility
   tab's rows (`RoR2Mac.conf`, a NotProton plugin). Its progress window and messages are
   `native-stubs/progress`.

## Sound engine details

The game's sound code was made for the Windows version of the Wwise 2023.1.4 Unity integration.
The build connects it to the Mac engine with Audiokinetic's own Mac binding file
(`AkSoundEnginePINVOKE_Mac.cs`):

- The binding tool numbers its functions differently on each platform, because Windows has extra
  wide-text versions. So each call is matched to the Mac function with the same parameter types,
  not by name.
- Windows Wwise uses UTF-16 text and Mac Wwise uses UTF-8, so text is converted to UTF-8.
- Calls that have no Mac version (Windows-only settings and audio device lists, plus a few
  functions the game never uses) go to a small stand-in library made by `tools/wwise-compat.py`.
- All the sound effects the game uses (EQ, limiter, reverb, delay, harmonizer, distortion and
  meter) are built into the Mac engine.
