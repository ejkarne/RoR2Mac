<p align="center">
  <a href="https://store.steampowered.com/app/632360/Risk_of_Rain_2/">
    <img src="https://cdn.cloudflare.steamstatic.com/steamcommunity/public/images/apps/632360/3f53e1f00e3021cec85a45663c597128890e74b5.ico" width="128" height="128" alt="Risk of Rain 2">
  </a>
</p>

<h1 align="center">Risk of Rain 2</h1>

<p align="center"><b>Native macOS Build for Apple Silicon (M1, M2, M3, M4)</b></p>

**ror2-silicon-macos**: play Risk of Rain 2 natively on Apple Silicon Macs.

**Tested on a Mac with an M1 chip and 8 GB of memory (macOS 26).**

This is an **unofficial** project: a native macOS version of Risk of Rain 2. It does not use
Wine, CrossOver or Rosetta. The game's code runs on Unity's own Mac player, and the graphics are
converted to Metal.

**It is for players who own Risk of Rain 2 on Steam.** You build it from your own Steam copy and
play it from the game's entry in your Steam library.

The source code in this repository has no game files. The ready-made app on the
[Releases](https://github.com/wisnuub/ror2-silicon-macos/releases) page does include the game
files, sound included. You can also build the app yourself from your own Steam copy.

> **Do not sell the release.** Don't charge for it, put it behind a paywall or bundle it with
> anything paid. See [Legal](#legal).

> This project is not made by, or connected to, Hopoo Games, Gearbox, Unity, Audiokinetic or
> Valve. Risk of Rain 2 and its icon belong to their owners. The icon above is loaded from Steam
> and links to the game's Steam page.

## What works

| Part | Status |
|---|---|
| Singleplayer (menus, runs, stages, HUD, combat) | Works. 80+ fps at 1440x900 on an 8 GB M1 MacBook (low settings). See [Game optimization](#game-optimization) |
| Graphics (Metal) | Works. All 1,643 shaders and 696 compute shaders are converted |
| Steam (login, profile, cloud saves) | Works |
| Sound | Works. Included in the ready-made app. To build the app yourself, see [Sound](#sound) |
| Multiplayer (Steam lobbies, Mac and Windows together) | Hosting and joining worked in tests. Please report problems |
| Water (Calm Water shader) | Works, using the same tessellated water shader as Windows |
| Mods (BepInEx, Thunderstore) | Works from the same mod folder as Windows (experimental). See [Mods](#mods-experimental) |

### Fixed for Mac

These looked wrong on Apple GPUs at first and are fixed in the current release:

- **Blank health bars.** Health bars (yours, allies' and enemies') showed up empty. The game's
  health bar shader divides by zero, which D3D11 on Windows happens to survive but Metal does
  not. The shader converter now handles that case, so the bars fill and drain normally.
- **Effects drawing through walls.** Clouds, water and zone effects no longer show through
  walls and terrain.
- **VSync setting.** Turning VSync off in the game's settings now really unlocks the frame rate.

## What you need

- A Mac with Apple Silicon (M1 or newer) and macOS 12 or newer
- Steam for Mac, installed and logged in
- A Steam account that owns Risk of Rain 2
- About 8 GB of free disk space to install (4 GB once installed; 15 GB to build the app yourself)

## Download and play

### 1. Download all the parts

Open the newest release on the [Releases](https://github.com/wisnuub/ror2-silicon-macos/releases/latest)
page (currently [v1.0.0](https://github.com/wisnuub/ror2-silicon-macos/releases/tag/v1.0.0)) and
download **every** file into the same folder (your Downloads folder is fine):

- `Risk-of-Rain-2-Mac-<version>.dmg`
- `Risk-of-Rain-2-Mac-<version>.002.dmgpart` (and `.003.dmgpart` and so on, if there are more)

The game is too big for one GitHub file, so it comes in parts. You don't need to join them: when
all the parts are in the same folder, macOS opens them as one disk image.

If macOS says **"missing segment"**, a part is missing or still downloading. Wait until every file
has finished downloading, then open the `.dmg` again.

### 2. Install

1. Double-click the `.dmg` file. macOS checks the disk image first, which can take a minute or two.
2. Drag **Risk of Rain 2** onto the **Applications** folder in the window. Don't play it straight
   from the disk image.
3. Eject the disk image. You can delete the downloaded files now.

### 3. Allow it in Gatekeeper (first time only)

The app isn't signed by Apple, so macOS blocks it the first time you open it. This is normal for
community projects. You only need to do this once.

**macOS 15 Sequoia or newer:**

1. Open **Risk of Rain 2** from Applications. macOS says *“Risk of Rain 2” Not Opened*. Click
   **Done** (not Move to Trash).
2. Open **System Settings**, go to **Privacy & Security** and scroll down to **Security**.
3. Next to *“Risk of Rain 2” was blocked to protect your Mac*, click **Open Anyway** and enter
   your Mac password.
4. Click **Open Anyway** once more when macOS asks.

**macOS 12 to 14:** Control-click (or right-click) **Risk of Rain 2** in Applications, choose
**Open**, then click **Open** again.

**Or with Terminal (any macOS version):**

```bash
xattr -dr com.apple.quarantine "/Applications/Risk of Rain 2.app"
```

### 4. Play

1. Open Steam and log in with the account that owns Risk of Rain 2.
2. Open **Risk of Rain 2** from Launchpad or the Applications folder.

**When Risk of Rain 2 gets an update on Steam**, download the newest release. Mac and Windows
players need the same game version to play together.

## Build it yourself

You don't need this if you use the ready-made app. To build it, you also need
[Homebrew](https://brew.sh). Open Terminal and run these steps one by one.

```bash
# 1. Install the tools
xcode-select --install
brew install cmake mono python@3.13

# 2. Get this project
git clone https://github.com/wisnuub/ror2-silicon-macos.git
cd ror2-silicon-macos

# 3. Download your copy of the game (the Windows version) with Valve's SteamCMD.
#    Steam for Mac must be running and logged in: the script first checks that your account
#    owns the game. SteamCMD asks for your Steam password and Steam Guard code. Type them there.
tools/fetch-ror2.sh <your-steam-username>

# 4. Download Unity's Mac player
tools/extract-unity-player.sh

# 5. Optional: add the Mac sound engine (see "Sound" below)

# 6. Build the app. The first build takes about 40 minutes on an M1, because it downloads
#    Unity parts and converts every shader. Later builds take a few minutes.
tools/build-mac.sh

# 7. Move the app into your Applications folder
tools/install-mac.sh
```

Now open **Risk of Rain 2** from Launchpad or the Applications folder. Steam must be running.

When the game gets an update, run `tools/fetch-ror2.sh`, `tools/build-mac.sh` and
`tools/install-mac.sh` again.

**Build kit (for other tools).** `tools/package-kit.sh` makes a small folder (about 5 MB) that builds
the app on any Apple Silicon Mac without Homebrew, Mono or Xcode's tools. It is meant for tools that
build the game for you, like a NotProton plugin. Run `ror2mac-build` inside it. It uses the Windows
copy of the game that Steam installed (or `--game <folder>`), downloads what it needs from Unity,
Valve and Python's official sources into `~/Library/Caches/RoR2Mac`, and writes the app there (or to
`--out <path>`). It never changes its own folder, so it can sit anywhere. The first build takes about
40 minutes; later builds take a few minutes. It contains none of the game's, Unity's, Valve's or
Audiokinetic's files. For sound, point `RoR2_WWISE_DIR` at your Wwise files, or put them in
`~/Library/Application Support/RoR2Mac/wwise` (`notproton-plugin/install.sh --kit` copies this
project's `lib/wwise` there, so the Steam tool's rebuilds keep the sound).

**A brand-new game update.** If a game update changed something this project changes, the build stops
and says what didn't match, until the project is updated. To try the new version straight away, build
with `tools/build-mac.sh --allow-untested`. The build then leaves out any speed-up that no longer
fits the game (it starts over by itself when it needs to), and shader problems become warnings. The
game may run a bit slower until the project catches up. If something the game can't run without has
changed (Steam, settings or sound), the build still stops. The end of the build lists what was left
out.

**The Play button in Steam can't start this app.** Steam lists Risk of Rain 2 as a Windows game,
so on a Mac it won't play it from your library. Start the game from Launchpad or Applications
instead. Steam still knows you are playing Risk of Rain 2, so friends, multiplayer and cloud
saves work as normal.

**The first start is slow.** macOS checks a new app the first time it opens, and the game builds
its Metal shaders the first time it needs them. Later starts are faster.

## Steam and sharing

The game needs the Steam app, logged in with the account that owns Risk of Rain 2, as on Windows.
Play it from Risk of Rain 2 in your Steam library (with the RoR2Mac compatibility tool), which only
lists games your account owns.

**Sharing:** the app has the game files in it. Don't share it or sell it; anyone who owns the game
can build their own.

## Sound

The ready-made app already has the Mac sound engine. This section is only for building the app
yourself.

The game uses Audiokinetic Wwise 2023.1 for sound. The game's sound files work on a Mac, but the
Mac sound engine is not in this repository. Only Audiokinetic gives it out. It is free, but you
need an Audiokinetic account. Without it, the app you build runs with no sound.

1. Install the [Wwise Launcher](https://www.audiokinetic.com/download/) and sign in (or make a
   free account).
2. Open the **Unity** tab and choose **Download Unity offline integration files**.
3. Pick the newest **2023.1.x** version (2023.1.19.8928 is tested) and tick **Mac**. Do not pick
   2024.1 or 2025.1. They cannot read the game's sound files.
4. Unpack `Unity.Mac.tar.xz` into the `lib/wwise/` folder of this project.
5. Run `tools/build-mac.sh` again.

## Multiplayer

Mac players and Windows players can play together. The game uses Steam lobbies and Steam's
network, and this app reports the same game version as the Windows game. Played from Steam (with the
RoR2Mac compatibility tool), invites, "Join Game" and the Steam overlay (Shift+Tab) work as on Windows,
also when the game isn't running yet. Opened from Launchpad instead, Steam didn't start the game: start
it before you join a friend, and invite friends from the Steam friends list.

## Controllers

Controllers work through SDL2 (the same controller library Steam uses), with or without Steam Input:
Xbox, PlayStation and Nintendo Switch Pro controllers among many others. Their controls and button
pictures are the game's own, as on Windows, and Nintendo controllers' face buttons work by position, as
the Windows game reads them (Jump on the bottom button).

## Discord

Discord shows "Playing Risk of Rain 2" for the Windows game by recognising its program; it has no entry
for the Mac version. Add it once in Discord: Settings > Registered Games (Activity) > "Add it!", and
pick Risk of Rain 2 while it runs. (The Windows game has no other Discord features: its Discord library
isn't used.)

## Settings

The game saves its settings the same way as on Windows: in Steam Cloud, and in the game's own
folder (`Risk of Rain 2.app/Contents/Config`). If you also play on a Windows PC, your screen and
quality settings follow you between the two, just like your key bindings do. Change them in the
game's settings as usual.

## Show the FPS

Press **F10** in the game to show a small FPS counter in the top-right corner. Press it again to
hide it. To have it on from the start, open the game from Terminal with:

```bash
open "/Applications/Risk of Rain 2.app" --args -fps
```

The counter shows how many frames the game renders each second, the average frame time, and the
slowest frame in the last half second.

**Apple's Metal performance HUD** shows more: frame rate, a graph of frame times, how long the graphics
chip works on each frame (GPU time), memory, the display mode and whether Game Mode is on. macOS draws
it over the game; it isn't part of the game itself. Turn on **Metal performance HUD** on the Compatibility
tab (RoR2Mac tool), or open the game with:

```bash
MTL_HUD_ENABLED=1 "/Applications/Risk of Rain 2.app/Contents/MacOS/RoR2"
```

Both sit in the top-right corner, so use one at a time.

## Render scale

To get more FPS, the game can draw the 3D world at a lower resolution and scale it up to fill the
screen. The menus and HUD stay sharp. By default the picture is stretched as on Windows; Apple's MetalFX
scalers (below) keep it much sharper. 0.75 means 75% of the width and height.

For one session, open the game from Terminal with:

```bash
open "/Applications/Risk of Rain 2.app" --args -renderscale 0.75
```

This does not change your saved settings. To keep a scale for every start, open the console
(**Ctrl+Alt+`**) and type `resolution_scale 0.75`. Type `resolution_scale 1` to go back to full
resolution.

**Choosing the scaler (optional).** When the render scale is below 1, `-upscaler` picks how the
picture is scaled up. It does nothing at full resolution.

| Option | What it does | FPS at 0.75 / 0.5 (M2, 2560x1440; full resolution: 98) |
|---|---|---|
| `-upscaler bilinear` (default) | A plain stretch, as on Windows. Blurry, but the fastest. | 142 / 237 |
| `-upscaler temporal` | MetalFX temporal ("MetalFX Quality" on the Compatibility tab): builds each picture from several frames, so fine details like thin branches come out the most like full resolution. It smooths edges itself, so the game's anti-aliasing is turned off while it runs. Slower than full resolution at 0.75 on an M2. | 91 / 127 |
| `-upscaler spatial` | Apple's MetalFX spatial scaler ("MetalFX Performance"). Sharp, and the fastest of the good-looking options. | 114 / 164 |
| `-upscaler fsr` | AMD FSR 1. About as sharp as spatial, a slightly different look. | 107 / 149 (with sharpening) |

**Sharpening (optional).** `-sharpen on` adds a sharpening step after FSR and MetalFX temporal (it
is off by default). `-sharpness` sets how strong it is: `0` is sharpest, `2` is soft (default 0.2).
With temporal it costs about 4%. MetalFX spatial sharpens on its own and has no switch.

For example:

```bash
open "/Applications/Risk of Rain 2.app" --args -renderscale 0.75 -upscaler spatial
open "/Applications/Risk of Rain 2.app" --args -renderscale 0.75 -sharpen on -sharpness 0.5
```

## Optional launch options

Launch options typed in Steam (Properties > General, after `%command%`) reach the game as on Windows.
Every option the game and Unity accept on the Mac is listed in `docs/launch-options.md`.

**Hard shadows (optional).** The game's sun shadows come from a soft-shadow add-on. On the game's
"Hard" shadow setting it still draws soft shadows, at the full cost, and the Mac version does the same
by default so the game looks like it does on Windows. If you want hard, sharp-edged shadows instead
(about 3-5% more FPS), set shadows to "Hard" in the game and open it with:

```bash
open "/Applications/Risk of Rain 2.app" --args -truehardshadows
```

**Cheaper soft shadows (optional).** With shadows set to "Soft", each pixel's shadow edge is worked out
from several samples. Opening the game with `-shadowsamples 2` uses only 2 of them: about 3-6% more FPS
on an M2 at 2560x1440, with slightly less smooth shadow edges. (`-shadowsamples 4` made no difference
in speed.) It does nothing while shadows are set to "Hard":

```bash
open "/Applications/Risk of Rain 2.app" --args -shadowsamples 2
```

**Shadow resolution that does what it says (optional).** The game's Shadow Resolution setting is
scaled by your screen size and capped: on a 2560x1440 screen Medium, High and Very High all give the
same shadows, and Very High is never sharper than High on any screen. With `-trueshadowres` each step
gets a fixed size, the same on every screen: Low 1024, Medium 2048, High 4096 (what most screens get
today) and Very High 8192 (the sharpest shadow edges, but about 10% fewer FPS on an M2 and about
200 MB more memory). You can change the setting in the game while it runs:

```bash
open "/Applications/Risk of Rain 2.app" --args -trueshadowres
```

**Fewer stutters in long runs (optional).** Late in a run the game cleans up its memory often, and
each cleanup makes one frame a few milliseconds longer. Opening the game with `-fewergc` makes those
cleanups about three times rarer (smoother in big fights), but the game uses about 150 MB more memory.
Best on Macs with 16 GB or more:

```bash
open "/Applications/Risk of Rain 2.app" --args -fewergc
```

**Faster ambient occlusion (optional).** Ambient occlusion (the soft shading where objects meet the
ground) is one of the most expensive effects in the game. Opening the game with `-halfao` draws it at
half resolution: about 7% more FPS at 2560x1440, and the shading looks very slightly softer. It only
matters while ambient occlusion is turned on in the game's settings:

```bash
open "/Applications/Risk of Rain 2.app" --args -halfao
```

Options can be combined, for example `--args -truehardshadows -fewergc`. They last until you quit.

**From Steam.** Put the options in the game's launch options in Steam (Properties, General), or turn
them on as rows on the Compatibility tab with the RoR2Mac compatibility tool (see
`notproton-plugin/README.md`).

## Game optimization

The port is tuned to run well on ordinary Mac laptops, including the base M1 MacBook Air with
8 GB of memory.

**Benchmark** (MacBook Air M1, 8 GB, macOS 26, Distant Roost, game in front and started from
Launchpad, VSync off, no FPS cap, low settings: shadows off, ambient occlusion off, bloom off,
full textures):

| Resolution | FPS | Slowest frames (p99) |
|---|---|---|
| 640x480 | 122 to 133 | 13 to 14 ms |
| 1280x800 | 77 to 86 | 21 to 40 ms |
| 1440x900 | 80 to 86 | 17 to 21 ms |
| 1920x1200 | 66 to 68 | 20 to 24 ms |

Measured with the game's own frame timer over 5-second windows. The numbers are the frames the
game renders. A 60 Hz MacBook screen shows up to 60 of them.

**With shadows on** (soft shadows, 2 cascades, medium resolution, distance 200) at 1280x800, the
game averaged **about 100 fps** across 5 stages and 25 different spots (92 to 108 fps per stage),
with typical slowest frames around 17 ms. So shadows are affordable even on a base M1.

**Why one CPU core sets the limit:** like every Unity game of its age, Risk of Rain 2 runs its game
logic (enemies, items, projectiles) one step at a time on a single main thread. This is the same on
Windows. The M1 has 8 cores, but in our measurements the main thread was about 92% busy while the
other cores were mostly idle. That is why fps drops when lots of enemies are on screen, and why fast
single-core speed matters more than core count. The graphics card is not the limit on an M1 at
these resolutions. macOS Game Mode keeps the main thread on a fast performance core.

**What costs the most** (measured at 1440x900):

- **Shadows** are the biggest cost. Turning them off took a scene from about 30 fps to 50+ fps.
  If you want shadows, set **Shadow Cascades to 1**: it keeps shadows and was about 25% faster
  than 2 cascades, with fewer stutters.
- **Ambient occlusion** costs more than it shows. The game draws it very faintly (a slight darkening
  where objects meet the ground), but at 2560x1440 on an M2 turning it off made the game about 13%
  faster (80 -> 91 fps). Bloom, detail level and particles cost very little.
- **Resolution:** 1440x900 looks almost the same as 2880x1800 on a MacBook screen and is about
  four times less work for the GPU.

**What the Mac version speeds up:** about 20 changes make the game draw less work than a plain port
(on an M2 at 2560x1440, 12 to 17% faster than upstream before the later rounds, then up to 15% more),
with the same picture as on Windows. Options that trade looks or memory for speed are off unless you
turn them on. The list, with numbers, is in [docs/performance.md](docs/performance.md).

**Tips for slower Macs:**

- Close big apps (browsers, chat apps) before playing. On 8 GB Macs the game and the browser fight
  for memory, and that causes stutters.
- **VSync off** lets the game run above 60 fps (good for benchmarks). **VSync on** or an FPS cap
  of 60 usually feels smoother, runs cooler and uses less battery.
- Start the game from **Launchpad**. If you add it to Steam as a non-Steam game, Steam's overlay
  holds it at 60 fps.

## Mods (experimental)

Mods made for the Windows game (BepInEx mods from Thunderstore) can run in the Mac version, from the
same mod folder you use on Windows:

1. Copy these from your Windows Risk of Rain 2 folder into the Mac game folder in Steam (where
   `Risk of Rain 2.app` is): the `BepInEx` folder, `winhttp.dll` and `doorstop_config.ini`.
2. Press Play in Steam (with the RoR2Mac compatibility tool).

The first start after new mods takes longer: the tool converts the mods' graphics for the Mac (you get a
notification). The converted files still work on Windows too, so you can keep one mod folder for both,
or switch the game back to a Windows compatibility tool and keep playing with the same mods. To play
without mods, turn on **Start without mods** on the Compatibility tab, or remove
those files. This is an early test version: it works with the common mod libraries and the mods we
tried, but not every mod works yet. See `mods/README.md` for what works and what doesn't.

## Problems

- **macOS says the app is damaged or won't open it:** run
  `xattr -cr "/Applications/Risk of Rain 2.app"`, then open it again. See
  [Allow it in Gatekeeper](#3-allow-it-in-gatekeeper-first-time-only).
- **"Missing segment" when opening the .dmg:** download every part of the release into the same
  folder as the `.dmg`, and wait until they have all finished downloading.
- **The game closes at start:** open Steam and log in with the account that owns Risk of Rain 2,
  then start the game from your Steam library. See [Steam and sharing](#steam-and-sharing).
- **Log file:** `~/Library/Logs/Hopoo Games, LLC/Risk of Rain 2/Player.log`
- **Test build:** `RoR2_MAC_DIAG=1 tools/build-mac.sh` adds a tool that writes performance
  numbers to the log, saves screenshots and can run automatic tests.

## Legal

- This repository only has build scripts, converters, small stand-in libraries and patch code.
  It has no Risk of Rain 2 files and no files from Unity, Audiokinetic or Valve.
- The ready-made app on the Releases page contains the game files.
- **Permission:** the Risk of Rain team has said it's fine to share this project as long as
  nobody is charged for it. Selling the release, charging for downloads or access, or bundling
  it with anything paid is not allowed.
- You must own Risk of Rain 2 on Steam: the app is built from your own Steam copy and started from
  your Steam library.
- Unity's Mac player, the Mono libraries, HLSLcc and Valve's Steam library come from their makers.
  Audiokinetic's sound engine comes from Audiokinetic. Their own licenses apply.
- The code in this project uses the MIT license (see `LICENSE`).

---

# How it works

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
   Unity's Mac player expects. (The shader's simpler fallback, used before, turned Commencement's
   water channels white.)

   The reflection data must list buffer variables in offset order. If it doesn't, HLSLcc reads
   the wrong values and models look "exploded". Compute shaders are converted the same way.
   Every shader is checked with Apple's Metal compiler (`mslcheck`).
4. **Patches to the game code** (`src/ILPatcher/`, using Mono.Cecil). Harmony can't change
   methods on arm64 Mono, so the build edits the game's files directly:
   - The Steam library check looks for the Windows `steam_api64.dll`, so it is told the Mac
     library is fine.
   - The Steam app ID is set inside the game, because the game deletes `steam_appid.txt`.
   - Without the Mac sound engine, sound files never finish loading, so the game does not wait
     for them.
   - The sound engine calls are matched to the Mac engine (see below).
   - Settings loading and saving is hooked to keep graphics settings on the Mac
     (`src/RoR2Mac/MacSettings.cs`). The Mac file is only saved after it has been loaded, so a
     game that quits during startup can't overwrite your settings with the defaults.
   - Unity's Post-processing Stack sets its render targets with "don't keep" load actions. Windows
     ignores them, but Apple GPUs really throw the depth buffer away, so clouds, water and zone
     effects drew through walls. The build changes those calls to keep the depth buffer.
   - A small FPS counter (F10) and a fix that makes the game's VSync setting work on macOS: with
     VSync off, display sync is turned off on the game's Metal layer, so the frame rate is not
     held at the screen's refresh rate (`src/RoR2Mac/MacFps.cs`, `MacDisplaySync.cs`).
5. **Steam layer** (`native-stubs/steamshim/`). The game's Steam code (Facepunch.Steamworks) was
   written for an old Steam SDK, version 1.42. Only new versions of `libsteam_api.dylib` exist
   for arm64. The layer gives the game the old 1.42 functions (696 of them, generated) and
   passes them to Valve's current library. That library comes from a fixed Steamworks.NET
   release.
6. **Stand-in libraries** for Windows-only parts (EOS, PlayFab Party, Discord, Rewired
   DirectInput, XAudio2, BCrypt, and a small kernel32/user32/ntdll library).
7. **Data fixes.** The graphics setting changes from D3D11 to Metal in `globalgamemanagers`, and
   the Addressables catalog paths change from `\` to `/`.
8. **App bundle.** The app uses the game's own icon (taken from the Windows exe) and supports
   macOS Game Mode.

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

Test builds can record the sound engine's output to a WAV file (`-autopilot audio`).

## Performance notes

- In a run, speed depends on the GPU and the scene, not on shader loading. macOS saves compiled
  shaders for each app, so later starts are faster.
- Short pauses on the title screen and between stages come from scene loading, memory cleanup
  and Mono compiling code.
- Unity's graphics jobs made frame times worse on Metal, so they are off.

## Project files

```
tools/
  fetch-ror2.sh              download your copy of the game with SteamCMD
  extract-unity-player.sh    get Unity's Mac player
  build-mac.sh               build the app
  install-mac.sh             move the app into /Applications
  fetch-steam-api.sh         get Valve's libsteam_api.dylib (pinned, checksummed)
  fetch-unity-classlibs.sh   get the Mac Mono libraries from the Unity Editor installer
  patch-graphics-api.py      change the graphics setting from D3D11 to Metal
  patch-catalog.py           fix Addressables paths for macOS
  make-icon.py               make the app icon from the game's Windows exe
  wwise-compat.py            list the Mac sound engine's functions, build the stand-in library
  shaderconv/                D3D11 to Metal shader converter (Python and HLSLcc)
src/
  ILPatcher/                 patches to the game's code (Mono.Cecil)
  RoR2Mac/                   code the patched game calls (Mac settings, FPS counter, VSync)
  MacDiag/                   optional test tool and automatic test runs
native-stubs/
  steamshim/                 Steam SDK 1.42 layer generator
  *.c                        stand-ins for Windows-only libraries
```

Multiplayer was tested by making a Steam lobby, hosting a game, and connecting a second copy of
the game to it over Steam's network, through the login and version checks.
