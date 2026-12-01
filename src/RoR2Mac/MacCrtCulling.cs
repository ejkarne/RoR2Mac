// Stop redrawing animated CustomRenderTextures that nothing can show (attached at startup next to MacFps).
//
// The game keeps ~18 animated 512x512 CustomRenderTextures (caustics, cloud shadows, glows of other
// stages and DLCs) loaded everywhere. They initialize from an animated material every frame
// (initializationMode Realtime), some also update every frame: ~1 ms of GPU time per frame at 1440p on
// an M2, on every stage, for textures that are usually not on screen.
//
// A texture is paused (initialization and update on load/on demand, so it keeps its last content) only
// when both hold:
//  - the game's Addressables catalog places it under Assets/RoR2/<DLC>/Scenes/... of a DLC (or the base
//    game) other than the current stage's. Textures anywhere else (items, portals, game modes) can be
//    spawned on any stage and are never paused, and a stage's own DLC textures resume the moment it
//    loads;
//  - two scans in a row find no user: no material referencing it on any renderer in the loaded scenes
//    (active or not, including particle trails), projector, terrain or skybox, and no light using it
//    as a cookie.
// Scans run 2, 8 and 20 s after each scene load and every 10 s (the 10 s ones can only resume), spread
// over frames (2 ms of work per frame at most; a scan is 2-8 ms of work in all). Measured at 1440p on
// an M2 with shadows + Sobel + SMAA: +2 to +5% fps depending on the stage, with the same image. RoR2_MAC_CRT_CULLING=0 (or the file
// /tmp/ror2-crt-culling-off) turns it off.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.UI;

public class MacCrtCulling : MonoBehaviour
{
    const double BudgetMs = 2.0;   // scanning work per frame
    readonly System.Diagnostics.Stopwatch budget = new System.Diagnostics.Stopwatch();
    bool OverBudget() { return budget.Elapsed.TotalMilliseconds >= BudgetMs; }   // restarted after each yield

    class State { public CustomRenderTextureUpdateMode init, update; public bool paused; }
    readonly Dictionary<CustomRenderTexture, State> states = new Dictionary<CustomRenderTexture, State>();
    readonly HashSet<CustomRenderTexture> used = new HashSet<CustomRenderTexture>();
    readonly Dictionary<Material, List<CustomRenderTexture>> materialUses = new Dictionary<Material, List<CustomRenderTexture>>();
    readonly List<Material> mats = new List<Material>();
    static readonly bool off = Environment.GetEnvironmentVariable("RoR2_MAC_CRT_CULLING") == "0" ||
                               System.IO.File.Exists("/tmp/ror2-crt-culling-off");   // for A/B runs (open drops env vars)
    int paused;

    static void Log(string s) { Debug.Log("[RoR2Mac] crt: " + s); }

    void Start()
    {
        if (off) return;
        var file = System.IO.Path.Combine(Application.streamingAssetsPath, "aa/catalog.json");
        System.Threading.ThreadPool.QueueUserWorkItem(_ => LoadCatalog(file));
        UnityEngine.SceneManagement.SceneManager.sceneLoaded += (scene, mode) => { fullScanAt = new[] { 2f, 8f, 20f }; materialUses.Clear(); ResumeForStage(); };
        UnityEngine.SceneManagement.SceneManager.activeSceneChanged += (from, to) => ResumeForStage();
        StartCoroutine(Loop());
    }

    // Seconds after a scene load at which to run full scans (only these can pause a texture). In
    // between, a scan every 10 s can resume textures but never pauses one.
    float[] fullScanAt = { 2f, 8f, 20f };
    float sceneTime;
    readonly HashSet<CustomRenderTexture> unusedLastFullScan = new HashSet<CustomRenderTexture>();

    IEnumerator Loop()
    {
        float lastLight = 0f;
        while (true)
        {
            float[] plan = fullScanAt;
            fullScanAt = null;
            if (plan != null)
            {
                sceneTime = Time.realtimeSinceStartup;
                foreach (var at in plan)
                {
                    while (Time.realtimeSinceStartup - sceneTime < at && fullScanAt == null) yield return null;
                    if (fullScanAt != null) break;   // another scene was loaded meanwhile: start over
                    yield return Scan(true);
                }
                continue;
            }
            if (Time.realtimeSinceStartup - lastLight > 10f) { lastLight = Time.realtimeSinceStartup; yield return Scan(false); }
            yield return new WaitForSecondsRealtime(1f);
        }
    }

    IEnumerator Scan(bool full)
    {
        float started = Time.realtimeSinceStartup;
        var work = System.Diagnostics.Stopwatch.StartNew();
        int frames = 0;
        // The animated textures and the materials that sample them
        var crts = new List<CustomRenderTexture>();
        foreach (var c in Resources.FindObjectsOfTypeAll<CustomRenderTexture>())
            if (c != null && (states.ContainsKey(c) || c.initializationMode == CustomRenderTextureUpdateMode.Realtime ||
                              c.updateMode == CustomRenderTextureUpdateMode.Realtime))
                crts.Add(c);
        if (crts.Count == 0) yield break;
        // Each FindObjectsOfType walks every object of the scene: one per frame
        work.Stop(); frames++; yield return null; work.Start();
        budget.Reset(); budget.Start();
        used.Clear();
        // Renderers in loaded scenes, active or not (they may be shown later)
        var renderers = FindObjectsOfType<Renderer>(true);
        for (int i = 0; i < renderers.Length; i++)
        {
            var r = renderers[i];
            if (r == null) continue;
            r.GetSharedMaterials(mats);
            foreach (var m in mats) MarkMaterial(m);
            if (OverBudget()) { work.Stop(); frames++; yield return null; work.Start(); budget.Reset(); budget.Start(); }
        }
        double rendererMs = work.Elapsed.TotalMilliseconds;
        work.Stop(); frames++; yield return null; work.Start();
        foreach (var p in FindObjectsOfType<Projector>(true)) MarkMaterial(p.material);
        var terrain = Type.GetType("UnityEngine.Terrain, UnityEngine.TerrainModule");   // not referenced at build time
        var template = terrain == null ? null : terrain.GetProperty("materialTemplate");
        work.Stop(); frames++; yield return null; work.Start();
        if (template != null) foreach (var t in FindObjectsOfType(terrain, true)) MarkMaterial(template.GetValue(t, null) as Material);
        MarkMaterial(RenderSettings.skybox);
        work.Stop(); frames++; yield return null; work.Start();
        // Light cookies (Siphoned Forest's sun caustics are projected this way). Graphic.material is not
        // read: it creates material instances (TextMeshPro); UI users are covered by the catalog rule.
        foreach (var l in FindObjectsOfType<Light>(true)) MarkTexture(l.cookie);
        // A used texture whose own materials sample other animated textures keeps those running too
        bool grew = true;
        while (grew)
        {
            grew = false;
            foreach (var c in crts)
            {
                if (c == null || !used.Contains(c)) continue;
                int before = used.Count;
                MarkMaterial(c.material);
                MarkMaterial(c.initializationMaterial);
                MarkTexture(c.initializationTexture);
                if (used.Count != before) grew = true;
            }
        }
        Apply(crts, full);
        if (full) Log(string.Format("full scan: {0:F1} s over {1} frames, {2:F0} ms of work ({3} renderers: {4:F0} ms, {5} materials looked up)",
            Time.realtimeSinceStartup - started, frames, work.Elapsed.TotalMilliseconds, renderers.Length, rendererMs, materialUses.Count));
    }

    // Which animated textures a material samples, looked up once per material and scene (cheaper than
    // going through every material in memory: the game keeps thousands loaded)
    readonly List<int> ids = new List<int>();
    static readonly List<CustomRenderTexture> none = new List<CustomRenderTexture>();
    void MarkMaterial(Material m)
    {
        if (m == null) return;
        List<CustomRenderTexture> l;
        if (!materialUses.TryGetValue(m, out l))
        {
            l = none;
            m.GetTexturePropertyNameIDs(ids);
            foreach (var id in ids)
            {
                var t = m.GetTexture(id) as CustomRenderTexture;
                if (t == null) continue;
                if (l == none) l = new List<CustomRenderTexture>();
                if (!l.Contains(t)) l.Add(t);
            }
            materialUses[m] = l;
        }
        foreach (var c in l) used.Add(c);
    }

    void MarkTexture(Texture t)
    {
        var c = t as CustomRenderTexture;
        if (c != null) used.Add(c);
    }

    // Where each texture lives in the game's Addressables catalog. A texture under
    // Assets/RoR2/<DLC>/Scenes/... belongs to that DLC's stages; any other location (items, portals,
    // game modes) can be spawned anywhere and is never paused. A stage texture may be paused only on a
    // stage of another DLC (or the base game), and only if the scans also find no user: the scans alone
    // missed users on some stages (light cookies, textures set from code).
    volatile Dictionary<string, List<string>> catalogPaths;   // filled by LoadCatalog on a worker thread

    // The catalog is several MB of JSON: read it off the main thread (~0.3 s), once
    void LoadCatalog(string file)
    {
        var paths = new Dictionary<string, List<string>>();
        try
        {
            var text = System.IO.File.ReadAllText(file);
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text, "\"(Assets/[^\"]+)\\.asset\""))
            {
                var path = m.Groups[1].Value;
                var name = path.Substring(path.LastIndexOf('/') + 1);
                List<string> l;
                if (!paths.TryGetValue(name, out l)) paths[name] = l = new List<string>();
                l.Add(path);
            }
        }
        catch (Exception e) { Debug.Log("[RoR2Mac] crt: catalog not readable, nothing will be paused: " + e.Message); }
        catalogPaths = paths;
    }
    static string Dlc(string path)
    {
        // "Assets/RoR2/DLC4/Scenes/fungal/..." -> "DLC4"
        var parts = path.Split('/');
        return parts.Length > 2 && parts[0] == "Assets" && parts[1] == "RoR2" ? parts[2] : null;
    }

    bool StageOfAnotherDlc(CustomRenderTexture c, string scenePath)
    {
        var catalog = catalogPaths;
        if (catalog == null) return false;                                                   // not read yet: keep running
        List<string> paths;
        if (!catalog.TryGetValue(c.name, out paths) || paths.Count == 0) return false;   // unknown: keep running
        string sceneDlc = Dlc(scenePath ?? "");
        if (sceneDlc == null) return false;
        foreach (var p in paths)
        {
            if (p.IndexOf("/Scenes/", StringComparison.Ordinal) < 0) return false;   // not a stage asset
            if (Dlc(p) == sceneDlc) return false;                                   // same DLC as this stage
        }
        return true;
    }

    // Right when a stage loads (no scan needed): its own DLC's stage textures run again
    void ResumeForStage()
    {
        string scenePath = UnityEngine.SceneManagement.SceneManager.GetActiveScene().path;
        foreach (var kv in states)
        {
            var c = kv.Key; var st = kv.Value;
            if (c == null || !st.paused || StageOfAnotherDlc(c, scenePath)) continue;
            c.initializationMode = st.init; c.updateMode = st.update; st.paused = false;
            unusedLastFullScan.Remove(c);
            paused--;
            Log("resumed " + c.name + " for " + scenePath);
        }
    }

    void Apply(List<CustomRenderTexture> crts, bool full)
    {
        string scenePath = UnityEngine.SceneManagement.SceneManager.GetActiveScene().path;
        int now = 0;
        foreach (var c in crts)
        {
            if (c == null) continue;
            State s;
            if (!states.TryGetValue(c, out s)) states[c] = s = new State { init = c.initializationMode, update = c.updateMode };
            // Pause only after two full scans in a row found no user; any scan can resume
            bool unused = !used.Contains(c) && StageOfAnotherDlc(c, scenePath);
            bool shouldPause = unused && (s.paused || (full && unusedLastFullScan.Contains(c)));
            if (full) { if (unused) unusedLastFullScan.Add(c); else unusedLastFullScan.Remove(c); }
            if (shouldPause && !s.paused)
            {
                c.initializationMode = CustomRenderTextureUpdateMode.OnLoad;
                c.updateMode = CustomRenderTextureUpdateMode.OnDemand;
                s.paused = true;
            }
            else if (!shouldPause && s.paused)
            {
                c.initializationMode = s.init;
                c.updateMode = s.update;
                s.paused = false;
                Log("resumed " + c.name);
            }
            if (s.paused) now++;
        }
        if (now != paused) { paused = now; Log(paused + " of " + crts.Count + " animated CustomRenderTextures paused (other DLC's stage textures with no user) in " + scenePath); }
    }
}
