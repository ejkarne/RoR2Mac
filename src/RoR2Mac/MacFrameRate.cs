// Caches Unity's per-frame "target frame rate" query (see ror2mac_cache_target_frame_rate in
// native-stubs/macupscale.m): the player recreates a display link every frame to read the refresh
// rate. Same frame pacing; a changed frame cap or VSync setting applies within 250 ms.
// RoR2_MAC_FRAMERATE_CACHE=0 turns it off.
using System;
using System.Runtime.InteropServices;
using UnityEngine;

public static class MacFrameRate
{
    [DllImport("macupscale")] static extern int ror2mac_cache_target_frame_rate();

    public static void Init()
    {
        if (Environment.GetEnvironmentVariable("RoR2_MAC_FRAMERATE_CACHE") == "0") return;
        try
        {
            int r = ror2mac_cache_target_frame_rate();
            if (r != 1) Debug.Log("[RoR2Mac] frame-rate query cache not installed (" + r + ")");
        }
        catch (Exception e) { Debug.Log("[RoR2Mac] frame-rate query cache: " + e.Message); }
    }
}
