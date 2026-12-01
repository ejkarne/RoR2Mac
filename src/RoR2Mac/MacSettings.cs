// Graphics settings and launch options for the macOS port (hooked into RoR2.dll by src/ILPatcher).
//
// Like the Windows game (and a native Mac release), the settings live in the game's config.cfg, which
// Steam Cloud syncs: a Windows PC and this Mac share resolution, window mode and quality settings.
// RoR2_MAC_LOCAL_GRAPHICS=1 keeps the hardware-specific graphics/display settings in a Mac-only file
// instead (persistentDataPath/mac_graphics.cfg; everything else, audio, HUD, language, gameplay
// toggles and controls, stays shared).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using RoR2;
using Path = System.IO.Path;
using UnityEngine;
using Zio;

public static class MacSettings
{
    static readonly string[] LocalKeys = {
        "resolution", "window_mode", "resolution_scale", "vsync_count", "fps_max",
        "master_texture_limit", "anisotropic_filtering", "shadow_resolution", "shadow_cascades",
        "shadow_distance", "r_shadows", "r_softparticles", "r_lod_bias", "r_lod_max", "r_foliagewind",
        "pp_aa", "pp_ao", "pp_bloom", "pp_motionblur", "vfxbudget_particle_cost_bias",
    };

    static readonly bool localFile = Environment.GetEnvironmentVariable("RoR2_MAC_LOCAL_GRAPHICS") == "1";
    static readonly Dictionary<string, string> cloudValues = new Dictionary<string, string>();
    static string cloudConfigPath;
    // Set once the Mac file has been applied this session. Saves before that (e.g. the game quitting
    // during startup) would write RoR2's defaults over the player's settings, so they're skipped.
    static bool applied;

    // Launch options come from the command line only, as for any Steam game (Steam's launch options
    // or the RoR2Mac compatibility tool's rows).
    public static string[] Args()
    {
        return Environment.GetCommandLineArgs();
    }

    // -halfao: PPv2's ambient occlusion at half resolution (~7% faster at 1440p, slightly softer AO).
    // src/ILPatcher gives MultiScaleVO a size shift field; 0 (default) keeps full resolution.
    static bool halfAoApplied;
    public static void ApplyHalfAo()
    {
        if (halfAoApplied || !LaunchFlag("halfao")) return;
        halfAoApplied = true;
        try
        {
            var t = Type.GetType("UnityEngine.Rendering.PostProcessing.MultiScaleVO, Unity.Postprocessing.Runtime");
            var f = t == null ? null : t.GetField("MacResolutionShift", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
            if (f == null) { Debug.Log("[RoR2Mac] -halfao not available in this build (post-processing code didn't match)"); return; }
            f.SetValue(null, 1);
            Debug.Log("[RoR2Mac] -halfao: ambient occlusion at half resolution");
        }
        catch (Exception e) { Debug.Log("[RoR2Mac] -halfao failed: " + e.Message); }
    }

    // Opt-in launch switches (e.g. -truehardshadows, -fewergc): true when the flag is given
    public static bool LaunchFlag(string name)
    {
        foreach (var a in Args())
            if (string.Equals(a, "-" + name, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    // Launch option -renderscale <0.25..1> (or -renderscale=<v>): render scale for this session only.
    // It is applied after the settings are loaded and never saved; the saved resolution_scale stays as it was,
    // unless it is changed in the console during the session.
    static string launchScale, savedScale;

    static string LaunchScale()
    {
        var args = Args();
        for (int i = args.Length - 1; i >= 0; i--)   // (last one wins)
        {
            string v = null;
            if (args[i] == "-renderscale" && i + 1 < args.Length) v = args[i + 1];
            else if (args[i].StartsWith("-renderscale=", StringComparison.Ordinal)) v = args[i].Substring(13);
            if (v == null) continue;
            float f;
            if (!float.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out f) || f <= 0f)
            {
                Debug.Log("[RoR2Mac] ignored -renderscale " + v + " (expected a number like 0.75)");
                return null;
            }
            return Mathf.Clamp(f, 0.25f, 1f).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        }
        return null;
    }

    static bool SameScale(string a, string b)
    {
        float x, y;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        return a != null && b != null && float.TryParse(a, System.Globalization.NumberStyles.Float, inv, out x) &&
               float.TryParse(b, System.Globalization.NumberStyles.Float, inv, out y) && Mathf.Abs(x - y) < 0.0005f;
    }

    static string LocalPath
    {
        get { return Path.Combine(Application.persistentDataPath, "mac_graphics.cfg"); }
    }

    public static string Get(string key)
    {
        var cv = RoR2.Console.instance != null ? RoR2.Console.instance.FindConVar(key) : null;
        return cv != null ? cv.GetString() : null;
    }

    static string Serialize(Func<string, string> value)
    {
        var sb = new StringBuilder();
        foreach (var k in LocalKeys)
        {
            var v = value(k);
            if (v != null) sb.Append(k).Append(' ').Append(v).Append(";\n");
        }
        return sb.ToString();
    }

    // Hooked at the end of Console.LoadUserConfigFile(path): the cloud config has just been applied.
    public static void AfterUserConfigLoaded(string path)
    {
        try
        {
            cloudConfigPath = path;
            cloudValues.Clear();
            if (!localFile)
            {
                applied = true;
                ApplyLaunchScale();
                return;
            }
            foreach (var k in LocalKeys) { var v = Get(k); if (v != null) cloudValues[k] = v; }

            if (!File.Exists(LocalPath))
            {
                // First run on this Mac: start from the shared values, with Mac-appropriate display defaults.
                var defaults = new Dictionary<string, string>(cloudValues);
                defaults["window_mode"] = "Windowed";
                defaults["resolution"] = "1920x1080x60";
                if (SystemInfo.systemMemorySize <= 8 * 1024)
                    defaults["master_texture_limit"] = "1"; // full-size textures push 8 GB Macs into swap
                Directory.CreateDirectory(Path.GetDirectoryName(LocalPath));
                File.WriteAllText(LocalPath, Serialize(k => defaults.ContainsKey(k) ? defaults[k] : null));
                Debug.Log("[RoR2Mac] created " + LocalPath);
            }
            RoR2.Console.instance.SubmitCmd((NetworkUser)null, File.ReadAllText(LocalPath), false);
            applied = true;
            Debug.Log("[RoR2Mac] applied Mac graphics settings from " + LocalPath);
            ApplyLaunchScale();
        }
        catch (Exception e) { Debug.LogError("[RoR2Mac] AfterUserConfigLoaded: " + e); }
    }

    static void ApplyLaunchScale()
    {
        launchScale = LaunchScale();
        if (launchScale == null) return;
        savedScale = Get("resolution_scale");
        RoR2.Console.instance.SubmitCmd((NetworkUser)null, "resolution_scale " + launchScale, false);
        Debug.Log("[RoR2Mac] -renderscale " + launchScale + " for this session (saved setting " + savedScale + " kept)");
    }

    // The value of a setting to save: the launch options' render scale is not saved (a value changed
    // in the console during the session is)
    static string Saved(string key)
    {
        string v = Get(key);
        return key == "resolution_scale" && launchScale != null && savedScale != null && SameScale(v, launchScale) ? savedScale : v;
    }

    // Hooked at the start of Console.SaveArchiveConVars(): the settings are final at this point, so
    // the Mac file is written before the game's own saves. The cloud copy is written last, and when
    // Steam is offline that write can throw, which skips everything after it in the method.
    public static void BeforeSave()
    {
        if (!localFile) return;
        if (!applied)
        {
            Debug.Log("[RoR2Mac] settings not loaded yet this session; not saving Mac graphics settings");
            return;
        }
        try
        {
            File.WriteAllText(LocalPath, Serialize(Saved));
        }
        catch (Exception e) { Debug.LogError("[RoR2Mac] BeforeSave: " + e); }
    }

    // Hooked at the end of Console.SaveArchiveConVars(), after the cloud copy was written: put the
    // Windows (cloud) values of the Mac-local settings back into it, or (shared settings) the saved
    // render scale in place of the launch option's.
    public static void AfterSave()
    {
        if (!applied) return;
        try
        {
            var fix = new Dictionary<string, string>();
            if (localFile) foreach (var kv in cloudValues) fix[kv.Key] = kv.Value;
            else if (launchScale != null && savedScale != null && SameScale(Get("resolution_scale"), launchScale)) fix["resolution_scale"] = savedScale;
            if (cloudConfigPath == null || RoR2Application.cloudStorage == null || fix.Count == 0) return;
            var fs = RoR2Application.cloudStorage;
            var upath = (UPath)cloudConfigPath;
            if (!fs.FileExists(upath)) return;
            var lines = fs.ReadAllText(upath).Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                var line = lines[i].Trim();
                int sp = line.IndexOf(' ');
                if (sp <= 0) continue;
                var key = line.Substring(0, sp);
                string original;
                if (fix.TryGetValue(key, out original)) lines[i] = key + " " + original + ";";
            }
            fs.WriteAllText(upath, string.Join("\n", lines));
        }
        catch (Exception e) { Debug.LogError("[RoR2Mac] AfterSave: " + e); }
    }
}
