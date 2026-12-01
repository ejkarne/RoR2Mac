// Colour grading table built only when it changes (on by default; RoR2_MAC_LUT_CACHE=0 at build time
// turns it off).
//
// In HDR mode PPv2's ColorGradingRenderer.RenderHDRPipeline3D rebuilds its 33^3 grading table every
// frame: it re-samples the eight grading curves into a texture and uploads it, sets ~20 compute
// parameters by name and dispatches the table compute shader, although the table only depends on
// the (blended) ColorGrading settings. The IL patcher makes it call Unchanged right after
// CheckInternalLogLut; when that returns true it jumps straight to binding the table for the uber
// pass, which it does every frame as before.
//
// Unchanged compares every parameter value with the ones the table was last built from (exact
// comparison, curves by their cachedData samples, which is what GetCurveTexture uploads) and checks
// that the table texture is the same, still created, one. Any parameter type it doesn't know makes it
// return false, so PPv2 always rebuilds. Same image; the GPU dispatch and the CPU work are left out.
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering.PostProcessing;

public static class MacColorGrading
{
    sealed class State
    {
        public float[] values = new float[0];
        public object[] refs = new object[0];
        public int frame = -1;
    }

    // (one ColorGradingRenderer, and so one table texture, per camera layer)
    static readonly Dictionary<RenderTexture, State> states = new Dictionary<RenderTexture, State>();
    static float[] scratch = new float[64];
    // (PostProcessEffectSettings.parameters is internal)
    static readonly System.Reflection.FieldInfo paramsField = typeof(PostProcessEffectSettings).GetField("parameters",
        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
    static object[] scratchRefs = new object[16];

    // (A/B switch for diagnostic builds: MacDiag `!static MacColorGrading Enabled 0`)
    public static bool Enabled = true;
    public static int Skipped, Built;

    public static bool Unchanged(ColorGrading settings, RenderTexture lut)
    {
        bool r = Check(settings, lut);
        if (r) Skipped++; else Built++;
        return r;
    }

    static bool Check(ColorGrading settings, RenderTexture lut)
    {
        if (!Enabled) { states.Clear(); return false; }   // (PPv2 builds the table from other values meanwhile)
        if (settings == null || lut == null || !lut.IsCreated()) return false;
        int nv = 0, nr = 0;
        int frame = Time.renderedFrameCount;
        if (paramsField == null) return false;
        var ps = paramsField.GetValue(settings) as System.Collections.ObjectModel.ReadOnlyCollection<ParameterOverride>;
        if (ps == null) return false;
        for (int i = 0; i < ps.Count; i++)
        {
            var p = ps[i];
            if (p is ParameterOverride<float>) Put(ref nv, ((ParameterOverride<float>)p).value);
            else if (p is ParameterOverride<int>) Put(ref nv, ((ParameterOverride<int>)p).value);
            else if (p is ParameterOverride<bool>) Put(ref nv, ((ParameterOverride<bool>)p).value ? 1f : 0f);
            else if (p is ParameterOverride<Color>) { var c = ((ParameterOverride<Color>)p).value; Put(ref nv, c.r); Put(ref nv, c.g); Put(ref nv, c.b); Put(ref nv, c.a); }
            else if (p is ParameterOverride<Vector4>) { var v = ((ParameterOverride<Vector4>)p).value; Put(ref nv, v.x); Put(ref nv, v.y); Put(ref nv, v.z); Put(ref nv, v.w); }
            else if (p is ParameterOverride<Vector3>) { var v = ((ParameterOverride<Vector3>)p).value; Put(ref nv, v.x); Put(ref nv, v.y); Put(ref nv, v.z); }
            else if (p is ParameterOverride<Vector2>) { var v = ((ParameterOverride<Vector2>)p).value; Put(ref nv, v.x); Put(ref nv, v.y); }
            else if (p is ParameterOverride<Tonemapper>) Put(ref nv, (int)((ParameterOverride<Tonemapper>)p).value);
            else if (p is ParameterOverride<GradingMode>) Put(ref nv, (int)((ParameterOverride<GradingMode>)p).value);
            else if (p is ParameterOverride<Texture>) PutRef(ref nr, ((ParameterOverride<Texture>)p).value);
            else if (p is ParameterOverride<Spline>)
            {
                var s = ((ParameterOverride<Spline>)p).value;
                if (s == null) { Put(ref nv, float.NaN); continue; }
                var d = s.cachedData;
                if (d == null) return false;
                for (int k = 0; k < d.Length; k++) Put(ref nv, d[k]);
            }
            else return false;
        }
        State st;
        if (!states.TryGetValue(lut, out st))
        {
            if (states.Count > 8) Prune();
            st = new State();
            states[lut] = st;
        }
        bool same = st.frame >= 0 && st.values.Length == nv && st.refs.Length == nr;
        for (int i = 0; same && i < nv; i++)
            if (!BitEqual(st.values[i], scratch[i])) same = false;
        for (int i = 0; same && i < nr; i++)
            if (!ReferenceEquals(st.refs[i], scratchRefs[i])) same = false;
        if (same) return true;
        // PPv2 builds the table this frame from exactly these values
        if (st.values.Length != nv) st.values = new float[nv];
        if (st.refs.Length != nr) st.refs = new object[nr];
        System.Array.Copy(scratch, st.values, nv);
        System.Array.Copy(scratchRefs, st.refs, nr);
        st.frame = frame;
        return false;
    }

    static bool BitEqual(float a, float b)
    {
        return a == b || (float.IsNaN(a) && float.IsNaN(b));
    }

    static void Put(ref int n, float v)
    {
        if (n == scratch.Length) System.Array.Resize(ref scratch, n * 2);
        scratch[n++] = v;
    }

    static void PutRef(ref int n, object o)
    {
        if (n == scratchRefs.Length) System.Array.Resize(ref scratchRefs, n * 2);
        scratchRefs[n++] = o;
    }

    // (tables of cameras that went away)
    static void Prune()
    {
        var dead = new List<RenderTexture>();
        foreach (var k in states.Keys) if (k == null || !k.IsCreated()) dead.Add(k);
        foreach (var k in dead) states.Remove(k);
    }
}
