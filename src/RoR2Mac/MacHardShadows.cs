// "Hard" shadows that are actually hard (attached at startup next to MacFps).
//
// The game's sun shadows come from NGSS (Next-Gen Soft Shadows), which replaces Unity's screen-space
// shadow shader and forces the sun light to Soft every frame. Its shader does have hard sub-shaders,
// but this Unity version never selects them: with the game's shadow setting on Hard
// (QualitySettings.shadows = HardOnly) the full soft filter still runs, with the same image and cost as
// Soft. On Windows this is very likely the same (shared engine code; not verified there).
//
// While the setting is Hard, this collapses NGSS's filter right before every camera renders: softness and
// filter size 0 and the fewest samples, so every tap lands on the same spot and each pixel gets one
// hardware-filtered shadow test, i.e. a hard shadow edge. (The shader clamps sample counts to at least
// 4; the shader converter's sample-count floor lets them go down to one.) NGSS's own values are
// remembered while the setting is not Hard and put back when it changes away from Hard.
//
// Opt-in, because it changes the look compared with Windows: launch option -truehardshadows (or
// RoR2_MAC_TRUE_HARD_SHADOWS=1).
//
// Also here, opt-in for the same reason: launch option -shadowsamples <n> caps NGSS's blocker-search and
// filter sample counts per pixel at n while shadows are not Hard (soft shadows with fewer taps: cheaper,
// a little grainier at the edges). NGSS's own counts are kept and come back without the option.
using System;
using UnityEngine;

public class MacHardShadows : MonoBehaviour
{
    static readonly bool hardOn = MacSettings.LaunchFlag("truehardshadows") || Environment.GetEnvironmentVariable("RoR2_MAC_TRUE_HARD_SHADOWS") == "1";
    static readonly int sampleCap = SampleCap();
    static readonly bool off = !hardOn && sampleCap == 0;
    // (indices in Keys of the two sample counts)
    const int TestSamples = 3, FilterSamples = 4;
    static bool capping, capLogged;

    // -shadowsamples <n> (or -shadowsamples=<n>), 1..64
    static int SampleCap()
    {
        var args = MacSettings.Args();
        for (int i = args.Length - 1; i >= 0; i--)   // (last one wins, see MacSettings.Args)
        {
            string v = null;
            if (string.Equals(args[i], "-shadowsamples", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) v = args[i + 1];
            else if (args[i].StartsWith("-shadowsamples=", StringComparison.OrdinalIgnoreCase)) v = args[i].Substring(15);
            if (v == null) continue;
            int n;
            if (int.TryParse(v, out n) && n >= 1) return Math.Min(n, 64);
            Debug.Log("[RoR2Mac] ignored -shadowsamples " + v + " (expected a whole number like 4)");
        }
        return 0;
    }
    // (sample counts of 1 need the converter's NGSS count floor, tools/shaderconv/convert.py; without it
    // the shader clamps them back to 4)
    static readonly string[] Keys = { "NGSS_GLOBAL_SOFTNESS", "NGSS_PCSS_FILTER_DIR_MIN", "NGSS_PCSS_FILTER_DIR_MAX",
                                      "NGSS_TEST_SAMPLERS_DIR", "NGSS_FILTER_SAMPLERS_DIR" };
    static readonly float[] Hard = { 0f, 0f, 0f, 1f, 1f };
    static readonly int[] ids = new int[Keys.Length];
    static readonly float[] saved = new float[Keys.Length];
    static readonly float[] applied = new float[Keys.Length];
    static bool haveSaved, overriding, logged;

    // The host object can be replaced on scene loads (several instances over a session), so the camera
    // hook is static, added once and never removed: removing it from a destroyed instance would remove
    // it for all
    static bool hooked;

    void Start()
    {
        if (off || hooked) return;
        hooked = true;
        for (int i = 0; i < Keys.Length; i++) ids[i] = Shader.PropertyToID(Keys[i]);
        Camera.onPreRender += BeforeRender;
    }

    // Started on Hard, so NGSS's values were never seen: have NGSS apply them again (its Update skips
    // that once set up when NGSS_NO_UPDATE_ON_PLAY is on)
    static void ResetNgss()
    {
        try
        {
            Type t = null;
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                if ((t = a.GetType("NGSS_Directional")) != null) break;
            var f = t == null ? null : t.GetField("isSetup", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            if (f == null) return;
            foreach (var o in FindObjectsOfType(t)) f.SetValue(o, false);
        }
        catch (Exception e) { Debug.Log("[RoR2Mac] hard shadows: could not reset NGSS: " + e.Message); }
    }

    static void BeforeRender(Camera cam)
    {
        if (hardOn && QualitySettings.shadows == ShadowQuality.HardOnly)
        {
            if (!overriding)
            {
                overriding = true;
                if (!logged) { logged = true; Debug.Log("[RoR2Mac] hard shadows: NGSS filter collapsed while shadows are set to Hard"); }
            }
            for (int i = 0; i < ids.Length; i++) Shader.SetGlobalFloat(ids[i], Hard[i]);
            return;
        }
        if (overriding)
        {
            overriding = false;
            if (haveSaved) for (int i = 0; i < ids.Length; i++) Shader.SetGlobalFloat(ids[i], saved[i]);
            else ResetNgss();
            Debug.Log("[RoR2Mac] hard shadows: shadows no longer Hard, NGSS filter " + (haveSaved ? "restored" : "re-applied by NGSS"));
            logged = false;
            return;
        }
        // Not Hard: remember NGSS's current values (it may set them only once); a value that is still the
        // one the sample cap set last frame is not NGSS's
        for (int i = 0; i < ids.Length; i++)
        {
            float cur = Shader.GetGlobalFloat(ids[i]);
            if (!(capping && (i == TestSamples || i == FilterSamples) && cur == applied[i])) saved[i] = cur;
        }
        haveSaved = true;
        if (sampleCap > 0 && QualitySettings.shadows != ShadowQuality.Disable)
        {
            for (int i = TestSamples; i <= FilterSamples; i++)
            {
                applied[i] = Mathf.Min(saved[i], sampleCap);
                Shader.SetGlobalFloat(ids[i], applied[i]);
            }
            capping = true;
            if (!capLogged && saved[FilterSamples] > 0f)
            {
                capLogged = true;
                Debug.Log("[RoR2Mac] -shadowsamples " + sampleCap + ": soft shadow samples " + saved[TestSamples] + "/" + saved[FilterSamples] +
                          " -> " + applied[TestSamples] + "/" + applied[FilterSamples] + " (blocker search/filter)");
            }
        }
    }
}
