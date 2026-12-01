// Shadow resolution that does what the setting says (attached at startup next to MacFps).
//
// The game's Shadow Resolution setting only sets QualitySettings.shadowResolution, and NGSS (the sun's
// soft-shadow add-on) leaves the sun's shadow map size to Unity. Unity scales that size with the
// screen and caps it at 4096 (measured with MacDiag !shadowmap, 4 cascades): at 1280x720 Low/Medium/
// High/Very High give 1024/2048/4096/4096, at 2560x1440 2048/4096/4096/4096. So Very High is never
// above High, and on a 1440p screen everything from Medium up is the same.
//
// With this on, the sun's shadow map gets a fixed size per setting, the same on every screen and
// doubling per step: Low 1024, Medium 2048, High 4096, Very High 8192 (the whole shadow atlas: with
// 4 cascades each cascade gets half of each side). Very High costs ~256 MB instead of ~64 MB.
//
// Set right before every camera culls, through the light's public shadowCustomResolution (no game
// code or assets changed). Only lights that NGSS (or nothing) left at "use the quality setting"
// (custom resolution 0 or below) or that this set itself are touched: a mod or scene that picks its own
// size is left alone.
//
// Opt-in, because it changes the look and memory compared with Windows: launch option -trueshadowres
// (or RoR2_MAC_TRUE_SHADOW_RES=1).
using System;
using UnityEngine;

public class MacShadowResolution : MonoBehaviour
{
    static readonly bool on = MacSettings.LaunchFlag("trueshadowres") || Environment.GetEnvironmentVariable("RoR2_MAC_TRUE_SHADOW_RES") == "1";
    static bool hooked;
    static Light[] lights = new Light[0];
    static int scanFrame = -1000, lastSize;

    void Start()
    {
        if (!on || hooked) return;
        hooked = true;
        Camera.onPreCull += BeforeCull;
        Debug.Log("[RoR2Mac] shadow resolution: fixed sizes per setting (Low 1024, Medium 2048, High 4096, Very High 8192)");
    }

    static int SizeFor(ShadowResolution r)
    {
        switch (r)
        {
            case ShadowResolution.Low: return 1024;
            case ShadowResolution.Medium: return 2048;
            case ShadowResolution.High: return 4096;
            case ShadowResolution.VeryHigh: return 8192;
            default: return 0;
        }
    }

    static void BeforeCull(Camera cam)
    {
        // (lights come and go with stages: look again every few seconds, cheap)
        if (Time.frameCount - scanFrame > 300) { lights = FindObjectsOfType<Light>(); scanFrame = Time.frameCount; }
        int size = SizeFor(QualitySettings.shadowResolution);
        if (size == 0) return;
        foreach (var l in lights)
        {
            if (l == null || l.type != LightType.Directional || l.shadows == LightShadows.None) continue;
            int cur = l.shadowCustomResolution;
            if (cur == size) continue;
            if (cur > 0 && cur != lastSize) continue;   // someone else chose a size
            l.shadowCustomResolution = size;
        }
        if (size != lastSize)
        {
            Debug.Log("[RoR2Mac] shadow resolution: " + QualitySettings.shadowResolution + " -> " + size);
            lastSize = size;
        }
    }
}
