# Steam compatibility tool and NotProton options

Plays the Mac version of Risk of Rain 2 from the normal Risk of Rain 2 entry in your Steam library,
the way Steam plays native Mac games: Play, Stop, playtime, achievements and the Steam overlay work as
usual, and Steam updates of the game can rebuild the Mac version for you.

It needs [NotProton](https://github.com/NotProtonNot/NotProton) (made for 1.2.9): NotProton turns on
Steam's compatibility tools on the Mac, and its plugin system puts this project's options on the
game's Compatibility tab. NotProton's plugins are still a preview, so this may need changes when
NotProton changes.

## Install

```bash
tools/package-kit.sh
notproton-plugin/install.sh --app-dir steam --kit dist/RoR2Mac-kit
```

With `--kit`, the Mac sound engine from this project's `lib/wwise` (or `--wwise <folder>`) is copied
to `~/Library/Application Support/RoR2Mac/wwise`, so the app rebuilt after a game update keeps its
sound; without one, the rebuilt app is silent and the sound alert appears at each start.

`--app-dir` is the folder that holds `Risk of Rain 2.app`, or `steam` for Steam's own Risk of Rain 2
folder (where native Steam games live; build or move the app there). `--kit` copies the build kit,
which is needed only for rebuilding after game updates.

Then restart Steam once and open Risk of Rain 2's **Properties**:

1. **Compatibility**: choose **Native (RoR2Mac)**.
2. **General**: leave the launch options empty (the options below write their own entries there).
3. **Compatibility** again: the options for the Mac version are listed under the tool: the FPS
   counter, Apple's Metal performance HUD, render scale, upscaler and sharpening, fix hard shadows,
   force shadow resolution, fewer soft shadow samples, half-resolution ambient occlusion, fewer memory
   clean-ups, starting without mods, not rebuilding after updates, not building untested game versions
   and removing the Windows game files (the main README describes each). The Steam overlay follows
   the game's own **General** setting, "Enable the Steam Overlay while in-game", as for any Steam game.

## How it works

`install.sh` puts the tool in `~/Library/Application Support/Steam/compatibilitytools.d/notproton-ror2mac/`
and the options (`RoR2Mac.conf`) in `~/Library/Application Support/notproton/plugins/`.

When you press Play, Steam runs the tool's `run` script, which replaces itself with the Mac app's
program, started in the app's folder with Steam's overlay library, as Steam does for native games. The
folder name starts with `notproton` so that NotProton passes the launch options (the options above)
through a shell, as it does for its own tools. Steam also runs the game's Windows install scripts
(DirectX and other redistributables) through the tool before the game; the Mac version needs none of
them, so the tool ends that step at once.

In NotProton's plugin list the plugin is called **RoR2Mac**: NotProton names a plugin
after its first row, so `RoR2Mac.conf` starts with a row that only gives the name and the game.

Before starting the game, the tool builds and installs the Mac app with the kit (your settings are
kept) when there is none yet, when Steam's build number of the game differs from the one the app was
built from, when the build kit is newer than the one the app was built with (a RoR2Mac update; both
unless "Don't rebuild after updates" is on), and when the app was built without sound
but Audiokinetic's sound engine is available now. The sound engine may not be redistributed: at every
start while it's missing, an alert offers Audiokinetic's site and "Choose File…" for `Unity.Mac.tar.xz`
(Wwise Launcher, Unity tab, offline integration files for Mac, 2023.1). Only the file you pick is read;
the tool never searches your folders. NotProton's plugin rows are only switches, choices and sliders
(no file picker), so this is an alert rather than a row.
A progress window (game icon, step, progress bar, time remaining, a stop button) shows while it works,
the same for preparing new mods; if a build fails, an alert says so (with Show Log) and the previous Mac
app starts. The window and alerts come from a small helper in the kit (`prebuilt/progress`,
`native-stubs/progress/progress.m`), named after the game, so nothing appears as from Script Editor.

Mods: when the game folder has BepInEx as a Windows install has it (`winhttp.dll`,
`doorstop_config.ini`, `BepInEx/`), the tool starts the game with mods, converting the mods' graphics
for the Mac first with the kit (with a progress window when there are new mod files). See
`mods/README.md` (experimental).

Settings: `~/Library/Application Support/RoR2Mac/app-dir` (the app's folder, or `steam`) and
`~/Library/Application Support/RoR2Mac/kit` (the build kit).
Logs: `~/Library/Logs/RoR2Mac/steam-tool.log` and `build.log`.

## Installer package

`tools/package-pkg.sh` builds `dist/RoR2Mac-<version>.pkg` (`--sign`, `--notarize` for a Developer ID
release). It installs the build kit into `/Library/Application Support/RoR2Mac` (owned by the system,
so nothing running as the player can change what Steam starts) and sets Steam up for the person
installing (`installer/setup-user.sh`: the compatibility tool, whose `run` only starts the kit's copy,
and the plugin rows). It refuses Intel Macs and macOS before 15, and warns (but installs) when NotProton
isn't there yet. The tool uses a developer's own kit (`install.sh --kit`) when there is one, else the
installer's. `.github/workflows/release.yml` builds the package on GitHub's Mac runner for every
version tag and publishes it as a release, with its SHA-256.
`/Library/Application Support/RoR2Mac/uninstall.sh` removes it again. No game, Unity, Audiokinetic or
Valve files are in the package.
