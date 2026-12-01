// Optional in-game diagnostic for the macOS port (built with RoR2_MAC_DIAG=1).
// - Logs startup state, frame-time statistics and input status to Player.log ("[MacDiag]").
// - Autopilot (when /tmp/ror2-autopilot exists): starts a singleplayer run through the game's
//   own console commands and grabs frames to /tmp/ror2-run-*.png, so a build can be verified
//   without anyone at the keyboard.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;
using UnityEngine.SceneManagement;

public class MacDiag : MonoBehaviour
{
    // Called from RoR2Application.Awake via a build-time IL patch.
    public static void Boot(GameObject host)
    {
        if (host.GetComponent<MacDiag>() == null) host.AddComponent<MacDiag>();
        // RoR2_MAC_JITMAP=1: write /tmp/perf-<pid>.map so CPU profiles name game-script frames
        // (=early: native-stubs/macjitmap.c, preloaded, already writes it from Mono's start; only fall back)
        var jm = Environment.GetEnvironmentVariable("RoR2_MAC_JITMAP");
        if ((jm == "1" || jm == "early") && !jitmapStarted)
        {
            jitmapStarted = true;
            var path = "/tmp/perf-" + System.Diagnostics.Process.GetCurrentProcess().Id + ".map";
            if (jm == "early" && System.IO.File.Exists(path)) Log("jitmap: " + path + " (preloaded, from Mono's start)");
            else Log("jitmap: " + path + " -> " + ror2mac_jitmap_start(path));
        }
    }
    static bool jitmapStarted;
    static float lightCull; static bool lightCullRunning;
    static IEnumerator LightCull()
    {
        var off = new List<Light>();
        while (lightCull > 0)
        {
            var cam = Camera.main;
            if (cam != null)
            {
                var p = cam.transform.position;
                foreach (var l in FindObjectsOfType<Light>())
                    if (l.type != LightType.Directional && l.enabled && (l.transform.position - p).sqrMagnitude > lightCull * lightCull) { l.enabled = false; off.Add(l); }
                for (int i = off.Count - 1; i >= 0; i--)
                    if (off[i] == null) off.RemoveAt(i);
                    else if ((off[i].transform.position - p).sqrMagnitude <= lightCull * lightCull) { off[i].enabled = true; off.RemoveAt(i); }
            }
            yield return null;
        }
        foreach (var l in off) if (l != null) l.enabled = true;
        lightCullRunning = false;
    }

    [System.Runtime.InteropServices.DllImport("macupscale")] static extern int ror2mac_jitmap_start(string path);

    static void Log(string s) { Debug.Log("[MacDiag] " + s); }

    static string Arg(string name)
    {
        var args = Environment.GetCommandLineArgs();
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    string apMode, cmdPath;

    readonly List<float> frameTimes = new List<float>();
    float statsNext, stateNext;
    bool autopilot;
    string apStage = "wait-title";
    float apAt;
    int grabs;
    int burstLeft;

    void DumpHud()
    {
        int n = 0;
        foreach (var g in FindObjectsOfType<UnityEngine.UI.Graphic>())
        {
            var path = g.transform.name; var tr = g.transform.parent;
            for (int d = 0; d < 4 && tr != null; d++, tr = tr.parent) path = tr.name + "/" + path;
            if (!(path.Contains("Health") || path.Contains("health"))) continue;
            var img = g as UnityEngine.UI.Image;
            var mat = g.materialForRendering;
            Log(string.Format("hud {0} type={1} active={2} color={3} shader={4} mat={5} sprite={6} fill={7} rect={8}",
                path, g.GetType().Name, g.isActiveAndEnabled, g.color, mat ? mat.shader.name : "null", mat ? mat.name : "null",
                img && img.sprite ? img.sprite.name : "-", img ? img.fillAmount.ToString() : "-", g.rectTransform.rect.size));
            if (mat && mat.shader.name == "UI/Healthbar")
            {
                Log(string.Format("  props fill=[{0},{1}] rect={2} st={3} color={4} tex={5}",
                    mat.GetFloat("_FillStart"), mat.GetFloat("_FillEnd"), mat.GetVector("_Rect"), mat.GetVector("_MainTex_ST"),
                    mat.GetColor("_Color"), mat.mainTexture ? mat.mainTexture.name + " " + mat.mainTexture.width : "null"));
                healthImages.Add(g);
            }
            if (++n > 40) break;
        }
    }
    readonly List<UnityEngine.UI.Graphic> healthImages = new List<UnityEngine.UI.Graphic>();

    void SwapHealthShader()
    {
        var ui = Shader.Find("UI/Default");
        foreach (var g in healthImages) { var m = new Material(ui); g.material = m; }
        Log("swapped " + healthImages.Count + " health images to UI/Default");
    }

    void Awake()
    {
        apMode = Arg("-autopilot") ?? (System.IO.File.Exists("/tmp/ror2-autopilot") ? System.IO.File.ReadAllText("/tmp/ror2-autopilot") : null);
        autopilot = apMode != null;
        cmdPath = Arg("-diagcmd") ?? "/tmp/ror2-cmd";
        Log("loaded; autopilot=" + autopilot + " cwd=" + Environment.CurrentDirectory);
        if (autopilot && apMode.StartsWith("bench")) MacBench.Launch(gameObject, apMode);   // tools/bench.sh
        Application.logMessageReceived += (msg, trace, type) => {
            if (type == LogType.Exception) Log("EXC: " + msg + "\n" + trace);
        };
    }

    void Update()
    {
        frameTimes.Add(Time.unscaledDeltaTime);
        float now = Time.realtimeSinceStartup;
        if (now >= statsNext) { statsNext = now + 5; LogStats(); }
        if (now >= stateNext) { stateNext = now + 30; LogState(); }
        if (inputLog) LogInput();
        if (autopilot) Autopilot(now);
        // Autopilot runs are unattended: make the test character invulnerable once it has spawned
        if (godPending && LocalBody() != null) { godPending = false; ToggleGod(); }
        if (now >= cmdNext) { cmdNext = now + 1; RunCommandFile(); }
        // Test keys (diagnostic builds only): F7 place a Warbanner, F8 god mode, F9 capture the frame
        try
        {
            if (Input.GetKeyDown(KeyCode.F8)) ToggleGod();
            if (Input.GetKeyDown(KeyCode.F9)) CaptureBug();
            if (Input.GetKeyDown(KeyCode.F7)) { Helper(new[] { "ward" }); Chat("<color=#ffd060>[Mac test] Warbanner placed (F7)</color>"); }
        }
        catch (Exception e) { Log("test key: " + e); }
    }

    int bugCaptures;
    bool godPending;

    static void Chat(string msg)
    {
        try { Asm("RoR2").GetType("RoR2.Chat").GetMethod("AddMessage", new[] { typeof(string) }).Invoke(null, new object[] { msg }); }
        catch (Exception) { }
    }

    static bool damageHooked;
    static void OnDiagClientDamage<T>(T msg)
    {
        var v = msg.GetType().GetField("victim").GetValue(msg) as GameObject;
        Log("client damage message: victim " + (v ? v.name : "-") + " damage " + msg.GetType().GetField("damage").GetValue(msg));
    }

    internal static Component LocalBodyForTools() { return LocalBody(); }
    static PropertyInfo localUsers, cachedBody;   // (cached: called every frame by MacDiagFire)
    static Component LocalBody()
    {
        if (localUsers == null)
            localUsers = Asm("RoR2").GetType("RoR2.LocalUserManager").GetProperty("readOnlyLocalUsersList", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        var users = localUsers != null ? localUsers.GetValue(null, null) : StaticGet(Asm("RoR2").GetType("RoR2.LocalUserManager"), "readOnlyLocalUsersList");
        foreach (var u in (IEnumerable)users)
        {
            if (cachedBody == null) cachedBody = u.GetType().GetProperty("cachedBody", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            return (cachedBody != null ? cachedBody.GetValue(u, null) : InstGet(u, "cachedBody")) as Component;
        }
        return null;
    }

    void ToggleGod()
    {
        var body = LocalBody();
        var hc = body ? body.GetComponent(Asm("RoR2").GetType("RoR2.HealthComponent")) : null;
        if (hc == null) { Chat("<color=#ff8080>[Mac test] No character yet</color>"); return; }
        var prop = hc.GetType().GetProperty("godMode");
        bool on = !(bool)prop.GetValue(hc, null);
        prop.SetValue(hc, on, null);
        Log("god mode " + (on ? "on" : "off"));
        Chat(on ? "<color=#80ff80>[Mac test] God mode ON (F8 to turn off)</color>" : "<color=#ffff80>[Mac test] God mode OFF</color>");
    }

    void CaptureBug()
    {
        int n = ++bugCaptures;
        var cam = Camera.main;
        Log(string.Format("BUG CAPTURE {0}: scene={1} camPos={2} camRot={3} screen={4}x{5} mode={6}", n, SceneManager.GetActiveScene().name,
            cam ? cam.transform.position.ToString() : "-", cam ? cam.transform.eulerAngles.ToString() : "-", Screen.width, Screen.height, Screen.fullScreenMode));
        ScreenCapture.CaptureScreenshot("/tmp/ror2-bug-" + n + ".png");
        Helper(new[] { "cam" });
        Helper(new[] { "cmdbufs" });
        StartCoroutine(DumpDepth("/tmp/ror2-bug-" + n + "-depth.png"));
        Chat("<color=#80c0ff>[Mac test] Captured #" + n + ". Hold still a moment.</color>");
    }

    float cmdNext;

    // Console lines written to the command file (-diagcmd, default /tmp/ror2-cmd) are submitted once
    // and the file removed. Lines starting with '!' are diagnostic helpers (see Helper).
    void RunCommandFile()
    {
        instance = this;   // the live component (RoR2 may create and destroy a duplicate app object)
        var path = cmdPath;
        try
        {
            if (!System.IO.File.Exists(path)) return;
            var lines = System.IO.File.ReadAllLines(path);
            System.IO.File.Delete(path);
            foreach (var line in lines)
                if (line.Trim().Length > 0)
                    try { if (line.Trim().StartsWith("!")) Helper(line.Trim().Substring(1).Split(' ')); else Submit(line.Trim()); } catch (Exception e) { Log(line + " failed: " + (e.InnerException ?? e)); }
        }
        catch (Exception e) { Log("command file: " + e.Message); }
    }

    void LogStats()
    {
        if (frameTimes.Count == 0) return;
        var sorted = frameTimes.OrderBy(x => x).ToList();
        float avg = frameTimes.Average();
        float p99 = sorted[Mathf.Min(sorted.Count - 1, (int)(sorted.Count * 0.99f))];
        int hitches = frameTimes.Count(x => x > 0.0334f);
        Log(string.Format("perf scene={0} fps={1:F1} avg={2:F1}ms p99={3:F1}ms max={4:F1}ms hitches(>33ms)={5} frames={6} res={7}x{8} vsync={9} target={10}",
            SceneManager.GetActiveScene().name, 1f / avg, avg * 1000, p99 * 1000, sorted[sorted.Count - 1] * 1000, hitches,
            frameTimes.Count, Screen.width, Screen.height, QualitySettings.vSyncCount, Application.targetFrameRate));
        frameTimes.Clear();
    }

    [System.Runtime.InteropServices.DllImport("macupscale")] static extern int ror2mac_capture_begin(string path);
    [System.Runtime.InteropServices.DllImport("macupscale")] static extern void ror2mac_capture_end();
    [System.Runtime.InteropServices.DllImport("macupscale")] static extern IntPtr ror2mac_upscale_message();
    [System.Runtime.InteropServices.DllImport("macupscale")] static extern IntPtr ror2mac_depthwatch_event();
    [System.Runtime.InteropServices.DllImport("macupscale")] static extern void ror2mac_depthwatch_stats(int[] o);
    [System.Runtime.InteropServices.DllImport("macupscale")] static extern IntPtr ror2mac_depthwatch_labels();
    [System.Runtime.InteropServices.DllImport("macupscale")] static extern void ror2mac_passseq_arm(int n);
    [System.Runtime.InteropServices.DllImport("macupscale")] static extern IntPtr ror2mac_passseq_get();
    // !spin <pitch> <degrees per second> [seconds]: turn the player camera steadily (temporal upscaling tests)
    static bool quietPitch;
    static IEnumerator Spin(string pitch, float speed, float seconds)
    {
        Log("spin: " + speed + " deg/s for " + seconds + " s");
        float end = Time.unscaledTime + seconds;
        while (Time.unscaledTime < end)
        {
            quietPitch = true;
            try { Helper(new[] { "pitch", pitch, (speed * Time.unscaledDeltaTime).ToString(System.Globalization.CultureInfo.InvariantCulture) }); }
            finally { quietPitch = false; }
            yield return null;
        }
        Log("spin: done");
    }

    // !tilt <from pitch> <degrees per second> <seconds>: tilt the player camera steadily (motion vector tests)
    static IEnumerator Tilt(float from, float speed, float seconds)
    {
        Log("tilt: from " + from + " at " + speed + " deg/s for " + seconds + " s");
        float start = Time.unscaledTime;
        while (Time.unscaledTime < start + seconds)
        {
            quietPitch = true;
            try { Helper(new[] { "pitch", (from + speed * (Time.unscaledTime - start)).ToString(System.Globalization.CultureInfo.InvariantCulture) }); }
            finally { quietPitch = false; }
            yield return null;
        }
        Log("tilt: done");
    }

    static IEnumerator SceneDepth(string planes)
    {
        var all = Resources.FindObjectsOfTypeAll<Camera>().Where(c => c.isActiveAndEnabled).ToArray();
        var cam = all.FirstOrDefault(c => c.name == "Scene Camera") ?? all.FirstOrDefault(c => c.targetTexture == null && c.cameraType == CameraType.Game);
        if (cam == null) { Log("scenedepth: no scene camera among " + string.Join(", ", all.Select(c => c.name).ToArray())); yield break; }
        int w = cam.pixelWidth, h = cam.pixelHeight;
        var ids = new[] { UnityEngine.Rendering.BuiltinRenderTextureType.ResolvedDepth, UnityEngine.Rendering.BuiltinRenderTextureType.Depth };
        var rts = ids.Select(i => new RenderTexture(w, h, 0, RenderTextureFormat.RFloat)).ToArray();
        var cb = new UnityEngine.Rendering.CommandBuffer { name = "scenedepth" };
        for (int i = 0; i < ids.Length; i++) cb.Blit(ids[i], rts[i]);
        cb.Blit(new UnityEngine.Rendering.RenderTargetIdentifier("_CameraDepthTexture"), rts[0]);   // the global the water samples
        cam.AddCommandBuffer(UnityEngine.Rendering.CameraEvent.AfterForwardAlpha, cb);
        yield return null; yield return null;
        cam.RemoveCommandBuffer(UnityEngine.Rendering.CameraEvent.AfterForwardAlpha, cb);
        var zb = Shader.GetGlobalVector("_ZBufferParams");
        string[] names = { "_CameraDepthTexture", "live depth" };
        var tex = new Texture2D(1, 1, TextureFormat.RFloat, false);
        foreach (var dy in new[] { 0, -h / 8, h / 8 })
        {
            for (int i = 0; i < rts.Length; i++)
            {
                RenderTexture.active = rts[i];
                tex.ReadPixels(new Rect(w / 2, h / 2 + dy, 1, 1), 0, 0); tex.Apply();
                float d = tex.GetPixel(0, 0).r, eye = 1f / (zb.z * d + zb.w);
                Log(string.Format("scenedepth: {0} at centre{1:+0;-0;+0}px raw={2:F6} eye={3:F3} m", names[i], dy, d, eye));
            }
            var ray = cam.ViewportPointToRay(new Vector3(0.5f, 0.5f + (float)dy / h, 0));
            float along = Vector3.Dot(ray.direction, cam.transform.forward);
            if (planes != null)
                foreach (var ys in planes.Split(','))
                {
                    float y = float.Parse(ys, System.Globalization.CultureInfo.InvariantCulture);
                    float t = (y - ray.origin.y) / ray.direction.y;
                    Log(string.Format("scenedepth: ray at {0:+0;-0;+0}px meets plane y={1} at eye depth {2:F3} m", dy, y, t * along));
                }
        }
        // Save both as pictures: linear eye depth 0..60 m as black..white
        for (int i = 0; i < rts.Length; i++)
        {
            RenderTexture.active = rts[i];
            var full = new Texture2D(w, h, TextureFormat.RFloat, false);
            full.ReadPixels(new Rect(0, 0, w, h), 0, 0); full.Apply();
            var px = full.GetPixels(); var outp = new Color32[px.Length];
            for (int k = 0; k < px.Length; k++) { float e = 1f / (zb.z * px[k].r + zb.w); byte v = (byte)Mathf.Clamp(e / 60f * 255f, 0, 255); outp[k] = new Color32(v, v, v, 255); }
            var png = new Texture2D(w, h, TextureFormat.RGBA32, false); png.SetPixels32(outp); png.Apply();
            System.IO.File.WriteAllBytes("/tmp/ror2-scenedepth-" + i + ".png", png.EncodeToPNG());
        }
        RenderTexture.active = null;
        foreach (var rt in rts) rt.Release();
        Log("scenedepth: camera " + cam.name + " pos " + cam.transform.position + " zbuffer " + zb);
    }

    static IEnumerator GrabSeq(string tag, int count, int gap)
    {
        for (int i = 0; i < count; i++)
        {
            instance.Grab(tag + i);
            for (int k = 0; k < gap; k++) yield return null;
        }
    }

    static readonly Dictionary<string, float> heldGlobals = new Dictionary<string, float>();
    static bool holdHooked;

    static IEnumerator PassList(int n)
    {
        int[] st = new int[6]; ror2mac_depthwatch_stats(st);
        if (st[0] == 0)
        {
            var cb = new UnityEngine.Rendering.CommandBuffer();
            cb.IssuePluginEvent(ror2mac_depthwatch_event(), 0);
            Graphics.ExecuteCommandBuffer(cb);
            for (int i = 0; i < 5; i++) yield return new WaitForEndOfFrame();
        }
        yield return new WaitForEndOfFrame();
        ror2mac_passseq_arm(n);
        for (int i = 0; i < 5; i++) yield return new WaitForEndOfFrame();
        foreach (var line in System.Runtime.InteropServices.Marshal.PtrToStringAnsi(ror2mac_passseq_get()).Split('\n')) Log("pass: " + line);
    }

    static IEnumerator GpuCapture(string path, int frames)
    {
        yield return new WaitForEndOfFrame();
        GL.Flush();
        int r = ror2mac_capture_begin(path);
        Log("gpucapture: begin " + path + " -> " + r + (r == -3 ? " " + System.Runtime.InteropServices.Marshal.PtrToStringAnsi(ror2mac_upscale_message()) : ""));
        if (r != 0) yield break;
        for (int i = 0; i < frames; i++) yield return new WaitForEndOfFrame();
        GL.Flush();
        yield return null;
        ror2mac_capture_end();
        Log("gpucapture: done");
    }

    // (cached: per-frame helpers like MacDiagFire call this, and the scan cost ~9% of the main thread)
    static readonly Dictionary<string, Assembly> asmCache = new Dictionary<string, Assembly>();
    internal static Assembly Asm(string name)
    {
        Assembly a;
        if (asmCache.TryGetValue(name, out a)) return a;
        a = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(x => x.GetName().Name == name);
        if (a != null) asmCache[name] = a;
        return a;
    }

    // Every field of an object, recursively (arrays included), one log line per value
    static void DumpObject(string path, object o, int depth)
    {
        if (o == null) { Log(path + " = null"); return; }
        var t = o.GetType();
        if (t.IsPrimitive || t.IsEnum || o is string || o is Guid || depth > 8) { Log(path + " = " + o); return; }
        var arr = o as Array;
        if (arr != null)
        {
            if (arr.Length == 0) { Log(path + " = []"); return; }
            for (int i = 0; i < arr.Length && i < 64; i++) DumpObject(path + "[" + i + "]", arr.GetValue(i), depth + 1);
            return;
        }
        if (o is UnityEngine.Object) { Log(path + " = " + o); return; }
        foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            DumpObject(path + "." + f.Name, f.GetValue(o), depth + 1);
    }

    static object StaticGet(Type t, string name)
    {
        if (t == null) return null;
        var p = t.GetProperty(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        if (p != null) return p.GetValue(null, null);
        var f = t.GetField(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        return f != null ? f.GetValue(null) : null;
    }

    static object InstGet(object o, string name)
    {
        if (o == null) return null;
        var t = o.GetType();
        var p = t.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (p != null) return p.GetValue(o, null);
        var f = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        return f != null ? f.GetValue(o) : null;
    }

    // !inputlog on|off (or RoR2_MAC_INPUT_LOG=1): logs every controller button and axis Rewired sees, by its
    // hardware element name, with the controller it came from
    static bool inputLog = Environment.GetEnvironmentVariable("RoR2_MAC_INPUT_LOG") == "1" || System.IO.File.Exists("/tmp/ror2-input-log");
    readonly Dictionary<string, bool> axisHeld = new Dictionary<string, bool>();
    void LogInput()
    {
        try
        {
            var reinput = Asm("Rewired_Core").GetType("Rewired.ReInput");
            if (!(bool)StaticGet(reinput, "isReady")) return;
            var joys = InstGet(StaticGet(reinput, "controllers"), "Joysticks") as IEnumerable;
            if (joys == null) return;
            foreach (var j in joys)
            {
                var jt = j.GetType();
                string jn = (string)InstGet(j, "name") + " (" + InstGet(j, "hardwareName") + ")";
                int buttons = (int)InstGet(j, "buttonCount");
                var bids = InstGet(j, "ButtonElementIdentifiers") as IList;
                var down = jt.GetMethod("GetButtonDown", new[] { typeof(int) });
                for (int i = 0; i < buttons; i++)
                    if ((bool)down.Invoke(j, new object[] { i }))
                        Log("input: " + jn + " button " + i + " = " + (bids != null && i < bids.Count ? InstGet(bids[i], "name") : "?"));
                int axes = (int)InstGet(j, "axisCount");
                var aids = InstGet(j, "AxisElementIdentifiers") as IList;
                var axis = jt.GetMethod("GetAxis", new[] { typeof(int) });
                for (int i = 0; i < axes; i++)
                {
                    float v = (float)axis.Invoke(j, new object[] { i });
                    string key = jn + i;
                    bool held = Math.Abs(v) > 0.8f, was;
                    axisHeld.TryGetValue(key, out was);
                    if (held && !was) Log("input: " + jn + " axis " + i + " = " + (aids != null && i < aids.Count ? InstGet(aids[i], "name") : "?") + " " + v.ToString("0.0"));
                    axisHeld[key] = held;
                }
            }
        }
        catch (Exception e) { Log("input: " + e.Message); inputLog = false; }
    }

    void LogState()
    {
        try
        {
            var rw = Asm("Rewired_Core");
            var reinput = rw == null ? null : rw.GetType("Rewired.ReInput");
            var controllers = StaticGet(reinput, "controllers");
            Log(string.Format("input rewired.ready={0} keyboard={1} mouse={2} joysticks={3} unityMouse={4}",
                StaticGet(reinput, "isReady"), InstGet(controllers, "Keyboard") != null, InstGet(controllers, "Mouse") != null,
                InstGet(controllers, "joystickCount"), Input.mousePresent));
            var ror2 = Asm("RoR2");
            var lum = ror2.GetType("RoR2.LocalUserManager");
            var users = StaticGet(lum, "readOnlyLocalUsersList") as IEnumerable;
            int n = 0;
            if (users != null) foreach (var u in users) n++;
            Log(string.Format("memory textures current={0:F0}MB desired={1:F0}MB total={2:F0}MB nonStreamed={3:F0}MB mipLimit={4} | unity allocated={5:F0}MB reserved={6:F0}MB gfx={7:F0}MB | mono used={8:F0}MB heap={9:F0}MB",
                Texture.currentTextureMemory / 1048576.0, Texture.desiredTextureMemory / 1048576.0, Texture.totalTextureMemory / 1048576.0,
                Texture.nonStreamingTextureMemory / 1048576.0, QualitySettings.masterTextureLimit,
                UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong() / 1048576.0, UnityEngine.Profiling.Profiler.GetTotalReservedMemoryLong() / 1048576.0,
                UnityEngine.Profiling.Profiler.GetAllocatedMemoryForGraphicsDriver() / 1048576.0,
                UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong() / 1048576.0, UnityEngine.Profiling.Profiler.GetMonoHeapSizeLong() / 1048576.0));
            Log("users signedIn=" + StaticGet(lum, "isAnyUserSignedIn") + " count=" + n +
                " gpu=" + SystemInfo.graphicsDeviceName + " quality=" + QualitySettings.GetQualityLevel());
        }
        catch (Exception e) { Log("state error: " + e.Message); }
    }

    internal static void Helper(string[] a)
    {
        var ror2 = Asm("RoR2");
        switch (a[0])
        {
            case "serverid":
            {
                // Facepunch caches Server.SteamId before logon; ask the GameServer interface directly.
                var server = StaticGet(Asm("Facepunch.Steamworks").GetType("Facepunch.Steamworks.Server"), "Instance");
                var gs = InstGet(InstGet(server, "native"), "gameServer");
                var id = gs == null ? null : gs.GetType().GetMethod("GetSteamID").Invoke(gs, null);
                Log("gameserver steamid=" + id + " loggedOn=" + InstGet(server, "LoggedOn"));
                break;
            }
            case "p2p":
            {
                // Connect to a Steam ID over P2P (what joining a lobby does, without the lobby check).
                var pidType = ror2.GetType("RoR2.PlatformID");
                var hdType = ror2.GetType("RoR2.Networking.HostDescription");
                var pid = Activator.CreateInstance(pidType, new object[] { ulong.Parse(a[1]) });
                var steamType = Enum.Parse(hdType.GetNestedType("HostType"), "Steam");
                var hd = Activator.CreateInstance(hdType, new object[] { pid, steamType });
                var nms = StaticGet(ror2.GetType("RoR2.Networking.NetworkManagerSystem"), "singleton");
                nms.GetType().GetProperty("desiredHost").SetValue(nms, hd, null);
                Log("desiredHost = P2P " + a[1]);
                break;
            }
            case "capture":
            case "endcapture":
            {
                // Wwise records its final mix to a WAV file: lets an unattended run check the audio.
                var se = Asm("AK.Wwise.Unity.API").GetType("AkSoundEngine");
                object r = a[0] == "capture"
                    ? se.GetMethod("StartOutputCapture").Invoke(null, new object[] { a[1] })
                    : se.GetMethod("StopOutputCapture").Invoke(null, null);
                Log(a[0] + " -> " + r);
                break;
            }
            case "ward":
            {
                // Place a Warbanner zone at the local player (repro for transparent effects vs depth)
                var lra = AppDomain.CurrentDomain.GetAssemblies().Select(x => x.GetTypes().FirstOrDefault(t => t.Name == "LegacyResourcesAPI"))
                    .First(t => t != null);
                var load = lra.GetMethods().First(m => m.Name == "Load" && m.IsGenericMethod).MakeGenericMethod(typeof(GameObject));
                float dy = a.Length > 1 ? float.Parse(a[1], System.Globalization.CultureInfo.InvariantCulture) : 0f;
                var prefab = (GameObject)load.Invoke(null, new object[] { a.Length > 2 ? a[2] : "Prefabs/NetworkedObjects/WarbannerWard" });
                var users = StaticGet(ror2.GetType("RoR2.LocalUserManager"), "readOnlyLocalUsersList") as IEnumerable;
                Vector3 pos = Vector3.zero;
                foreach (var u in users) { var body = InstGet(u, "cachedBody") as Component; if (body) pos = body.transform.position; break; }
                pos.y += dy;
                var go = Instantiate(prefab, pos, Quaternion.identity);
                var spawn = Asm("com.unity.multiplayer-hlapi.Runtime").GetType("UnityEngine.Networking.NetworkServer").GetMethods()
                    .First(m => m.Name == "Spawn" && m.GetParameters().Length == 1);
                spawn.Invoke(null, new object[] { go });
                Log("ward: spawned " + prefab.name + " at " + pos);
                break;
            }
            case "tp":
            {
                // Move the player next to the teleporter and activate it (repro for the holdout zone)
                var tp = StaticGet(ror2.GetType("RoR2.TeleporterInteraction"), "instance") as Component;
                if (tp == null) { Log("tp: no teleporter"); break; }
                Component body = null;
                foreach (var u in (IEnumerable)StaticGet(ror2.GetType("RoR2.LocalUserManager"), "readOnlyLocalUsersList")) { body = InstGet(u, "cachedBody") as Component; break; }
                var target = tp.transform.position + tp.transform.forward * 6f + Vector3.up * 1f;
                ror2.GetType("RoR2.TeleportHelper").GetMethod("TeleportBody", new[] { ror2.GetType("RoR2.CharacterBody"), typeof(Vector3), typeof(bool) })
                    .Invoke(null, new object[] { body, target, true });
                var interactor = body.GetComponent(ror2.GetType("RoR2.Interactor"));
                tp.GetType().GetMethod("OnInteractionBegin").Invoke(tp, new object[] { interactor });
                Log("tp: activated teleporter at " + tp.transform.position);
                break;
            }
            case "scene":
            {
                // Switch the running game to another stage (host only), e.g. !scene golemplains2
                var nms = StaticGet(ror2.GetType("RoR2.Networking.NetworkManagerSystem"), "singleton");
                nms.GetType().GetMethod("ServerChangeScene", new[] { typeof(string) }).Invoke(nms, new object[] { a[1] });
                Log("scene: changing to " + a[1]);
                break;
            }
            case "goto":
            {
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                var target = new Vector3(float.Parse(a[1], inv), float.Parse(a[2], inv), float.Parse(a[3], inv));
                ror2.GetType("RoR2.TeleportHelper").GetMethod("TeleportBody", new[] { ror2.GetType("RoR2.CharacterBody"), typeof(Vector3), typeof(bool) })
                    .Invoke(null, new object[] { LocalBody(), target, true });
                Log("goto: " + target);
                break;
            }
            case "fog":   // !fog [on|off]: log (and set) Unity's scene fog (RenderSettings)
                if (a.Length > 1) RenderSettings.fog = a[1] == "on";
                Log(string.Format("fog: enabled={0} mode={1} color={2} density={3} start={4} end={5}", RenderSettings.fog, RenderSettings.fogMode,
                    RenderSettings.fogColor, RenderSettings.fogDensity, RenderSettings.fogStartDistance, RenderSettings.fogEndDistance));
                break;
            case "near":   // !near <x> <y> <z> <radius>: renderers whose bounds touch that sphere (name, materials, shader, queue, enabled)
            {
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                var c = new Vector3(float.Parse(a[1], inv), float.Parse(a[2], inv), float.Parse(a[3], inv)); float rad = float.Parse(a[4], inv);
                int n = 0;
                foreach (var r in FindObjectsOfType<Renderer>())
                {
                    if (r.bounds.SqrDistance(c) > rad * rad) continue;
                    var mats = string.Join(", ", r.sharedMaterials.Select(m => m == null ? "null" : m.name + "<" + m.shader.name + " q" + m.renderQueue + ">").ToArray());
                    Log(string.Format("near: {0} [{1}] enabled={2} visible={3} layer={4} bounds={5} size={6} mats={7}", r.name, r.GetType().Name, r.enabled,
                        r.isVisible, LayerMask.LayerToName(r.gameObject.layer), r.bounds.center, r.bounds.size, mats));
                    if (++n > 40) break;
                }
                Log("near: " + n + " renderers");
                break;
            }
            case "aniso":   // !aniso [Disable|Enable|ForceEnable] [min max]: log or set anisotropic filtering (tests)
            {
                if (a.Length > 1) QualitySettings.anisotropicFiltering = (AnisotropicFiltering)Enum.Parse(typeof(AnisotropicFiltering), a[1], true);
                if (a.Length > 3) Texture.SetGlobalAnisotropicFilteringLimits(int.Parse(a[2]), int.Parse(a[3]));
                var hist = new Dictionary<int, int>();
                foreach (var t in Resources.FindObjectsOfTypeAll<Texture2D>()) { int k = t.anisoLevel; int c; hist.TryGetValue(k, out c); hist[k] = c + 1; }
                var sb = new System.Text.StringBuilder();
                foreach (var kv in hist) sb.Append(" level" + kv.Key + "=" + kv.Value);
                Log("aniso: " + QualitySettings.anisotropicFiltering + " textures:" + sb);
                break;
            }
            case "nodecals":   // !nodecals: fade every Decalicious decal out (Fade 0: they stop queueing themselves), for A/B tests
            {
                var dt = Asm("Decalicious").GetType("ThreeEyedGames.Decal");
                int n = 0;
                foreach (Component d in FindObjectsOfType(dt)) { dt.GetField("Fade").SetValue(d, 0f); n++; }
                Log("nodecals: " + n + " decals faded out");
                break;
            }
            case "decals":   // !decals: list Decalicious decals in the scene (material, render mode, active, distance)
            {
                var dt = Asm("Decalicious").GetType("ThreeEyedGames.Decal");
                var objs = FindObjectsOfType(dt);
                var body = LocalBody();
                Log("decals: " + objs.Length);
                int shown = 0;
                foreach (Component d in objs)
                {
                    if (shown++ >= 25) break;
                    var mat = dt.GetField("Material").GetValue(d) as Material;
                    Log(string.Format("decal: {0} mat={1} mode={2} active={3} dist={4:F0}", d.name, mat ? mat.name : "-",
                        dt.GetField("RenderMode").GetValue(d), ((Behaviour)d).isActiveAndEnabled,
                        body ? Vector3.Distance(body.transform.position, d.transform.position) : -1));
                }
                break;
            }
            case "lookat":   // !lookat <material name part> [distance] [height]: stand beside the first renderer using it and face it
            {
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                Renderer hit = null;
                foreach (var r in FindObjectsOfType<Renderer>())
                {
                    foreach (var m in r.sharedMaterials) if (m != null && m.name.IndexOf(a[1], StringComparison.OrdinalIgnoreCase) >= 0) { hit = r; break; }
                    if (hit != null) break;
                }
                if (hit == null) { Log("lookat: nothing uses " + a[1]); break; }
                float dist = a.Length > 2 ? float.Parse(a[2], inv) : 12f, height = a.Length > 3 ? float.Parse(a[3], inv) : 6f;
                var b = hit.bounds; var center = b.center;
                var target = center + new Vector3(-dist, height, -dist) * 0.7071f;
                ror2.GetType("RoR2.TeleportHelper").GetMethod("TeleportBody", new[] { ror2.GetType("RoR2.CharacterBody"), typeof(Vector3), typeof(bool) })
                    .Invoke(null, new object[] { LocalBody(), target, true });
                var dir = center - (target + Vector3.up * 1.5f);
                float yaw = Mathf.Atan2(dir.x, dir.z) * Mathf.Rad2Deg, pitch = -Mathf.Atan2(dir.y, new Vector2(dir.x, dir.z).magnitude) * Mathf.Rad2Deg;
                const BindingFlags F = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                var rigType = Asm("RoR2").GetType("RoR2.CameraRigController");
                foreach (var rig in (IEnumerable)rigType.GetField("readOnlyInstancesList", BindingFlags.Static | BindingFlags.Public).GetValue(null))
                {
                    var mode = rigType.GetField("_cameraMode", F).GetValue(rig);
                    if (mode == null) continue;
                    foreach (var data in ((System.Collections.IDictionary)mode.GetType().BaseType.GetField("camToRawInstanceData", F).GetValue(mode)).Values)
                    {
                        var pyField = data.GetType().GetField("pitchYaw", F); if (pyField == null) continue;
                        object py = pyField.GetValue(data);
                        py.GetType().GetField("pitch").SetValue(py, pitch); py.GetType().GetField("yaw").SetValue(py, yaw);
                        pyField.SetValue(data, py);
                    }
                }
                Log(string.Format("lookat: {0} ({1}) bounds {2} size {3}; player at {4}, pitch {5:F0} yaw {6:F0}", hit.name, a[1], center, b.size, target, pitch, yaw));
                break;
            }
            case "reflprobes":   // !reflprobes on|off: enable/disable every reflection probe (upper bound of the reflection pass)
            {
                int n = 0;
                foreach (var rp in FindObjectsOfType<ReflectionProbe>()) { rp.enabled = a.Length < 2 || a[1] != "off"; n++; }
                Log("reflprobes: " + n + " probes " + (a.Length < 2 || a[1] != "off" ? "on" : "off"));
                break;
            }
            case "lightcull":   // !lightcull <metres>|off: keep point/spot lights farther than this from the camera switched off (every frame)
            {
                lightCull = a.Length > 1 && a[1] != "off" ? float.Parse(a[1], System.Globalization.CultureInfo.InvariantCulture) : 0f;
                if (lightCull > 0 && !lightCullRunning) { lightCullRunning = true; instance.StartCoroutine(LightCull()); }
                Log("lightcull: " + (lightCull > 0 ? lightCull + " m" : "off"));
                break;
            }
            case "shadowdist":   // !shadowdist <metres>: QualitySettings.shadowDistance (the game's setting may put it back)
            {
                Log("shadowdist: " + QualitySettings.shadowDistance + " -> " + a[1] + ", cascades " + QualitySettings.shadowCascades);
                QualitySettings.shadowDistance = float.Parse(a[1], System.Globalization.CultureInfo.InvariantCulture);
                break;
            }
            case "animators":   // !animators: how many animators, by culling mode and visibility
            {
                var c = new Dictionary<string, int>();
                foreach (var an in FindObjectsOfType<Animator>())
                {
                    if (!an.isActiveAndEnabled) continue;
                    var k = an.cullingMode + (an.hasBoundPlayables ? "" : " (no graph)") + (an.isInitialized ? "" : " (uninit)");
                    var rs = an.GetComponentsInChildren<Renderer>();
                    bool vis = rs.Any(r => r.isVisible);
                    k += vis ? " visible" : " offscreen";
                    int v; c.TryGetValue(k, out v); c[k] = v + 1;
                }
                Log("animators: " + string.Join(", ", c.Select(kv => kv.Value + " " + kv.Key).ToArray()));
                int dirs = FindObjectsOfType<UnityEngine.Playables.PlayableDirector>().Count(d => d.isActiveAndEnabled);
                Log("animators: " + dirs + " active PlayableDirectors");
                break;
            }
            case "memstats":   // !memstats: estimated memory of loaded textures, render textures and meshes (largest first)
            {
                long tex = 0, rt = 0, mesh = 0; int nt = 0, nr = 0, nm = 0;
                var big = new List<KeyValuePair<long, string>>();
                foreach (var t in Resources.FindObjectsOfTypeAll<Texture>())
                {
                    long b;
                    var r = t as RenderTexture;
                    if (r != null)
                    {
                        if (!r.IsCreated()) continue;
                        int bpp = (int)UnityEngine.Experimental.Rendering.GraphicsFormatUtility.GetBlockSize(r.graphicsFormat);
                        b = (long)r.width * r.height * Math.Max(1, r.volumeDepth) * bpp * Math.Max(1, r.antiAliasing) * (r.useMipMap ? 4 : 3) / 3 + (r.depth > 0 ? (long)r.width * r.height * 4 : 0);
                        rt += b; nr++;
                    }
                    else
                    {
                        var f = t.graphicsFormat;
                        uint bs = UnityEngine.Experimental.Rendering.GraphicsFormatUtility.GetBlockSize(f);
                        uint bw = UnityEngine.Experimental.Rendering.GraphicsFormatUtility.GetBlockWidth(f), bh = UnityEngine.Experimental.Rendering.GraphicsFormatUtility.GetBlockHeight(f);
                        int faces = t.dimension == UnityEngine.Rendering.TextureDimension.Cube ? 6 : t.dimension == UnityEngine.Rendering.TextureDimension.Tex3D ? Math.Max(1, (t as Texture3D) != null ? ((Texture3D)t).depth : 1) : 1;
                        b = (long)((t.width + bw - 1) / bw) * ((t.height + bh - 1) / bh) * bs * faces * (t.mipmapCount > 1 ? 4 : 3) / 3;
                        tex += b; nt++;
                    }
                    big.Add(new KeyValuePair<long, string>(b, (r != null ? "RT " : "") + t.name + " " + t.width + "x" + t.height + " " + t.graphicsFormat));
                }
                foreach (var m in Resources.FindObjectsOfTypeAll<Mesh>())
                {
                    long b = 0;
                    for (int i = 0; i < m.vertexBufferCount; i++) b += (long)m.vertexCount * m.GetVertexBufferStride(i);
                    for (int i = 0; i < m.subMeshCount; i++) b += (long)m.GetIndexCount(i) * (m.indexFormat == UnityEngine.Rendering.IndexFormat.UInt32 ? 4 : 2);
                    mesh += b; nm++;
                }
                Log(string.Format("memstats: textures {0} ({1} MB), render textures {2} ({3} MB), meshes {4} ({5} MB); GC heap {6} MB",
                    nt, tex >> 20, nr, rt >> 20, nm, mesh >> 20, GC.GetTotalMemory(false) >> 20));
                foreach (var kv in big.OrderByDescending(x => x.Key).Take(25)) Log("memstats:   " + (kv.Key >> 20) + " MB  " + kv.Value);
                break;
            }
            case "matinfo":   // !matinfo <material name part>: keywords and float/color/texture properties of a scene material
            case "matkw":     // !matkw <material name part> <KEYWORD> on|off: toggle a shader keyword on every instance
            case "matf":      // !matf <material name part> <property> <float>: set a float property
            {
                var seen = new HashSet<Material>();
                foreach (var r in FindObjectsOfType<Renderer>())
                    foreach (var m in r.sharedMaterials)
                    {
                        if (m == null || m.name.IndexOf(a[1], StringComparison.OrdinalIgnoreCase) < 0 || !seen.Add(m)) continue;
                        if (a[0] == "matkw") { if (a[3] == "on") m.EnableKeyword(a[2]); else m.DisableKeyword(a[2]); }
                        if (a[0] == "matf")
                        {
                            var inv = System.Globalization.CultureInfo.InvariantCulture;
                            if (a[3].Contains(","))   // r,g,b[,a]: a color
                            {
                                var v = a[3].Split(',').Select(x => float.Parse(x, inv)).ToArray();
                                m.SetColor(a[2], new Color(v[0], v[1], v[2], v.Length > 3 ? v[3] : 1f));
                            }
                            else m.SetFloat(a[2], float.Parse(a[3], inv));
                        }
                        var sb = new System.Text.StringBuilder(a[0] + ": " + m.name + " shader=" + m.shader.name + " keywords=" + string.Join(" ", m.shaderKeywords));
                        if (a[0] == "matinfo")
                        {
                            sb.Append(" | queue=" + m.renderQueue + " RenderType=" + m.GetTag("RenderType", true, "-") + " passes:");
                            for (int i = 0; i < m.passCount; i++) sb.Append(" " + m.GetPassName(i) + (m.GetShaderPassEnabled(m.GetPassName(i)) ? "" : "(disabled)"));
                            sb.Append(" | renderer " + r.name + " shadowCasting=" + r.shadowCastingMode + " layer=" + LayerMask.LayerToName(r.gameObject.layer));
                        }
                        if (a[0] == "matinfo")
                            for (int i = 0; i < m.shader.GetPropertyCount(); i++)
                            {
                                var n = m.shader.GetPropertyName(i); var t = m.shader.GetPropertyType(i);
                                sb.Append(" | " + n + "=" + (t == UnityEngine.Rendering.ShaderPropertyType.Color ? m.GetColor(n).ToString()
                                    : t == UnityEngine.Rendering.ShaderPropertyType.Vector ? m.GetVector(n).ToString()
                                    : t == UnityEngine.Rendering.ShaderPropertyType.Texture ? (m.GetTexture(n) ? m.GetTexture(n).name : "-")
                                    : m.GetFloat(n).ToString(System.Globalization.CultureInfo.InvariantCulture)));
                            }
                        Log(sb.ToString());
                    }
                break;
            }
            case "showmat":
            {
                // !showmat <Addressables key> [distance]: put spheres with that material in front of the
                // camera, to check a shader without unlocking what uses it (e.g. the Solus skin wireframe)
                var key = a[1];
                float dist = a.Length > 2 ? float.Parse(a[2], System.Globalization.CultureInfo.InvariantCulture) : 4f;
                var addr = AppDomain.CurrentDomain.GetAssemblies().Select(x => x.GetType("UnityEngine.AddressableAssets.Addressables")).First(t => t != null);
                var loadM = addr.GetMethods().First(m => m.Name == "LoadAssetAsync" && m.IsGenericMethod &&
                    m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(object)).MakeGenericMethod(typeof(Material));
                var handle = loadM.Invoke(null, new object[] { key });
                var mat = (Material)handle.GetType().GetMethod("WaitForCompletion").Invoke(handle, null);
                if (mat == null) { Log("showmat: not found: " + key); break; }
                if (a.Length > 3 && a[3] == "glow")
                {
                    // Debug copy: plain white emission and a strong wireframe colour, so only the
                    // wireframe edge term (fed by the triangle's barycentrics) varies across a face
                    mat = new Material(mat);
                    foreach (var tex in new[] { "_EmTex", "_ScrollTex" }) if (mat.HasProperty(tex)) mat.SetTexture(tex, Texture2D.whiteTexture);
                    if (mat.HasProperty("_WireframeColor")) mat.SetColor("_WireframeColor", Color.white * 4f);
                    if (mat.HasProperty("_EmPower")) mat.SetFloat("_EmPower", 4f);
                    if (mat.HasProperty("_EmBoost")) mat.SetFloat("_EmBoost", 4f);
                    Log("showmat glow: EmBoost was " + (mat.HasProperty("_EmBoost") ? mat.GetFloat("_EmBoost").ToString() : "-"));
                    if (mat.HasProperty("_EmColor")) mat.SetColor("_EmColor", Color.cyan);
                    if (mat.HasProperty("_VertColor")) mat.SetColor("_VertColor", Color.cyan);
                }
                var cam = Camera.main;
                for (int i = 0; i < 3; i++)
                {
                    var go = GameObject.CreatePrimitive(i == 1 ? PrimitiveType.Cube : PrimitiveType.Sphere);
                    foreach (var c in go.GetComponents<Component>()) if (c.GetType().Name.EndsWith("Collider")) Destroy(c);
                    go.transform.position = cam.transform.position + cam.transform.forward * dist + cam.transform.right * (i - 1) * 1.6f;
                    go.transform.localScale = Vector3.one * 1.2f;
                    go.GetComponent<Renderer>().sharedMaterial = mat;
                }
                Log(string.Format("showmat: {0} shader='{1}' supported={2} passes={3} subshaderLOD={4}", mat.name, mat.shader.name,
                    mat.shader.isSupported, mat.passCount, mat.shader.maximumLOD));
                break;
            }
            case "mats":
            {
                // Log renderers whose material/shader name contains a string (e.g. !mats Water)
                var key = a.Length > 1 ? a[1] : "Water"; int shown = 0;
                foreach (var r in FindObjectsOfType<Renderer>())
                    foreach (var m in r.sharedMaterials)
                    {
                        if (m == null || (m.name.IndexOf(key, StringComparison.OrdinalIgnoreCase) < 0 && m.shader.name.IndexOf(key, StringComparison.OrdinalIgnoreCase) < 0)) continue;
                        Log(string.Format("mat: {0} on {1} shader='{2}' supported={3} subshaders={9} queue={4} passes={5} lod={6} visible={7} keywords={8}",
                            m.name, r.name, m.shader.name, m.shader.isSupported, m.renderQueue, m.passCount, m.shader.maximumLOD, r.isVisible, string.Join(" ", m.shaderKeywords), m.shader.subshaderCount));
                        if (++shown > 20) break;
                    }
                Log("mats: " + shown + " matches for " + key);
                break;
            }
            case "fps":   // !fps on|off: toggle the port's FPS counter (MacFps) for A/B frame-time tests
            {
                var t = AppDomain.CurrentDomain.GetAssemblies().Select(x => x.GetType("MacFps")).First(x => x != null);
                var c = FindObjectOfType(t);
                t.GetMethod("SetVisible", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(c, new object[] { a.Length < 2 || a[1] == "on" });
                Log("fps counter " + (a.Length < 2 || a[1] == "on" ? "on" : "off"));
                break;
            }
            case "grabseq":   // !grabseq <tag> <count> <frames between>: a sequence of screenshots (motion/jitter tests)
                instance.StartCoroutine(GrabSeq(a[1], int.Parse(a[2]), int.Parse(a[3])));
                break;
            case "grab":
                instance.Grab(a.Length > 1 ? a[1] : "manual");
                break;
            case "cam":
            {
                foreach (var c in Camera.allCameras)
                    Log(string.Format("cam: {0} enabled={1} depth={2} path={3} target={4} pixel={5}x{6} hdr={7} msaa={8} dynRes={9} cmdBufs={10}",
                        c.name, c.enabled, c.depth, c.actualRenderingPath, c.targetTexture ? c.targetTexture.name + " " + c.targetTexture.width + "x" + c.targetTexture.height : "screen",
                        c.pixelWidth, c.pixelHeight, c.allowHDR, c.allowMSAA, c.allowDynamicResolution, c.commandBufferCount));
                Log("cam: screen=" + Screen.width + "x" + Screen.height + " fullScreen=" + Screen.fullScreenMode + " dpi=" + Screen.dpi);
                break;
            }
            case "cmdbufs":
            case "rmcmd":
            {
                // List the scene camera's command buffers, or remove one by index (bisecting render issues)
                var cam = Camera.main; int idx = 0, target = a[0] == "rmcmd" ? int.Parse(a[1]) : -1;
                foreach (UnityEngine.Rendering.CameraEvent ev in Enum.GetValues(typeof(UnityEngine.Rendering.CameraEvent)))
                    foreach (var cb in cam.GetCommandBuffers(ev))
                    {
                        if (target < 0) Log(string.Format("cmdbuf {0}: {1} '{2}' size={3}", idx, ev, cb.name, cb.sizeInBytes));
                        else if (idx == target) { cam.RemoveCommandBuffer(ev, cb); Log("cmdbuf removed " + idx + ": " + ev + " '" + cb.name + "'"); }
                        idx++;
                    }
                break;
            }
            case "pitch":   // !pitch <deg> [yaw delta]: aim the player camera (0 = horizon, positive looks down), for sky-heavy benchmark views
            {
                const BindingFlags F = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                var rigType = Asm("RoR2").GetType("RoR2.CameraRigController");
                var rigs = (System.Collections.IEnumerable)rigType.GetField("readOnlyInstancesList", BindingFlags.Static | BindingFlags.Public).GetValue(null);
                foreach (var rig in rigs)
                {
                    var mode = rigType.GetField("_cameraMode", F).GetValue(rig);
                    if (mode == null) { Log("pitch: no camera mode"); continue; }
                    var dict = (System.Collections.IDictionary)mode.GetType().BaseType.GetField("camToRawInstanceData", F).GetValue(mode);
                    foreach (var data in dict.Values)
                    {
                        var pyField = data.GetType().GetField("pitchYaw", F);
                        if (pyField == null) { Log("pitch: camera mode " + mode.GetType().Name + " has no pitchYaw"); continue; }
                        object py = pyField.GetValue(data);
                        var pf = py.GetType().GetField("pitch"); var yf = py.GetType().GetField("yaw");
                        pf.SetValue(py, float.Parse(a[1], System.Globalization.CultureInfo.InvariantCulture));
                        if (a.Length > 2) yf.SetValue(py, (float)yf.GetValue(py) + float.Parse(a[2], System.Globalization.CultureInfo.InvariantCulture));
                        pyField.SetValue(data, py);
                        if (!quietPitch) Log("pitch: " + mode.GetType().Name + " pitch=" + pf.GetValue(py) + " yaw=" + yf.GetValue(py));
                    }
                }
                // (in the escape pod the camera follows the networked view angles every frame)
                var nva = Asm("RoR2").GetType("RoR2.Networking.NetworkedViewAngles");
                foreach (var o in UnityEngine.Object.FindObjectsOfType(nva))
                {
                    var f = nva.GetField("viewAngles", F);
                    object py = f.GetValue(o);
                    py.GetType().GetField("pitch").SetValue(py, float.Parse(a[1], System.Globalization.CultureInfo.InvariantCulture));
                    f.SetValue(o, py);
                    if (!quietPitch) Log("pitch: networked view angles of " + ((Component)o).name);
                }
                break;
            }
            // Late-game load for benchmarks (bench.sh --cmds '!late+40;!items+120;!eject;!fire'):
            case "shadowmap":   // !shadowmap: size of the depth-only render passes (shadow maps) since the last call
            {
                var st = new int[6]; ror2mac_depthwatch_stats(st);
                if (st[0] == 0)
                {
                    var cb = new UnityEngine.Rendering.CommandBuffer();
                    cb.IssuePluginEvent(ror2mac_depthwatch_event(), 0);
                    Graphics.ExecuteCommandBuffer(cb);
                    Log("shadowmap: watch installed; run !shadowmap again");
                }
                else Log(string.Format("shadowmap: last depth-only pass {0}x{1}, largest {2}x{3}, {4} passes; quality {5}, cascades {6}, screen {7}x{8}",
                    st[1], st[2], st[3], st[4], st[5], QualitySettings.shadowResolution, QualitySettings.shadowCascades, Screen.width, Screen.height));
                if (st[0] != 0) Log("shadowmap: depth-only passes by label: " + System.Runtime.InteropServices.Marshal.PtrToStringAnsi(ror2mac_depthwatch_labels()));
                break;
            }
            case "probes":   // !probes: reflection probes (box, blend distance, importance, size) and whether the camera is inside
            {
                var cam = Camera.main;
                foreach (var rp in UnityEngine.Object.FindObjectsOfType<ReflectionProbe>())
                {
                    var b = rp.bounds;
                    Log(string.Format("probe {0}: enabled={1} mode={2} importance={3} blend={4} box={5} center={6} size={7} res={8} tex={9} camInside={10}",
                        rp.name, rp.isActiveAndEnabled, rp.mode, rp.importance, rp.blendDistance, rp.boxProjection, b.center, b.size, rp.resolution,
                        rp.texture != null ? rp.texture.width + " " + rp.texture.graphicsFormat : "none", cam != null && b.Contains(cam.transform.position)));
                }
                Log("probes: default reflection " + RenderSettings.defaultReflectionMode + " intensity " + RenderSettings.reflectionIntensity);
                break;
            }
            case "probeoff":   // !probeoff <index>: disable the n-th reflection probe in !probes order (tests)
            {
                var all = UnityEngine.Object.FindObjectsOfType<ReflectionProbe>();
                int i = int.Parse(a[1]);
                if (i < all.Length) { all[i].enabled = false; Log("probeoff: " + all[i].name + " size " + all[i].bounds.size); }
                break;
            }
            case "passlist":   // !passlist [n]: the next n Metal render passes in order (label, attachments, load/store); a frame or two
                instance.StartCoroutine(PassList(a.Length > 1 ? int.Parse(a[1]) : 70));
                break;
            case "glyphtable":   // !glyphtable <controller name...>: element numbers as the button pictures see them (MacGlyphs.Translate)
            {
                var name = string.Join(" ", a.Skip(1).ToArray());
                var t = Asm("RoR2Mac").GetType("MacGlyphs");
                var tr = t.GetMethod("Translate");
                var parts = new List<string>();
                for (int i = 0; i <= 24; i++) parts.Add(i + ">" + tr.Invoke(null, new object[] { name, i }));
                Log("glyphtable " + name + ": " + string.Join(" ", parts.ToArray()));
                break;
            }
            case "inputlog":   // !inputlog on|off: log controller presses as Rewired sees them
                inputLog = a.Length < 2 || a[1] == "on" || a[1] == "1";
                Log("inputlog " + (inputLog ? "on" : "off"));
                break;
            case "rewireddefaults":   // !rewireddefaults [guid start]: the game's default joystick maps (Rewired UserData), with their bindings for that hardware/template guid
            {
                var rw = Asm("Rewired_Core");
                object ud = null;
                foreach (var f in rw.GetType("Rewired.ReInput").GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public))
                    if (f.FieldType.FullName == "Rewired.Data.UserData") ud = f.GetValue(null);
                if (ud == null) { Log("rewireddefaults: no UserData"); break; }
                var names = new Dictionary<int, string>();
                foreach (var act in (IEnumerable)InstGet(ud, "actions")) names[(int)InstGet(act, "id")] = (string)InstGet(act, "name");
                foreach (var map in (IEnumerable)InstGet(ud, "joystickMaps"))
                {
                    var g = (string)InstGet(map, "hardwareGuidString");
                    var aems = InstGet(map, "actionElementMaps") as IList;
                    Log("rewireddefaults: map " + InstGet(map, "name") + " guid " + g + " category " + InstGet(map, "categoryId") + " layout " + InstGet(map, "layoutId") + " bindings " + (aems == null ? 0 : aems.Count));
                    if (a.Length < 2 || g == null || !g.StartsWith(a[1]) || aems == null) continue;
                    foreach (var m in aems)
                    {
                        int act = Convert.ToInt32(InstGet(m, "_actionId") ?? InstGet(m, "actionId"));
                        string n; names.TryGetValue(act, out n);
                        Log("rewireddefaults:   " + n + " <- element " + (InstGet(m, "_elementIdentifierId") ?? InstGet(m, "elementIdentifierId")) + " " + (InstGet(m, "_axisContribution") ?? InstGet(m, "axisContribution")));
                    }
                }
                break;
            }
            case "rewiredtemplate":   // !rewiredtemplate <controller guid start>: dump how Rewired's templates map that controller's elements
            {
                var rw = Asm("Rewired_Core");
                object files = null;
                foreach (var f in rw.GetType("Rewired.ReInput").GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public))
                    if (f.FieldType.FullName == "Rewired.Data.ControllerDataFiles") files = f.GetValue(null);
                var templates = files == null ? null : InstGet(files, "joystickTemplates") as Array;
                if (templates == null) { Log("rewiredtemplate: none"); break; }
                foreach (var tm in templates)
                {
                    var ids = InstGet(tm, "elementIdentifiers") as Array;
                    var joys = InstGet(tm, "joysticks") as IEnumerable;
                    if (joys == null) continue;
                    foreach (var j in joys)
                    {
                        var g = Convert.ToString(InstGet(j, "joystickGuid"));
                        if (g == null || !g.StartsWith(a[1])) continue;
                        Log("rewiredtemplate: " + InstGet(tm, "controllerName") + " for " + InstGet(j, "name") + " " + g);
                        if (ids != null) foreach (var id in ids) Log("rewiredtemplate:   template element " + InstGet(id, "id") + " = " + InstGet(id, "name"));
                        DumpObject("rewiredtemplate:   map", InstGet(j, "elementIdentifierMappings"), 0);
                    }
                }
                break;
            }
            case "rewiredmap":   // !rewiredmap <name part> [section]: dump Rewired's hardware definitions whose name contains it (default sections sdl2_OSX, sdl2_Linux, sdl2_Windows)
            {
                var rw = Asm("Rewired_Core");
                object files = null;
                foreach (var f in rw.GetType("Rewired.ReInput").GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public))
                    if (f.FieldType.FullName == "Rewired.Data.ControllerDataFiles") files = f.GetValue(null);
                if (files == null) { Log("rewiredmap: no ControllerDataFiles"); break; }
                Log("rewiredmap: looking for " + a[1]);
                var want = string.Join(" ", a.Skip(1).Take(1).ToArray());
                var sections = a.Length > 2 ? a.Skip(2).ToArray() : new[] { "sdl2_OSX", "sdl2_Linux", "sdl2_Windows" };
                foreach (var f in files.GetType().GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
                {
                    var arr = f.GetValue(files) as Array;
                    if (arr == null) continue;
                    foreach (var map in arr)
                    {
                        if (map == null || map.GetType().Name != "HardwareJoystickMap") continue;
                        var name = (string)InstGet(map, "controllerName");
                        var guid = Convert.ToString(InstGet(map, "controllerGuid"));
                        if ((name == null || name.IndexOf(want, StringComparison.OrdinalIgnoreCase) < 0) && (guid == null || !guid.StartsWith(want))) continue;
                        Log("rewiredmap: " + name + " guid " + InstGet(map, "controllerGuid"));
                        var ids = InstGet(map, "elementIdentifiers") as Array;
                        if (ids != null) foreach (var id in ids) Log("rewiredmap:   element " + InstGet(id, "id") + " = " + InstGet(id, "name"));
                        foreach (var sec in sections) DumpObject("rewiredmap:   " + sec, InstGet(map, sec), 0);
                    }
                }
                break;
            }
            case "static":   // !static <Type> <field> [value]: log (and set) a public static bool/int/float field of the port's code (A/B switches)
            {
                var t = AppDomain.CurrentDomain.GetAssemblies().Select(x => x.GetType(a[1])).FirstOrDefault(x => x != null);
                var f = t == null ? null : t.GetField(a[2], BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (f == null) { Log("static: no field " + a[1] + "." + a[2]); break; }
                if (a.Length > 3)
                {
                    object v = f.FieldType == typeof(bool) ? (object)(a[3] == "1" || a[3] == "on" || a[3] == "true") :
                               f.FieldType == typeof(int) ? (object)int.Parse(a[3]) :
                               (object)float.Parse(a[3], System.Globalization.CultureInfo.InvariantCulture);
                    f.SetValue(null, v);
                }
                Log("static: " + a[1] + "." + a[2] + " = " + f.GetValue(null));
                break;
            }
            case "jobworkers":   // !jobworkers [n]: log (and set) Unity's job worker thread count
            {
                if (a.Length > 1) Unity.Jobs.LowLevel.Unsafe.JobsUtility.JobWorkerCount = int.Parse(a[1]);
                Log("jobworkers: " + Unity.Jobs.LowLevel.Unsafe.JobsUtility.JobWorkerCount + " (max " + Unity.Jobs.LowLevel.Unsafe.JobsUtility.JobWorkerMaximumCount + ", cores " + SystemInfo.processorCount + ")");
                break;
            }
            case "splits":   // !splits [a b c]: log (and set) the 4-cascade split fractions (QualitySettings.shadowCascade4Split)
            {
                if (a.Length > 3) QualitySettings.shadowCascade4Split = new Vector3(float.Parse(a[1], System.Globalization.CultureInfo.InvariantCulture),
                    float.Parse(a[2], System.Globalization.CultureInfo.InvariantCulture), float.Parse(a[3], System.Globalization.CultureInfo.InvariantCulture));
                Log("splits: " + QualitySettings.shadowCascade4Split + " distance " + QualitySettings.shadowDistance + " cascades " + QualitySettings.shadowCascades);
                break;
            }
            case "highlights":   // !highlights: Highlight components that are on, and OutlineHighlight's pre-render requesters
            {
                var ht = ror2.GetType("RoR2.Highlight");
                var list = (IEnumerable)ht.GetProperty("readonlyHighlightList", BindingFlags.Static | BindingFlags.Public).GetValue(null, null);
                int n = 0, on = 0;
                foreach (var h in list)
                {
                    n++;
                    if ((bool)ht.GetField("isOn").GetValue(h)) { on++; if (on <= 10) Log("highlight on: " + ((Component)h).name + " color " + ht.GetField("highlightColor").GetValue(h)); }
                }
                var req = ror2.GetType("RoR2.OutlineHighlight").GetField("preRenderHighlightRequesters", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null) as IEnumerable;
                int r = 0; if (req != null) foreach (var x in req) { r++; if (r <= 5) Log("highlight requester: " + x); }
                Log("highlights: " + on + " of " + n + " on, " + r + " requesters");
                break;
            }
            case "timescale":   // !timescale <v>: Time.timeScale (0 freezes game time: still scenes for upscaler tests)
                Time.timeScale = float.Parse(a[1], System.Globalization.CultureInfo.InvariantCulture);
                Log("timescale " + Time.timeScale);
                break;
            case "late":   // !late <minutes>: set the run timer (enemy level, spawn budget) as if that far into the run
            {
                var run = StaticGet(Asm("RoR2").GetType("RoR2.Run"), "instance");
                float min = float.Parse(a[1], System.Globalization.CultureInfo.InvariantCulture);
                run.GetType().GetMethod("SetRunStopwatch").Invoke(run, new object[] { min * 60f });
                Log("late: run timer " + min + " min, difficulty coefficient " + InstGet(run, "difficultyCoefficient"));
                break;
            }
            case "items":   // !items <n>: give the player n random white/green/red items (no lunar, no void)
            {
                var body = LocalBody();
                var inv = body ? InstGet(body, "inventory") : null;
                if (inv == null) { Log("items: no inventory"); break; }
                inv.GetType().GetMethod("GiveRandomItems", new[] { typeof(int), typeof(bool), typeof(bool) })
                    .Invoke(inv, new object[] { int.Parse(a[1]), false, false });
                Log("items: gave " + a[1] + " random items");
                break;
            }
            case "eject":   // !eject: leave the escape pod (or any vehicle seat)
            {
                var body = LocalBody();
                var seatType = Asm("RoR2").GetType("RoR2.VehicleSeat");
                foreach (var seat in UnityEngine.Object.FindObjectsOfType(seatType))
                {
                    var p = seatType.GetProperty("currentPassengerBody").GetValue(seat, null) as Component;
                    if (p == null || p != body) continue;
                    seatType.GetMethod("EjectPassenger", new[] { typeof(GameObject) }).Invoke(seat, new object[] { body.gameObject });
                    Log("eject: left " + ((Component)seat).name);
                }
                break;
            }
            case "camflags":   // !camflags [allowMSAA 0|1] [stopNaN 0|1]: log (and set) camera MSAA/HDR flags and PPv2 NaN stopping
            {
                bool? msaa = null, nan = null;
                for (int i = 1; i + 1 < a.Length; i += 2)
                {
                    if (a[i] == "allowMSAA") msaa = a[i + 1] == "1";
                    else if (a[i] == "stopNaN") nan = a[i + 1] == "1";
                }
                foreach (var c in Camera.allCameras)
                {
                    if (msaa.HasValue) c.allowMSAA = msaa.Value;
                    string pp = "";
                    foreach (var comp in c.GetComponents<Component>())
                    {
                        if (comp == null || comp.GetType().Name != "PostProcessLayer") continue;
                        var f = comp.GetType().GetField("stopNaNPropagation");
                        if (nan.HasValue) f.SetValue(comp, nan.Value);
                        pp = " stopNaNPropagation=" + f.GetValue(comp);
                    }
                    Log("camflags: " + c.name + " allowMSAA=" + c.allowMSAA + " allowHDR=" + c.allowHDR + " path=" + c.actualRenderingPath + " msaaQuality=" + QualitySettings.antiAliasing + pp);
                }
                break;
            }
            case "taa":   // !taa [field value]...: log (and set) PPv2 TAA settings (jitterSpread, sharpness, stationaryBlending, motionBlending)
            {
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    var lt = asm.GetType("UnityEngine.Rendering.PostProcessing.PostProcessLayer");
                    if (lt == null) continue;
                    foreach (var layer in Resources.FindObjectsOfTypeAll(lt))
                    {
                        var taa = lt.GetField("temporalAntialiasing").GetValue(layer);
                        for (int i = 1; i + 1 < a.Length; i += 2)
                        {
                            var f = taa.GetType().GetField(a[i]);
                            if (f != null) f.SetValue(taa, float.Parse(a[i + 1], System.Globalization.CultureInfo.InvariantCulture));
                        }
                        var sb = new System.Text.StringBuilder("taa: " + ((Component)layer).name + " mode=" + lt.GetField("antialiasingMode").GetValue(layer));
                        foreach (var f in taa.GetType().GetFields()) if (f.FieldType == typeof(float)) sb.Append(" " + f.Name + "=" + f.GetValue(taa));
                        Log(sb.ToString());
                    }
                }
                break;
            }
            case "smaa":   // !smaa [Low|Medium|High]: log (and set) the SMAA quality of every PPv2 layer
            {
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    var lt = asm.GetType("UnityEngine.Rendering.PostProcessing.PostProcessLayer");
                    if (lt == null) continue;
                    foreach (var layer in Resources.FindObjectsOfTypeAll(lt))
                    {
                        var smaa = lt.GetField("subpixelMorphologicalAntialiasing").GetValue(layer);
                        var qf = smaa.GetType().GetField("quality");
                        string before = qf.GetValue(smaa).ToString();
                        if (a.Length > 1) qf.SetValue(smaa, Enum.Parse(qf.FieldType, a[1], true));
                        Log("smaa: " + ((Component)layer).name + " " + before + (a.Length > 1 ? " -> " + qf.GetValue(smaa) : ""));
                    }
                }
                break;
            }
            case "tilt":
                instance.StartCoroutine(Tilt(float.Parse(a[1], System.Globalization.CultureInfo.InvariantCulture), float.Parse(a[2], System.Globalization.CultureInfo.InvariantCulture), float.Parse(a[3], System.Globalization.CultureInfo.InvariantCulture)));
                break;
            case "spin":
                instance.StartCoroutine(Spin(a[1], float.Parse(a[2], System.Globalization.CultureInfo.InvariantCulture), a.Length > 3 ? float.Parse(a[3], System.Globalization.CultureInfo.InvariantCulture) : 3600f));
                break;
            case "gpucapture":   // !gpucapture <path.gputrace> [frames]: Metal frame capture (game started with MTL_CAPTURE_ENABLED=1)
                instance.StartCoroutine(GpuCapture(a[1], a.Length > 2 ? int.Parse(a[2]) : 1));
                break;
            case "gcslice":   // !gcslice <microseconds>: Unity's incremental GC time slice per frame (default 3000)
                UnityEngine.Scripting.GarbageCollector.incrementalTimeSliceNanoseconds = ulong.Parse(a[1]) * 1000UL;
                Log("gcslice: " + UnityEngine.Scripting.GarbageCollector.incrementalTimeSliceNanoseconds + " ns, mode " + UnityEngine.Scripting.GarbageCollector.GCMode + ", incremental " + UnityEngine.Scripting.GarbageCollector.isIncremental);
                break;
            case "swarm":   // !swarm <multiplier>: multiply the spawn budget of every combat director (more enemies)
            {
                var t = Asm("RoR2").GetType("RoR2.CombatDirector");
                var f = t.GetField("creditMultiplier");
                float m = float.Parse(a[1], System.Globalization.CultureInfo.InvariantCulture);
                int n = 0;
                foreach (var d in UnityEngine.Object.FindObjectsOfType(t)) { f.SetValue(d, (float)f.GetValue(d) * m); n++; }
                Log("swarm: credit multiplier x" + m + " on " + n + " combat directors");
                break;
            }
            case "calm":   // !calm: stop the combat directors and kill every monster (still scenes for visual tests)
            {
                var ror = Asm("RoR2");
                foreach (var d in UnityEngine.Object.FindObjectsOfType(ror.GetType("RoR2.CombatDirector"))) ((Behaviour)d).enabled = false;
                int n = 0;
                var hcType = ror.GetType("RoR2.HealthComponent");
                var tcType = ror.GetType("RoR2.TeamComponent");
                foreach (var hc in UnityEngine.Object.FindObjectsOfType(hcType))
                {
                    var tc = ((Component)hc).GetComponent(tcType);
                    if (tc == null || tcType.GetProperty("teamIndex").GetValue(tc, null).ToString() != "Monster") continue;
                    var suicide = hcType.GetMethod("Suicide");
                    var dmgType = suicide.GetParameters()[2].ParameterType;
                    suicide.Invoke(hc, new object[] { null, null, dmgType.IsEnum ? Enum.ToObject(dmgType, 0) : Activator.CreateInstance(dmgType) });
                    n++;
                }
                Log("calm: directors off, " + n + " monsters killed");
                break;
            }
            case "fire":   // !fire: hold the primary attack from now on
                if (UnityEngine.Object.FindObjectOfType<MacDiagFire>() == null) new GameObject("MacDiagFire").AddComponent<MacDiagFire>();
                Log("fire: primary attack held");
                break;
            case "console":   // !console <command...>: submit a game console command (bench --cmds can't otherwise)
                Submit(string.Join(" ", a, 1, a.Length - 1));
                break;
            case "lighthard":   // !lighthard: force directional lights' shadows to Hard before every camera culls (test)
            {
                Camera.onPreCull += c =>
                {
                    foreach (var l in UnityEngine.Object.FindObjectsOfType<Light>())
                        if (l.type == LightType.Directional && l.shadows == LightShadows.Soft) l.shadows = LightShadows.Hard;
                };
                Log("lighthard: directional light shadows forced to Hard before culling; quality shadows=" + QualitySettings.shadows);
                break;
            }
            case "lighthard2":
            {
                new GameObject("MacDiagLightHard").AddComponent<MacDiagLightHard>();
                Log("lighthard2: directional lights forced to Hard in LateUpdate");
                break;
            }
            case "ngsshard":   // !ngsshard: collapse NGSS's directional filter to one spot (hard shadows) before every camera culls
            {
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                float fmin = a.Length > 1 ? float.Parse(a[1], inv) : 0f, fmax = a.Length > 2 ? float.Parse(a[2], inv) : fmin,
                      soft = a.Length > 3 ? float.Parse(a[3], inv) : 0f;
                Camera.onPreCull += c =>
                {
                    Shader.SetGlobalFloat("NGSS_GLOBAL_SOFTNESS", soft);
                    Shader.SetGlobalFloat("NGSS_PCSS_FILTER_DIR_MIN", fmin);
                    Shader.SetGlobalFloat("NGSS_PCSS_FILTER_DIR_MAX", fmax);
                };
                Log("ngsshard: filter min " + fmin + " max " + fmax + " softness " + soft);
                Log("ngsshard: NGSS directional filter collapsed");
                break;
            }
            case "disable":   // !disable <camera name> <component type name>: turn a camera component off (tests)
            {
                foreach (var cam in Camera.allCameras)
                    if (cam.name == a[1].Replace('_', ' '))
                        foreach (var b in cam.GetComponents<Behaviour>())
                            if (b.GetType().Name == a[2]) { b.enabled = false; Log("disable: " + cam.name + " " + a[2]); }
                break;
            }
            case "canvas":   // !canvas: root canvases (render mode, camera, scale factor, pixel size)
            {
                foreach (var c in UnityEngine.Object.FindObjectsOfType<Canvas>())
                {
                    if (!c.isRootCanvas || !c.isActiveAndEnabled) continue;
                    var rt = c.GetComponent<RectTransform>();
                    Log(string.Format("canvas: {0} mode={1} camera={2} scale={3} size={4} pixelRect={5} target={6}",
                        c.name, c.renderMode, c.worldCamera ? c.worldCamera.name : "-", c.scaleFactor, rt.rect.size, c.pixelRect,
                        c.worldCamera && c.worldCamera.targetTexture ? c.worldCamera.targetTexture.width + "x" + c.worldCamera.targetTexture.height : "screen"));
                }
                break;
            }
            case "hurt":   // !hurt <fraction>: set the player's health to that fraction of full (screen-damage tests)
            {
                var body = LocalBody();
                var hc = body ? body.GetComponent(Asm("RoR2").GetType("RoR2.HealthComponent")) : null;
                if (hc == null) { Log("hurt: no body"); break; }
                float full = (float)hc.GetType().GetProperty("fullHealth").GetValue(hc, null);
                float v = full * float.Parse(a[1], System.Globalization.CultureInfo.InvariantCulture);
                hc.GetType().GetProperty("Networkhealth").SetValue(hc, v, null);
                Log("hurt: health " + v + " of " + full);
                break;
            }
            case "damage":   // !damage <amount>: deal real damage to the player from the nearest body (god mode and the bench's hidden invincibility lifted for the hit; logs client damage messages)
            {
                var r2 = Asm("RoR2");
                var body = LocalBody();
                var hcT = r2.GetType("RoR2.HealthComponent");
                var hc = body ? body.GetComponent(hcT) : null;
                if (hc == null) { Log("damage: no body"); break; }
                GameObject attacker = null; float best = float.MaxValue;
                foreach (var c in (IEnumerable)StaticGet(r2.GetType("RoR2.CharacterBody"), "readOnlyInstancesList"))
                {
                    var cb = c as Component;
                    if (cb == null || cb == body) continue;
                    float d = (cb.transform.position - body.transform.position).sqrMagnitude;
                    if (d < best) { best = d; attacker = cb.gameObject; }
                }
                var diT = r2.GetType("RoR2.DamageInfo");
                var di = Activator.CreateInstance(diT);
                diT.GetField("damage").SetValue(di, float.Parse(a[1], System.Globalization.CultureInfo.InvariantCulture));
                diT.GetField("position").SetValue(di, attacker ? attacker.transform.position : body.transform.position + body.transform.forward * 5);
                diT.GetField("attacker").SetValue(di, attacker);
                diT.GetField("procCoefficient").SetValue(di, 0f);
                var god = hcT.GetProperty("godMode");
                bool wasGod = (bool)god.GetValue(hc, null);
                god.SetValue(hc, false, null);
                if (!damageHooked)
                {
                    damageHooked = true;
                    var ev = r2.GetType("RoR2.GlobalEventManager").GetEvent("onClientDamageNotified", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    var h = typeof(MacDiag).GetMethod("OnDiagClientDamage", BindingFlags.Static | BindingFlags.NonPublic);
                    ev.AddEventHandler(null, Delegate.CreateDelegate(ev.EventHandlerType, h.MakeGenericMethod(r2.GetType("RoR2.DamageDealtMessage"))));
                }
                var comb = hcT.GetProperty("combinedHealth");
                float before = (float)comb.GetValue(hc, null);
                var cbType = r2.GetType("RoR2.CharacterBody");
                var inv = r2.GetType("RoR2.RoR2Content+Buffs").GetField("HiddenInvincibility").GetValue(null);
                var bdT = inv.GetType();
                var invIdx = bdT.GetProperty("buffIndex").GetValue(inv, null);
                var getCount = cbType.GetMethod("GetBuffCount", new[] { invIdx.GetType() });
                var setCount = cbType.GetMethod("SetBuffCount", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                int invCount = (int)getCount.Invoke(body, new[] { invIdx });
                bool hadInv = invCount > 0;
                if (hadInv) setCount.Invoke(body, new[] { invIdx, (object)0 });
                try { hcT.GetMethod("TakeDamage", new[] { diT }).Invoke(hc, new[] { di }); }
                finally
                {
                    god.SetValue(hc, wasGod, null);
                    if (hadInv) setCount.Invoke(body, new[] { invIdx, (object)invCount });
                }
                Log("damage: " + a[1] + " from " + (attacker ? attacker.name : "nowhere") + ", health " + before + " -> " + comb.GetValue(hc, null));
                break;
            }
            case "ppset":   // !ppset <SettingsType> <parameter> <value> (float, int, bool or enum name): override it in every loaded PPv2 profile (tests)
            {
                const BindingFlags F = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                int n = 0;
                foreach (var t in AppDomain.CurrentDomain.GetAssemblies())
                {
                    var pt = t.GetType("UnityEngine.Rendering.PostProcessing.PostProcessProfile");
                    if (pt == null) continue;
                    foreach (var prof in Resources.FindObjectsOfTypeAll(pt))
                        foreach (var s in (System.Collections.IList)pt.GetField("settings").GetValue(prof))
                        {
                            if (s.GetType().Name != a[1]) continue;
                            var p = s.GetType().GetField(a[2], F).GetValue(s);
                            var vf = p.GetType().GetField("value");
                            var vt = vf.FieldType;
                            object v = vt.IsEnum ? Enum.Parse(vt, a[3], true)
                                : vt == typeof(bool) ? (object)(a[3] == "1" || a[3].ToLowerInvariant() == "true")
                                : vt == typeof(int) ? (object)int.Parse(a[3])
                                : float.Parse(a[3], System.Globalization.CultureInfo.InvariantCulture);
                            vf.SetValue(p, v);
                            p.GetType().GetField("overrideState").SetValue(p, true);
                            n++;
                        }
                }
                Log("ppset: " + a[1] + "." + a[2] + " = " + a[3] + " in " + n + " profiles");
                break;
            }
            case "ppval":   // !ppval <SettingsType>: parameter values of that PPv2 effect, as blended by the scene camera's layer
            {
                const BindingFlags F = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                var cam = Camera.main;
                Component layer = null;
                foreach (var b in cam.GetComponents<Behaviour>()) if (b.GetType().Name == "PostProcessLayer") layer = b;
                if (layer == null) { Log("ppval: no PostProcessLayer"); break; }
                var bundles = layer.GetType().GetField("m_Bundles", F).GetValue(layer) as System.Collections.IDictionary;
                foreach (System.Collections.DictionaryEntry e in bundles)
                {
                    if (((Type)e.Key).Name != a[1]) continue;
                    var settings = e.Value.GetType().GetProperty("settings", F).GetValue(e.Value, null);
                    var sb = new System.Text.StringBuilder();
                    foreach (var f in settings.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public))
                    {
                        var p = f.GetValue(settings);
                        var vf = p == null ? null : p.GetType().GetField("value");
                        if (vf != null) sb.Append(' ').Append(f.Name).Append('=').Append(vf.GetValue(p));
                    }
                    Log("ppval: " + a[1] + sb);
                }
                break;
            }
            case "pp":
            {
                // !pp: components on the scene camera and the post-processing effects active in loaded volumes
                foreach (var cam in Camera.allCameras)
                    foreach (var b in cam.GetComponents<Behaviour>())
                        Log("pp: " + cam.name + " component " + b.GetType().FullName + " enabled=" + b.enabled +
                            (b.GetType().GetMethod("OnRenderImage", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) != null ? " OnRenderImage" : ""));
                foreach (var t in AppDomain.CurrentDomain.GetAssemblies())
                {
                    var vt = t.GetType("UnityEngine.Rendering.PostProcessing.PostProcessVolume");
                    if (vt == null) continue;
                    foreach (var v in UnityEngine.Object.FindObjectsOfType(vt))
                    {
                        var vb = (Behaviour)v;
                        Func<string, object> get = n => { var f = vt.GetField(n); if (f != null) return f.GetValue(v); var q = vt.GetProperty(n); return q != null ? q.GetValue(v, null) : null; };
                        var prof = get("sharedProfile") as ScriptableObject;
                        object w = get("weight"), global = get("isGlobal"), prio = get("priority");
                        var sb = new System.Text.StringBuilder();
                        if (prof != null)
                            foreach (var s in (System.Collections.IList)prof.GetType().GetField("settings").GetValue(prof))
                            {
                                var st = s.GetType();
                                var af = st.GetField("active"); bool active = af == null || (bool)af.GetValue(s);
                                var ef = st.GetField("enabled"); var en = ef == null ? null : ef.GetValue(s);
                                bool on = en != null && (bool)en.GetType().GetField("value").GetValue(en);
                                bool ov = en != null && (bool)en.GetType().GetField("overrideState").GetValue(en);
                                sb.Append(' ').Append(st.Name).Append(active ? "" : "(inactive)").Append(ov ? (on ? "=on" : "=off") : "");
                            }
                        Log(string.Format("pp: volume {0} enabled={1} global={2} weight={3} prio={4} profile={5}:{6}",
                            vb.name, vb.isActiveAndEnabled, global, w, prio, prof ? prof.name : "none", sb));
                    }
                }
                break;
            }
            case "scenedepth":   // !scenedepth: the scene camera's resolved depth (what shaders sample) and live depth at screen centre, vs ray hits on planes
                instance.StartCoroutine(SceneDepth(a.Length > 1 ? a[1] : null));
                break;
            case "depth":
                instance.StartCoroutine(instance.DumpDepth(a.Length > 1 ? a[1] : "/tmp/ror2-depth.png"));
                break;
            case "crt":   // !crt: every live CustomRenderTexture (they update on the GPU every frame when Realtime)
                foreach (var c in Resources.FindObjectsOfTypeAll<CustomRenderTexture>())
                    Log(string.Format("crt: {0} {1}x{2} {3} update={4} period={5} init={6} double={7} zones={8} material={9} shader={10} created={11}",
                        c.name, c.width, c.height, c.graphicsFormat, c.updateMode, c.updatePeriod, c.initializationMode, c.doubleBuffered,
                        c.updateZoneSpace, c.material ? c.material.name : "-", c.material ? c.material.shader.name : "-", c.IsCreated())
                        + string.Format(" initSource={0} initMaterial={1} initTexture={2} initColor={3}", c.initializationSource,
                            c.initializationMaterial ? c.initializationMaterial.name + "/" + c.initializationMaterial.shader.name : "-",
                            c.initializationTexture ? c.initializationTexture.name : "-", c.initializationColor));
                break;
            case "crtinit":   // !crtinit <OnLoad|Realtime>: switch CustomRenderTexture initialization mode (experiment)
            {
                var mode = (CustomRenderTextureUpdateMode)Enum.Parse(typeof(CustomRenderTextureUpdateMode), a[1]);
                int n = 0;
                foreach (var c in Resources.FindObjectsOfTypeAll<CustomRenderTexture>())
                    if (c.initializationMode != mode) { c.initializationMode = mode; n++; }
                Log("crtinit: " + n + " CustomRenderTextures now initialize " + mode);
                break;
            }
            case "crtmode":   // !crtmode <OnDemand|Realtime> [name filter]: switch realtime CustomRenderTextures (experiment)
            {
                var mode = (CustomRenderTextureUpdateMode)Enum.Parse(typeof(CustomRenderTextureUpdateMode), a[1]);
                int n = 0;
                foreach (var c in Resources.FindObjectsOfTypeAll<CustomRenderTexture>())
                {
                    if (a.Length > 2 && c.name.IndexOf(a[2], StringComparison.OrdinalIgnoreCase) < 0) continue;
                    if (mode == CustomRenderTextureUpdateMode.OnDemand && c.updateMode != CustomRenderTextureUpdateMode.Realtime) continue;
                    if (mode == CustomRenderTextureUpdateMode.Realtime && !crtChanged.Contains(c)) continue;
                    c.updateMode = mode; n++;
                    if (mode == CustomRenderTextureUpdateMode.OnDemand) crtChanged.Add(c); else crtChanged.Remove(c);
                }
                Log("crtmode: " + n + " CustomRenderTextures set to " + mode);
                break;
            }
            case "setglobal":   // !setglobal <name> <float>|off: hold a global shader float at a value before every camera renders (shader experiments)
            {
                if (a[2] == "off") heldGlobals.Remove(a[1]); else heldGlobals[a[1]] = float.Parse(a[2], System.Globalization.CultureInfo.InvariantCulture);
                if (!holdHooked) { holdHooked = true; Camera.onPreRender += c => { foreach (var kv in heldGlobals) Shader.SetGlobalFloat(kv.Key, kv.Value); }; }
                Log("setglobal: " + a[1] + " = " + a[2]);
                break;
            }
            case "global":   // !global <name> ...: log global shader properties (int, float and vector views)
                foreach (var n in a.Skip(1))
                    Log(string.Format("global {0}: int={1} float={2} vector={3}", n, Shader.GetGlobalInt(n), Shader.GetGlobalFloat(n), Shader.GetGlobalVector(n)));
                break;
            case "reflinfo":   // !reflinfo: the sky reflection cubemap the deferred reflection pass samples
            {
                var t = ReflectionProbe.defaultTexture;
                Log(string.Format("reflinfo: mode={0} resolution={1} custom={2} quality.aniso={3} masterTextureLimit={4}",
                    RenderSettings.defaultReflectionMode, RenderSettings.defaultReflectionResolution,
                    RenderSettings.customReflection ? RenderSettings.customReflection.name : "-",
                    QualitySettings.anisotropicFiltering, QualitySettings.masterTextureLimit));
                if (t != null)
                    Log(string.Format("reflinfo: default={0} {1} {2}x{3} mips={4} format={5} filter={6} aniso={7} hdr={8}",
                        t.name, t.dimension, t.width, t.height, t.mipmapCount, t.graphicsFormat, t.filterMode, t.anisoLevel,
                        ReflectionProbe.defaultTextureHDRDecodeValues));
                foreach (var p in FindObjectsOfType<ReflectionProbe>())
                    Log(string.Format("reflinfo: probe {0} mode={1} res={2} hdr={3} importance={4} size={5} enabled={6} tex={7}",
                        p.name, p.mode, p.resolution, p.hdr, p.importance, p.size, p.isActiveAndEnabled,
                        p.texture ? p.texture.width + " " + p.texture.graphicsFormat : "-"));
                break;
            }
            case "tex":   // !tex <global texture name> [png path]: read back any global texture
                instance.StartCoroutine(instance.DumpDepth(a.Length > 2 ? a[2] : "/tmp/ror2-tex-" + a[1] + ".png", a[1]));
                break;
            default: Log("unknown helper " + a[0]); break;
        }
    }

    static MacDiag instance;
    static readonly HashSet<CustomRenderTexture> crtChanged = new HashSet<CustomRenderTexture>();

    // Read _CameraDepthTexture back after a frame: log its range and save a grayscale picture.
    System.Collections.IEnumerator DumpDepth(string path, string texName = "_CameraDepthTexture")
    {
        yield return new WaitForEndOfFrame();
        var cam = Camera.main;
        Log("depth: camera=" + (cam ? cam.name : "none") + " path=" + (cam ? cam.actualRenderingPath.ToString() : "-") +
            " depthTextureMode=" + (cam ? cam.depthTextureMode.ToString() : "-"));
        var tex = Shader.GetGlobalTexture(texName);
        if (tex == null) { Log("depth: " + texName + " is null"); yield break; }
        var rt = tex as RenderTexture;
        Log("depth: tex=" + tex.name + " " + tex.width + "x" + tex.height + " format=" + (rt ? rt.format.ToString() + " depthBits=" + rt.depth : tex.GetType().Name) +
            " created=" + (rt ? rt.IsCreated().ToString() : "-"));
        var tmp = RenderTexture.GetTemporary(tex.width, tex.height, 0, RenderTextureFormat.ARGBFloat);
        Graphics.Blit(tex, tmp);
        var prev = RenderTexture.active; RenderTexture.active = tmp;
        var read = new Texture2D(tex.width, tex.height, TextureFormat.RGBAFloat, false);
        read.ReadPixels(new Rect(0, 0, tex.width, tex.height), 0, 0); read.Apply();
        RenderTexture.active = prev; RenderTexture.ReleaseTemporary(tmp);
        var px = read.GetPixels();
        float mn = float.MaxValue, mx = float.MinValue, sum = 0; int zeros = 0;
        foreach (var c in px) { mn = Mathf.Min(mn, c.r); mx = Mathf.Max(mx, c.r); sum += c.r; if (c.r == 0) zeros++; }
        Log(string.Format("depth: {4} r min={0} max={1} mean={2} zeroPixels={3:P1}", mn, mx, sum / px.Length, zeros / (float)px.Length, texName));
        // Stretch to the observed range so the picture is readable
        float range = Mathf.Max(mx - mn, 1e-6f);
        var vis = new Texture2D(tex.width, tex.height, TextureFormat.RGB24, false);
        var outPx = new Color[px.Length];
        for (int i = 0; i < px.Length; i++) { float v = (px[i].r - mn) / range; outPx[i] = new Color(v, v, v); }
        vis.SetPixels(outPx); vis.Apply();
        System.IO.File.WriteAllBytes(path, vis.EncodeToPNG());
        Log("depth: saved " + path);
    }

    static void Submit(string cmd)
    {
        var console = StaticGet(Asm("RoR2").GetType("RoR2.Console"), "instance");
        var m = console.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .First(x => x.Name == "SubmitCmd" && x.GetParameters().Length >= 2 && x.GetParameters()[1].ParameterType == typeof(string));
        var args = new object[m.GetParameters().Length];
        args[1] = cmd;
        for (int i = 2; i < args.Length; i++) args[i] = m.GetParameters()[i].ParameterType == typeof(bool) ? (object)false : null;
        m.Invoke(console, args);
        Log("autopilot submitted: " + cmd);
    }

    void Grab(string tag)
    {
        var path = "/tmp/ror2-run-" + grabs++ + "-" + tag + ".png";
        ScreenCapture.CaptureScreenshot(path);
        Log("grab " + path);
    }

    void Autopilot(float now)
    {
        string scene = SceneManager.GetActiveScene().name;
        try
        {
            switch (apStage)
            {
                case "wait-title":
                    if (scene == "title") { apStage = "title"; apAt = now + 8; }
                    break;
                case "title":
                    if (now >= apAt)
                    {
                        Grab("title");
                        if (apMode.Contains("audio"))
                        {
                            Helper(new[] { "capture", "/tmp/ror2-title-audio.wav" });
                            apStage = "audio"; apAt = now + 15;
                            break;
                        }
                        var cfg = apMode;
                        var m = System.Text.RegularExpressions.Regex.Match(cfg, @"stage=(\w+)");
                        if (m.Success) Submit("run_scene_override " + m.Groups[1].Value);
                        if (cfg.Contains("host"))
                        {
                            // Multiplayer host test: Steam lobby + listen server (GameServer, P2P).
                            Submit("steam_id");
                            if (cfg.Contains("gsp2p")) Submit("steam_p2p_use_steam_server 1");
                            Submit("steam_lobby_create");
                            apStage = "host-lobby"; apAt = now + 10;
                            break;
                        }
                        Submit("transition_command \"gamemode ClassicRun; host 0;\"");
                        apStage = "wait-lobby"; apAt = now + 60;
                    }
                    break;
                case "audio":
                    if (now >= apAt) { Helper(new[] { "endcapture" }); apStage = "done"; Log("autopilot: finished"); }
                    break;
                case "host-lobby":
                    if (now >= apAt)
                    {
                        Submit("steam_lobby_id");
                        Submit("transition_command \"gamemode ClassicRun; host 1;\"");
                        apStage = "wait-lobby"; apAt = now + 60;
                    }
                    break;
                case "wait-lobby":
                    if (scene == "lobby") { apStage = "lobby"; apAt = now + 8; }
                    else if (now >= apAt) { Log("autopilot: no lobby, scene=" + scene); apStage = "done"; }
                    break;
                case "lobby":
                    if (now >= apAt)
                    {
                        Grab("lobby");
                        var mode = apMode;
                        if (mode.Contains("host"))
                        {
                            foreach (var c in new[] { "steam_lobby_id", "steam_lobby_print_members", "steam_lobby_print_data", "steam_server_print_info" })
                                try { Submit(c); } catch (Exception e) { Log(c + " failed: " + (e.InnerException ?? e).Message); }
                            apStage = "done"; break;
                        }
                        if (mode.Contains("lobby")) { apStage = "done"; break; }
                        Submit("pregame_start_run"); apStage = "wait-stage"; apAt = now + 90;
                    }
                    break;
                case "wait-stage":
                    if (scene != "lobby" && scene != "title" && scene != "loadingbasic")
                    { Log("autopilot: in stage " + scene); apStage = "stage"; apAt = now + 30; godPending = true; }
                    else if (now >= apAt) { Log("autopilot: no stage, scene=" + scene); apStage = "done"; }
                    break;
                case "stage":
                    if (apMode.StartsWith("bench")) { apStage = "done"; break; }   // MacBench takes over in the stage
                    if (now >= apAt)
                    {
                        DumpHud();
                        apStage = "burst"; burstLeft = 10; apAt = now;
                    }
                    break;
                case "burst":
                    if (burstLeft == 5) SwapHealthShader();
                    if (now >= apAt && burstLeft-- > 0) { Grab(scene); apAt = now + 0.25f; }
                    else if (burstLeft <= 0) { apStage = "done"; Log("autopilot: finished"); }
                    break;
            }
        }
        catch (Exception e) { Log("autopilot error in " + apStage + ": " + e); apStage = "done"; }
    }
}

// !lighthard2: forces directional lights' shadows to Hard late in every frame (after scripts such as
// NGSS_Directional set them back to Soft in Update), to test which shadow collector Unity then uses
[DefaultExecutionOrder(32000)]
public class MacDiagLightHard : MonoBehaviour
{
    void LateUpdate()
    {
        foreach (var l in FindObjectsOfType<Light>())
            if (l.type == LightType.Directional && l.shadows == LightShadows.Soft) l.shadows = LightShadows.Hard;
    }
}

// !fire: keeps the local player's primary attack pressed (after the player controller wrote this frame's
// input), so items and attacks produce their usual load during benchmarks
[DefaultExecutionOrder(32000)]
public class MacDiagFire : MonoBehaviour
{
    System.Reflection.FieldInfo skill1;
    System.Reflection.MethodInfo push;
    Component lastBody, bank;
    float nextCount;
    void Awake() { DontDestroyOnLoad(gameObject); }
    void Update()
    {
        var body = MacDiag.LocalBodyForTools();
        if (body != lastBody) { lastBody = body; bank = body ? body.GetComponent(MacDiag.Asm("RoR2").GetType("RoR2.InputBankTest")) : null; }
        if (bank == null) return;
        if (skill1 == null) { skill1 = bank.GetType().GetField("skill1"); push = skill1.FieldType.GetMethod("PushState"); }
        if (Time.unscaledTime >= nextCount)
        {
            nextCount = Time.unscaledTime + 10f;
            var bodies = FindObjectsOfType(MacDiag.Asm("RoR2").GetType("RoR2.CharacterBody")).Length;
            Debug.Log("[MacDiag] fire: " + bodies + " characters alive, " + FindObjectsOfType(Type.GetType("UnityEngine.ParticleSystem, UnityEngine.ParticleSystemModule")).Length + " particle systems");
        }
        object state = skill1.GetValue(bank);
        push.Invoke(state, new object[] { true });
        skill1.SetValue(bank, state);
    }
}

