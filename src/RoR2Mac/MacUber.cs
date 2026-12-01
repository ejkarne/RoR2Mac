// PPv2's Uber pass without the NaN-removal copy before it (on by default; RoR2_MAC_UBER_INPLACE=0 at build
// time turns it off).
//
// Before the main post-processing stack, PostProcessLayer.Render copies the whole frame to a temporary
// with NaN pixels replaced by 0 (stopNaNPropagation), and the stack reads the copy: a full-screen
// RGBA16F copy every frame (~0.2 ms at 2560x1440 on an M2). When Uber is the only thing that reads the
// frame (no bloom, auto exposure, depth of field, motion blur, lens distortion, chromatic aberration,
// TAA or custom stack effects), Uber reads each pixel once at its own position, and the shader converter
// gives those Uber variants the same NaN replacement right after that read
// (tools/shaderconv/convert.py uber_inplace). The IL patcher makes both places that make the copy
// (PostProcessLayer.BuildCommandBuffers, every frame in the built-in pipeline, and Render's own, which
// then sees the frame not yet cleaned) ask SkipNaNCopy first, and RenderBuiltins draw Uber through Draw:
//  - SkipNaNCopy: true (copy left out, Uber reads the frame itself) in that case.
//  - Draw: when Uber's source is also its destination (no anti-aliasing: Uber writes the camera target
//    directly), Uber is drawn over its target with a 1x1 marker as _MainTex, which makes the converted
//    program read the pixel it is writing; otherwise PPv2's own draw.
// Same output: the NaN test is the copy's, and a pixel is read at the same place. Measured (M2,
// 2560x1440): Distant Roost 131.8 -> 135.2 fps, Titanic Plains 127.1 -> 130.0, and +2.3/+2.5% with SMAA
// on (Uber then writes a temporary and reads the camera target directly); screenshots within noise.
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.PostProcessing;

public static class MacUber
{
    // (A/B switch for diagnostic builds: MacDiag `!static MacUber Enabled 0`)
    public static bool Enabled = true;
    public static int Skipped, InPlace;

    static readonly int mainTex = Shader.PropertyToID("_MainTex");
    static Texture2D marker;
    static readonly PostProcessEvent[] stackEvents = { PostProcessEvent.BeforeStack, PostProcessEvent.AfterStack };
    static readonly System.Type[] readers = {
        typeof(Bloom), typeof(AutoExposure), typeof(DepthOfField), typeof(MotionBlur), typeof(LensDistortion), typeof(ChromaticAberration) };

    public static int Calls;
    public static bool SkipNaNCopy(PostProcessLayer layer, PostProcessRenderContext context)
    {
        Calls++;
        if (!Enabled || layer.breakBeforeColorGrading || context.IsTemporalAntialiasingActive()) return false;
        foreach (var t in readers)
        {
            var b = layer.GetBundle(t);
            if (b != null && b.settings != null && b.settings.IsEnabledAndSupported(context)) return false;
        }
        var sorted = layer.sortedBundles;
        if (sorted != null)
        {
            foreach (var evt in stackEvents)
            {
                System.Collections.Generic.List<PostProcessLayer.SerializedBundleRef> list;
                if (!sorted.TryGetValue(evt, out list)) continue;
                for (int i = 0; i < list.Count; i++)
                {
                    var b = list[i].bundle;
                    if (b != null && b.settings != null && b.settings.IsEnabledAndSupported(context)) return false;
                }
            }
        }
        Skipped++;
        return true;
    }

    // In place of RenderBuiltins' BlitFullscreenTriangle(source, destination, uberSheet, pass, clear, viewport)
    public static void Draw(CommandBuffer cmd, RenderTargetIdentifier source, RenderTargetIdentifier destination,
                            PropertySheet sheet, int pass, bool clear, Rect? viewport)
    {
        if (!source.Equals(destination) || clear)
        {
            cmd.BlitFullscreenTriangle(source, destination, sheet, pass, clear, viewport);
            return;
        }
        if (marker == null)
        {
            marker = new Texture2D(1, 1, TextureFormat.RGBA32, false) { name = "MacUber marker" };
            marker.SetPixel(0, 0, Color.clear); marker.Apply(false, true);
        }
        sheet.properties.SetTexture(mainTex, marker);
        cmd.BlitFullscreenTriangle(destination, destination, sheet, pass, RenderBufferLoadAction.Load, viewport);
        InPlace++;
    }
}
