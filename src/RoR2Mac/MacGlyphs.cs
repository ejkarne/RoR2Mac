// Controller button pictures for controllers that arrive through SDL2.
//
// RoR2.Glyphs looks up a button picture by (controller name, element number). Its tables are numbered
// the way Rewired's own definition for that controller type numbers its elements (Xbox: 6 = A, 8 = X,
// 10 = LB; Switch Pro: 4 = B, 8 = L, 9 = R, ...). On the Mac every controller comes through SDL2 as
// Rewired's generic "Gamepad" type, numbered differently (4 = A/bottom, 6 = X/left, 8 = L1, 10 = R1), so a
// virtual Xbox pad from Steam Input showed the wrong pictures. The IL patcher (PatchGlyphs) passes the
// element number through Translate first: for a controller whose type the game has no definition of,
// the number is carried over to the definition the game pairs with that name (its DefaultControllerMaps
// fields), position by position through Rewired's Gamepad template, from Rewired's own data. Anything
// this can't work out keeps the number as it was.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Rewired;

public static class MacGlyphs
{
    static readonly Dictionary<string, Dictionary<int, int>> tables = new Dictionary<string, Dictionary<int, int>>();
    static HashSet<Guid> known;
    static Dictionary<string, Guid> nameToGuid;
    static object dataFiles;

    public static int Translate(string controllerName, int elementId)
    {
        try
        {
            if (controllerName == null || !ReInput.isReady) return elementId;
            Joystick joystick = null;
            foreach (var j in ReInput.controllers.Joysticks) if (j.name == controllerName) { joystick = j; break; }
            if (joystick == null) return elementId;
            Init();
            if (known.Contains(joystick.hardwareTypeGuid)) return elementId;   // (a type the game knows: its own numbering)
            Guid target;
            if (!nameToGuid.TryGetValue(controllerName, out target)) { Note("no controller type paired with the name " + controllerName); return elementId; }
            string key = joystick.hardwareTypeGuid + ">" + target;
            Dictionary<int, int> table;
            if (!tables.TryGetValue(key, out table))
            {
                tables[key] = table = Build(joystick.hardwareTypeGuid, target);
                if (table == null) Note("no template data for " + joystick.hardwareTypeGuid + " and " + target);
            }
            int mapped;
            return table != null && table.TryGetValue(elementId, out mapped) ? mapped : elementId;
        }
        catch (Exception e)
        {
            if (!failed) { failed = true; UnityEngine.Debug.Log("[RoR2Mac] button pictures: " + e); }
            return elementId;
        }
    }
    static bool failed;

    // The game's own pairs of controller type and names (RoR2.DefaultControllerMaps' public fields)
    static void Init()
    {
        if (known != null) return;
        known = new HashSet<Guid>();
        nameToGuid = new Dictionary<string, Guid>();
        var t = typeof(RoR2.DefaultControllerMaps);
        Func<string, Guid> guid = n => { var f = t.GetField(n, BindingFlags.Public | BindingFlags.Static); return f != null && f.FieldType == typeof(Guid) ? (Guid)f.GetValue(null) : Guid.Empty; };
        Func<string, string> name = n => { var f = t.GetField(n, BindingFlags.Public | BindingFlags.Static); return f != null && f.FieldType == typeof(string) ? (string)f.GetValue(null) : null; };
        foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
            if (f.FieldType == typeof(Guid)) known.Add((Guid)f.GetValue(null));
        var all = t.GetField("defaultControllerGuids", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        if (all != null && all.GetValue(null) is Guid[]) foreach (var g in (Guid[])all.GetValue(null)) known.Add(g);
        known.Remove(Guid.Empty);
        known.Remove(guid("gamepadTemplateGuid"));   // (a template, not a controller type)
        Action<string, string> pair = (n, g) => { var s = name(n); var id = guid(g); if (!string.IsNullOrEmpty(s) && id != Guid.Empty) nameToGuid[s] = id; };
        pair("xbox360ControllerName", "xbox360ControllerGuid");
        pair("xboxOneControllerName", "xboneControllerGuid");
        pair("steamControllerName", "xboneControllerGuid");
        pair("dualshock4ControllerName", "PS4Guid");
        pair("dualshock4ControllerNameAlt", "PS4Guid");
        pair("dualSenseController", "PS5Guid");
        pair("switchControllerName", "switchHandheldGuid");
        pair("switchProControllerName", "switchProGuid");
        pair("switchProControllerNameAlt", "switchProGuid");
        // (names the game gives the Xbox pictures without a field: XInput's own)
        if (!nameToGuid.ContainsKey("XInput Gamepad") && guid("xboneControllerGuid") != Guid.Empty) nameToGuid["XInput Gamepad"] = guid("xboneControllerGuid");
    }

    // element of `from` -> Gamepad template element -> element of `to`, from Rewired's template data
    static Dictionary<int, int> Build(Guid from, Guid to)
    {
        if (dataFiles == null)
            foreach (var f in typeof(ReInput).GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public))
                if (f.FieldType.FullName == "Rewired.Data.ControllerDataFiles") dataFiles = f.GetValue(null);
        if (dataFiles == null) return null;
        var templates = Get(dataFiles, "joystickTemplates") as IEnumerable;
        if (templates == null) return null;
        foreach (var tm in templates)
        {
            Dictionary<int, int> fromToTemplate = null, templateToTo = null;
            foreach (var j in (IEnumerable)Get(tm, "joysticks"))
            {
                Guid g;
                try { g = new Guid((string)Get(j, "joystickGuid")); } catch (Exception) { continue; }
                if (g != from && g != to) continue;
                var pairs = new Dictionary<int, int>();
                foreach (var m in (IEnumerable)Get(j, "elementIdentifierMappings"))
                {
                    int tid = Convert.ToInt32(Get(m, "templateId")), jid = Convert.ToInt32(Get(m, "joystickId"));
                    if (g == from) { if (!pairs.ContainsKey(jid)) pairs[jid] = tid; }
                    else if (!pairs.ContainsKey(tid)) pairs[tid] = jid;
                }
                if (g == from) fromToTemplate = pairs; else templateToTo = pairs;
            }
            if (fromToTemplate == null || templateToTo == null) continue;
            var table = new Dictionary<int, int>();
            foreach (var kv in fromToTemplate)
            {
                int target;
                if (templateToTo.TryGetValue(kv.Value, out target)) table[kv.Key] = target;
            }
            UnityEngine.Debug.Log("[RoR2Mac] button pictures for controller type " + from + " use the numbering of " + to + " (" + table.Count + " elements)");
            return table;
        }
        return null;
    }

    static readonly HashSet<string> noted = new HashSet<string>();
    static void Note(string s) { if (noted.Add(s)) UnityEngine.Debug.Log("[RoR2Mac] button pictures: " + s); }

    static object Get(object o, string name)
    {
        for (var t = o.GetType(); t != null; t = t.BaseType)
        {
            var f = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (f != null) return f.GetValue(o);
            var p = t.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (p != null) return p.GetValue(o, null);
        }
        return null;
    }
}
