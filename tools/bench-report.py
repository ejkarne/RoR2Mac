#!/usr/bin/env python3
"""Summarize a tools/bench.sh result folder: per stage and run, then across repeats.

    tools/bench-report.py <.work/bench/<run folder>>

Writes summary.md and summary.json next to the runs and prints summary.md.

Definitions:
- fps: frames / total frame time over the recording window (frames the game rendered; with VSync on
  and a 60 Hz screen, at most 60 of them are shown).
- p50/p95/p99/max: frame-time percentiles (nearest rank).
- 1% low: 1000 / mean of the slowest 1% of frame times (not the p99 frame time).
- hitches: frames over 16.7 / 33.3 / 50 ms, also per minute.
- gc: gen-0 collections during the window; gc_frame_ms is the mean frame time of frames in which a
  collection happened, against other_frame_ms for the rest.
- Profiler columns are means per frame in ms (markers) or MB (memory counters), when the player
  exposes them. wait_present_share = Gfx.WaitForPresentOnGfxThread / frame time: the share of the
  frame the main thread spent waiting for the render thread / GPU / display (a coarse CPU-vs-GPU
  hint for item 09, not a replacement for an Instruments trace). FrameTiming_CPU/GPU are Unity's
  FrameTimingManager times in ms; gpu_share = GPU time / frame time (near 1: the GPU is the limit).
- Across repeats: mean and sample standard deviation; cv = sd / mean. Differences between two
  benchmarks smaller than about 2 x sd are within run-to-run noise.
"""
import csv
import glob
import json
import math
import os
import re
import statistics
import sys

MEMORY_COLS = ("GC_Used_Memory", "System_Used_Memory", "GC_Allocated_In_Frame")
COUNT_COLS = ("Draw_Calls_Count", "SetPass_Calls_Count")


def pct(sorted_vals, p):
    if not sorted_vals:
        return float("nan")
    i = min(len(sorted_vals) - 1, max(0, int(math.ceil(p / 100.0 * len(sorted_vals))) - 1))
    return sorted_vals[i]


def frames_stats(path):
    with open(path) as f:
        rows = list(csv.DictReader(f))
    if not rows:
        return None
    dt = [float(r["dt_ms"]) for r in rows]
    s = sorted(dt)
    total = sum(dt)
    n1 = max(1, len(s) // 100)
    gc_frames = [float(r["dt_ms"]) for r in rows if int(r["gc"]) > 0]
    other = [float(r["dt_ms"]) for r in rows if int(r["gc"]) == 0]
    minutes = total / 60000.0
    out = {
        "frames": len(dt),
        "seconds": round(total / 1000.0, 1),
        "fps": round(len(dt) / (total / 1000.0), 1),
        "p50_ms": round(pct(s, 50), 2), "p95_ms": round(pct(s, 95), 2),
        "p99_ms": round(pct(s, 99), 2), "max_ms": round(s[-1], 1),
        "low1_fps": round(1000.0 / statistics.mean(s[-n1:]), 1),
        "hitch_16": sum(1 for x in dt if x > 16.7), "hitch_33": sum(1 for x in dt if x > 33.3),
        "hitch_50": sum(1 for x in dt if x > 50.0),
        "hitch_33_per_min": round(sum(1 for x in dt if x > 33.3) / minutes, 1) if minutes else None,
        "gc": sum(int(r["gc"]) for r in rows),
        "gc_frame_ms": round(statistics.mean(gc_frames), 2) if gc_frames else None,
        "other_frame_ms": round(statistics.mean(other), 2) if other else None,
        "unfocused_frames": sum(1 for r in rows if r["focused"] == "0"),
    }
    # 5-second windows: the time series behind the averages (warm-up effects, thermal drift)
    windows, w, acc, cnt = [], 0, 0.0, 0
    for x in dt:
        acc += x; cnt += 1
        if acc >= 5000:
            windows.append(round(cnt / (acc / 1000.0), 1)); acc, cnt = 0.0, 0
    out["fps_5s_windows"] = windows
    for col in rows[0]:
        if col in ("frame", "t", "dt_ms", "gc", "focused"):
            continue
        vals = [float(r[col]) for r in rows if r[col] not in ("", None)]
        if not vals or not any(vals):
            continue
        if col in MEMORY_COLS:
            out[col + "_mb"] = round(statistics.mean(vals) / 1048576.0, 2 if col == "GC_Allocated_In_Frame" else 0)
        elif col.startswith("FrameTiming_"):  # FrameTimingManager, already ms
            out[col + "_ms"] = round(statistics.mean(vals), 2)
        elif col in COUNT_COLS:
            out[col] = round(statistics.mean(vals))
        else:  # markers: ns per frame
            out[col + "_ms"] = round(statistics.mean(vals) / 1e6, 2)
    if "Gfx_WaitForPresentOnGfxThread_ms" in out:
        out["wait_present_share"] = round(out["Gfx_WaitForPresentOnGfxThread_ms"] / (total / len(dt)), 2)
    if "FrameTiming_GPU_ms" in out:
        out["gpu_share"] = round(out["FrameTiming_GPU_ms"] / (total / len(dt)), 2)
    return out


def system_stats(path):
    if not os.path.exists(path):
        return {}
    with open(path) as f:
        rows = list(csv.DictReader(f))
    if not rows:
        return {}
    num = lambda k: [float(r[k]) for r in rows if r.get(k) not in ("", None)]
    out = {}
    if "pid" in rows[0]:
        out["pids"] = sorted(set(r["pid"] for r in rows))
    if num("rss_mb"): out["peak_rss_mb"] = int(max(num("rss_mb")))
    if num("swap_used_mb"): out["swap_used_mb_max"] = int(max(num("swap_used_mb")))
    if num("swap_used_mb"): out["swap_growth_mb"] = int(max(num("swap_used_mb")) - num("swap_used_mb")[0])
    if num("shader_compiler_cpu_s"):
        sc = num("shader_compiler_cpu_s")
        out["shader_compiler_cpu_s"] = round(max(sc) - sc[0], 1)  # may drop when a compiler process exits
    if num("thermal_pressure"):
        tp = num("thermal_pressure")
        out["thermal_max"] = int(max(tp))
        out["thermal_elevated_share"] = round(sum(1 for x in tp if x > 0) / len(tp), 2)
    return out


def game_mode(path, at=None):
    """Game Mode states reported by gamepolicyd ("Game mode status is now on", ...), in order without
    repeats, and the status when recording started (`at`, local "YYYY-MM-DD HH:MM:SS.fff")."""
    if not os.path.exists(path):
        return "unknown"
    states, status_at = [], None
    for line in open(path, errors="replace"):
        m = re.search(r"gamepolicyd.*Game mode (status )?is now (\w+)", line)
        if not m:
            continue
        if not states or states[-1] != m.group(2):
            states.append(m.group(2))
        if m.group(1) and at and line[:23] <= at:
            status_at = m.group(2)
    seq = " > ".join(states) if states else "no Game Mode messages"
    return ("%s while recording (%s)" % (status_at, seq)) if at else seq


def runtime(path):
    out = {}
    if os.path.exists(path):
        for line in open(path):
            if "=" in line and not line.startswith("#"):
                k, v = line.rstrip("\n").split("=", 1)
                out.setdefault(k, v)
    return out


def record_starts(run):
    """Seconds from launch until each stage's recording began: boot, title, stage load and warm-up
    (cold vs warm shader cache)."""
    import datetime
    try:
        t0 = datetime.datetime.strptime(open(os.path.join(run, "launched")).read().strip(), "%Y-%m-%d %H:%M:%S")
        out = []
        for line in open(os.path.join(run, "runtime.txt")):
            if line.startswith("record_start_local="):
                t = datetime.datetime.strptime(line.split("=", 1)[1].strip(), "%Y-%m-%d %H:%M:%S.%f")
                out.append(round((t - t0).total_seconds(), 1))
        return out
    except (OSError, ValueError):
        return []


def agg(vals):
    vals = [v for v in vals if v is not None and not (isinstance(v, float) and math.isnan(v))]
    if not vals:
        return None
    m = statistics.mean(vals)
    sd = statistics.stdev(vals) if len(vals) > 1 else 0.0
    return {"mean": round(m, 1), "sd": round(sd, 1), "cv": round(sd / m, 3) if m else None, "n": len(vals)}


def main():
    root = sys.argv[1]
    runs = sorted(glob.glob(os.path.join(root, "run-*")), key=lambda p: int(p.rsplit("-", 1)[1]))
    result = {"env": runtime(os.path.join(root, "env.txt")), "runs": []}
    by_stage = {}
    for run in runs:
        r = {"run": os.path.basename(run), "finished": os.path.exists(os.path.join(run, "done")),
             "runtime": runtime(os.path.join(run, "runtime.txt")), "system": system_stats(os.path.join(run, "system.csv")),
             "stages": {}}
        r["record_starts_s"] = record_starts(run)
        r["game_mode"] = game_mode(os.path.join(run, "gamemode.log"), r["runtime"].get("record_start_local"))
        for fpath in sorted(glob.glob(os.path.join(run, "frames-*.csv"))):
            stage = re.match(r"frames-\d+-(.+)\.csv", os.path.basename(fpath)).group(1)
            st = frames_stats(fpath)
            if st:
                r["stages"][stage] = st
                by_stage.setdefault(stage, []).append(st)
        result["runs"].append(r)
    result["across_runs"] = {
        stage: {k: agg([s.get(k) for s in sts]) for k in ("fps", "low1_fps", "p50_ms", "p95_ms", "p99_ms", "hitch_33_per_min", "gc")}
        for stage, sts in by_stage.items()}
    with open(os.path.join(root, "summary.json"), "w") as f:
        json.dump(result, f, indent=1)

    env, rt = result["env"], (result["runs"][0]["runtime"] if result["runs"] else {})
    md = ["# Benchmark %s" % os.path.basename(root.rstrip("/")), ""]
    md.append("%s, %s, %s GB, macOS %s, power %s, low power mode %s" % (
        env.get("model"), env.get("chip"), env.get("memory_gb"), env.get("macos"), env.get("power_source"), env.get("low_power_mode")))
    md.append("Build %s (game build %s), %s" % (env.get("app.source_commit"), env.get("app.steam_build_id"), env.get("args")))
    md.append("Rendering threading: %s; GC: %s, incremental %s (slice %s ns); %s at %s Hz, %s, VSync %s, frame cap %s" % (
        rt.get("rendering_threading_mode"), rt.get("gc_mode"), rt.get("gc_incremental"), rt.get("gc_incremental_slice_ns"),
        rt.get("screen"), rt.get("display_refresh_hz"), rt.get("fullscreen_mode"), rt.get("vsync_count"), rt.get("cvar.fps_max")))
    md.append("")
    md.append("| run | stage | fps | 1% low | p50 | p95 | p99 | max ms | >33ms/min | GC | GC frame / other ms | wait-present | GPU share | peak RSS | swap +MB | thermal max (share >0) | Game Mode | unfocused |")
    md.append("|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|")
    for r in result["runs"]:
        for stage, s in r["stages"].items():
            md.append("| %s | %s | %s | %s | %s | %s | %s | %s | %s | %s | %s / %s | %s | %s | %s | %s | %s | %s | %s |" % (
                r["run"][4:], stage, s["fps"], s["low1_fps"], s["p50_ms"], s["p95_ms"], s["p99_ms"], s["max_ms"],
                s["hitch_33_per_min"], s["gc"], s["gc_frame_ms"], s["other_frame_ms"], s.get("wait_present_share", "-"), s.get("gpu_share", "-"),
                r["system"].get("peak_rss_mb", "-"), r["system"].get("swap_growth_mb", "-"),
                "%s (%s)" % (r["system"]["thermal_max"], r["system"]["thermal_elevated_share"]) if "thermal_max" in r["system"] else "-", r["game_mode"], s["unfocused_frames"]))
        extra = []
        if r["record_starts_s"]: extra.append("recording started %s s after launch" % " / ".join(map(str, r["record_starts_s"])))
        if "shader_compiler_cpu_s" in r["system"]: extra.append("shader compiler CPU %s s" % r["system"]["shader_compiler_cpu_s"])
        if extra: md.append("| %s | (%s) | | | | | | | | | | | | | | | | |" % (r["run"][4:], "; ".join(extra)))
        if not r["finished"]:
            md.append("| %s | (did not finish) | | | | | | | | | | | | | | | | |" % r["run"][4:])
    md.append("")
    md.append("Across runs (mean ± sd, cv):")
    md.append("")
    for stage, a in result["across_runs"].items():
        parts = ["%s %s ± %s (cv %s)" % (k, v["mean"], v["sd"], v["cv"]) for k, v in a.items() if v]
        md.append("- **%s**: %s" % (stage, "; ".join(parts)))
    probes = [k for k in (result["runs"][0]["stages"].values().__iter__().__next__() if result["runs"] and result["runs"][0]["stages"] else {})
              if k.endswith("_ms") and k[0].isupper()]
    if probes:
        md.append("")
        md.append("Profiler means per frame (run 1): " + ", ".join(
            "%s %s" % (k, v) for st in list(result["runs"][0]["stages"].values())[:1] for k, v in st.items()
            if (k.endswith("_ms") and k[0].isupper()) or k.endswith("_mb") or k in COUNT_COLS))
    text = "\n".join(md) + "\n"
    with open(os.path.join(root, "summary.md"), "w") as f:
        f.write(text)
    print(text)


if __name__ == "__main__":
    main()
