// Default controller controls for controllers the game has none for (controllers through SDL2).
//
// RoR2.DefaultControllerMaps keeps hand-made default controls for a fixed list of controller types
// (Xbox 360/One, DualShock, Switch Pro, ...), by Rewired hardware GUID. For any other type it falls back
// to the Xbox controls, which on Windows is right: unknown pads there are XInput pads. On the Mac every
// controller arrives through SDL2 as Rewired's generic "Gamepad" type, so it got the Xbox controls by
// element number on a definition where those numbers are other buttons (Jump on X, Interact on L1, ...).
// The IL patcher (PatchDefaultControllerMaps) calls Lookup after the game's own list has nothing: it asks
// Rewired for that type's default controls, which Rewired builds from the game's Gamepad template
// controls (the same buttons by position as the game's Xbox and Switch Pro controls). Only when Rewired
// has none either does the game's own fallback run, as before.
using System;
using System.Collections.Generic;
using Rewired;

public static class MacControllerMaps
{
    static readonly Dictionary<string, JoystickMap> cache = new Dictionary<string, JoystickMap>();

    public static JoystickMap Lookup(Guid hardwareGuid, int category)
    {
        if (hardwareGuid == Guid.Empty || !ReInput.isReady) return null;
        string key = hardwareGuid + "/" + category;
        JoystickMap map;
        if (cache.TryGetValue(key, out map)) return map;
        try
        {
            map = ReInput.mapping.GetJoystickMapInstance(hardwareGuid, category, 0);
            if (map != null && map.AllMaps != null && map.AllMaps.Count == 0) map = null;
        }
        catch (Exception) { map = null; }
        cache[key] = map;
        UnityEngine.Debug.Log("[RoR2Mac] controls for controller type " + hardwareGuid + " (category " + category + "): "
            + (map != null ? "Rewired's defaults (" + map.AllMaps.Count + " bindings)" : "none, the game's fallback"));
        return map;
    }
}
