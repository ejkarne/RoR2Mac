# Launch options

Everything typed after `%command%` in the game's Steam launch options reaches the Mac version, as it
reaches the Windows game, and so does what Steam adds itself (for example `+connect_lobby <id>` when a
friend's invite starts the game). The Compatibility tab's rows are added first, so an option typed in
Steam wins. Checked on 2026-12-01 against the game's 1.5.1 code (`RoR2.dll`) and Unity's 2021.3 player
documentation.

## The game's own (Risk of Rain 2)

| Option | What it does | On the Mac |
|---|---|---|
| `+connect_lobby <lobby id>` | Joins a Steam lobby at start (Steam adds it for invites) | Works |
| `+steam_lobby_join <lobby id>` | Joins a Steam lobby | Works |
| `+connect <address>[:port]` | Joins a server by address | Works |
| `+connect_steamworks_p2p <Steam id>` | Joins a host over Steam networking | Works |
| `--disableCrossplay` / `--enableCrossplay` | Crossplay off / on (saved) | Crossplay stays off (see README) |
| `-console`, `-console_detach` | Opens a separate Windows console window | No effect (Windows only); the in-game console (Ctrl+Alt+\`) works |

## Unity's (2021.3 player)

| Option | What it does | On the Mac |
|---|---|---|
| `-monitor <n>` | Starts on display n (1 is the main one) | Works |
| `-screen-fullscreen 0\|1` | Starts windowed or full screen | Works (the game's own setting then applies) |
| `-screen-width <px>`, `-screen-height <px>` | Starting window size | Works (the game's resolution setting then applies) |
| `-logFile <path>` | Where Player.log is written (`-` for the terminal) | Works |
| `-nolog` | No Player.log | Works |
| `-force-gfx-direct` | Single-threaded rendering | Works (slower; for testing) |
| `-disable-gpu-skinning` | Skinning on the CPU | Works (slower; for testing) |
| `-force-device-index <n>` | Picks a GPU | Apple Silicon Macs have one |
| `-force-low-power-device` | Prefers a low-power GPU | Apple Silicon Macs have one |
| `-force-metal` | Metal | Always Metal |
| `-screen-quality <name>` | Unity quality level | The game sets its own quality from its settings |
| `-popupwindow` | Borderless window | Not supported on macOS (Unity) |
| `-window-mode exclusive\|borderless` | Full-screen mode | Windows only |
| `-force-d3d11`, `-force-d3d12`, `-force-glcore`, `-force-vulkan`, ... | Graphics API | Windows/Linux only; the Mac version is Metal |
| `-single-instance` | One running copy | Windows and Linux only |

## The Mac version's

The Compatibility tab sets these; they can also be typed in Steam: `-renderscale`, `-upscaler`,
`-sharpen`, `-sharpness`, `-truehardshadows`, `-shadowsamples`, `-trueshadowres`, `-halfao`, `-fewergc`,
`-fps` (see README). Apple's Metal performance HUD is the environment variable `MTL_HUD_ENABLED=1`
(the Compatibility tab row).

## Candidates for the Compatibility tab

Most of the above are for testing or are better set in the game's own settings. The ones a player might
want without typing: `-monitor <n>` (start on another display) and `-screen-fullscreen 0` (start
windowed, e.g. after a full-screen problem).
