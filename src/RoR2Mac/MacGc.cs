// Fewer garbage collections (called at startup by MacFps.Boot).
//
// Unity's Mono uses the Boehm collector, which starts a collection whenever the program has allocated
// more than heap size / free-space divisor since the last one. In heavy late-game fights RoR2
// allocates enough to collect 14-15 times a minute, and every collection makes its frame ~6 ms longer.
// A divisor of 1 lets the heap fill once before collecting: measured in a late-game scene (40 min run
// timer, 150 items, ~40 enemies) on an M2: 4-5 collections a minute, 1% lows 47-55 -> 60-63 fps,
// worst frame 49 -> 24 ms. Nothing in the game changes; the collector just
// runs less often.
//
// Opt-in, because the game then uses ~120-150 MB more memory: launch option -fewergc (divisor 1), or
// RoR2_MAC_GC_DIVISOR=<n> for another divisor (0 leaves Mono's default). GC_FREE_SPACE_DIVISOR in the
// environment (read by the collector itself) is left alone.
using System;
using System.Runtime.InteropServices;
using UnityEngine;

public static class MacGc
{
    [DllImport("__Internal")] static extern UIntPtr GC_get_free_space_divisor();
    [DllImport("__Internal")] static extern void GC_set_free_space_divisor(UIntPtr value);

    static bool done;

    public static void Configure()
    {
        if (done) return;
        done = true;
        try
        {
            if (Environment.GetEnvironmentVariable("GC_FREE_SPACE_DIVISOR") != null) return;
            int want = MacSettings.LaunchFlag("fewergc") ? 1 : 0;
            var env = Environment.GetEnvironmentVariable("RoR2_MAC_GC_DIVISOR");
            if (env != null && !int.TryParse(env, out want))
            {
                Debug.Log("[RoR2Mac] ignored RoR2_MAC_GC_DIVISOR=" + env + " (expected a whole number)");
                want = MacSettings.LaunchFlag("fewergc") ? 1 : 0;
            }
            if (want <= 0) return;
            ulong before = GC_get_free_space_divisor().ToUInt64();
            GC_set_free_space_divisor(new UIntPtr((ulong)want));
            Debug.Log("[RoR2Mac] GC free-space divisor " + before + " -> " + want + " (fewer collections)");
        }
        catch (Exception e) { Debug.Log("[RoR2Mac] GC tuning not available: " + e.Message); }
    }
}
