#!/bin/bash
# Repeatable benchmark of a diagnostic build (RoR2_MAC_DIAG=1 tools/build-mac.sh). See docs/performance.md.
#
#   tools/bench.sh [--stages blackbeach,golemplains] [--warm 20] [--secs 60] [--repeat 3]
#                  [--set vsync_count=0,fps_max=-1] [--trace time|metal|counters] [--label name] [--app <path>]
#                  [--cooldown 300] [--chunks <n>] [--seed 1234567] [--shots] [--cmds '!crtmode+OnDemand']
#
# Each repeat starts the game, plays a singleplayer run (invulnerable, standing at the spawn point)
# through the stages in order, warms up for --warm seconds on each, then records every frame for
# --secs seconds (src/MacDiag/MacBench.cs). Meanwhile it samples the game's memory/CPU, swap, thermal
# state and macOS Game Mode messages. Results go to .work/bench/<time>-<label>/ with a summary
# (tools/bench-report.py). --set overrides game settings for the benchmark only: the Steam Cloud profile config
# (where settings are saved) is restored after every repeat. --trace records an Instruments trace (Time Profiler or Metal
# System Trace) of the first stage's recording window. --chunks sets Shader.maximumChunksOverride for
# the run, like a build with RoR2_MAC_SHADER_CHUNKS. Every run uses the same run seed
# (--seed, 0 for a random one), so it spawns at the same point with the same view: without it, the
# random spawn point alone changed GPU times by more than the effects being measured. --shots saves
# a screenshot after each stage's recording with game time frozen (shot-<n>-<stage>.png), to compare
# two builds' images with tools/bench-imgdiff.py. Before each repeat it waits (up to --cooldown
# seconds) for the Mac's thermal pressure to be back to nominal: a fanless Mac that is still warm from
# the previous repeat runs slower, which otherwise shows up as run-to-run noise.
#
# Keep the game in front and don't use the Mac while it runs: focus changes are flagged in the results.
set -euo pipefail
REPO="$(cd "$(dirname "$0")/.." && pwd)"
APP="$REPO/build/Risk of Rain 2.app"
STAGES=blackbeach WARM=20 SECS=60 REPEAT=3 SET="" TRACE="" LABEL=bench COOLDOWN=300 CHUNKS="" SEED=1234567 SHOTS="" CMDS=""
while [ $# -gt 0 ]; do
    case "$1" in
        --stages) STAGES="$2"; shift 2 ;;
        --warm) WARM="$2"; shift 2 ;;
        --secs) SECS="$2"; shift 2 ;;
        --repeat) REPEAT="$2"; shift 2 ;;
        --set) SET="$2"; shift 2 ;;
        --trace) TRACE="$2"; shift 2 ;;
        --label) LABEL="$2"; shift 2 ;;
        --app) APP="$2"; shift 2 ;;
        --cooldown) COOLDOWN="$2"; shift 2 ;;
        --chunks) CHUNKS="$2"; shift 2 ;;
        --seed) SEED="$2"; shift 2 ;;
        --shots) SHOTS=1; shift ;;
        --cmds) CMDS="$2"; shift 2 ;;
        *) echo "unknown option $1"; exit 2 ;;
    esac
done
grep -q '^diag=1' "$APP/Contents/Resources/ror2mac-build.txt" 2>/dev/null \
    || { echo "$APP is not a diagnostic build. Run: RoR2_MAC_DIAG=1 tools/build-mac.sh"; exit 1; }
pgrep -x steam_osx >/dev/null || { echo "Steam is not running. Open Steam and log in first."; exit 1; }
pgrep -x RoR2 >/dev/null && { echo "Risk of Rain 2 is running. Quit it first."; exit 1; }
EXTRA_INSTR=()
case "$TRACE" in "") ;; time) TEMPLATE="Time Profiler" ;; metal) TEMPLATE="Metal System Trace" ;;
    counters) TEMPLATE="Metal System Trace"; EXTRA_INSTR=(--instrument "Metal GPU Counters") ;;
    *) echo "--trace must be time, metal or counters"; exit 2 ;; esac

OUT="$REPO/.work/bench/$(date +%Y%m%d-%H%M%S)-$LABEL"
mkdir -p "$OUT"

# Run from the internal disk. A game that runs from (or writes to) an external drive asks for
# removable-volume access, and an ad-hoc signed app counts as a new app after every rebuild, so
# the question would come back at each launch with nobody there to answer it. The app is copied
# once per build; each run's results are written next to it and then moved to $OUT.
STAGE_DIR="${ROR2_BENCH_STAGE:-$HOME/Library/Caches/ror2mac-bench}"
WORK="$OUT"
if [ "$(df "$APP" | awk 'NR == 2 { print $1 }')" != "$(df "$HOME" | awk 'NR == 2 { print $1 }')" ]; then
    STAGED="$STAGE_DIR/Risk of Rain 2.app"
    mkdir -p "$STAGE_DIR"
    if ! cmp -s "$APP/Contents/Resources/ror2mac-build.txt" "$STAGED/Contents/Resources/ror2mac-build.txt"; then
        echo "Copying the app to the internal disk ($STAGE_DIR)..."
        rm -rf "${STAGED:?}"
        ditto "$APP" "$STAGED"
    fi
    APP="$STAGED"
    WORK="$STAGE_DIR/results"
    rm -rf "${WORK:?}"; mkdir -p "$WORK"
fi
compiler_cpu() { ps -axo time=,comm= | awk '/MTLCompilerService$/ { n = split($1, p, ":"); s += (n == 3 ? p[1] * 3600 + p[2] * 60 + p[3] : p[1] * 60 + p[2]) } END { printf "%.1f", s }'; }
thermal() { notifyutil -g com.apple.system.thermalpressurelevel 2>/dev/null | awk '{ print $2 }'; }
PLAYER_LOG="$HOME/Library/Logs/Hopoo Games, LLC/Risk of Rain 2/Player.log"
# The game also saves console settings (anything a --cmds '!console ...' changes, e.g. hud_enable) to the
# Steam Cloud profile config, which then follows the player into normal play: keep a copy and put it back
# too (a benchmark once left the HUD switched off this way)
CLOUD_CFGS=(); for f in "$HOME/Library/Application Support/Steam/userdata/"*/632360/remote/UserProfiles/config.cfg; do
    [ -f "$f" ] || continue; CLOUD_CFGS+=("$f"); cp "$f" "$OUT/cloud-config-${#CLOUD_CFGS[@]}.cfg.saved"; done
restore() {
    local i=0; for f in ${CLOUD_CFGS[@]+"${CLOUD_CFGS[@]}"}; do i=$((i + 1)); cp "$OUT/cloud-config-$i.cfg.saved" "$f"; done
}
# The copy on the internal disk is about 4 GB: remove it when done (ROR2_BENCH_KEEP_STAGE=1 keeps it for a
# series of benchmarks of the same build)
unstage() { [ -n "${STAGED:-}" ] && [ "${ROR2_BENCH_KEEP_STAGE:-0}" != 1 ] && rm -rf "${STAGED:?}"; return 0; }
trap 'restore; unstage; pkill -P $$ 2>/dev/null || true' EXIT

# Environment the numbers depend on (no account or personal details)
{
    echo "date=$(date -u +%Y-%m-%dT%H:%M:%SZ)"
    echo "source_commit=$(git -C "$REPO" describe --always --dirty 2>/dev/null || echo unknown)"
    echo "args=stages=$STAGES warm=$WARM secs=$SECS repeat=$REPEAT set=$SET trace=$TRACE chunks=$CHUNKS"
    sed 's/^/app./' "$APP/Contents/Resources/ror2mac-build.txt"
    echo "macos=$(sw_vers -productVersion) ($(sw_vers -buildVersion))"
    echo "model=$(sysctl -n hw.model)"
    echo "chip=$(sysctl -n machdep.cpu.brand_string)"
    echo "memory_gb=$(( $(sysctl -n hw.memsize) / 1073741824 ))"
    echo "power_source=$(pmset -g batt | head -1 | sed "s/.*'\(.*\)'.*/\1/")"
    echo "low_power_mode=$(pmset -g | awk '/lowpowermode/ { print $2 }')"
    echo "thermal_pressure_at_start=$(thermal)"
    system_profiler SPDisplaysDataType 2>/dev/null | awk -F': ' '/Resolution|UI Looks like|Refresh Rate|Main Display/ { gsub(/^ +/, "", $1); print "display." $1 "=" $2 }'
    [ -f "$OUT/cloud-config-1.cfg.saved" ] && grep -E '^(resolution|window_mode|resolution_scale|vsync_count|fps_max|master_texture_limit|anisotropic_filtering|shadow_[a-z]+|r_[a-z_]+|pp_[a-z]+|vfxbudget_particle_cost_bias) ' \
        "$OUT/cloud-config-1.cfg.saved" | sed 's/^/settings./; s/;$//' || true
} > "$OUT/env.txt"

[ "$SEED" != 0 ] && SET="${SET:+$SET,}override_run_seed=$SEED"
FIRST="${STAGES%%,*}"
NSTAGES=$(( $(echo "$STAGES" | tr -cd ',' | wc -c) + 1 ))
TIMEOUT=$(( 240 + NSTAGES * (WARM + SECS + 60) ))
echo "Benchmark: $REPEAT x [$STAGES], ${WARM}s warm-up + ${SECS}s recorded per stage -> $OUT"

for r in $(seq 1 "$REPEAT"); do
    RUN="$WORK/run-$r"; mkdir -p "$RUN"
    waited=0
    while [ "$(thermal)" != 0 ] && [ "$waited" -lt "$COOLDOWN" ]; do sleep 10; waited=$((waited + 10)); done
    echo "== run $r/$REPEAT (thermal pressure $(thermal)$([ "$waited" -gt 0 ] && echo ", waited ${waited}s to cool down"))"
    log stream --info --style compact --predicate '(process == "gamepolicyd" OR process == "GamePolicyAgent")' \
        > "$RUN/gamemode.log" 2>/dev/null &
    LOGPID=$!
    MODE="bench stage=$FIRST stages=$STAGES warm=$WARM secs=$SECS out=$RUN${SET:+ set=$SET}${CHUNKS:+ chunks=$CHUNKS}${SHOTS:+ shots}${CMDS:+ cmds=$CMDS}"
    date '+%Y-%m-%d %H:%M:%S' > "$RUN/launched"   # stage load times are measured from here
    # ROR2_BENCH_ARGS: extra launch arguments (e.g. "-renderscale 0.75"); ROR2_BENCH_ENV: environment
    # variables for the game, space-separated VAR=value (open drops the shell's environment)
    # The game always gets the normal per-user temp folder: Mono probes it at startup, and a TMPDIR on an
    # external drive (set for trace exports) made every launch wait on a removable-volume permission prompt
    ENVS=(--env "TMPDIR=$(getconf DARWIN_USER_TEMP_DIR)"); for e in ${ROR2_BENCH_ENV:-}; do ENVS+=(--env "$e"); done
    # (names game-script frames: /tmp/perf-<pid>.map, from the very start via a preloaded library,
    # native-stubs/macjitmap.c; if that doesn't load, MacDiag starts one at its boot)
    if [ "$TRACE" = time ]; then
        JM="${STAGE_DIR:-$HOME/Library/Caches/ror2mac-bench}/macjitmap.dylib"   # (internal disk: a library on an external drive waits on a permission prompt at launch)
        mkdir -p "$(dirname "$JM")"
        [ "$JM" -nt "$REPO/native-stubs/macjitmap.c" ] || cc -shared -arch arm64 -o "$JM" "$REPO/native-stubs/macjitmap.c"
        ENVS+=(--env RoR2_MAC_JITMAP=early --env "DYLD_INSERT_LIBRARIES=$JM")
    fi
    open -n ${ENVS[@]+"${ENVS[@]}"} "$APP" --args -autopilot "$MODE" ${ROR2_BENCH_ARGS:-}
    PID=""
    for _ in $(seq 1 60); do PID="$(pgrep -nx RoR2 || true)"; [ -n "$PID" ] && break; sleep 1; done
    [ -n "$PID" ] || { echo "the game did not start"; kill $LOGPID; exit 1; }

    # System samples every 2 s: the game's resident memory and CPU (found by its executable path, with
    # the PID it had), swap in use, thermal pressure (0 nominal, 1 moderate, 2 heavy, 3+ throttling hard),
    # and the CPU seconds used so far by macOS's Metal shader compiler processes (shader compiles)
    ( echo "t,pid,rss_mb,cpu_pct,swap_used_mb,thermal_pressure,shader_compiler_cpu_s"
      start=$(date +%s)
      while pgrep -x RoR2 >/dev/null; do
          ps -axo pid=,rss=,%cpu=,comm= | awk -v t=$(( $(date +%s) - start )) \
              -v swap="$(sysctl -n vm.swapusage | awk '{ gsub(/M/, "", $6); print $6 }')" \
              -v lim="$(thermal)" -v mtl="$(compiler_cpu)" \
              '/\/Contents\/MacOS\/RoR2$/ { printf "%d,%s,%.0f,%s,%s,%s,%s\n", t, $1, $2 / 1024, $3, swap, lim, mtl }'
          sleep 2
      done ) > "$RUN/system.csv" &
    SAMPLER=$!

    if [ -n "$TRACE" ] && [ "$r" = 1 ]; then
        # Start the trace when the first stage's recording window opens
        for _ in $(seq 1 "$TIMEOUT"); do
            [ -f "$RUN/recording-1" ] && break
            kill -0 "$PID" 2>/dev/null || break; sleep 1
        done
        # Stop before the game quits at the end of the window: a trace whose target exits mid-recording
        # is never finalized. A Metal System Trace grows by about 150 MB per second, so it is kept short.
        TSECS=$(( SECS > 10 ? SECS - 5 : SECS )); [ "$TRACE" != time ] && [ "$TSECS" -gt 15 ] && TSECS=15
        echo "   recording an Instruments trace ($TEMPLATE, ${TSECS}s)"
        # (bounded: a permission dialog for Instruments must not stall an unattended run)
        # xctrace leaves its raw kernel recording (2-10 GB each) in the per-user temp folder: remove the
        # ones this recording created, or a few traces fill the internal disk
        KT="$(getconf DARWIN_USER_TEMP_DIR)"; KT_BEFORE="$(find "$KT" -maxdepth 1 -name 'instruments*.ktrace' 2>/dev/null)"
        timeout $((TSECS + 120)) xcrun xctrace record --template "$TEMPLATE" ${EXTRA_INSTR[@]+"${EXTRA_INSTR[@]}"} --attach "$PID" --time-limit "${TSECS}s" \
            --output "$RUN/$TRACE-$FIRST.trace" > "$RUN/xctrace.log" 2>&1 || echo "   xctrace failed (see $RUN/xctrace.log)"
        find "$KT" -maxdepth 1 -name 'instruments*.ktrace' 2>/dev/null | while read -r f; do
            printf '%s\n' "$KT_BEFORE" | grep -qxF "$f" || rm -f "$f"
        done
        # Unity's player is stripped; its symbols ship in the Mac Build Support installer (UnityPlayer.dSYM,
        # kept in lib/unity/symbols by tools/extract-unity-player.sh). Symbolicate after the game quits.
        SYMS="$REPO/lib/unity/symbols"
        [ -d "$SYMS" ] && [ -d "$RUN/$TRACE-$FIRST.trace" ] && SYMBOLICATE="$RUN/$TRACE-$FIRST.trace"
    fi

    waited=0
    while kill -0 "$PID" 2>/dev/null && [ "$waited" -lt "$TIMEOUT" ]; do sleep 2; waited=$((waited + 2)); done
    if kill -0 "$PID" 2>/dev/null; then
        echo "   timed out after ${TIMEOUT}s; stopping the game"
        osascript -e "tell application \"$APP\" to quit" >/dev/null 2>&1 || true; sleep 10; kill "$PID" 2>/dev/null || true
    fi
    wait "$SAMPLER" 2>/dev/null || true
    { kill "$LOGPID" && wait "$LOGPID"; } 2>/dev/null || true
    cp "$PLAYER_LOG" "$RUN/Player.log" 2>/dev/null || true
    [ ${#CLOUD_CFGS[@]} -gt 0 ] && cp "${CLOUD_CFGS[0]}" "$RUN/cloud-config.cfg.after"   # as the game left it (restored below)
    [ -f "$RUN/done" ] || echo "   WARNING: run $r did not finish (see $RUN/Player.log)"
    [ -n "$PID" ] && [ -f "/tmp/perf-$PID.map" ] && mv "/tmp/perf-$PID.map" "$RUN/jitmap.txt"
    if [ -n "${SYMBOLICATE:-}" ]; then
        echo "   symbolicating the trace with $SYMS"
        xcrun xctrace symbolicate --input "$SYMBOLICATE" --dsym "$SYMS" > "$RUN/symbolicate.log" 2>&1 \
            || echo "   symbolication failed (see $RUN/symbolicate.log)"
        SYMBOLICATE=""
    fi
    [ "$WORK" = "$OUT" ] || { ditto "$RUN" "$OUT/run-$r" && rm -rf "${RUN:?}"; }
    restore
    sleep 5
done

"$REPO/.venv/bin/python" -I "$REPO/tools/bench-report.py" "$OUT"
