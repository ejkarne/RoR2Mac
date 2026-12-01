// Repeatable benchmark for the macOS port (diagnostic builds only; driven by tools/bench.sh).
//
//   -autopilot "bench stage=<first> stages=<a,b,...> warm=<s> secs=<s> out=<dir> [set=<cvar>=<v>,...] [chunks=<n>] [shots] [cmds=<!helper+args;...>] [keep]"
//
// MacDiag's autopilot starts a singleplayer run on the first stage. For each stage MacBench then makes
// the player invulnerable, waits `warm` seconds (spawn, first-use shader and asset loading), records
// every frame for `secs` seconds, writes <out>/frames-<n>-<stage>.csv, and moves on to the next stage.
// At the start it writes <out>/runtime.txt: the rendering, GC, display and hardware state the
// numbers depend on. When done it writes <out>/done and quits (unless `keep`).
//
// Per-frame columns: dt_ms (Time.unscaledDeltaTime), gc (gen-0 collections that frame), focused,
// and every Unity profiler marker/counter below that this player actually exposes (see runtime.txt).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.SceneManagement;

public class MacBench : MonoBehaviour
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    static readonly string[] NotStages = { "title", "lobby", "loadingbasic", "splash", "intro", "logbook", "" };
    // Settings the numbers depend on (the Mac-local ones from MacSettings, plus a few shared ones)
    static readonly string[] SettingKeys = {
        "resolution", "window_mode", "resolution_scale", "vsync_count", "fps_max", "master_texture_limit",
        "anisotropic_filtering", "shadow_resolution", "shadow_cascades", "shadow_distance", "r_shadows",
        "r_softparticles", "r_lod_bias", "r_lod_max", "r_foliagewind", "pp_aa", "pp_ao", "pp_bloom",
        "pp_motionblur", "vfxbudget_particle_cost_bias",
    };

    struct Probe { public string name; public ProfilerRecorder rec; }

    string outDir;
    string[] stages;
    float warm = 20, secs = 60;
    bool keep, shots;
    string cmds;
    int shotFrame;
    int stageIndex;
    string phase = "wait-stage", recScene, pendingScene;
    float phaseEnd;
    readonly List<Probe> probes = new List<Probe>();
    readonly StringBuilder csv = new StringBuilder();
    readonly FrameTiming[] timing = new FrameTiming[1];
    int frame, lastGc, unfocused;
    float recStart;

    static MacBench instance;

    // RoR2 recreates the object MacDiag lives on at every scene load, so the benchmark keeps its own
    // object across scenes, and only one is ever made.
    public static void Launch(GameObject host, string mode)
    {
        if (instance != null) return;
        // chunks=<n>: Shader.maximumChunksOverride for this run. This runs at the start of
        // RoR2Application.Awake, the same point where RoR2_MAC_SHADER_CHUNKS sets it in a normal build.
        int chunks;
        if (int.TryParse(Opt(mode, "chunks") ?? "", NumberStyles.Integer, Inv, out chunks))
            Shader.maximumChunksOverride = chunks;
        var go = new GameObject("MacBench");
        DontDestroyOnLoad(go);
        instance = go.AddComponent<MacBench>();
        instance.Init(mode);
    }

    static void Log(string s) { Debug.Log("[MacBench] " + s); }

    static string Opt(string mode, string key)
    {
        var m = System.Text.RegularExpressions.Regex.Match(mode, @"(?:^|\s)" + key + @"=(\S+)");
        return m.Success ? m.Groups[1].Value : null;
    }

    void Init(string mode)
    {
        outDir = Opt(mode, "out") ?? "/tmp/ror2-bench";
        stages = (Opt(mode, "stages") ?? Opt(mode, "stage") ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
        float.TryParse(Opt(mode, "warm") ?? "20", NumberStyles.Float, Inv, out warm);
        float.TryParse(Opt(mode, "secs") ?? "60", NumberStyles.Float, Inv, out secs);
        keep = System.Text.RegularExpressions.Regex.IsMatch(mode, @"(?:^|\s)keep(?:\s|$)");
        shots = System.Text.RegularExpressions.Regex.IsMatch(mode, @"(?:^|\s)shots(?:\s|$)");
        cmds = Opt(mode, "cmds");
        Directory.CreateDirectory(outDir);
        Log("mode: " + mode);
        StartProbes();
        File.WriteAllText(Path.Combine(outDir, "runtime.txt"), RuntimeInfo());
        var set = Opt(mode, "set");
        if (set != null) StartCoroutine(ApplySettings(set));
    }

    // Unity profiler markers (ns per frame) and counters. Many are compiled out of release players:
    // only the ones that report Valid are recorded, and runtime.txt lists which.
    void StartProbes()
    {
        var wanted = new[] {
            new { c = ProfilerCategory.Internal, n = "PlayerLoop" },
            new { c = ProfilerCategory.Internal, n = "Main Thread" },
            new { c = ProfilerCategory.Render, n = "Gfx.WaitForPresentOnGfxThread" },
            new { c = ProfilerCategory.Render, n = "Gfx.PresentFrame" },
            new { c = ProfilerCategory.Render, n = "Render Thread" },
            // Where the main thread waits (item 09): for the render thread, the GPU/drawable, or a frame cap
            new { c = ProfilerCategory.Render, n = "Gfx.WaitForRenderThread" },
            new { c = ProfilerCategory.Render, n = "Gfx.WaitForGfxCommandsFromMainThread" },
            new { c = ProfilerCategory.Internal, n = "Semaphore.WaitForSignal" },
            new { c = ProfilerCategory.Internal, n = "WaitForTargetFPS" },
            new { c = ProfilerCategory.Internal, n = "PostLateUpdate.FinishFrameRendering" },
            new { c = ProfilerCategory.Internal, n = "PostLateUpdate.PresentAfterDraw" },
            new { c = ProfilerCategory.Internal, n = "Update.ScriptRunBehaviourUpdate" },
            new { c = ProfilerCategory.Internal, n = "FixedUpdate.PhysicsFixedUpdate" },
            new { c = ProfilerCategory.Scripts, n = "BehaviourUpdate" },
            new { c = ProfilerCategory.Physics, n = "Physics.Simulate" },
            new { c = ProfilerCategory.Memory, n = "GC.Collect" },
            new { c = ProfilerCategory.Memory, n = "GC Allocated In Frame" },
            new { c = ProfilerCategory.Memory, n = "GC Used Memory" },
            new { c = ProfilerCategory.Memory, n = "System Used Memory" },
            new { c = ProfilerCategory.Render, n = "Draw Calls Count" },
            new { c = ProfilerCategory.Render, n = "SetPass Calls Count" },
        };
        foreach (var w in wanted)
        {
            try
            {
                var r = ProfilerRecorder.StartNew(w.c, w.n, 1);
                if (r.Valid) probes.Add(new Probe { name = w.n, rec = r });
                else r.Dispose();
            }
            catch (Exception e) { Log("probe " + w.n + ": " + e.Message); }
        }
        Log("probes: " + string.Join(", ", probes.Select(p => p.name).ToArray()));
    }

    void OnDestroy() { foreach (var p in probes) p.rec.Dispose(); }

    IEnumerator ApplySettings(string set)
    {
        // Wait until the game (and MacSettings) has applied the saved settings, then override them
        while (Cvar("vsync_count") == null || SceneManager.GetActiveScene().name != "title") yield return new WaitForSeconds(1);
        yield return new WaitForSeconds(3);
        foreach (var kv in set.Split(','))
        {
            int eq = kv.IndexOf('=');
            if (eq <= 0) continue;
            string key = kv.Substring(0, eq), val = kv.Substring(eq + 1);
            Submit(key + " " + val);
            if (Cvar(key) != val) SetCvar(key, val);  // e.g. override_run_seed is cheat-protected in the console
        }
        Log("settings overridden: " + set);
    }

    void Update()
    {
        float now = Time.realtimeSinceStartup;
        string scene = SceneManager.GetActiveScene().name;
        try
        {
            switch (phase)
            {
                case "wait-stage":
                    if (Array.IndexOf(NotStages, scene) >= 0 || LocalBody() == null) break;
                    if (stageIndex < stages.Length && scene != stages[stageIndex])
                    {
                        // The run picks its own first stage (run_scene_override needs cheats): go to the wanted one
                        if (scene != pendingScene) { pendingScene = scene; ChangeScene(stages[stageIndex]); }
                        break;
                    }
                    SetGod();
                    Log("stage " + scene + ": warming up " + warm + "s");
                    if (cmds != null)   // cmds=<!helper args;...> ('+' for spaces): MacDiag helpers for A/B experiments
                        foreach (var c in cmds.Split(';'))
                        {
                            var parts = c.TrimStart('!').Split('+');
                            Log("cmd: " + string.Join(" ", parts));
                            try { MacDiag.Helper(parts); } catch (Exception e) { Log("cmd failed: " + e); }
                        }
                    phase = "warm"; phaseEnd = now + warm;
                    break;
                case "warm":
                    if (now < phaseEnd) break;
                    SetGod();   // in case the body was replaced
                    BeginRecord(scene, now);
                    phase = "record"; phaseEnd = now + secs;
                    break;
                case "record":
                    RecordFrame(now);
                    if (scene != recScene) { Log("scene changed during recording: " + scene); EndRecord(); NextStage(); break; }
                    if (now >= phaseEnd) { EndRecord(); if (shots) { Time.timeScale = 0f; shotFrame = 0; phase = "shot"; } else NextStage(); }
                    break;
                case "shot":
                    // Game time frozen: a few frames later save the frame, so two builds can be compared on
                    // the same view (fixed run seed) with tools/bench-imgdiff.py
                    shotFrame++;
                    if (shotFrame == 8) ScreenCapture.CaptureScreenshot(Path.Combine(outDir, string.Format("shot-{0}-{1}.png", stageIndex + 1, recScene)));
                    if (shotFrame >= 20) { Time.timeScale = 1f; NextStage(); }
                    break;
            }
        }
        catch (Exception e) { Log("error in " + phase + ": " + e); Finish(); }
    }

    // Where the camera is when recording starts: runs are only comparable when this matches
    // (a fixed run seed, override_run_seed, gives the same spawn point)
    static string View()
    {
        var cam = Camera.main;
        if (cam == null) return "camera=none\n";
        var p = cam.transform.position; var r = cam.transform.eulerAngles;
        return string.Format(Inv, "camera_position={0:F1},{1:F1},{2:F1}\ncamera_rotation={3:F1},{4:F1},{5:F1}\n", p.x, p.y, p.z, r.x, r.y, r.z);
    }

    void BeginRecord(string scene, float now)
    {
        recScene = scene; recStart = now; frame = 0; unfocused = 0;
        lastGc = GC.CollectionCount(0);
        csv.Length = 0;
        csv.Append("frame,t,dt_ms,gc,focused");
        foreach (var p in probes) csv.Append(',').Append(p.name.Replace(' ', '_').Replace('.', '_'));
        csv.Append(",FrameTiming_CPU,FrameTiming_GPU\n");   // FrameTimingManager, ms (0 where unsupported)
        File.AppendAllText(Path.Combine(outDir, "runtime.txt"), "\n# stage " + scene + " (" + (stageIndex + 1) + ")\n" +
            "record_start_local=" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", Inv) + "\n" + View() + Settings());
        File.WriteAllText(Path.Combine(outDir, "recording-" + (stageIndex + 1)), scene + "\n");   // tools/bench.sh starts traces on this
        Log("record start " + scene + " " + secs + "s");
    }

    void RecordFrame(float now)
    {
        int gc = GC.CollectionCount(0);
        bool focused = Application.isFocused;
        if (!focused) unfocused++;
        csv.Append(frame++).Append(',').Append((now - recStart).ToString("F4", Inv)).Append(',')
           .Append((Time.unscaledDeltaTime * 1000f).ToString("F3", Inv)).Append(',').Append(gc - lastGc).Append(',').Append(focused ? 1 : 0);
        lastGc = gc;
        foreach (var p in probes) csv.Append(',').Append(p.rec.LastValue);
        // GPU time per frame, the direct CPU-vs-GPU answer, when the player measures it
        if (FrameTimingManager.GetLatestTimings(1, timing) == 1)
            csv.Append(',').Append(timing[0].cpuFrameTime.ToString("F3", Inv)).Append(',').Append(timing[0].gpuFrameTime.ToString("F3", Inv)).Append('\n');
        else
            csv.Append(",,\n");
        FrameTimingManager.CaptureFrameTimings();
    }

    void EndRecord()
    {
        var path = Path.Combine(outDir, string.Format("frames-{0}-{1}.csv", stageIndex + 1, recScene));
        File.WriteAllText(path, csv.ToString());
        Log(string.Format("record end {0}: {1} frames, {2} unfocused -> {3}", recScene, frame, unfocused, path));
        if (unfocused > 0) Log("WARNING: the game lost focus during recording; macOS may have throttled it");
    }

    void NextStage()
    {
        stageIndex++;
        if (stageIndex >= stages.Length) { Finish(); return; }
        ChangeScene(stages[stageIndex]);
        phase = "wait-stage";
    }

    void Finish()
    {
        phase = "done";
        File.WriteAllText(Path.Combine(outDir, "done"), DateTime.UtcNow.ToString("o", Inv) + "\n");
        Log("finished");
        if (!keep) Application.Quit();
    }

    // ---- state the numbers depend on (review items 11, 12, 13) ------------------------------------
    static string RuntimeInfo()
    {
        var sb = new StringBuilder();
        Action<string, object> kv = (k, v) => sb.Append(k).Append('=').Append(v).Append('\n');
        kv("unity_version", Application.unityVersion);
        kv("game_version", Application.version);
        kv("device_model", SystemInfo.deviceModel);
        kv("cpu", SystemInfo.processorType);
        kv("cpu_count", SystemInfo.processorCount);
        kv("memory_mb", SystemInfo.systemMemorySize);
        kv("os", SystemInfo.operatingSystem);
        kv("gpu", SystemInfo.graphicsDeviceName);
        kv("gpu_memory_mb", SystemInfo.graphicsMemorySize);
        kv("graphics_api", SystemInfo.graphicsDeviceType + " " + SystemInfo.graphicsDeviceVersion);
        // Item 11: render thread / graphics jobs as the player actually runs them
        kv("rendering_threading_mode", SystemInfo.renderingThreadingMode);
        kv("graphics_multithreaded", SystemInfo.graphicsMultiThreaded);
        // Item 13: garbage collector
        kv("gc_mode", UnityEngine.Scripting.GarbageCollector.GCMode);
        kv("shader_maximum_chunks_override", Shader.maximumChunksOverride);
        kv("gc_incremental", UnityEngine.Scripting.GarbageCollector.isIncremental);
        kv("gc_incremental_slice_ns", UnityEngine.Scripting.GarbageCollector.incrementalTimeSliceNanoseconds);
        return sb.ToString();
    }

    static string Settings()
    {
        var sb = new StringBuilder();
        Action<string, object> kv = (k, v) => sb.Append(k).Append('=').Append(v).Append('\n');
        // Item 12: presentation
        kv("screen", Screen.width + "x" + Screen.height);
        kv("fullscreen_mode", Screen.fullScreenMode);
        kv("display_refresh_hz", Screen.currentResolution.refreshRate);
        kv("vsync_count", QualitySettings.vSyncCount);
        kv("target_frame_rate", Application.targetFrameRate);
        kv("focused", Application.isFocused);
        kv("run_in_background", Application.runInBackground);
        kv("quality_level", QualitySettings.GetQualityLevel());
        kv("texture_mip_limit", QualitySettings.masterTextureLimit);
        kv("mono_heap_mb", (UnityEngine.Profiling.Profiler.GetMonoHeapSizeLong() / 1048576.0).ToString("F0", Inv));
        kv("gfx_driver_mb", (UnityEngine.Profiling.Profiler.GetAllocatedMemoryForGraphicsDriver() / 1048576.0).ToString("F0", Inv));
        foreach (var k in SettingKeys) kv("cvar." + k, Cvar(k) ?? "?");
        return sb.ToString();
    }

    // ---- game access (reflection, like MacDiag, so nothing here depends on RoR2's compile-time API) ----
    static Assembly Asm(string name) { return AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == name); }

    static object Member(object o, Type t, string name)
    {
        var f = BindingFlags.Public | BindingFlags.NonPublic | (o == null ? BindingFlags.Static : BindingFlags.Instance);
        var p = t.GetProperty(name, f);
        if (p != null) return p.GetValue(o, null);
        var fi = t.GetField(name, f);
        return fi != null ? fi.GetValue(o) : null;
    }

    static string Cvar(string key)
    {
        var con = Member(null, Asm("RoR2").GetType("RoR2.Console"), "instance");
        if (con == null) return null;
        var cv = con.GetType().GetMethod("FindConVar").Invoke(con, new object[] { key });
        return cv == null ? null : (string)cv.GetType().GetMethod("GetString").Invoke(cv, null);
    }

    static void SetCvar(string key, string val)
    {
        var con = Member(null, Asm("RoR2").GetType("RoR2.Console"), "instance");
        var cv = con == null ? null : con.GetType().GetMethod("FindConVar").Invoke(con, new object[] { key });
        if (cv == null) { Log("no convar " + key); return; }
        cv.GetType().GetMethod("SetString").Invoke(cv, new object[] { val });
        Log("set " + key + " = " + Cvar(key) + " (directly)");
    }

    static void Submit(string cmd)
    {
        var con = Member(null, Asm("RoR2").GetType("RoR2.Console"), "instance");
        var m = con.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .First(x => x.Name == "SubmitCmd" && x.GetParameters().Length >= 2 && x.GetParameters()[1].ParameterType == typeof(string));
        var args = new object[m.GetParameters().Length];
        args[1] = cmd;
        for (int i = 2; i < args.Length; i++) args[i] = m.GetParameters()[i].ParameterType == typeof(bool) ? (object)false : null;
        m.Invoke(con, args);
        Log("submitted: " + cmd);
    }

    static Component LocalBody()
    {
        var users = Member(null, Asm("RoR2").GetType("RoR2.LocalUserManager"), "readOnlyLocalUsersList") as IEnumerable;
        if (users == null) return null;
        foreach (var u in users) return Member(u, u.GetType(), "cachedBody") as Component;
        return null;
    }

    static void SetGod()
    {
        var body = LocalBody();
        var hc = body ? body.GetComponent(Asm("RoR2").GetType("RoR2.HealthComponent")) : null;
        if (hc != null) hc.GetType().GetProperty("godMode").SetValue(hc, true, null);
    }

    static void ChangeScene(string scene)
    {
        var nms = Member(null, Asm("RoR2").GetType("RoR2.Networking.NetworkManagerSystem"), "singleton");
        nms.GetType().GetMethod("ServerChangeScene", new[] { typeof(string) }).Invoke(nms, new object[] { scene });
        Log("changing to " + scene);
    }
}
