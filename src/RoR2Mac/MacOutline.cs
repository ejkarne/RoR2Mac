// Outline highlights composited in place (on by default; RoR2_MAC_OUTLINE_INPLACE=0 at build time turns it
// off). Used by MacIdleEffects, which already decides each frame whether RoR2.OutlineHighlight has anything
// to draw.
//
// RoR2.OutlineHighlight (scene camera) draws the highlighted objects into a mask texture and composites it
// over the frame in OnRenderImage. Any enabled OnRenderImage makes Unity copy the camera's frame to a
// temporary before the image effects and back afterwards: two full-screen RGBA16F copies, ~0.3 ms each at
// 2560x1440 on an M2. With the outline on (practically always: pickups keep a highlight on) and PPv2's own
// pass-through OnRenderImage removed by the IL patcher, the outline is the only reason for those copies.
//
// So while the outline has something to draw and no other image effect is enabled on that camera, the
// component stays disabled and this draws it:
//  - After the camera has rendered (Camera.onPostRender) the game's own RenderHighlights fills the mask
//    exactly as OnRenderImage did. It needs this frame's Renderer.isVisible, so it can't run earlier.
//  - The game's composite pass (material pass 1) is drawn over the camera's target from a command buffer
//    at AfterImageEffects, with a 1x1 marker texture as _MainTex: the converted program then reads the
//    pixel it is writing instead of sampling a copy. (Without any OnRenderImage, Unity runs the camera's
//    image-effect buffers, PPv2's final pass among them, after Camera.onPostRender, so the composite
//    can't be drawn from there: PPv2 would write over it.)
//  - In place, the converted programs find their texture positions (mask, Sobel buffer, depth texture)
//    from the fragment position instead of from texture coordinates or a projection that follows
//    Unity's render-target flip state, which differs from OnRenderImage's (tools/shaderconv/convert.py
//    outline_inplace). That needs a full-size mask: OutlineHighlight resolution Full, checked below.
// Same output. With another image effect on the camera (render scale below 1, rain, blur) the game's own
// OnRenderImage path is used, which keeps the effects' order.
using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.Rendering;

public static class MacOutline
{
#if ROR2MAC_OUTLINE_INPLACE
    const bool Built = true;
#else
    const bool Built = false;
#endif
    // (A/B switch for diagnostic builds: MacDiag `!static MacOutline Enabled 0`)
    public static bool Enabled = true;
    public static int Drawn;

    const BindingFlags F = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    static bool ready, hooked, failed;
    static FieldInfo matField, resField;
    static MethodInfo renderHighlights, clearBuffers;
    static Type sobelType;
    static FieldInfo sobelField;
    static Texture2D marker;
    static Mesh quad;
    static readonly int mainTex = Shader.PropertyToID("_MainTex"), outlineMap = Shader.PropertyToID("_OutlineMap"), sobelId = Shader.PropertyToID("_SobelTex"), color = Shader.PropertyToID("_Color");
    static readonly Dictionary<Camera, Behaviour> thisFrame = new Dictionary<Camera, Behaviour>();
    // other image effects (components with OnRenderImage) on each camera, rescanned now and then
    static readonly Dictionary<Camera, List<Behaviour>> effects = new Dictionary<Camera, List<Behaviour>>();
    static readonly Dictionary<Type, bool> hasOnRenderImage = new Dictionary<Type, bool>();
    static float nextScan;
    static int otherLogged;

    public static bool Init(Type outlineType)
    {
        if (!Built || failed) return false;
        if (ready) return true;
        matField = outlineType.GetField("highlightMaterial", F);
        resField = outlineType.GetField("m_resolution", F);
        renderHighlights = outlineType.GetMethod("RenderHighlights", F, null, new[] { typeof(RenderTexture) }, null);
        clearBuffers = outlineType.GetMethod("ClearCommandBuffers", F, null, Type.EmptyTypes, null);
        sobelType = outlineType.Assembly.GetType("RoR2.PostProcess.SobelCommandBuffer");
        sobelField = sobelType != null ? sobelType.GetField("sobelInfoTex", F) : null;
        if (matField == null || resField == null || renderHighlights == null || clearBuffers == null || sobelField == null)
        {
            failed = true;
            Debug.Log("[RoR2Mac] outline in place unavailable: RoR2.OutlineHighlight no longer matches");
            return false;
        }
        marker = new Texture2D(1, 1, TextureFormat.RGBA32, false) { name = "MacOutline marker" };
        marker.SetPixel(0, 0, Color.clear); marker.Apply(false, true);
        // (what Graphics.Blit draws: a unit quad under an orthographic 0..1 projection)
        quad = new Mesh { name = "MacOutline quad" };
        quad.vertices = new[] { new Vector3(0, 0, 0.1f), new Vector3(1, 0, 0.1f), new Vector3(1, 1, 0.1f), new Vector3(0, 1, 0.1f) };
        quad.uv = new[] { new Vector2(0, 0), new Vector2(1, 0), new Vector2(1, 1), new Vector2(0, 1) };
        quad.triangles = new[] { 0, 1, 2, 0, 2, 3 };
        quad.UploadMeshData(true);
        Camera.onPostRender += OnPostRender;
        hooked = true;
        ready = true;
        Debug.Log("[RoR2Mac] outline highlights composited in place (no frame copies) while no other image effect is on");
        return true;
    }

    // Each frame, for an outline that has something to draw: true when it is drawn here this frame
    // (the caller keeps the component disabled), false when the game's own path must draw it.
    public static bool TakeOver(Behaviour outline)
    {
        if (!ready || !Enabled) return false;
        var cam = outline.GetComponent<Camera>();
        // (only cameras drawing to the screen; a camera rendering into its own texture keeps the game's path)
        if (cam == null || cam.targetTexture != null) return false;
        // (the converted mask program assumes a full-size mask: tools/shaderconv/convert.py outline_inplace)
        if (Convert.ToInt32(resField.GetValue(outline)) != 1 || OtherEffects(cam, outline)) { thisFrame.Remove(cam); return false; }
        thisFrame[cam] = outline;
        return true;
    }

    public static void Drop(Behaviour outline)
    {
        if (thisFrame.Count == 0) return;
        var cam = outline != null ? outline.GetComponent<Camera>() : null;
        if (cam != null) thisFrame.Remove(cam);
    }

    public static void Stop()
    {
        thisFrame.Clear();
        if (hooked) Camera.onPostRender -= OnPostRender;
        foreach (var kv in cams)
        {
            if (kv.Key != null) kv.Key.RemoveCommandBuffer(CameraEvent.AfterImageEffects, kv.Value.composite);
            if (kv.Value.mask != null) RenderTexture.ReleaseTemporary(kv.Value.mask);
        }
        cams.Clear();
        hooked = false; ready = false;
    }

    // RoR2.OutlineHighlight.AddHighlight(Renderer, Color) calls this first (IL patcher): while the mask is
    // being filled, note how far left and right on screen each renderer it will draw can reach.
    // RenderHighlights draws a renderer only if it is visible; a plain MeshRenderer's mesh lies inside its
    // world bounds (the mask shader doesn't move vertices), so its 8 corners projected by this camera bound
    // its pixels. Anything else (skinned or particle renderers, whose bounds can lag the animated mesh, or
    // a corner behind the camera) means the whole width.
    public static bool ColumnOnly = true;   // (A/B switch: MacDiag `!static MacOutline ColumnOnly 0`)
    public static int Columns, Empty;
    static bool noting, noteAny, noteFull;
    static float noteMinX, noteMaxX;
    static Matrix4x4 noteVP;
    static float noteNear, noteW, noteX0;

    public static void Note(Renderer r)
    {
        if (!noting || noteFull || r == null || !r.isVisible) return;
        noteAny = true;
        if (r.GetType() != typeof(MeshRenderer)) { noteFull = true; return; }
        var b = r.bounds;
        Vector3 mn = b.min, mx = b.max;
        for (int i = 0; i < 8; i++)
        {
            var w = new Vector3((i & 1) != 0 ? mx.x : mn.x, (i & 2) != 0 ? mx.y : mn.y, (i & 4) != 0 ? mx.z : mn.z);
            // (the camera's view-projection, taken once per frame: Camera.WorldToScreenPoint per corner
            // cost ~1% of the main thread; columns get 2 pixels of margin, so rounding doesn't matter)
            var m = noteVP;
            float cw = m.m30 * w.x + m.m31 * w.y + m.m32 * w.z + m.m33;
            if (!(cw > noteNear)) { noteFull = true; return; }
            float sx = noteX0 + noteW * (0.5f + 0.5f * (m.m00 * w.x + m.m01 * w.y + m.m02 * w.z + m.m03) / cw);
            if (float.IsNaN(sx)) { noteFull = true; return; }
            if (sx < noteMinX) noteMinX = sx;
            if (sx > noteMaxX) noteMaxX = sx;
        }
    }

    static bool OtherEffects(Camera cam, Behaviour outline)
    {
        List<Behaviour> list;
        if (Time.unscaledTime >= nextScan) { nextScan = Time.unscaledTime + 0.5f; effects.Clear(); }
        if (!effects.TryGetValue(cam, out list))
        {
            list = new List<Behaviour>();
            foreach (var mb in cam.GetComponents<MonoBehaviour>())
            {
                if (mb == null || mb == outline) continue;
                var t = mb.GetType();
                bool has;
                if (!hasOnRenderImage.TryGetValue(t, out has))
                {
                    has = t.GetMethod("OnRenderImage", F, null, new[] { typeof(RenderTexture), typeof(RenderTexture) }, null) != null;
                    hasOnRenderImage[t] = has;
                }
                if (has) list.Add(mb);
            }
            effects[cam] = list;
        }
        for (int i = 0; i < list.Count; i++)
            if (list[i] != null && list[i].isActiveAndEnabled)
            {
                if (otherLogged++ < 3) Debug.Log("[RoR2Mac] outline: the game's own path, " + list[i].GetType().FullName + " is an image effect on " + cam.name);
                return true;
            }
        return false;
    }


    // After the camera rendered (where OnRenderImage ran, before the UI camera draws over the same target)
    // Per camera: the composite buffer, attached at AfterImageEffects (filled each frame the outline is drawn
    // here, empty otherwise), and the mask it reads, returned the next frame (after the buffer ran)
    sealed class CamState { public CommandBuffer composite; public RenderTexture mask; }
    static readonly Dictionary<Camera, CamState> cams = new Dictionary<Camera, CamState>();

    static void OnPostRender(Camera cam)
    {
        CamState st;
        if (cams.TryGetValue(cam, out st))
        {
            if (st.mask != null) { RenderTexture.ReleaseTemporary(st.mask); st.mask = null; }
            st.composite.Clear();
        }
        Behaviour outline;
        if (!ready || !thisFrame.TryGetValue(cam, out outline)) return;
        thisFrame.Remove(cam);
        if (outline == null) return;
        RenderTexture rt = null;
        try
        {
            var target = cam.activeTexture;
            var mat = matField.GetValue(outline) as Material;
            if (target == null || mat == null) return;
            // (the camera's Sobel buffer binds _SobelTex from inside the camera's rendering only)
            var sobel = sobelType != null ? cam.GetComponent(sobelType) : null;
            var sobelTex = sobel != null ? sobelField.GetValue(sobel) as Texture : null;
            if (sobelTex == null) throw new Exception("no Sobel texture on " + cam.name);
            // (OutlineHighlight.OnRenderImage: mask at the destination's size over m_resolution, cleared, then filled)
            float res = Convert.ToSingle(resField.GetValue(outline));
            rt = RenderTexture.GetTemporary((int)(target.width / res), (int)(target.height / res), 0, RenderTextureFormat.ARGB32);
            RenderTexture.active = rt;
            GL.Clear(true, true, Color.clear);
            RenderTexture.active = null;
            clearBuffers.Invoke(outline, null);
            noteVP = cam.projectionMatrix * cam.worldToCameraMatrix; noteNear = cam.nearClipPlane;
            noteW = cam.pixelWidth; noteX0 = cam.pixelRect.x; noting = true; noteAny = false; noteFull = !ColumnOnly || cam.orthographic; noteMinX = float.MaxValue; noteMaxX = float.MinValue;
            try { renderHighlights.Invoke(outline, new object[] { rt }); }
            finally { noting = false; }
            mat.SetTexture(outlineMap, rt);
            mat.SetColor(color, Color.white);
            mat.SetTexture(mainTex, marker);
            mat.SetTexture(sobelId, sobelTex);
            if (st == null)
            {
                st = new CamState { composite = new CommandBuffer { name = "MacOutline composite" } };
                cams[cam] = st;
                cam.AddCommandBuffer(CameraEvent.AfterImageEffects, st.composite);
            }
            // (without OnRenderImage Unity runs the camera's image-effect buffers after Camera.onPostRender:
            // PPv2's final pass writes the target there, so the composite follows it in the same place)
            var c = st.composite;
            c.SetRenderTarget(BuiltinRenderTextureType.CameraTarget, RenderBufferLoadAction.Load, RenderBufferStoreAction.Store,
                              RenderBufferLoadAction.Load, RenderBufferStoreAction.Store);
            // Only the columns the highlighted renderers can cover: outside the mask the composite writes the
            // pixel back unchanged (see Note). Nothing visible to highlight: no composite at all.
            if (noteAny || noteFull)
            {
                if (!noteFull)
                {
                    int x0 = Mathf.Clamp(Mathf.FloorToInt(noteMinX) - 2, 0, target.width), x1 = Mathf.Clamp(Mathf.CeilToInt(noteMaxX) + 2, 0, target.width);
                    c.SetViewport(new Rect(x0, 0, Mathf.Max(0, x1 - x0), target.height));
                    Columns++;
                }
                c.SetViewProjectionMatrices(Matrix4x4.identity, Matrix4x4.Ortho(0, 1, 0, 1, -1, 1));
                c.DrawMesh(quad, Matrix4x4.identity, mat, 0, 1);
                c.SetViewProjectionMatrices(cam.worldToCameraMatrix, cam.projectionMatrix);
            }
            else Empty++;
            st.mask = rt;
            rt = null;
            Drawn++;
        }
        catch (Exception e)
        {
            failed = true;
            Stop();
            Debug.Log("[RoR2Mac] outline in place stopped (the game's own path draws it again): " + e.Message);
        }
        finally
        {
            if (rt != null) RenderTexture.ReleaseTemporary(rt);
        }
    }
}
