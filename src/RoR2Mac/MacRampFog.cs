// Distance fog without a frame copy (on by default; RoR2_MAC_RAMPFOG_INPLACE=0 at build time turns it off).
//
// Hopoo's RampFog is the stages' only opaque-only post effect. For one such effect PPv2 copies the
// whole frame to a temporary (with its NaN kill) and the fog then reads the copy and writes the camera
// target: a full-screen RGBA16F copy every frame. On Apple GPUs a fragment program can read the pixel
// it is writing, so the shader converter makes the fog program read the target's own pixel (same NaN
// kill, tools/shaderconv/convert.py rampfog_inplace) and the IL patcher wires up the two calls below:
//
//  - SkipOpaqueCopy, from PostProcessLayer.BuildCommandBuffers right before that copy: when the copy
//    only feeds RampFog, renders over the camera target and kills NaNs, leave it out and let the fog
//    draw in place. Any other case (more opaque effects, PPv2 fog, an initial blit PPv2 needs anyway,
//    NaN kill off) keeps PPv2's own path.
//  - Draw, in place of RampFogRenderer.Render's BlitFullscreenTriangle: when source and destination
//    differ (the cases above), copies first, then draws the fog over the destination, keeping its pixels.
//
// Same output, one full-screen pass less.
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.PostProcessing;

public static class MacRampFog
{
    static readonly int mainTex = Shader.PropertyToID("_MainTex");
    static Texture2D marker;
    static readonly RenderTargetIdentifier cameraTarget = new RenderTargetIdentifier(BuiltinRenderTextureType.CameraTarget);

    // At the call: source = camera target, destination = the temporary `dst` (PPv2 already asked for
    // it), src = -1. When skipping: the temporary becomes `src`, so PPv2 releases it at the end as
    // usual, and the fog's destination is the camera target itself.
    public static bool SkipOpaqueCopy(PostProcessLayer layer, PostProcessRenderContext context, bool ppFog, ref int src, ref int dst)
    {
        if (!layer.stopNaNPropagation || src != -1 || dst == -1) return false;
        if (ppFog) return false;   // (PPv2's own deferred fog, also opaque-only)
        if (!context.source.Equals(cameraTarget)) return false;
        var bundles = layer.sortedBundles;
        if (bundles == null) return false;
        System.Collections.Generic.List<PostProcessLayer.SerializedBundleRef> list;
        if (!bundles.TryGetValue(PostProcessEvent.BeforeTransparent, out list)) return false;
        int active = 0;
        bool fog = false;
        for (int i = 0; i < list.Count; i++)
        {
            var b = list[i].bundle;
            if (b == null || b.settings == null || !b.settings.IsEnabledAndSupported(context)) continue;
            active++;
            fog = b.settings is RampFog;
        }
        if (active != 1 || !fog) return false;
        src = dst;
        dst = -1;
        context.destination = context.source;
        return true;
    }

    public static void Draw(CommandBuffer cmd, RenderTargetIdentifier source, RenderTargetIdentifier destination,
                            PropertySheet sheet, int pass, bool clear, Rect? viewport)
    {
        if (!source.Equals(destination)) RuntimeUtilities.BuiltinBlit(cmd, source, destination);
        // (a 1x1 _MainTex makes the converted program read its own pixel; any other texture, as mods
        // using the RampFog shader themselves pass, gets the program as on Windows)
        if (marker == null)
        {
            marker = new Texture2D(1, 1, TextureFormat.RGBA32, false) { name = "MacRampFog marker" };
            marker.SetPixel(0, 0, Color.clear); marker.Apply(false, true);
        }
        sheet.properties.SetTexture(mainTex, marker);
        // (PPv2's overload that keeps the destination's pixels; RampFog never asks for a clear)
        RuntimeUtilities.BlitFullscreenTriangle(cmd, destination, destination, sheet, pass, RenderBufferLoadAction.Load, viewport);
    }
}
