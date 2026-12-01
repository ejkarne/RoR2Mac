# Performance

What the Mac version does to run faster than a plain port, what each change gained, the opt-in options,
and what was tried and ruled out. Measured November 2026 on an M2 MacBook Air (8-core GPU, 16 GB) at
2560x1440, with `tools/bench.sh` on a diagnostic build. README's "Game optimization" section has the
player-facing numbers for an M1.

## How to measure

- `RoR2_MAC_DIAG=1 tools/build-mac.sh`, then
  `tools/bench.sh --stages blackbeach,golemplains --repeat 1 --secs 30 [--shots] [--set <cvars>] [--cmds '!helper+arg;...']`.
  Fixed seed, god mode at the spawn point, warm-up before recording. It waits for thermal pressure to
  return to nominal between repeats: on a fanless Mac the run order otherwise dominates the variance.
  `tools/bench-report.py` summarises a run (`.work/bench/`).
- **A/B:** every change below has an off switch. Compare A B A B in one session, not against older
  numbers. Screenshots (`--shots`, `tools/bench-imgdiff.py`) check that the image didn't change; compare
  against an A-A pair for the noise level (animated foliage, particles).
- **GPU:** `--trace metal`, then `tools/bench-gpu-passes.py` / `tools/bench-gpu-counters.py`. Metal trace
  intervals alternate nesting levels 0 and 1: count every level, and use each pass's time alone on the
  GPU. `!passlist [n]` logs render passes with their load/store actions.
- **CPU:** `--trace time`; `tools/bench-cpu-profile.py <trace> "Main Thread" 40 <run-1/jitmap.txt>`
  names Unity's functions (`lib/unity/symbols/UnityPlayer.dSYM`) and the game's scripts (Mono JIT map,
  `native-stubs/macjitmap.c`).
- **GPU- vs CPU-limited:** at 2560x1440 the M2 is GPU-limited (main thread about a third busy).
  `ROR2_BENCH_ARGS='-renderscale 0.5 -upscaler bilinear'` makes it CPU-limited (about 147 fps, GPU
  3.5 ms per frame), closer to an M1 at lower resolutions; CPU changes are measured that way.
- **Fight benchmark:** `--cmds '!late+40;!swarm+4;!items+60'` plus firing; about ±7% noise.

## Result

Same settings, no opt-in options, against upstream (2026-11-24, before the later rounds below):
Distant Roost 79.2 -> 92.7 fps (+17%), Titanic Plains 84.4 -> 94.3 (+12%), Wetland Aspect 83.7 -> 92.8
(+11%), Rallypoint Delta 71.9 -> 82.0 (+14%); p99 frame times about 2 ms lower. The 2026-11-27 round
added +6 to +15% on ten stages (Abyssal Depths +15%, Rallypoint Delta +12%), and the 2026-11-30 CPU
round +2-3% in the CPU-limited setup.

## On by default (same image)

Each has an off switch for A/B runs; build-time switches need a rebuild.

| Change | Gain (Distant Roost / Titanic Plains) | Off switch | Where |
|---|---|---|---|
| Animated CustomRenderTextures nobody sees are paused | +4-5%, +2% on DLC stages (the biggest general win) | `RoR2_MAC_CRT_CULLING=0` or file `/tmp/ror2-crt-culling-off` (run time) | `src/RoR2Mac/MacCrtCulling.cs` |
| Render scaler idle at scale 1 | +2.6% / +2.2% | - | `src/RoR2Mac/MacUpscale.cs` |
| NGSS soft-shadow spiral rewritten (tap positions within 4e-5) | +2.3% / +1.8% with shadows | `RoR2_MAC_NGSS_SPIRAL=0` | converter |
| NGSS skips pixels outside every cascade (sky, beyond shadow distance) | up to +5% with short shadow distances | `RoR2_MAC_NGSS_CASCADE_EXIT=0` | converter |
| NGSS: transform by the selected cascade only; water not tessellated without waves | +2.0% / +2.0% | `RoR2_MAC_NGSS_ONE_CASCADE=0`, `RoR2_MAC_WATER_FLAT_TESS=0` | converter |
| Screen-damage effect skipped at full health | +1.9% | `RoR2_MAC_SCREEN_DAMAGE_SKIP=0` | IL patcher |
| Write-only screen surface (Player Setting `metalFramebufferOnly`) | +1% | `RoR2_MAC_FRAMEBUFFER_ONLY=0` | `tools/patch-player-settings.py` |
| Idle DamageIndicator / OutlineHighlight passes and Decalicious G-buffer copies skipped | +0.8-1.1%, about +2% more with no decal in view | `RoR2_MAC_IDLE_EFFECTS=0` (run time), `RoR2_MAC_DECAL_NORMALS_SKIP=0` | `MacIdleEffects.cs` |
| 16-bit colour texture reads in fragment programs | +1.2% / +1.5% | `RoR2_MAC_HALF_TEX=0` | converter |
| Sky reflection skipped where its intensity is 0 | small | `RoR2_MAC_REFL_ZERO_SKIP=0` | converter |
| Fog drawn in place, no frame copy | | `RoR2_MAC_RAMPFOG_INPLACE=0` | `MacRampFog.cs` + converter + IL |
| Colour grading table rebuilt only when its settings change | +0.6% / +3.2% (with the decal change) | `RoR2_MAC_LUT_CACHE=0` | `MacColorGrading.cs` |
| Outline highlight composited in place, only over the columns highlights can cover | +3.3% / +3.1%, then +2.6% / +3.2% | `RoR2_MAC_OUTLINE_INPLACE=0`; run time `!static MacOutline ColumnOnly 0` | `MacOutline.cs` |
| Uber without PPv2's NaN-removal frame copy | +2.5% / +2.3% | `RoR2_MAC_UBER_INPLACE=0`; run time `!static MacUber Enabled 0` | `MacUber.cs` |
| Sun light skips fully shadowed pixels; reflections skip pixels with occlusion or GBuffer1.a 0 | +3.2% / +1.6% | `RoR2_MAC_LIGHT_SHADOW_SKIP=0`, `RoR2_MAC_REFL_PIXEL_SKIP=0` | converter |
| Point lights skip pixels where their falloff is 0 | +6% in a crowded fight | `RoR2_MAC_LIGHT_POINT_SKIP=0` | converter |
| Steam P2P polled once a second until a P2P session can exist | together with the next: +2.8% / +1.9% CPU-limited | `RoR2_MAC_STEAM_P2P_IDLE=0` | `MacSteamP2P.cs` |
| Screen refresh rate cached for 250 ms (Unity queried it every frame) | (above) | `RoR2_MAC_FRAMERATE_CACHE=0` (run time) | `MacFrameRate.cs` |

Framebuffer-reading speed-ups (fog, outline, Uber) are gated by a 1x1 `_MainTex` marker, so mods that
call the game's shaders get the Windows behaviour.

## Opt-in (change the look or use more memory)

| Option | Gain | Cost |
|---|---|---|
| `-renderscale <0.25..1>` with `-upscaler bilinear` (default, as on Windows), `spatial` (MetalFX), `fsr` (AMD FSR 1), `temporal` (MetalFX temporal); `-sharpen`, `-sharpness` | at 0.75: bilinear +32%, MetalFX spatial +20%, FSR +14%, temporal slower than native | softer image; temporal is the quality option, not the fast one |
| `-truehardshadows` | +3-5%, +2.4% more from the hard-mode NGSS sections (`RoR2_MAC_NGSS_HARD_PCSS=0`) | Hard shadows really hard |
| `-halfao` | about +7% | softer ambient occlusion (off entirely is +13%) |
| `-shadowsamples <n>` (NGSS's minimum of 4 samples is lowered at build time; `RoR2_MAC_NGSS_HARD_FLOOR=0` keeps it) | 2: +3-6% with soft shadows; 4: nothing | noisier soft shadows |
| `-trueshadowres` | Low/Medium faster at high resolutions | fixed shadow map per setting, up to 8192 at Very High |
| `-fewergc` | 1% lows +7% (14 -> 4-5 collections a minute) | +120-150 MB |
| `RoR2_MAC_SHADER_CHUNKS=<n>` at build time | about 100 MB less memory (at most n decompressed shader chunks per shader) | load hitches when a chunk is decompressed again |

## Settings that matter most (M2, 2560x1440)

Ambient occlusion off +12-13%; shadow cascades 4 -> 1 +5-6% (4 -> 2 about +1%); SMAA costs about 8% and
FXAA about 4% over no anti-aliasing; shadow resolution and LOD bias change little. TAA leaves pale halos
on this port's G-buffer and is not recommended.

## Tried and ruled out

Don't retry without a new angle.

- **Unity Graphics Jobs:** legacy jobs no change, native jobs -5%. Left off.
- **Render targets in Private (compressible) storage:** no gain; bandwidth isn't the limit.
- **Stop-the-world GC instead of incremental:** GC frames 19.5 -> 78.6 ms. Incremental stays.
- **GPU skinning:** no gain, slightly worse.
- **Job worker count** (`-job-worker-count`): within noise.
- **PPv2 main stack without depth load/store; NaN stopping off; UI camera without MSAA:** under 1%.
- **SMAA blend weights only on edge pixels (stencil):** slower.
- **NGSS hard-mode early exit / hard subshader:** Unity never picks those variants; replaced by the PCSS
  hard sections above.
- **Shadow casters as depth-only programs:** no gain.
- **Terrain layers with zero weight:** every stage material needs all layers' alpha; the branches cost
  2% when not taken.
- **16-bit math in the reflection pass:** about 1%, not exact. 16-bit texture reads shipped instead.
- **Sobel buffer** cheaper or only inside the outline: 58 world shaders read it; any change alters
  outlines.
- **Covered or disabled reflection probes:** visible on some stages, too narrow a gain.
- **Pausing animated textures that can appear anywhere** (caustics): visible.
- **Blue-noise read replaced by a constant in NGSS:** +0.3-0.5%.
- **Dropping position invariance, 30 m light culling, shadow distance 100:** no gain.
- **Shader warm-up:** hitches are Metal's own compile on first use; warming every variant costs more
  than it saves.
- **Engine internals** (depth copy, job wake-ups, shadow-caster batching, global property lookups, tree
  wind): not reachable without changing Unity, or visible.
- **UI per-frame rebuilds, interaction-glyph cache, HUD:** under 1% or real work.
