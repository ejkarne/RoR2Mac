// Idle image effects (attached at startup next to MacFps). Three of the game's camera passes run
// full-screen work every frame even when they have nothing to show:
//  - RoR2.PostProcessing.DamageIndicator (UI camera): with no direction indicator active its shader
//    returns the image unchanged (every indicator's strength is 0), yet it runs and makes Unity copy the
//    frame for the image-effect chain. It is disabled while no indicator is active and re-enabled on the
//    game's client damage event; that same damage message is passed on to it, so no hit is missed (while
//    disabled it isn't subscribed itself: it subscribes in OnEnable).
//  - RoR2.OutlineHighlight (scene camera): when nothing is highlighted it only copies the frame
//    (Graphics.Blit(source, destination)). It is disabled while its own NeedsHighlight() is false,
//    checked every frame before cameras render, and re-enabled as soon as it is true.
//  - Decalicious (ThreeEyedGames.DecaliciousRenderer, scene camera): before drawing deferred decals it
//    copies two G-buffer textures (two full-screen copies) whenever its material table has any entry. It
//    empties each material's decal set after drawing but never removes the material, so after the first
//    decal of a stage it copies every frame, decals in view or not. Before each camera's culling (where
//    decals queue themselves), the renderer is pointed at an empty spare table unless decals were queued
//    recently: with nothing queued it skips the copies. A decal that comes into view meanwhile queues
//    itself into the spare, which the renderer then draws as usual; its entries are moved back into the
//    renderer's own table before the next frame, which is used for the next 60 frames.
// Nothing on screen changes. Runtime only (no IL changes): the game's members are looked up by name
// (Decalicious's two types are compiled against), and if any is missing that part is left alone. RoR2_MAC_IDLE_EFFECTS=0 turns it off.
using System;
using System.Collections.Generic;
using System.Reflection;
using ThreeEyedGames;
using UnityEngine;

public class MacIdleEffects : MonoBehaviour
{
    const BindingFlags F = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    static readonly bool off = Environment.GetEnvironmentVariable("RoR2_MAC_IDLE_EFFECTS") == "0";

    Type diType, outlineType;
    FieldInfo diTimestamps, tsActive;
    MethodInfo diOnClientDamage, outlineNeeds;
    readonly HashSet<Behaviour> diSleeping = new HashSet<Behaviour>(), outlineSleeping = new HashSet<Behaviour>();
    readonly List<Behaviour> dis = new List<Behaviour>(), outlines = new List<Behaviour>();
    Camera[] cameras = new Camera[8];
    float nextScan;
    bool ready, subscribed, logged;
    int wakes;

    // Decalicious
    class DecalTables { public DecaliciousRenderer r; public Dictionary<Material, HashSet<Decal>> own, spare; public bool swapped; public int hold; }
    const int DecalHoldFrames = 60;
    FieldInfo decDeferred;
    readonly List<DecalTables> decalTables = new List<DecalTables>();
    bool decalHooked, decalLogged;
    int decalSkips, decalWakes;

    // Decalicious's normal/gloss pass copies GBuffer1 and GBuffer2 for its blending before drawing the
    // decals that have DrawNormalAndGloss on, and only those read the copies. Most of the game's decals
    // (the drop pod's scorch mark among them) draw albedo only, so the copies usually feed nothing. The IL
    // patcher (PatchDecalNormals, RoR2_MAC_DECAL_NORMALS_SKIP=0 at build time turns it off) makes that pass
    // return before the copies when this finds no such decal. Same test the pass's own draw loop makes.
    public static bool DecalNormalsSkip = true;   // (A/B switch: MacDiag `!static MacIdleEffects DecalNormalsSkip 0`)

    public static bool AnyNormalDecal(Dictionary<Material, HashSet<Decal>> table)
    {
        if (!DecalNormalsSkip || table == null) return true;
        foreach (var kv in table)
            foreach (var d in kv.Value)
                if (d != null && d.DrawNormalAndGloss) return true;
        return false;
    }

    void Start()
    {
        if (off) { enabled = false; return; }
        try
        {
            var asm = typeof(RoR2.RoR2Application).Assembly;
            diType = asm.GetType("RoR2.PostProcessing.DamageIndicator");
            outlineType = asm.GetType("RoR2.OutlineHighlight");
            if (diType != null)
            {
                diTimestamps = diType.GetField("_indicatorTimestamps", F);
                diOnClientDamage = diType.GetMethod("OnClientDamage", F);
                var tsType = diTimestamps != null ? diTimestamps.FieldType.GetElementType() : null;
                tsActive = tsType != null ? tsType.GetField("isActive", F) : null;
                if (diTimestamps == null || diOnClientDamage == null || tsActive == null) diType = null;
            }
            if (outlineType != null)
            {
                outlineNeeds = outlineType.GetMethod("NeedsHighlight", F);
                if (outlineNeeds == null || outlineNeeds.GetParameters().Length != 0 || outlineNeeds.ReturnType != typeof(bool)) outlineType = null;
                else MacOutline.Init(outlineType);
            }
            if (diType != null)
            {
                RoR2.GlobalEventManager.onClientDamageNotified += OnClientDamage;
                subscribed = true;
            }
            decDeferred = typeof(DecaliciousRenderer).GetField("_deferredDecals", F);
            if (decDeferred != null && decDeferred.FieldType == typeof(Dictionary<Material, HashSet<Decal>>))
            {
                Camera.onPreCull += OnCameraPreCull;
                decalHooked = true;
            }
            ready = diType != null || outlineType != null || decalHooked;
            Debug.Log("[RoR2Mac] idle image effects: damage indicator " + (diType != null ? "on" : "unavailable") +
                      ", outline " + (outlineType != null ? "on" : "unavailable") + ", decal copies " + (decalHooked ? "on" : "unavailable"));
        }
        catch (Exception e) { Debug.Log("[RoR2Mac] idle image effects unavailable: " + e.Message); ready = false; }
        if (!ready) enabled = false;
    }

    void OnDestroy()
    {
        if (subscribed) RoR2.GlobalEventManager.onClientDamageNotified -= OnClientDamage;
        Wake(diSleeping); Wake(outlineSleeping);
        UnhookDecals();
    }

    void UnhookDecals()
    {
        if (!decalHooked) return;
        decalHooked = false;
        Camera.onPreCull -= OnCameraPreCull;
        foreach (var t in decalTables)
        {
            if (t.r == null) continue;
            if (t.swapped) MergeSpare(t);
            decDeferred.SetValue(t.r, t.own);
        }
        decalTables.Clear();
    }

    static void MergeSpare(DecalTables t)
    {
        foreach (var kv in t.spare)
        {
            HashSet<Decal> set;
            if (t.own.TryGetValue(kv.Key, out set)) set.UnionWith(kv.Value);
            else t.own[kv.Key] = kv.Value;   // (that set now belongs to the renderer's own table)
        }
        t.spare.Clear();
    }

    // Each camera, before culling (decals queue themselves into the renderer's table during culling)
    void OnCameraPreCull(Camera cam)
    {
        if (!decalHooked) return;
        try
        {
            var r = cam.GetComponent<DecaliciousRenderer>();
            if (r == null) return;
            DecalTables t = null;
            for (int i = decalTables.Count - 1; i >= 0; i--)
            {
                if (decalTables[i].r == null) { decalTables.RemoveAt(i); continue; }
                if (decalTables[i].r == r) t = decalTables[i];
            }
            var cur = decDeferred.GetValue(r) as Dictionary<Material, HashSet<Decal>>;
            if (cur == null) return;
            if (t == null)
            {
                t = new DecalTables { r = r, own = cur, spare = new Dictionary<Material, HashSet<Decal>>() };
                decalTables.Add(t);
            }
            if (t.swapped)
            {
                if (!ReferenceEquals(cur, t.spare)) { t.own = cur; t.swapped = false; t.spare.Clear(); }   // replaced by the game
                else
                {
                    t.swapped = false;
                    if (t.spare.Count > 0) { MergeSpare(t); t.hold = DecalHoldFrames; if (++decalWakes <= 3) Debug.Log("[RoR2Mac] idle image effects: decals in view, G-buffer copies back on"); }
                    decDeferred.SetValue(r, t.own);
                }
            }
            else if (!ReferenceEquals(cur, t.own)) t.own = cur;   // replaced by the game
            if (t.hold > 0) { t.hold--; return; }
            if (t.own.Count == 0) return;   // the renderer skips the copies by itself
            decDeferred.SetValue(r, t.spare);
            t.swapped = true;
            if (++decalSkips == 600 && !decalLogged)
            {
                decalLogged = true;
                Debug.Log("[RoR2Mac] idle image effects: decal G-buffer copies skipped while no decal is in view");
            }
        }
        catch (Exception e) { Debug.Log("[RoR2Mac] idle image effects: decal copies hook stopped: " + e.Message); UnhookDecals(); }
    }

    static void Wake(HashSet<Behaviour> set)
    {
        foreach (var b in set) if (b != null) b.enabled = true;
        set.Clear();
    }

    // A damage message while a damage indicator sleeps: wake it and hand it the message it missed
    void OnClientDamage(RoR2.DamageDealtMessage msg)
    {
        if (diSleeping.Count == 0) return;
        try
        {
            foreach (var b in diSleeping)
            {
                if (b == null) continue;
                b.enabled = true;   // OnEnable subscribes it for later messages
                diOnClientDamage.Invoke(b, new object[] { msg });
                if (++wakes <= 3) Debug.Log("[RoR2Mac] idle image effects: damage indicator woken by a damage message");
            }
        }
        catch (Exception e) { Fail(e); }
        diSleeping.Clear();
    }

    void Fail(Exception e)
    {
        Debug.Log("[RoR2Mac] idle image effects stopped: " + e.Message);
        MacOutline.Stop();
        Wake(diSleeping); Wake(outlineSleeping);
        ready = false; enabled = false;
    }

    void Scan()
    {
        dis.Clear(); outlines.Clear();
        int n = Camera.allCamerasCount;
        if (cameras.Length < n) cameras = new Camera[n + 4];
        n = Camera.GetAllCameras(cameras);
        for (int i = 0; i < n; i++)
        {
            if (diType != null) { var c = cameras[i].GetComponent(diType) as Behaviour; if (c != null) dis.Add(c); }
            if (outlineType != null) { var c = cameras[i].GetComponent(outlineType) as Behaviour; if (c != null) outlines.Add(c); }
            cameras[i] = null;
        }
        foreach (var b in diSleeping) if (b != null && !dis.Contains(b)) dis.Add(b);
        foreach (var b in outlineSleeping) if (b != null && !outlines.Contains(b)) outlines.Add(b);
    }

    // After the frame's game logic (damage, highlights) and before cameras render
    void LateUpdate()
    {
        if (!ready) return;
        try
        {
            if (Time.unscaledTime >= nextScan) { nextScan = Time.unscaledTime + 0.5f; Scan(); }
            foreach (var b in dis)
            {
                if (b == null || !b.enabled || diSleeping.Contains(b)) continue;
                bool active = false;
                var ts = diTimestamps.GetValue(b) as Array;
                if (ts != null) foreach (var t in ts) if ((bool)tsActive.GetValue(t)) { active = true; break; }
                if (!active) { b.enabled = false; diSleeping.Add(b); }
            }
            foreach (var b in outlines)
            {
                if (b == null) continue;
                bool ours = outlineSleeping.Contains(b);
                if (!ours && !b.enabled) { MacOutline.Drop(b); continue; }   // (turned off by the game)
                bool needs = (bool)outlineNeeds.Invoke(b, null);
                // (with something to draw, MacOutline draws it in place this frame when it can)
                bool inPlace = needs && MacOutline.TakeOver(b);
                if (!inPlace) MacOutline.Drop(b);
                bool run = needs && !inPlace;
                if (ours && run) { b.enabled = true; outlineSleeping.Remove(b); }
                else if (!ours && !run) { b.enabled = false; outlineSleeping.Add(b); }
            }
            if (!logged && (diSleeping.Count > 0 || outlineSleeping.Count > 0))
            {
                logged = true;
                Debug.Log("[RoR2Mac] idle image effects: " + diSleeping.Count + " damage indicator(s), " + outlineSleeping.Count + " outline(s) asleep");
            }
        }
        catch (Exception e) { Fail(e); }
    }
}
