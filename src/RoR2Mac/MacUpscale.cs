// Render scale for the macOS port (attached at startup by src/ILPatcher, next to MacFps).
//
// RoR2's CameraResolutionScaler renders the scene camera into a smaller texture when the game's
// resolution_scale is below 1 (made functional by src/ILPatcher; also the -renderscale launch option,
// see MacSettings) and stretches it to the screen in OnRenderImage. src/ILPatcher routes that stretch
// here, and this class shows the scaled scene differently:
//  - The game switched the scene camera back to the screen in the middle of its OnRenderImage and drew
//    the stretch there. That left the following UI camera rendering the HUD at the scene's reduced size
//    (text visibly soft at 0.75, blocky at 0.5). Now the scene camera keeps its small texture for the
//    whole render (restored after it), and the next camera that renders to the screen (the UI camera,
//    which only clears depth) draws the upscaled scene first with a command buffer; the HUD then draws
//    on top at full resolution.
//  - The upscale is Apple's MetalFX spatial scaler (native-stubs/macupscale.m, encoded on Unity's own
//    Metal command buffer) into a full-size texture: edges and detail hold up much better than a
//    bilinear stretch. ~2 ms per frame at 1440p on an M2. Any failure (no MetalFX, unsupported
//    formats, ...) falls back to a bilinear stretch for the rest of the session, logged once.
//  - If no screen camera follows the scene camera (nothing would show the scene), the game's own
//    stretch to the screen is used from then on.
//  - The scaler switches the camera to its small target before culling (Camera.onPreCull, calling the
//    game's renamed OnPreRender), not before rendering.
//  - At resolution_scale 1 the scaler's OnRenderImage only copies the frame, which makes Unity render
//    the camera into an extra texture and copy it to the screen every frame. Update turns such scalers
//    off while the scale is 1 (the image is the same) and back on when it changes; it only re-enables
//    scalers it turned off itself (the game turns some off on purpose, e.g. in model panels).
//
// Which upscaler: launch option -upscaler <temporal|spatial|fsr|bilinear> (or the RoR2_MAC_UPSCALER
// environment variable), only used while the render scale is below 1:
//  - temporal: MetalFX temporal scaler ("MetalFX Quality" on the Compatibility tab). The scene camera's projection is moved by a different
//    sub-pixel offset every frame (as PPv2's TAA does), Unity renders motion vectors, and
//    MTLFXTemporalScaler combines the frames into a full-size image using the scene's depth and motion.
//    It anti-aliases on its own, and the game's SMAA/FXAA would erase the sub-pixel detail it combines,
//    so the scene camera's PPv2 anti-aliasing is off while it runs (TemporalAntialiasingOff). With
//    -sharpen on its output is sharpened with FSR's RCAS pass (-sharpness). Closest to native of the
//    scalers on detail, but slower than native resolution on an M2 at 0.75 (the scaler costs ~3.7 ms).
//  - spatial: MetalFX spatial scaler ("MetalFX Performance").
//  - fsr: AMD FidelityFX Super Resolution 1 (EASU upscale, native-stubs/macfsr.m; with -sharpen on also
//    RCAS sharpening, -sharpness <stops>, 0 sharpest, default 0.2). About as sharp as MetalFX spatial,
//    a slightly different look; ~2.3 ms at 1440p on an M2 against ~1.8 ms for MetalFX spatial.
//  - bilinear (default, as on Windows): the game's plain stretch (fastest, blurriest).
// Measured at 2560x1440 on an M2, Distant Roost fps at -renderscale 0.75 / 0.5 (native 98): spatial
// 114/164, fsr 107/149 (with -sharpen on), temporal 91/127 (87/121 with -sharpen on), bilinear 142/237.
// RoR2_MAC_METALFX_MODE=perceptual|linear|hdr sets MetalFX spatial's colour processing mode (default
// perceptual: the frame is tone-mapped by then).
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;

public class MacUpscale : MonoBehaviour
{
    [DllImport("macupscale")] static extern IntPtr ror2mac_upscale_event();
    [DllImport("macupscale")] static extern int ror2mac_upscale_status();
    [DllImport("macupscale")] static extern IntPtr ror2mac_upscale_message();
    [DllImport("macupscale")] static extern int ror2mac_upscale_loaded();
    [DllImport("macupscale")] static extern IntPtr ror2mac_temporal_event();
    [DllImport("macupscale")] static extern int ror2mac_temporal_status();
    [DllImport("macupscale")] static extern IntPtr ror2mac_temporal_message();
    [DllImport("macupscale")] static extern IntPtr ror2mac_fsr_event();
    [DllImport("macupscale")] static extern int ror2mac_fsr_status();
    [DllImport("macupscale")] static extern IntPtr ror2mac_fsr_message();

    static readonly string upscaler = ChooseUpscaler();
    static string ChooseUpscaler()
    {
        string v = Environment.GetEnvironmentVariable("RoR2_MAC_UPSCALER");
        var a = MacSettings.Args();
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i] == "-upscaler" && i + 1 < a.Length) v = a[i + 1];
            else if (a[i].StartsWith("-upscaler=", StringComparison.Ordinal)) v = a[i].Substring(10);
        }
        v = (v ?? "bilinear").ToLowerInvariant();
        if (v != "spatial" && v != "temporal" && v != "fsr" && v != "bilinear")
        {
            Debug.Log("[RoR2Mac] upscale: unknown -upscaler " + v + " (expected temporal, spatial, fsr or bilinear); using bilinear");
            v = "bilinear";
        }
        return v;
    }
    // -name <v> or -name=<v>
    static float LaunchFloat(string name, float fallback)
    {
        float f;
        var v = LaunchString(name, null);
        return v != null && float.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out f) ? f : fallback;
    }

    static bool metalFxOff = upscaler == "bilinear";
    static int colorMode = ModeFromEnv();
    static IntPtr eventFn, args;
    static CommandBuffer cmd;
    static RenderTexture output;
    static Texture lastSrc;
    static IntPtr lastSrcPtr, outputPtr;
    // /tmp/ror2-upscale-debug containing "black" shows black instead of the MetalFX output, "src" a
    // plain bilinear stretch: to check the display path in diagnostic runs
    static int frames;

    static Type scalerType;
    static FieldInfo scaleField;
    readonly HashSet<Behaviour> turnedOff = new HashSet<Behaviour>();
    Camera[] cameras = new Camera[8];
    float nextScan;

    static int ModeFromEnv()
    {
        switch (Environment.GetEnvironmentVariable("RoR2_MAC_METALFX_MODE"))
        {
            case "linear": return 1;
            case "hdr": return 2;
            default: return 0;
        }
    }

    static void Log(string s) { Debug.Log("[RoR2Mac] upscale: " + s); }

    static float Scale()
    {
        if (scaleField == null)
        {
            scalerType = typeof(RoR2.RoR2Application).Assembly.GetType("RoR2.CameraResolutionScaler");
            scaleField = scalerType == null ? null : scalerType.GetField("resolutionScale", BindingFlags.Static | BindingFlags.NonPublic);
            if (scaleField == null) return 1f;
        }
        return (float)scaleField.GetValue(null);
    }

    // Called by RoR2.CameraResolutionScaler.OnRenderImage (src/ILPatcher) in place of
    // Graphics.Blit(source, oldTarget), right after the game switched the camera back to oldTarget.
    static FieldInfo scalingTextureField;
    static bool directToScreen;          // no screen camera showed the scaled scene: use the game's stretch
    static Camera sceneCamera;
    static RenderTexture sceneTexture;   // the scaler's small texture, holding this frame's scene
    static int sceneFrame = -1, shownFrame = -1, upscaledFrame = -1, missed;

    public static void Blit(Texture src, RenderTexture oldTarget, RenderTexture destination)
    {
        var cam = Camera.current;
        if (sceneFrame >= 0 && !directToScreen)
        {
            missed = shownFrame < sceneFrame ? missed + 1 : 0;   // (a stage change can skip a frame or two)
            if (missed >= 30)
            {
                directToScreen = true;
                Log("no camera after the scene camera showed the scaled scene; stretching to the screen instead");
            }
        }
        if (scalingTextureField == null && scalerType != null)
            scalingTextureField = scalerType.GetField("scalingRenderTexture", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        var scaler = cam != null && scalerType != null ? cam.GetComponent(scalerType) : null;
        var small = scaler != null && scalingTextureField != null ? scalingTextureField.GetValue(scaler) as RenderTexture : null;
        if (directToScreen || oldTarget != null || small == null || destination == null)
        {
            Graphics.Blit(src, oldTarget);   // the game's own stretch
            sceneFrame = -1;
            return;
        }
        cam.targetTexture = small;           // keep rendering into the small texture (given back in BeforeCull)
        Graphics.Blit(src, destination);     // Unity copies destination into it
        sceneCamera = cam; sceneTexture = small; sceneFrame = Time.frameCount;
        if (!metalFxOff && src is RenderTexture && (temporal ? TryTemporal((RenderTexture)src) : fsr ? TryFsr((RenderTexture)src) : TryMetalFx((RenderTexture)src)))
            upscaledFrame = Time.frameCount;
    }

    // The next camera rendering to the screen draws the scaled scene first (before its opaque pass), so
    // its own content, the HUD, is drawn on top at full resolution.
    static Camera overlayCamera;
    static CommandBuffer overlay;

    static int filledFrame = -1;
    static void BeforeCameraRenders(Camera cam)
    {
        if (cam == sceneCamera || cam.targetTexture != null) return;
        if (sceneFrame == Time.frameCount)
        {
            if (overlayCamera != cam)
            {
                RemoveOverlay();
                if (overlay == null) overlay = new CommandBuffer { name = "Scaled scene" };
                cam.AddCommandBuffer(CameraEvent.BeforeForwardOpaque, overlay);
                overlayCamera = cam;
                Log("scaled scene drawn by camera " + cam.name);
            }
            if (filledFrame != sceneFrame)   // (a second render of this camera in the same frame draws it again)
            {
                overlay.Clear();
                Texture shown = upscaledFrame == sceneFrame && output != null ? (Texture)(sharpened != null && temporal ? sharpened : output) : sceneTexture;
                overlay.Blit(shown, BuiltinRenderTextureType.CameraTarget);
                filledFrame = sceneFrame;
            }
            shownFrame = sceneFrame;
        }
        else if (overlayCamera == cam && filledFrame != Time.frameCount)
        {
            overlay.Clear();                 // no scaled scene this frame: draw nothing (kept attached)
            filledFrame = Time.frameCount;
        }
    }

    static void RemoveOverlay()
    {
        if (overlayCamera != null && overlay != null) overlayCamera.RemoveCommandBuffer(CameraEvent.BeforeForwardOpaque, overlay);
        overlayCamera = null;
    }

    void OnEnable() { Camera.onPreRender += BeforeCameraRenders; Camera.onPreCull += BeforeCull; Camera.onPostRender += AfterRender; }
    void OnDisable() { Camera.onPreRender -= BeforeCameraRenders; Camera.onPreCull -= BeforeCull; Camera.onPostRender -= AfterRender; }

    // The game's CameraResolutionScaler.OnPreRender, renamed by src/ILPatcher, runs here before culling
    static MethodInfo applyBeforeCull;
    static void BeforeCull(Camera cam)
    {
        if (scalerType == null) { Scale(); if (scalerType == null) return; }
        // The camera kept the small texture through last frame's image effects (see Blit): give it back
        // its screen target before the game's scaler looks at it (onPostRender would be too early, it runs
        // before OnRenderImage)
        if (cam == sceneCamera && sceneTexture != null && cam.targetTexture == sceneTexture) cam.targetTexture = null;
        var scaler = cam.GetComponent(scalerType) as Behaviour;
        if (scaler == null || !scaler.enabled) return;
        if (applyBeforeCull == null)
            applyBeforeCull = scalerType.GetMethod("MacApplyBeforeCull", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (applyBeforeCull != null) applyBeforeCull.Invoke(scaler, null);
        bool temporalNow = temporal && !metalFxOff && cam == sceneCamera && cam.targetTexture != null && cam.targetTexture == sceneTexture;
        if (temporalNow) Jitter(cam);
        if (temporal) TemporalAntialiasingOff(cam, temporalNow);
    }

    // ---- Temporal upscaling ----------------------------------------------------------------------
    static bool temporal = upscaler == "temporal", fsr = upscaler == "fsr";
    // Sign conventions (Unity flips Y when rendering into textures on Metal)
    const float jitterSignX = -1f, jitterSignY = -1f;
    // Directions are in the input texture as stored, which MetalFX works on: Unity keeps these render
    // textures bottom-up in memory (row 0 is the bottom of the image), so a texture row increases upward.
    // - Jitter: MetalFX wants the image's own sub-pixel shift. Moving the projection by (jx, jy) shifts
    //   the image by (-jx, -jy) texture pixels (measured: -jx right/left, and jy downward on screen,
    //   which is -jy rows in a bottom-up texture).
    // - Motion: Unity's vectors are (current - previous) in UV units, Y up; MetalFX wants (previous -
    //   current) in texture pixels: both axes negated.
    // Checked by replaying a moving intro shot offline (MetalFX output's frame-to-frame zigzag on a rigid
    // object: 0.03/0.05 px with these signs, 0.19/0.71 with Y jitter and motion the other way)
    const float motionSignX = -1f, motionSignY = -1f;
    static Camera jittered;
    static float jitterX, jitterY;       // this frame's offset, input pixels
    static int jitterIndex, lastTemporalFrame = -10;
    static CommandBuffer copyBuffers;    // motion vectors and depth into textures MetalFX can read
    static Camera copyCamera;
    static RenderTexture motionTex, depthTex;
    static IntPtr temporalEvent;
    static IntPtr[] temporalArgs;
    static int temporalFrames;

    // The game's anti-aliasing (SMAA or FXAA, PPv2) runs before the upscaler and smooths each jittered
    // frame's edges, which removes the sub-pixel detail MetalFX temporal combines (measured: with SMAA
    // the jitter gained nothing over no jitter; without it the result is the closest to native of all
    // the scalers). MetalFX temporal anti-aliases by itself, so the scene camera's PPv2 anti-aliasing is
    // off while the temporal scaler runs, and the game's choice is put back when it stops.
    static Type ppLayerType;
    static FieldInfo ppAaField;
    static Component aaOffLayer;   // the layer whose anti-aliasing this turned off
    // The game's PPv2 is modified to build its command buffers once and reuse them until a volume
    // settings change is announced (the game's own pp_aa setter announces one): without it, a changed
    // anti-aliasing mode only takes effect at the next settings change, and SMAA kept running
    static MethodInfo ppSettingsChanged;
    static void RebuildPostProcessing()
    {
        if (ppSettingsChanged != null) ppSettingsChanged.Invoke(null, null);
        else if (!temporalAaUnknown) { Log("temporal: PPv2 has no DispatchVolumeSettingsChangedEvent; the anti-aliasing change applies at the next settings change"); temporalAaUnknown = true; }
    }
    static void TemporalAntialiasingOff(Camera cam, bool off)
    {
        try
        {
            if (ppLayerType == null)
            {
                foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                    if ((ppLayerType = a.GetType("UnityEngine.Rendering.PostProcessing.PostProcessLayer")) != null) break;
                if (ppLayerType == null) { temporalAaUnknown = true; return; }
                ppAaField = ppLayerType.GetField("antialiasingMode");
                var vt = ppLayerType.Assembly.GetType("UnityEngine.Rendering.PostProcessing.PostProcessVolume");
                if (vt != null) ppSettingsChanged = vt.GetMethod("DispatchVolumeSettingsChangedEvent", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            }
            if (ppAaField == null) return;
            var layer = cam.GetComponent(ppLayerType);
            if (layer == null) return;
            var none = Enum.ToObject(ppAaField.FieldType, 0);
            var cur = ppAaField.GetValue(layer);
            if (off)
            {
                // (also catches the game re-applying its setting, e.g. when it is changed mid-session)
                if (!cur.Equals(none))
                {
                    ppAaField.SetValue(layer, none);
                    RebuildPostProcessing();
                    aaOffLayer = layer;
                    Log("temporal: the game's anti-aliasing (" + cur + ") is off while MetalFX temporal runs");
                }
            }
            else if ((object)aaOffLayer == (object)layer)
            {
                // put back what the game's setting says now (it may have been changed meanwhile)
                string want = MacSettings.Get("pp_aa");
                string mode = want == "FXAA" ? "FastApproximateAntialiasing" : want == "SMAA" ? "SubpixelMorphologicalAntialiasing" :
                              want == "TAA" ? "TemporalAntialiasing" : "None";
                ppAaField.SetValue(layer, Enum.Parse(ppAaField.FieldType, mode));
                RebuildPostProcessing();
                aaOffLayer = null;
                Log("temporal: anti-aliasing back to the game's setting (" + mode + ")");
            }
        }
        catch (Exception e) { if (!temporalAaUnknown) Log("temporal: could not change anti-aliasing: " + e.Message); temporalAaUnknown = true; }
    }
    static bool temporalAaUnknown;

    // MetalFX temporal doesn't sharpen: with -sharpen on its output goes through FSR's RCAS sharpening
    // pass (-sharpness; RoR2_MAC_MFX_RCAS=0 overrides) into a second full-size texture, which is shown
    static readonly bool rcasEnv = Environment.GetEnvironmentVariable("RoR2_MAC_MFX_RCAS") != "0";
    static bool temporalRcas { get { return sharpen && rcasEnv; } }   // (sharpen is set further down)
    static RenderTexture sharpened;
    static IntPtr sharpenedPtr;
    static IntPtr[] rcasArgs;
    static void TemporalSharpen()
    {
        if (!temporalRcas) { sharpened = null; return; }
        if (fsrEvent == IntPtr.Zero) fsrEvent = ror2mac_fsr_event();
        if (rcasArgs == null) { rcasArgs = new IntPtr[4]; for (int i = 0; i < rcasArgs.Length; i++) rcasArgs[i] = Marshal.AllocHGlobal(24); }
        if (sharpened == null || sharpened.width != output.width || sharpened.height != output.height || sharpened.format != output.format)
        {
            if (sharpened != null) sharpened.Release();
            sharpened = new RenderTexture(output.width, output.height, 0, output.format, output.sRGB ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear) { name = "MetalFX temporal sharpened" };
            sharpened.Create();
            sharpenedPtr = sharpened.GetNativeTexturePtr();
            Log("temporal: output sharpened with RCAS, sharpness " + sharpness);
        }
        var a = rcasArgs[Time.frameCount & 3];
        Marshal.WriteIntPtr(a, 0, outputPtr);
        Marshal.WriteIntPtr(a, 8, sharpenedPtr);
        WriteFloat(a, 16, sharpness);
        cmd.IssuePluginEventAndData(fsrEvent, 1, a);
    }

    static float Halton(int index, int b)
    {
        float f = 1f, r = 0f;
        for (int i = index; i > 0; i /= b) { f /= b; r += f * (i % b); }
        return r;
    }

    static void Jitter(Camera cam)
    {
        var rt = cam.targetTexture;
        int w = rt.width, h = rt.height;
        // 32-step Halton(2,3) sequence: enough phases for scales down to ~0.5
        jitterIndex = (jitterIndex + 1) % 32;
        jitterX = Halton(jitterIndex + 1, 2) - 0.5f;
        jitterY = Halton(jitterIndex + 1, 3) - 0.5f;
        cam.ResetProjectionMatrix();
        var p = cam.projectionMatrix;
        var unjittered = p;
        p.m02 += jitterX * 2f / w;
        p.m12 += jitterY * 2f / h;
        cam.projectionMatrix = p;
        cam.nonJitteredProjectionMatrix = unjittered;   // Unity computes motion vectors from this one (set after projectionMatrix, which overwrites it)
        cam.useJitteredProjectionMatrixForTransparentRendering = true;
        cam.depthTextureMode |= DepthTextureMode.Depth | DepthTextureMode.MotionVectors;
        jittered = cam;
        EnsureCopies(cam, w, h);
    }

    static void AfterRender(Camera cam)
    {
        if (cam != jittered) return;
        cam.ResetProjectionMatrix();
        jittered = null;
    }

    static void EnsureCopies(Camera cam, int w, int h)
    {
        if (motionTex == null || motionTex.width != w || motionTex.height != h)
        {
            if (motionTex != null) { motionTex.Release(); depthTex.Release(); }
            motionTex = new RenderTexture(w, h, 0, RenderTextureFormat.RGHalf, RenderTextureReadWrite.Linear) { name = "MetalFX motion" };
            depthTex = new RenderTexture(w, h, 0, RenderTextureFormat.RFloat, RenderTextureReadWrite.Linear) { name = "MetalFX depth" };
            motionTex.Create(); depthTex.Create();
            if (copyBuffers == null) copyBuffers = new CommandBuffer { name = "MetalFX inputs" };
            copyBuffers.Clear();
            copyBuffers.Blit(BuiltinRenderTextureType.MotionVectors, motionTex);
            copyBuffers.Blit(BuiltinRenderTextureType.ResolvedDepth, depthTex);
        }
        if (copyCamera != cam)
        {
            if (copyCamera != null) copyCamera.RemoveCommandBuffer(CameraEvent.BeforeImageEffects, copyBuffers);
            cam.AddCommandBuffer(CameraEvent.BeforeImageEffects, copyBuffers);
            copyCamera = cam;
            Log("temporal: motion vectors and depth copied from camera " + cam.name);
        }
    }

    static bool TryTemporal(RenderTexture src)
    {
        try
        {
            if (motionTex == null) return false;   // the first scaled frame has no motion/depth copies yet
            if (temporalEvent == IntPtr.Zero)
            {
                temporalEvent = ror2mac_temporal_event();
                temporalArgs = new IntPtr[4];   // ring: the render thread reads them up to a frame later
                for (int i = 0; i < temporalArgs.Length; i++) temporalArgs[i] = Marshal.AllocHGlobal(64);
                cmd = new CommandBuffer { name = "MetalFX temporal" };
            }
            int w = Screen.width, h = Screen.height;
            if (src.width >= w && src.height >= h) return false;
            if (output == null || output.width != w || output.height != h || output.format != src.format || output.sRGB != src.sRGB)
            {
                if (output != null) output.Release();
                output = new RenderTexture(w, h, 0, src.format, src.sRGB ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear)
                    { enableRandomWrite = true, name = "MetalFX output" };
                output.Create();
                outputPtr = output.GetNativeTexturePtr();
                lastSrc = null;
            }
            if (src != lastSrc) { lastSrc = src; lastSrcPtr = src.GetNativeTexturePtr(); }
            var args = temporalArgs[Time.frameCount & 3];
            Marshal.WriteIntPtr(args, 0, lastSrcPtr);
            Marshal.WriteIntPtr(args, 8, depthTex.GetNativeTexturePtr());
            Marshal.WriteIntPtr(args, 16, motionTex.GetNativeTexturePtr());
            Marshal.WriteIntPtr(args, 24, outputPtr);
            WriteFloat(args, 32, jitterX * jitterSignX);
            WriteFloat(args, 36, jitterY * jitterSignY);
            WriteFloat(args, 40, motionSignX * src.width);
            WriteFloat(args, 44, motionSignY * src.height);
            Marshal.WriteInt32(args, 48, Time.frameCount - lastTemporalFrame > 2 ? 1 : 0);   // after a gap (loading, menus): drop history
            Marshal.WriteInt32(args, 52, SystemInfo.usesReversedZBuffer ? 1 : 0);
            lastTemporalFrame = Time.frameCount;
            cmd.Clear();
            cmd.IssuePluginEventAndData(temporalEvent, 0, args);
            TemporalSharpen();
            Graphics.ExecuteCommandBuffer(cmd);
            if (++temporalFrames == 4)
            {
                int status = ror2mac_temporal_status();
                string msg = Marshal.PtrToStringAnsi(ror2mac_temporal_message());
                if (status < 0) { Log("MetalFX temporal unavailable, using bilinear: " + msg); metalFxOff = true; return false; }
                Log(msg);
            }
            return true;
        }
        catch (Exception e)
        {
            Log("MetalFX temporal failed, using bilinear: " + e.Message);
            metalFxOff = true;
            return false;
        }
    }

    // ---- FSR 1 ----------------------------------------------------------------------------------------
    static IntPtr fsrEvent;
    static IntPtr[] fsrArgs;
    static int fsrFrames;
    static float sharpness = Mathf.Clamp(LaunchFloat("sharpness", 0.2f), 0f, 2f);
    // -sharpen on|off (default off): the RCAS sharpening pass after FSR's upscale and after MetalFX temporal
    // (MetalFX spatial sharpens inside Apple's scaler and has no switch)
    static readonly bool sharpen = LaunchString("sharpen", "off") == "on";
    static string LaunchString(string name, string fallback)
    {
        var a = MacSettings.Args();
        for (int i = a.Length - 1; i >= 0; i--)   // (last one wins, see MacSettings.Args)
        {
            if (a[i] == "-" + name && i + 1 < a.Length) return a[i + 1].ToLowerInvariant();
            if (a[i].StartsWith("-" + name + "=", StringComparison.Ordinal)) return a[i].Substring(name.Length + 2).ToLowerInvariant();
        }
        return fallback;
    }

    static bool TryFsr(RenderTexture src)
    {
        try
        {
            if (fsrEvent == IntPtr.Zero)
            {
                fsrEvent = ror2mac_fsr_event();
                fsrArgs = new IntPtr[4];
                for (int i = 0; i < fsrArgs.Length; i++) fsrArgs[i] = Marshal.AllocHGlobal(24);
                cmd = new CommandBuffer { name = "FSR 1" };
            }
            int w = Screen.width, h = Screen.height;
            if (src.width >= w && src.height >= h) return false;
            if (output == null || output.width != w || output.height != h || output.format != src.format || output.sRGB != src.sRGB)
            {
                if (output != null) output.Release();
                output = new RenderTexture(w, h, 0, src.format, src.sRGB ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear) { name = "FSR output" };
                output.Create();
                outputPtr = output.GetNativeTexturePtr();
                lastSrc = null;
            }
            if (src != lastSrc) { lastSrc = src; lastSrcPtr = src.GetNativeTexturePtr(); }
            var a = fsrArgs[Time.frameCount & 3];
            Marshal.WriteIntPtr(a, 0, lastSrcPtr);
            Marshal.WriteIntPtr(a, 8, outputPtr);
            WriteFloat(a, 16, sharpness);
            cmd.Clear();
            cmd.IssuePluginEventAndData(fsrEvent, sharpen ? 0 : 2, a);
            Graphics.ExecuteCommandBuffer(cmd);
            if (++fsrFrames == 4)
            {
                int status = ror2mac_fsr_status();
                string msg = Marshal.PtrToStringAnsi(ror2mac_fsr_message());
                if (status < 0) { Log("FSR unavailable, using bilinear: " + msg); metalFxOff = true; return false; }
                Log(msg + (sharpen ? ", sharpness " + sharpness : ""));
            }
            return true;
        }
        catch (Exception e)
        {
            Log("FSR failed, using bilinear: " + e.Message);
            metalFxOff = true;
            return false;
        }
    }

    static void WriteFloat(IntPtr p, int offset, float v)
    {
        Marshal.WriteInt32(p, offset, BitConverter.ToInt32(BitConverter.GetBytes(v), 0));
    }

    static bool TryMetalFx(RenderTexture src)
    {
        try
        {
            if (eventFn == IntPtr.Zero)
            {
                eventFn = ror2mac_upscale_event();
                args = Marshal.AllocHGlobal(24);
                cmd = new CommandBuffer { name = "MetalFX upscale" };
            }
            int w = Screen.width, h = Screen.height;
            if (src.width >= w && src.height >= h) return false;
            if (output == null || output.width != w || output.height != h || output.format != src.format || output.sRGB != src.sRGB)
            {
                if (output != null) output.Release();
                output = new RenderTexture(w, h, 0, src.format, src.sRGB ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear)
                    { enableRandomWrite = true, name = "MetalFX output" };
                output.Create();
                outputPtr = output.GetNativeTexturePtr();
                lastSrc = null;
            }
            if (src != lastSrc) { lastSrc = src; lastSrcPtr = src.GetNativeTexturePtr(); }
            Marshal.WriteIntPtr(args, 0, lastSrcPtr);
            Marshal.WriteIntPtr(args, 8, outputPtr);
            Marshal.WriteInt32(args, 16, colorMode);
            cmd.Clear();
            cmd.IssuePluginEventAndData(eventFn, 0, args);
            Graphics.ExecuteCommandBuffer(cmd);
            // The plugin reports its first result a frame later (it runs on the render thread)
            if (++frames == 3)
            {
                int status = ror2mac_upscale_status();
                string msg = Marshal.PtrToStringAnsi(ror2mac_upscale_message());
                if (status < 0) { Log("MetalFX unavailable, using bilinear: " + msg + " (plugin loaded: " + ror2mac_upscale_loaded() + ")"); metalFxOff = true; return false; }
                Log(msg + ", colour mode " + colorMode);
            }
            return true;
        }
        catch (Exception e)
        {
            Log("MetalFX failed, using bilinear: " + e.Message);
            metalFxOff = true;
            return false;
        }
    }

    void Update()
    {
        if (Time.unscaledTime < nextScan) return;
        nextScan = Time.unscaledTime + 0.5f;
        bool scaled = Scale() != 1f;
        if (scalerType == null) return;
        if (!scaled)
        {
            // The scaler sits on cameras: look only there (FindObjectsOfType walks every object in the
            // scene, a ~4 ms main-thread stall each time)
            int n = Camera.allCamerasCount;
            if (cameras.Length < n) cameras = new Camera[n + 4];
            n = Camera.GetAllCameras(cameras);
            for (int i = 0; i < n; i++)
            {
                var b = cameras[i].GetComponent(scalerType) as Behaviour;
                if (b != null && b.enabled) { b.enabled = false; turnedOff.Add(b); }
                cameras[i] = null;
            }
        }
        else if (turnedOff.Count > 0)
        {
            foreach (var b in turnedOff) if (b != null) b.enabled = true;
            turnedOff.Clear();
        }
    }
}
