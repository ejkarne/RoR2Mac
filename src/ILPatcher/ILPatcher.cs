// Build-time IL patcher for the macOS port. Harmony can't detour methods on arm64 Mono
// (BepInEx 5's MonoMod has no ARM64 backend), so behaviour changes are applied to the
// game assemblies directly with Mono.Cecil.
//
//   mono ILPatcher.exe <Managed dir> [--diag]
//       [--wwise-mac <AkSoundEnginePINVOKE_Mac.cs> --wwise-exports <exports.txt> --wwise-unmatched <out.txt>]
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class ILPatcher
{
    // A patch target the game no longer has (usually: the game was updated). Stops the build with a
    // message naming the target instead of producing an app with a patch silently missing.
    class PatchError : Exception { public PatchError(string m) : base(m) { } }

    static TypeDefinition FindType(ModuleDefinition module, string name)
    {
        var t = module.GetType(name);
        if (t == null) throw new PatchError(module.Assembly.Name.Name + ": type " + name + " not found");
        return t;
    }

    static MethodDefinition FindMethod(TypeDefinition type, string name, Func<MethodDefinition, bool> where = null)
    {
        var m = type.Methods.FirstOrDefault(x => x.Name == name && (where == null || where(x)));
        if (m == null) throw new PatchError(type.Module.Assembly.Name.Name + ": method " + type.FullName + "::" + name + " not found");
        return m;
    }

    static FieldDefinition FindField(TypeDefinition type, string name)
    {
        var f = type.Fields.FirstOrDefault(x => x.Name == name);
        if (f == null) throw new PatchError(type.Module.Assembly.Name.Name + ": field " + type.FullName + "." + name + " not found");
        return f;
    }

    static MethodDefinition FindGetter(TypeDefinition type, string property)
    {
        var p = type.Properties.FirstOrDefault(x => x.Name == property);
        if (p == null || p.GetMethod == null)
            throw new PatchError(type.Module.Assembly.Name.Name + ": property " + type.FullName + "." + property + " not found");
        return p.GetMethod;
    }

    // Run `hook` whenever `method` returns: the final ret becomes the hook call (so branches that
    // target it still reach the hook) followed by a new ret.
    static void HookReturns(MethodDefinition method, MethodReference hook, bool passArg0)
    {
        var il = method.Body.GetILProcessor();
        var rets = method.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList();
        if (rets.Count == 0) throw new PatchError(method.FullName + " has no return to hook");
        foreach (var ret in rets)
        {
            var tail = il.Create(OpCodes.Ret);
            il.InsertAfter(ret, tail);
            if (passArg0)
            {
                ret.OpCode = OpCodes.Ldarg_0; ret.Operand = null;
                il.InsertAfter(ret, il.Create(OpCodes.Call, hook));
            }
            else
            {
                ret.OpCode = OpCodes.Call; ret.Operand = hook;
            }
        }
    }

    // ---- Untested game versions (tools/build-mac.sh --allow-untested, RoR2_MAC_ALLOW_UNTESTED=1) ----
    // Speed-ups are optional: each has an off switch (env). Normally a patch that doesn't match the game
    // stops the build; in tolerant mode it is recorded instead, Run returns 4 with the list, and
    // build-mac.sh restarts from fresh game files with those switches off. Patches the game needs to run
    // (Steam, settings, crossplay, audio, depth) still stop the build.
    static bool Tolerant { get { return Environment.GetEnvironmentVariable("RoR2_MAC_ALLOW_UNTESTED") == "1"; } }
    static bool RenderScale { get { return Environment.GetEnvironmentVariable("RoR2_MAC_RENDER_SCALE") != "0"; } }
    static readonly List<string> Skipped = new List<string>();
    static void Optional(string env, string what, Action patch)
    {
        try
        {
            var tb = Environment.GetEnvironmentVariable("RoR2_MAC_TEST_BREAK");   // (testing: <env> or il:<env>)
            if (tb == env || tb == "il:" + env)
                throw new PatchError("RoR2_MAC_TEST_BREAK=" + env);
            patch();
        }
        catch (Exception e) when (Tolerant)
        {
            Console.WriteLine("WARNING: optional patch doesn't match this game version, leaving it out (" + env + "=0): " + what + ": " + e.Message);
            if (!Skipped.Contains(env)) Skipped.Add(env);
        }
    }

    // Replace a bool-returning method's body with "return value;".
    static void ReturnConstant(ModuleDefinition module, string type, string method, bool value)
    {
        var targets = FindType(module, type).Methods.Where(m => m.Name == method && m.HasBody).ToList();
        if (targets.Count == 0) throw new PatchError(module.Assembly.Name.Name + ": method " + type + "::" + method + " not found");
        int n = 0;
        foreach (var m in targets)
        {
            m.Body.Instructions.Clear();
            m.Body.ExceptionHandlers.Clear();
            m.Body.Variables.Clear();
            var il = m.Body.GetILProcessor();
            il.Append(il.Create(value ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0));
            il.Append(il.Create(OpCodes.Ret));
            n++;
        }
        Console.WriteLine("{0}::{1} -> return {2} ({3} overloads)", type, method, value, n);
    }

    // ---- Wwise: rebind the Windows integration's P/Invokes to the macOS engine ----------------

    class MacDecl { public string Entry, Base, Ret, RetMarshal; public string[] Types; public string[] Marshal; }

    static string BaseName(string entry) { return Regex.Replace(entry, "__SWIG_[0-9]+$", ""); }

    static readonly Dictionary<string, string> CsKeywords = new Dictionary<string, string> {
        { "uint", "UInt32" }, { "int", "Int32" }, { "ulong", "UInt64" }, { "long", "Int64" }, { "ushort", "UInt16" },
        { "short", "Int16" }, { "byte", "Byte" }, { "sbyte", "SByte" }, { "bool", "Boolean" }, { "float", "Single" },
        { "double", "Double" }, { "string", "String" }, { "char", "Char" }, { "void", "Void" }, { "object", "Object" } };

    // C# source type ("out uint", "global::System.IntPtr", "UnityEngine.Vector3[]") -> Cecil short name
    static string NormCs(string t)
    {
        t = t.Replace("global::", "").Trim();
        string suffix = "";
        foreach (var mod in new[] { "out ", "ref " })
            if (t.StartsWith(mod)) { t = t.Substring(mod.Length).Trim(); suffix = "&"; }
        string arr = "";
        while (t.EndsWith("[]")) { arr += "[]"; t = t.Substring(0, t.Length - 2).Trim(); }
        string name;
        if (!CsKeywords.TryGetValue(t, out name)) name = t.Substring(t.LastIndexOf('.') + 1);
        return name + arr + suffix;
    }

    static string NormCecil(TypeReference t)
    {
        var br = t as ByReferenceType;
        return br != null ? br.ElementType.Name + "&" : t.Name;
    }

    static List<string> SplitParams(string s)
    {
        var parts = new List<string>(); int depth = 0, last = 0;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '[' || c == '(' || c == '<') depth++;
            else if (c == ']' || c == ')' || c == '>') depth--;
            else if (c == ',' && depth == 0) { parts.Add(s.Substring(last, i - last)); last = i + 1; }
        }
        if (s.Trim().Length > 0) parts.Add(s.Substring(last));
        return parts;
    }

    static List<MacDecl> ParseMacPinvoke(string path)
    {
        var decls = new List<MacDecl>();
        var rx = new Regex(@"DllImport\(""AkSoundEngine"", EntryPoint=""(?<entry>\w+)""\)\]\s*(\[return: [^\]]*MarshalAs\([^)]*UnmanagedType\.(?<rm>\w+)\)\]\s*)?public static extern (?<ret>[^(]+?) \w+\((?<params>[^;]*)\);");
        foreach (Match m in rx.Matches(File.ReadAllText(path)))
        {
            var types = new List<string>(); var marsh = new List<string>();
            foreach (var raw in SplitParams(m.Groups["params"].Value))
            {
                var p = raw.Trim();
                var ma = Regex.Match(p, @"UnmanagedType\.(\w+)");
                marsh.Add(ma.Success ? ma.Groups[1].Value : null);
                p = Regex.Replace(p, @"^(\[[^\]]*\]\s*)+", "");          // attributes
                p = p.Substring(0, p.LastIndexOf(' '));                    // drop the parameter name
                types.Add(NormCs(p));
            }
            decls.Add(new MacDecl { Entry = m.Groups["entry"].Value, Base = BaseName(m.Groups["entry"].Value),
                Ret = NormCs(m.Groups["ret"].Value), RetMarshal = m.Groups["rm"].Success ? m.Groups["rm"].Value : null,
                Types = types.ToArray(), Marshal = marsh.ToArray() });
        }
        return decls;
    }

    static MarshalInfo ToMarshalInfo(string unmanagedType)
    {
        switch (unmanagedType)
        {
            case null: return null;
            case "LPStr": return new MarshalInfo(NativeType.LPStr);
            case "LPWStr": return new MarshalInfo(NativeType.LPWStr);
            default: return null;   // non-string marshalling is the same on every platform
        }
    }

    static void PatchWwise(string managed, ReaderParameters rp, AssemblyDefinition core, string macPinvoke, string exportsPath, string unmatchedOut)
    {
        string akPath = Path.Combine(managed, "AK.Wwise.Unity.API.dll");
        var ak = AssemblyDefinition.ReadAssembly(akPath, rp);
        var mod = ak.MainModule;
        var exports = new HashSet<string>(File.ReadAllLines(exportsPath));
        var mac = ParseMacPinvoke(macPinvoke).Where(d => exports.Contains(d.Entry)).ToList();
        var byBase = mac.GroupBy(d => d.Base).ToDictionary(g => g.Key, g => g.ToList());
        var compat = new ModuleReference("AkSoundEngineCompat");
        mod.ModuleReferences.Add(compat);

        int kept = 0, renamed = 0, remarshaled = 0;
        var unmatched = new List<string>();
        foreach (var t in mod.GetTypes())
            foreach (var m in t.Methods.Where(x => x.IsPInvokeImpl && x.PInvokeInfo != null && x.PInvokeInfo.Module.Name == "AkSoundEngine"))
            {
                string entry = m.PInvokeInfo.EntryPoint ?? m.Name;
                var types = m.Parameters.Select(p => NormCecil(p.ParameterType)).ToArray();
                string ret = NormCecil(m.ReturnType);
                List<MacDecl> cands;
                MacDecl match = null;
                if (byBase.TryGetValue(BaseName(entry), out cands))
                {
                    var same = cands.Where(d => d.Ret == ret && d.Types.SequenceEqual(types)).ToList();
                    match = same.FirstOrDefault(d => d.Entry == entry) ?? same.FirstOrDefault();
                }
                if (match == null)
                {
                    m.PInvokeInfo.Module = compat;
                    unmatched.Add(entry);
                    // A packaged kit has no compiler: its prebuilt compat library has one function that
                    // returns 0 (in x0 and d0) for every such entry point (native-stubs/akcompat-zero.s)
                    var shared = Environment.GetEnvironmentVariable("RoR2_MAC_AK_COMPAT_ENTRY");
                    if (!string.IsNullOrEmpty(shared)) m.PInvokeInfo.EntryPoint = shared;
                    continue;
                }
                if (match.Entry != entry) { m.PInvokeInfo.EntryPoint = match.Entry; renamed++; } else kept++;
                bool changed = false;
                // Only string encoding differs by platform (AkOSChar: wchar_t on Windows, char on macOS)
                for (int i = 0; i < m.Parameters.Count; i++)
                {
                    if (types[i] != "String") continue;
                    var want = ToMarshalInfo(match.Marshal[i]);
                    var have = m.Parameters[i].MarshalInfo;
                    if ((want == null) != (have == null) || (want != null && want.NativeType != have.NativeType))
                    {
                        m.Parameters[i].MarshalInfo = want;
                        changed = true;
                    }
                }
                var wantRet = ToMarshalInfo(match.RetMarshal);
                var haveRet = m.MethodReturnType.MarshalInfo;
                if (ret == "String" && ((wantRet == null) != (haveRet == null) || (wantRet != null && wantRet.NativeType != haveRet.NativeType)))
                {
                    m.MethodReturnType.MarshalInfo = wantRet;
                    changed = true;
                }
                if (changed) remarshaled++;
            }
        File.WriteAllLines(unmatchedOut, unmatched.Distinct());
        Console.WriteLine("AK.Wwise.Unity.API: {0} P/Invokes bound as is, {1} rebound to the matching macOS overload, " +
                          "{2} with string encoding fixed, {3} to AkSoundEngineCompat", kept, renamed, remarshaled, unmatched.Count);
        foreach (var u in unmatched) Console.WriteLine("  compat: " + u);

        // OS strings (AkOSChar) are UTF-16 on Windows and UTF-8 on macOS.
        var akSe = FindType(mod, "AkSoundEngine");
        var osString = FindMethod(akSe, "StringFromIntPtrOSString");
        var utf8 = FindMethod(akSe, "StringFromIntPtrString");
        osString.Body.Instructions.Clear();
        var op = osString.Body.GetILProcessor();
        op.Append(op.Create(OpCodes.Ldarg_0));
        op.Append(op.Create(OpCodes.Call, utf8));
        op.Append(op.Create(OpCodes.Ret));
        Console.WriteLine("AkSoundEngine.StringFromIntPtrOSString -> UTF-8");

        // The Windows build looks for AkSoundEngine.dll to find the plug-in folder and passes NULL
        // on macOS; point Wwise at Contents/PlugIns, where any DSP plug-in bundles are installed.
        var getPluginPath = FindMethod(FindType(mod, "AkCommonUserSettings"), "GetPluginPath");
        var appData = mod.ImportReference(FindGetter(FindType(core.MainModule, "UnityEngine.Application"), "dataPath"));
        var combine = mod.ImportReference(typeof(Path).GetMethod("Combine", new[] { typeof(string), typeof(string) }));
        var getFull = mod.ImportReference(typeof(Path).GetMethod("GetFullPath", new[] { typeof(string) }));
        getPluginPath.Body.Instructions.Clear();
        getPluginPath.Body.ExceptionHandlers.Clear();
        getPluginPath.Body.Variables.Clear();
        var gp = getPluginPath.Body.GetILProcessor();
        gp.Append(gp.Create(OpCodes.Call, appData));                       // <app>/Contents on macOS
        gp.Append(gp.Create(OpCodes.Ldstr, "PlugIns/"));
        gp.Append(gp.Create(OpCodes.Call, combine));
        gp.Append(gp.Create(OpCodes.Call, getFull));
        gp.Append(gp.Create(OpCodes.Ret));
        Console.WriteLine("AkCommonUserSettings.GetPluginPath -> Contents/PlugIns/");

        ak.Write(akPath + ".tmp");
        File.Copy(akPath + ".tmp", akPath, true);
        File.Delete(akPath + ".tmp");
    }

    // ---- Post-processing Stack v2: keep the depth buffer across its blits on Metal -------------
    // PPv2 binds blit targets with CommandBuffer.SetRenderTarget(rt, load, store), which applies
    // the same actions to the depth attachment. It passes DontCare when it overwrites all colour:
    // D3D11 ignores that, but Metal discards the depth buffer, so every transparent effect drawn
    // afterwards (clouds, water, holdout zones) stops depth-testing against the world. Rewrite each
    // such call to the overload with separate depth actions and always Load/Store depth.
    static void PatchPostProcessing(string managed, ReaderParameters rp)
    {
        string path = Path.Combine(managed, "Unity.Postprocessing.Runtime.dll");
        if (!File.Exists(path)) throw new PatchError("Unity.Postprocessing.Runtime.dll not found in " + managed);
        var asm = AssemblyDefinition.ReadAssembly(path, rp);
        var mod = asm.MainModule;
        MethodReference fiveArg = null;
        int n = 0;
        foreach (var t in mod.GetTypes())
            foreach (var m in t.Methods.Where(x => x.HasBody))
            {
                var il = m.Body.GetILProcessor();
                foreach (var ins in m.Body.Instructions.Where(i => i.OpCode == OpCodes.Callvirt || i.OpCode == OpCodes.Call).ToList())
                {
                    var target = ins.Operand as MethodReference;
                    if (target == null || target.Name != "SetRenderTarget" || target.DeclaringType.FullName != "UnityEngine.Rendering.CommandBuffer") continue;
                    var ps = target.Parameters;
                    if (ps.Count != 3 || ps[0].ParameterType.Name != "RenderTargetIdentifier" ||
                        ps[1].ParameterType.Name != "RenderBufferLoadAction" || ps[2].ParameterType.Name != "RenderBufferStoreAction") continue;
                    if (fiveArg == null)
                    {
                        var cb = target.DeclaringType.Resolve();
                        fiveArg = mod.ImportReference(FindMethod(cb, "SetRenderTarget", x => x.Parameters.Count == 5 &&
                            x.Parameters[0].ParameterType.Name == "RenderTargetIdentifier" && x.Parameters[3].ParameterType.Name == "RenderBufferLoadAction"));
                    }
                    il.InsertBefore(ins, il.Create(OpCodes.Ldc_I4_0));   // depth: RenderBufferLoadAction.Load
                    il.InsertBefore(ins, il.Create(OpCodes.Ldc_I4_0));   // depth: RenderBufferStoreAction.Store
                    ins.Operand = fiveArg;
                    n++;
                }
            }
        // Without this patch clouds, water and zone effects draw through walls again
        if (n == 0) throw new PatchError("Unity.Postprocessing.Runtime: no CommandBuffer.SetRenderTarget(id, load, store) calls found");
        PatchHalfResolutionAo(mod);
        if (RampFogInPlace) Optional("RoR2_MAC_RAMPFOG_INPLACE", "distance fog without a frame copy", () => PatchOpaqueCopy(mod, managed, rp));
        if (LutCache) Optional("RoR2_MAC_LUT_CACHE", "colour grading table cached", () => PatchLutCache(mod, managed, rp));
        if (OutlineInPlace) Optional("RoR2_MAC_OUTLINE_INPLACE", "outline composited in place", () => PatchLayerOnRenderImage(mod));
        if (UberInPlace) Optional("RoR2_MAC_UBER_INPLACE", "no NaN-removal frame copy before Uber", () => PatchUberInPlace(mod, managed, rp));
        asm.Write(path + ".tmp");
        File.Copy(path + ".tmp", path, true);
        File.Delete(path + ".tmp");
        Console.WriteLine("Unity.Postprocessing.Runtime: {0} SetRenderTarget calls keep depth (Load/Store)", n);
    }

    // ---- Distance fog without a frame copy (src/RoR2Mac/MacRampFog.cs; the shader half is
    // rampfog_inplace in tools/shaderconv/convert.py). Both halves follow RoR2_MAC_RAMPFOG_INPLACE.
    static bool RampFogInPlace { get { return Environment.GetEnvironmentVariable("RoR2_MAC_RAMPFOG_INPLACE") != "0"; } }

    // PostProcessLayer.BuildCommandBuffers, opaque-only block:
    //     UpdateSrcDstForOpaqueOnly(ref src, ref dst, context, cameraTarget, count + 1);
    //     if (RequiresInitialBlit(camera, context) || count == 1) { <copy: BuiltinBlit>; UpdateSrcDst... }
    //     if (fogEnabled) ...                                        <- label after the block
    // The count == 1 path gets: if (MacRampFog.SkipOpaqueCopy(this, context, fogEnabled, ref src, ref dst)) skip the copy.
    static void PatchOpaqueCopy(ModuleDefinition mod, string managed, ReaderParameters rp)
    {
        var layer = FindType(mod, "UnityEngine.Rendering.PostProcessing.PostProcessLayer");
        var build = FindMethod(layer, "BuildCommandBuffers");
        var ins = build.Body.Instructions;
        Func<Instruction, bool> isUpdate = x => (x.OpCode == OpCodes.Call) && x.Operand is MethodReference && ((MethodReference)x.Operand).Name == "UpdateSrcDstForOpaqueOnly";
        // (the opaque block's RequiresInitialBlit is the one right after an UpdateSrcDstForOpaqueOnly call)
        int r = -1;
        for (int i = 4; i < ins.Count; i++)
        {
            var mr = ins[i].Operand as MethodReference;
            if (ins[i].OpCode == OpCodes.Call && mr != null && mr.Name == "RequiresInitialBlit" && isUpdate(ins[i - 4]))
            {
                if (r >= 0) throw new PatchError("PostProcessLayer.BuildCommandBuffers: more than one opaque-only copy");
                r = i;
            }
        }
        if (r < 12 || !isUpdate(ins[r - 4]))
            throw new PatchError("PostProcessLayer.BuildCommandBuffers: opaque-only copy no longer matches (RequiresInitialBlit)");
        // ldarg.0; ldloca src; ldloca dst; ldloc context; ldloc cameraTarget; ldloc count; ldc.i4.1; add; call Update
        var u = r - 4;
        var srcIns = ins[u - 7]; var dstIns = ins[u - 6]; var ctxIns = ins[u - 5];
        var toCopy = ins[r + 1]; var cnt = ins[r + 2]; var one = ins[r + 3]; var ne = ins[r + 4];
        bool shape = ins[u - 8].OpCode == OpCodes.Ldarg_0 &&
            (srcIns.OpCode == OpCodes.Ldloca || srcIns.OpCode == OpCodes.Ldloca_S) &&
            (dstIns.OpCode == OpCodes.Ldloca || dstIns.OpCode == OpCodes.Ldloca_S) &&
            (ctxIns.OpCode == OpCodes.Ldloc_0 || ctxIns.OpCode == OpCodes.Ldloc || ctxIns.OpCode == OpCodes.Ldloc_S) &&
            (toCopy.OpCode == OpCodes.Brtrue || toCopy.OpCode == OpCodes.Brtrue_S) &&
            (cnt.OpCode == OpCodes.Ldloc_S || cnt.OpCode == OpCodes.Ldloc) && one.OpCode == OpCodes.Ldc_I4_1 &&
            (ne.OpCode == OpCodes.Bne_Un || ne.OpCode == OpCodes.Bne_Un_S) && toCopy.Operand == ins[r + 5];
        var copy = ins[r + 5];
        var blit = ins.Skip(r + 5).FirstOrDefault(x => x.OpCode == OpCodes.Call && ((MethodReference)x.Operand).Name == "BuiltinBlit");
        if (!shape || blit == null || ins.IndexOf(blit) > r + 20 || !ins.Skip(r + 5).Take(ins.IndexOf(blit) - r - 5).Any(x =>
                x.Operand is MethodReference && ((MethodReference)x.Operand).Name == "get_copyStdMaterial"))
            throw new PatchError("PostProcessLayer.BuildCommandBuffers: opaque-only copy no longer matches");
        // fogEnabled = fog.IsEnabledAndSupported(context), stored right before the block
        var fogCall = ins.Take(u).LastOrDefault(x => x.OpCode == OpCodes.Callvirt && ((MethodReference)x.Operand).Name == "IsEnabledAndSupported" &&
                                                      ((MethodReference)x.Operand).DeclaringType.Name == "Fog");
        var fogStore = fogCall == null ? null : fogCall.Next;
        if (fogStore == null || !(fogStore.Operand is VariableDefinition) || (fogStore.OpCode != OpCodes.Stloc_S && fogStore.OpCode != OpCodes.Stloc))
            throw new PatchError("PostProcessLayer.BuildCommandBuffers: fog check no longer matches");
        var macAsm = AssemblyDefinition.ReadAssembly(Path.Combine(managed, "RoR2Mac.dll"), rp);
        var skip = mod.ImportReference(FindMethod(FindType(macAsm.MainModule, "MacRampFog"), "SkipOpaqueCopy"));
        var il = build.Body.GetILProcessor();
        // (inserted before the copy's first instruction, which RequiresInitialBlit's branch keeps targeting)
        il.InsertBefore(copy, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(copy, ctxIns.Operand == null ? il.Create(ctxIns.OpCode) : il.Create(OpCodes.Ldloc, (VariableDefinition)ctxIns.Operand));
        il.InsertBefore(copy, il.Create(OpCodes.Ldloc, (VariableDefinition)fogStore.Operand));
        il.InsertBefore(copy, il.Create(OpCodes.Ldloca, (VariableDefinition)srcIns.Operand));
        il.InsertBefore(copy, il.Create(OpCodes.Ldloca, (VariableDefinition)dstIns.Operand));
        il.InsertBefore(copy, il.Create(OpCodes.Call, skip));
        il.InsertBefore(copy, il.Create(OpCodes.Brtrue, (Instruction)ne.Operand));
        ne.OpCode = OpCodes.Bne_Un; toCopy.OpCode = OpCodes.Brtrue;   // (short forms may no longer reach)
        Console.WriteLine("Unity.Postprocessing.Runtime: the opaque-only copy is left out when it only feeds RampFog (drawn in place)");
    }

    // ---- Outline highlights composited in place (src/RoR2Mac/MacOutline.cs; the shader half is outline_inplace in
    // tools/shaderconv/convert.py). All three halves follow RoR2_MAC_OUTLINE_INPLACE.
    static bool OutlineInPlace { get { return Environment.GetEnvironmentVariable("RoR2_MAC_OUTLINE_INPLACE") != "0"; } }

    // PostProcessLayer.OnRenderImage(src, dst) only passes the frame through:
    //     if (finalBlitToCameraTarget) RenderTexture.active = dst; else Graphics.Blit(src, dst);
    // PPv2 renders everything from its own command buffers (and forces the camera into a render texture
    // itself), but any OnRenderImage makes Unity copy the frame out to a temporary and back. Renamed, so
    // Unity no longer sees it; with no other image effect on the camera the frame stays where it is.
    static void PatchLayerOnRenderImage(ModuleDefinition mod)
    {
        var layer = FindType(mod, "UnityEngine.Rendering.PostProcessing.PostProcessLayer");
        var m = FindMethod(layer, "OnRenderImage");
        var calls = m.Body.Instructions.Where(x => x.Operand is MethodReference).Select(x => ((MethodReference)x.Operand).DeclaringType.Name + "." + ((MethodReference)x.Operand).Name).ToList();
        bool shape = m.Parameters.Count == 2 && calls.Count == 2 && calls.Contains("RenderTexture.set_active") && calls.Contains("Graphics.Blit") &&
            m.Body.Instructions.Count(x => x.Operand is FieldReference && ((FieldReference)x.Operand).Name == "finalBlitToCameraTarget") == 1;
        if (!shape) throw new PatchError("PostProcessLayer.OnRenderImage is no longer a pass-through (finalBlitToCameraTarget ? set active : Graphics.Blit)");
        m.Name = "MacPassThroughOnRenderImage";
        Console.WriteLine("Unity.Postprocessing.Runtime: PostProcessLayer.OnRenderImage removed (pass-through; no frame copies)");
    }

    // ---- Uber without the NaN-removal copy before it (src/RoR2Mac/MacUber.cs; the shader half is uber_inplace
    // in tools/shaderconv/convert.py). All three follow RoR2_MAC_UBER_INPLACE.
    static bool UberInPlace { get { return Environment.GetEnvironmentVariable("RoR2_MAC_UBER_INPLACE") != "0"; } }

    // PostProcessLayer.Render:  if (stopNaNPropagation && !m_NaNKilled) { <copy with NaN kill>; ... }
    //   gets                    if (stopNaNPropagation && !MacUber.SkipNaNCopy(this, context) && !m_NaNKilled)
    // PostProcessLayer.RenderBuiltins: its one 7-argument BlitFullscreenTriangle (Uber) -> MacUber.Draw
    static void PatchUberInPlace(ModuleDefinition mod, string managed, ReaderParameters rp)
    {
        var layer = FindType(mod, "UnityEngine.Rendering.PostProcessing.PostProcessLayer");
        var render = FindMethod(layer, "Render", m => m.Parameters.Count == 2);
        var ins = render.Body.Instructions;
        int k = -1;
        for (int i = 0; i + 4 < ins.Count; i++)
            if (ins[i].OpCode == OpCodes.Ldarg_0 && ins[i + 1].Operand is FieldReference && ((FieldReference)ins[i + 1].Operand).Name == "stopNaNPropagation" &&
                (ins[i + 2].OpCode == OpCodes.Brfalse || ins[i + 2].OpCode == OpCodes.Brfalse_S) &&
                ins[i + 3].OpCode == OpCodes.Ldarg_0 && ins[i + 4].Operand is FieldReference && ((FieldReference)ins[i + 4].Operand).Name == "m_NaNKilled")
            {
                if (k >= 0) throw new PatchError("PostProcessLayer.Render: more than one NaN-removal copy");
                k = i;
            }
        if (k < 0) throw new PatchError("PostProcessLayer.Render no longer matches (stopNaNPropagation && !m_NaNKilled copy)");
        var skipTo = (Instruction)ins[k + 2].Operand;
        var builtins = FindMethod(layer, "RenderBuiltins");
        var blits = builtins.Body.Instructions.Where(x => x.OpCode == OpCodes.Call && x.Operand is MethodReference &&
            ((MethodReference)x.Operand).Name == "BlitFullscreenTriangle" && ((MethodReference)x.Operand).Parameters.Count == 7 &&
            ((MethodReference)x.Operand).Parameters[5].ParameterType.FullName == "System.Boolean").ToList();
        if (blits.Count != 1) throw new PatchError("PostProcessLayer.RenderBuiltins: expected 1 Uber BlitFullscreenTriangle, found " + blits.Count);
        var macAsm = AssemblyDefinition.ReadAssembly(Path.Combine(managed, "RoR2Mac.dll"), rp);
        var mac = FindType(macAsm.MainModule, "MacUber");
        var il = render.Body.GetILProcessor();
        var at = ins[k + 3];
        il.InsertBefore(at, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(at, il.Create(OpCodes.Ldarg_1));
        il.InsertBefore(at, il.Create(OpCodes.Call, mod.ImportReference(FindMethod(mac, "SkipNaNCopy"))));
        il.InsertBefore(at, il.Create(OpCodes.Brtrue, skipTo));
        WidenBranches(render);
        // BuildCommandBuffers' main-stack copy (the one that runs every frame in the built-in pipeline; it sets
        // m_NaNKilled so Render's own is skipped):
        //   V = !m_NaNKilled && stopNaNPropagation && isFloatingPointFormat(fmt);
        //   if (RequiresInitialBlit(m_Camera, context) || V) <copy>
        // gets after V's store: if (V && MacUber.SkipNaNCopy(this, context)) V = false;
        var build = FindMethod(layer, "BuildCommandBuffers");
        var bi = build.Body.Instructions;
        int r = -1;
        for (int i = 4; i + 2 < bi.Count; i++)
            if (bi[i].OpCode == OpCodes.Call && bi[i].Operand is MethodReference && ((MethodReference)bi[i].Operand).Name == "RequiresInitialBlit" &&
                (bi[i + 1].OpCode == OpCodes.Ldloc_S || bi[i + 1].OpCode == OpCodes.Ldloc) && bi[i + 2].OpCode == OpCodes.Or)
            {
                if (r >= 0) throw new PatchError("PostProcessLayer.BuildCommandBuffers: more than one main-stack copy");
                r = i;
            }
        var vStore = r >= 4 ? bi[r - 4] : null;
        var v = r >= 0 ? bi[r + 1].Operand as VariableDefinition : null;
        if (v == null || vStore == null || !(vStore.OpCode == OpCodes.Stloc_S || vStore.OpCode == OpCodes.Stloc) || vStore.Operand != v ||
            bi[r - 1].OpCode != OpCodes.Ldloc_0 || bi[r - 3].OpCode != OpCodes.Ldarg_0)
            throw new PatchError("PostProcessLayer.BuildCommandBuffers no longer matches (RequiresInitialBlit || NaN copy)");
        var bil = build.Body.GetILProcessor();
        var next = vStore.Next;
        bil.InsertBefore(next, bil.Create(OpCodes.Ldloc, v));
        bil.InsertBefore(next, bil.Create(OpCodes.Brfalse, next));
        bil.InsertBefore(next, bil.Create(OpCodes.Ldarg_0));
        bil.InsertBefore(next, bil.Create(OpCodes.Ldloc_0));
        bil.InsertBefore(next, bil.Create(OpCodes.Call, mod.ImportReference(FindMethod(mac, "SkipNaNCopy"))));
        bil.InsertBefore(next, bil.Create(OpCodes.Brfalse, next));
        bil.InsertBefore(next, bil.Create(OpCodes.Ldc_I4_0));
        bil.InsertBefore(next, bil.Create(OpCodes.Stloc, v));
        WidenBranches(build);
        blits[0].Operand = mod.ImportReference(FindMethod(mac, "Draw"));
        Console.WriteLine("Unity.Postprocessing.Runtime: Uber reads the frame itself when nothing else does (no NaN-removal copy)");
    }

    // ---- Colour grading table built only when it changes (src/RoR2Mac/MacColorGrading.cs)
    static bool LutCache { get { return Environment.GetEnvironmentVariable("RoR2_MAC_LUT_CACHE") != "0"; } }

    // ColorGradingRenderer.RenderHDRPipeline3D:
    //     CheckInternalLogLut();
    //     <curves, ~20 compute parameters, DispatchCompute, EndSample>
    //     var lut = m_InternalLogLut; <bind it on the uber sheet>      <- target
    // gets, after CheckInternalLogLut: if (MacColorGrading.Unchanged(settings, m_InternalLogLut)) goto target.
    static void PatchLutCache(ModuleDefinition mod, string managed, ReaderParameters rp)
    {
        var renderer = FindType(mod, "UnityEngine.Rendering.PostProcessing.ColorGradingRenderer");
        var hdr = FindMethod(renderer, "RenderHDRPipeline3D");
        var ins = hdr.Body.Instructions;
        Func<Instruction, string, bool> calls = (x, name) => (x.OpCode == OpCodes.Call || x.OpCode == OpCodes.Callvirt) &&
            x.Operand is MethodReference && ((MethodReference)x.Operand).Name == name;
        var check = ins.FirstOrDefault(x => calls(x, "CheckInternalLogLut"));
        var getSettings = ins.FirstOrDefault(x => calls(x, "get_settings"));
        var dispatch = ins.Where(x => calls(x, "DispatchCompute")).ToList();
        var endSample = dispatch.Count == 1 ? ins.Skip(ins.IndexOf(dispatch[0])).FirstOrDefault(x => calls(x, "EndSample")) : null;
        var target = endSample == null ? null : endSample.Next;
        var lutField = target == null || target.Next == null ? null : target.Next.Operand as FieldReference;
        if (check == null || ins.IndexOf(check) != 1 || ins[0].OpCode != OpCodes.Ldarg_0 || getSettings == null || endSample == null ||
            target.OpCode != OpCodes.Ldarg_0 || target.Next.OpCode != OpCodes.Ldfld || lutField == null || lutField.Name != "m_InternalLogLut" ||
            ins.Skip(ins.IndexOf(target)).Any(x => calls(x, "DispatchCompute") || x.OpCode == OpCodes.Br || x.OpCode == OpCodes.Br_S))
            throw new PatchError("ColorGradingRenderer.RenderHDRPipeline3D no longer matches (CheckInternalLogLut ... DispatchCompute ... m_InternalLogLut)");
        var macAsm = AssemblyDefinition.ReadAssembly(Path.Combine(managed, "RoR2Mac.dll"), rp);
        var unchanged = mod.ImportReference(FindMethod(FindType(macAsm.MainModule, "MacColorGrading"), "Unchanged"));
        var il = hdr.Body.GetILProcessor();
        var after = check.Next;
        il.InsertBefore(after, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(after, il.Create(getSettings.OpCode, (MethodReference)getSettings.Operand));
        il.InsertBefore(after, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(after, il.Create(OpCodes.Ldfld, lutField));
        il.InsertBefore(after, il.Create(OpCodes.Call, unchanged));
        il.InsertBefore(after, il.Create(OpCodes.Brtrue, target));
        WidenBranches(hdr);   // (short branches over the inserted code may no longer reach)
        Console.WriteLine("Unity.Postprocessing.Runtime: the HDR colour grading table is rebuilt only when its settings change");
    }

    // ---- Decalicious: no G-buffer copies when no decal draws normals (src/RoR2Mac/MacIdleEffects.cs AnyNormalDecal)
    static bool DecalNormalsSkip { get { return Environment.GetEnvironmentVariable("RoR2_MAC_DECAL_NORMALS_SKIP") != "0"; } }

    // DecaliciousRenderer.DrawDeferredDecals_NormSpecSmooth:
    //     if (_deferredDecals.Count == 0) return;
    //     <copy GBuffer1 and GBuffer2 to temporaries>; <draw each decal with DrawNormalAndGloss>
    // The copies only feed those draws (the decal shader blends with them). Gets, after the count check:
    //     if (!MacIdleEffects.AnyNormalDecal(_deferredDecals)) return;
    static void PatchDecalNormals(string managed, ReaderParameters rp)
    {
        string path = Path.Combine(managed, "Decalicious.dll");
        if (!File.Exists(path)) throw new PatchError("Decalicious.dll not found in " + managed);
        var asm = AssemblyDefinition.ReadAssembly(path, rp);
        var mod = asm.MainModule;
        var r = FindType(mod, "ThreeEyedGames.DecaliciousRenderer");
        var m = FindMethod(r, "DrawDeferredDecals_NormSpecSmooth");
        var ins = m.Body.Instructions;
        var table = ins[1].Operand as FieldReference;
        bool shape = ins.Count > 8 && ins[0].OpCode == OpCodes.Ldarg_0 && ins[1].OpCode == OpCodes.Ldfld && table != null && table.Name == "_deferredDecals" &&
            ins[2].Operand is MethodReference && ((MethodReference)ins[2].Operand).Name == "get_Count" &&
            (ins[3].OpCode == OpCodes.Brtrue_S || ins[3].OpCode == OpCodes.Brtrue) && ins[4].OpCode == OpCodes.Ret && ins[3].Operand == ins[5] &&
            ins[5].OpCode == OpCodes.Ldstr && (string)ins[5].Operand == "_CameraGBufferTexture1Copy" &&
            ins.Count(x => x.Operand is FieldReference && ((FieldReference)x.Operand).Name == "DrawNormalAndGloss") == 1;
        if (!shape) throw new PatchError("DecaliciousRenderer.DrawDeferredDecals_NormSpecSmooth no longer matches (count check, G-buffer copies, DrawNormalAndGloss)");
        var macAsm = AssemblyDefinition.ReadAssembly(Path.Combine(managed, "RoR2Mac.dll"), rp);
        var any = mod.ImportReference(FindMethod(FindType(macAsm.MainModule, "MacIdleEffects"), "AnyNormalDecal"));
        var il = m.Body.GetILProcessor();
        var copies = ins[5];
        var ret = il.Create(OpCodes.Ret);
        il.InsertBefore(copies, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(copies, il.Create(OpCodes.Ldfld, table));
        il.InsertBefore(copies, il.Create(OpCodes.Call, any));
        il.InsertBefore(copies, il.Create(OpCodes.Brtrue, copies));
        il.InsertBefore(copies, ret);
        ins[3].Operand = ins[5];   // (the count check now lands on the new test)
        WidenBranches(m);
        asm.Write(path + ".tmp");
        File.Copy(path + ".tmp", path, true);
        File.Delete(path + ".tmp");
        Console.WriteLine("Decalicious: G-buffer copies only when a decal draws normals");
    }

    // Facepunch.Steamworks polls Steam for P2P packets 60 times a second per channel, each call a round
    // trip to the Steam client (~2% of the main thread), even when no P2P session can exist.
    // src/RoR2Mac/MacSteamP2P.cs: every path to a session (a peer's request, our accept, send, read or
    // socket creation) first calls MacSteamP2P.Active(); Networking.Update returns early while
    // MacSteamP2P.ShouldPoll() is false (it still polls once a second until then).
    static bool SteamP2PIdle { get { return Environment.GetEnvironmentVariable("RoR2_MAC_STEAM_P2P_IDLE") != "0"; } }
    // Long install paths (Steam's own game folder): every path Addressables loads passes through
    // ResourceManager.TransformInternalId; its result goes through MacPaths.Transform, which loads
    // bundles on long paths through a short link (src/RoR2Mac/MacPaths.cs). Here rather than through
    // InternalIdTransformFunc so it holds from the first load (mods load bundles before the game's
    // own setup runs) and whatever function a mod installs. Not optional: without it the game stops
    // loading at 99% in Steam's folder.
    static void PatchShortPaths(string managed, ReaderParameters rp)
    {
        string path = Path.Combine(managed, "Unity.ResourceManager.dll");
        if (!File.Exists(path)) throw new PatchError("Unity.ResourceManager.dll not found in " + managed);
        var asm = AssemblyDefinition.ReadAssembly(path, rp);
        var mod = asm.MainModule;
        var macAsm = AssemblyDefinition.ReadAssembly(Path.Combine(managed, "RoR2Mac.dll"), rp);
        var transform = mod.ImportReference(FindMethod(FindType(macAsm.MainModule, "MacPaths"), "Transform"));
        var rm = FindType(mod, "UnityEngine.ResourceManagement.ResourceManager");
        var m = FindMethod(rm, "TransformInternalId", x => x.Parameters.Count == 1 && x.ReturnType.FullName == "System.String");
        var il = m.Body.GetILProcessor();
        var rets = m.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList();
        if (rets.Count == 0) throw new PatchError(m.FullName + " has no return");
        foreach (var ret in rets) il.InsertBefore(ret, il.Create(OpCodes.Call, transform));
        asm.Write(path + ".tmp");
        File.Copy(path + ".tmp", path, true);
        File.Delete(path + ".tmp");
        Console.WriteLine("Unity.ResourceManager: bundles on long install paths load through a short link");
    }

    // Controllers: the game's Rewired (its controller input) has no macOS input code in the Windows game,
    // so on the Mac it fell back to Unity's joystick input, which recognised controllers but passed no
    // input from many of them (a Switch Pro Controller showed its buttons, but nothing reacted). Rewired
    // also supports SDL2 as its macOS input source (ConfigVars.osx_primaryInputSource == SDL2), with
    // SDL2's controller database; the Windows game's settings pick Unity input for macOS instead.
    // DoesPlatformUseSDL2 / DoesPlatformUseFallback now answer SDL2 for macOS unless the game asks for
    // Unity input only (alwaysUseUnityInput), and the build puts the official
    // SDL2 library in PlugIns. Without the library Rewired logs that and falls back to Unity input, as
    // before. RoR2_MAC_SDL2_INPUT=0 leaves it out.
    static void PatchRewiredSdl2(string managed, ReaderParameters rp)
    {
        if (Environment.GetEnvironmentVariable("RoR2_MAC_SDL2_INPUT") == "0") { Console.WriteLine("Rewired: SDL2 input off (RoR2_MAC_SDL2_INPUT=0)"); return; }
        string path = Path.Combine(managed, "Rewired_Core.dll");
        if (!File.Exists(path)) throw new PatchError("Rewired_Core.dll not found in " + managed);
        var asm = AssemblyDefinition.ReadAssembly(path, rp);
        var mod = asm.MainModule;
        var vars = FindType(mod, "Rewired.Data.ConfigVars");
        var unityOnly = vars.Fields.FirstOrDefault(f => f.Name == "alwaysUseUnityInput" && f.FieldType.FullName == "System.Boolean");
        if (unityOnly == null) throw new PatchError("Rewired.Data.ConfigVars.alwaysUseUnityInput not found");
        var osx = FindType(mod, "Rewired.Platforms.Platform").Fields.FirstOrDefault(f => f.Name == "OSX" && f.HasConstant);
        if (osx == null) throw new PatchError("Rewired.Platforms.Platform.OSX not found");
        // (the game's settings pick Unity input for macOS, which DoesPlatformUseFallback answers first)
        foreach (var name in new[] { "DoesPlatformUseSDL2", "DoesPlatformUseFallback" })
        {
            var m = FindMethod(vars, name, x => x.Parameters.Count >= 1 && x.Parameters[0].ParameterType.FullName == "Rewired.Platforms.Platform"
                                              && x.ReturnType.FullName == "System.Boolean" && !x.IsStatic);
            // if (platform == OSX && !this.alwaysUseUnityInput) return <SDL2: true, fallback: false>;
            var il = m.Body.GetILProcessor();
            var first = m.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));
            il.InsertBefore(first, il.Create(OpCodes.Ldc_I4, Convert.ToInt32(osx.Constant)));
            il.InsertBefore(first, il.Create(OpCodes.Bne_Un, first));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, unityOnly));
            il.InsertBefore(first, il.Create(OpCodes.Brtrue, first));
            il.InsertBefore(first, il.Create(name == "DoesPlatformUseSDL2" ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
        }
        asm.Write(path + ".tmp");
        File.Copy(path + ".tmp", path, true);
        File.Delete(path + ".tmp");
        Console.WriteLine("Rewired_Core: controllers through SDL2 on macOS");

        // Rewired's InputManager component (Rewired_CSharp.dll, compiled with the game) picks the platform
        // at compile time: the Windows game's DetectPlatform stores Windows, so Rewired set itself up for
        // Windows input it doesn't have there and used its Unity fallback. This app only runs on macOS.
        string cs = Path.Combine(managed, "Rewired_CSharp.dll");
        if (!File.Exists(cs)) throw new PatchError("Rewired_CSharp.dll not found in " + managed);
        var csAsm = AssemblyDefinition.ReadAssembly(cs, rp);
        var detect = FindMethod(FindType(csAsm.MainModule, "Rewired.InputManager"), "DetectPlatform");
        var windows = Convert.ToInt32(FindType(mod, "Rewired.Platforms.Platform").Fields.First(f => f.Name == "Windows" && f.HasConstant).Constant);
        var sets = detect.Body.Instructions.Where(i => i.OpCode == OpCodes.Stfld && ((FieldReference)i.Operand).Name == "platform"
                                                       && i.Previous != null && i.Previous.OpCode.Code == Code.Ldc_I4_1 && windows == 1).ToList();
        if (sets.Count != 1) throw new PatchError("Rewired.InputManager.DetectPlatform no longer stores Windows as the platform once (" + sets.Count + ")");
        sets[0].Previous.OpCode = OpCodes.Ldc_I4;
        sets[0].Previous.Operand = Convert.ToInt32(osx.Constant);
        csAsm.Write(cs + ".tmp");
        File.Copy(cs + ".tmp", cs, true);
        File.Delete(cs + ".tmp");
        Console.WriteLine("Rewired_CSharp: the platform is macOS");
    }

    // Controllers the game has no default controls for get Rewired's (src/RoR2Mac/MacControllerMaps.cs):
    // in DefaultControllerMaps.GetDefaultJoystickMap(Guid, int), right after the game's own dictionary
    // lookup fails, before its Xbox fallback.
    static void PatchDefaultControllerMaps(ModuleDefinition module, string managed, ReaderParameters rp)
    {
        var macAsm = AssemblyDefinition.ReadAssembly(Path.Combine(managed, "RoR2Mac.dll"), rp);
        var lookup = module.ImportReference(FindMethod(FindType(macAsm.MainModule, "MacControllerMaps"), "Lookup"));
        var m = FindMethod(FindType(module, "RoR2.DefaultControllerMaps"), "GetDefaultJoystickMap",
                           x => x.IsStatic && x.Parameters.Count == 2 && x.Parameters[0].ParameterType.FullName == "System.Guid"
                                && x.Parameters[1].ParameterType.FullName == "System.Int32" && x.ReturnType.FullName == "Rewired.JoystickMap");
        var ins = m.Body.Instructions;
        int t = ins.ToList().FindIndex(i => i.OpCode == OpCodes.Callvirt && ((MethodReference)i.Operand).Name == "TryGetValue");
        if (t < 0 || t + 1 >= ins.Count || (ins[t + 1].OpCode != OpCodes.Brfalse && ins[t + 1].OpCode != OpCodes.Brfalse_S))
            throw new PatchError("RoR2.DefaultControllerMaps.GetDefaultJoystickMap: its dictionary lookup isn't followed by a branch on failure");
        var notFound = (Instruction)ins[t + 1].Operand;
        var il = m.Body.GetILProcessor();
        var start = il.Create(OpCodes.Ldarg_0);
        var pop = il.Create(OpCodes.Pop);
        il.InsertBefore(notFound, start);
        il.InsertBefore(notFound, il.Create(OpCodes.Ldarg_1));
        il.InsertBefore(notFound, il.Create(OpCodes.Call, lookup));
        il.InsertBefore(notFound, il.Create(OpCodes.Dup));
        il.InsertBefore(notFound, il.Create(OpCodes.Brfalse, pop));
        il.InsertBefore(notFound, il.Create(OpCodes.Ret));
        il.InsertBefore(notFound, pop);
        ins[t + 1].OpCode = OpCodes.Brfalse;
        ins[t + 1].Operand = start;
        Console.WriteLine("RoR2.DefaultControllerMaps: controllers without the game's own controls get Rewired's");

        // The profile's own copy of those controls (UserProfile.GetJoystickMap(Guid), what the game applies):
        // same lookup after its dictionary has nothing, as a copy like the game's own (new JoystickMap(map))
        var gm = FindMethod(FindType(module, "RoR2.UserProfile"), "GetJoystickMap",
                            x => !x.IsStatic && x.Parameters.Count == 1 && x.Parameters[0].ParameterType.FullName == "System.Guid" && x.ReturnType.FullName == "Rewired.JoystickMap");
        var gins = gm.Body.Instructions;
        int c = gins.ToList().FindIndex(i => i.OpCode == OpCodes.Callvirt && ((MethodReference)i.Operand).Name == "ContainsKey");
        if (c < 0 || c + 1 >= gins.Count || (gins[c + 1].OpCode != OpCodes.Brfalse && gins[c + 1].OpCode != OpCodes.Brfalse_S))
            throw new PatchError("RoR2.UserProfile.GetJoystickMap: its dictionary lookup isn't followed by a branch on failure");
        var copy = gins.FirstOrDefault(i => i.OpCode == OpCodes.Newobj && ((MethodReference)i.Operand).DeclaringType.FullName == "Rewired.JoystickMap"
                                           && ((MethodReference)i.Operand).Parameters.Count == 1);
        if (copy == null) throw new PatchError("RoR2.UserProfile.GetJoystickMap: no JoystickMap copy constructor call");
        var missing = (Instruction)gins[c + 1].Operand;
        var gil = gm.Body.GetILProcessor();
        var gstart = gil.Create(OpCodes.Ldarg_1);
        var gpop = gil.Create(OpCodes.Pop);
        gil.InsertBefore(missing, gstart);
        gil.InsertBefore(missing, gil.Create(OpCodes.Ldc_I4_0));   // (the profile's controls: category Default)
        gil.InsertBefore(missing, gil.Create(OpCodes.Call, lookup));
        gil.InsertBefore(missing, gil.Create(OpCodes.Dup));
        gil.InsertBefore(missing, gil.Create(OpCodes.Brfalse, gpop));
        gil.InsertBefore(missing, gil.Create(OpCodes.Newobj, copy.Operand as MethodReference));
        gil.InsertBefore(missing, gil.Create(OpCodes.Ret));
        gil.InsertBefore(missing, gpop);
        gins[c + 1].OpCode = OpCodes.Brfalse;
        gins[c + 1].Operand = gstart;
        Console.WriteLine("RoR2.UserProfile.GetJoystickMap: the same for the profile's controls");
    }

    // Button pictures: RoR2.Glyphs keys its tables by (controller name, element number) in the numbering of
    // the controller type it pairs with that name; SDL2 controllers are numbered as Rewired's generic
    // Gamepad. Every GlyphKey(name, element) built in GetGlyphString gets the element through
    // MacGlyphs.Translate (src/RoR2Mac/MacGlyphs.cs) first.
    static void PatchGlyphs(ModuleDefinition module, string managed, ReaderParameters rp)
    {
        var macAsm = AssemblyDefinition.ReadAssembly(Path.Combine(managed, "RoR2Mac.dll"), rp);
        var translate = module.ImportReference(FindMethod(FindType(macAsm.MainModule, "MacGlyphs"), "Translate"));
        var glyphs = FindType(module, "RoR2.Glyphs");
        int patched = 0;
        foreach (var m in glyphs.Methods.Where(x => x.HasBody && x.Name == "GetGlyphString"))
        {
            // (built as newobj, or as call .ctor on a local's address: name and element on top of the stack either way)
            var keys = m.Body.Instructions.Where(i => (i.OpCode == OpCodes.Newobj || i.OpCode == OpCodes.Call) && i.Operand is MethodReference
                && ((MethodReference)i.Operand).Name == ".ctor" && ((MethodReference)i.Operand).DeclaringType.Name == "GlyphKey"
                && ((MethodReference)i.Operand).Parameters.Count == 2 && ((MethodReference)i.Operand).Parameters[0].ParameterType.FullName == "System.String"
                && ((MethodReference)i.Operand).Parameters[1].ParameterType.FullName == "System.Int32").ToList();
            if (keys.Count == 0) continue;
            var nameVar = new VariableDefinition(module.TypeSystem.String);
            var idVar = new VariableDefinition(module.TypeSystem.Int32);
            m.Body.Variables.Add(nameVar);
            m.Body.Variables.Add(idVar);
            var il = m.Body.GetILProcessor();
            foreach (var k in keys)
            {
                // (name, id) -> (name, Translate(name, id))
                il.InsertBefore(k, il.Create(OpCodes.Stloc, idVar));
                il.InsertBefore(k, il.Create(OpCodes.Stloc, nameVar));
                il.InsertBefore(k, il.Create(OpCodes.Ldloc, nameVar));
                il.InsertBefore(k, il.Create(OpCodes.Ldloc, nameVar));
                il.InsertBefore(k, il.Create(OpCodes.Ldloc, idVar));
                il.InsertBefore(k, il.Create(OpCodes.Call, translate));
                patched++;
            }
        }
        if (patched == 0) throw new PatchError("RoR2.Glyphs.GetGlyphString: no GlyphKey(string, int) built");
        Console.WriteLine("RoR2.Glyphs: button pictures of SDL2 controllers in the numbering of their controller type (" + patched + ")");
    }

    static void PatchSteamP2PIdle(string managed, ReaderParameters rp)
    {
        string path = Path.Combine(managed, "Facepunch.Steamworks.dll");
        if (!File.Exists(path)) throw new PatchError("Facepunch.Steamworks.dll not found in " + managed);
        var asm = AssemblyDefinition.ReadAssembly(path, rp);
        var mod = asm.MainModule;
        var macAsm = AssemblyDefinition.ReadAssembly(Path.Combine(managed, "RoR2Mac.dll"), rp);
        var mac = FindType(macAsm.MainModule, "MacSteamP2P");
        var active = mod.ImportReference(FindMethod(mac, "Active"));
        var should = mod.ImportReference(FindMethod(mac, "ShouldPoll"));
        var native = FindType(mod, "SteamNative.SteamNetworking");
        var net = FindType(mod, "Facepunch.Steamworks.Networking");
        var entries = new[] { FindMethod(native, "AcceptP2PSessionWithUser"), FindMethod(native, "SendP2PPacket"),
                              FindMethod(native, "ReadP2PPacket"), FindMethod(native, "CreateP2PConnectionSocket"),
                              FindMethod(net, "onP2PConnectionRequest") };
        // (any other method in the wrapper that could open or use a session would be missed: fail instead)
        var known = new HashSet<string> { "AcceptP2PSessionWithUser", "SendP2PPacket", "ReadP2PPacket", "IsP2PPacketAvailable",
            "CloseP2PSessionWithUser", "CloseP2PChannelWithUser", "GetP2PSessionState", "AllowP2PPacketRelay", "CreateP2PConnectionSocket" };
        var p2p = native.Methods.Where(m => m.Name.Contains("P2P") && !known.Contains(m.Name)).Select(m => m.Name).ToList();
        if (p2p.Count > 0) throw new PatchError("SteamNative.SteamNetworking has P2P methods this patch doesn't know: " + string.Join(", ", p2p));
        foreach (var m in entries)
        {
            var il = m.Body.GetILProcessor();
            il.InsertBefore(m.Body.Instructions[0], il.Create(OpCodes.Call, active));
        }
        // Update: if (OnP2PData == null) return; <timer check>; ... gets, after the null check:
        //     if (!MacSteamP2P.ShouldPoll()) return;
        var upd = FindMethod(net, "Update");
        var ins = upd.Body.Instructions;
        bool shape = ins.Count > 5 && ins[0].OpCode == OpCodes.Ldarg_0 && ins[1].Operand is FieldReference && ((FieldReference)ins[1].Operand).Name == "OnP2PData" &&
            (ins[2].OpCode == OpCodes.Brtrue_S || ins[2].OpCode == OpCodes.Brtrue) && ins[3].OpCode == OpCodes.Ret && ins[2].Operand == ins[4] &&
            ins.Count(x => x.Operand is MethodReference && ((MethodReference)x.Operand).Name == "ReadP2PPacket") == 1;
        if (!shape) throw new PatchError("Facepunch.Steamworks.Networking.Update no longer matches (OnP2PData check, ReadP2PPacket loop)");
        var uil = upd.Body.GetILProcessor();
        var rest = ins[4];
        var test = uil.Create(OpCodes.Call, should);
        uil.InsertBefore(rest, test);
        uil.InsertBefore(rest, uil.Create(OpCodes.Brtrue, rest));
        uil.InsertBefore(rest, uil.Create(OpCodes.Ret));
        ins[2].Operand = test;
        WidenBranches(upd);
        asm.Write(path + ".tmp");
        File.Copy(path + ".tmp", path, true);
        File.Delete(path + ".tmp");
        Console.WriteLine("Facepunch.Steamworks: P2P packet polling only once a P2P session can exist");
    }

    static void WidenBranches(MethodDefinition m)
    {
        var wide = new Dictionary<Code, OpCode> {
            { Code.Br_S, OpCodes.Br }, { Code.Brtrue_S, OpCodes.Brtrue }, { Code.Brfalse_S, OpCodes.Brfalse },
            { Code.Beq_S, OpCodes.Beq }, { Code.Bne_Un_S, OpCodes.Bne_Un }, { Code.Bge_S, OpCodes.Bge }, { Code.Bge_Un_S, OpCodes.Bge_Un },
            { Code.Bgt_S, OpCodes.Bgt }, { Code.Bgt_Un_S, OpCodes.Bgt_Un }, { Code.Ble_S, OpCodes.Ble }, { Code.Ble_Un_S, OpCodes.Ble_Un },
            { Code.Blt_S, OpCodes.Blt }, { Code.Blt_Un_S, OpCodes.Blt_Un }, { Code.Leave_S, OpCodes.Leave } };
        foreach (var x in m.Body.Instructions)
        {
            OpCode w;
            if (wide.TryGetValue(x.OpCode.Code, out w)) x.OpCode = w;
        }
    }

    // ---- Optional: ambient occlusion at half resolution (launch option -halfao, src/RoR2Mac/MacSettings.cs)
    // PPv2's MultiScaleVO sizes all its buffers from six screen-size reads in GenerateAOMap and
    // CheckAOTexture. Each read gets shifted right by a new static field, MultiScaleVO.MacResolutionShift:
    // 0 (the default) changes nothing; RoR2Mac sets 1 for -halfao. Its depth input and the final composite
    // are sampled by UV, so the rest follows. Measured +7% at 2560x1440 on an M2, slightly softer AO.
    // Optional feature, so it fails soft: if PPv2 ever stops matching, the build warns and skips it, and
    // -halfao does nothing.
    static void PatchHalfResolutionAo(ModuleDefinition mod)
    {
        var t = mod.GetType("UnityEngine.Rendering.PostProcessing.MultiScaleVO");
        var methods = t == null ? null : t.Methods.Where(m => m.HasBody && (m.Name == "GenerateAOMap" || m.Name == "CheckAOTexture")).ToList();
        Func<Instruction, bool> isSizeRead = ins =>
        {
            var mr = ins.Operand as MethodReference;
            return mr != null && (ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt) &&
                   ((mr.DeclaringType.Name == "Camera" && (mr.Name == "get_pixelWidth" || mr.Name == "get_pixelHeight")) ||
                    (mr.DeclaringType.Name == "PostProcessRenderContext" && (mr.Name == "get_width" || mr.Name == "get_height")));
        };
        int found = methods == null ? 0 : methods.Sum(m => m.Body.Instructions.Count(isSizeRead));
        if (methods == null || methods.Count != 2 || found != 6)
        {
            Console.WriteLine("WARNING: Unity.Postprocessing.Runtime: MultiScaleVO doesn't match ({0} size reads, expected 6); " +
                              "-halfao will do nothing in this build", found);
            return;
        }
        var shift = new FieldDefinition("MacResolutionShift", FieldAttributes.Public | FieldAttributes.Static, mod.TypeSystem.Int32);
        t.Fields.Add(shift);
        foreach (var m in methods)
        {
            var il = m.Body.GetILProcessor();
            foreach (var ins in m.Body.Instructions.Where(isSizeRead).ToList())
            {
                var shr = il.Create(OpCodes.Shr);
                il.InsertAfter(ins, shr);
                il.InsertAfter(ins, il.Create(OpCodes.Ldsfld, shift));
            }
        }
        Console.WriteLine("Unity.Postprocessing.Runtime: MultiScaleVO size reads follow MacResolutionShift (-halfao)");
    }

    static int Main(string[] args)
    {
        try { return Run(args); }
        catch (PatchError e)
        {
            Console.Error.WriteLine("ERROR: ILPatcher: " + e.Message);
            Console.Error.WriteLine("The game's code doesn't match what this build patches. The game was probably updated: " +
                                    "update this project (git pull), or the patch in src/ILPatcher/ILPatcher.cs needs updating for this game version.");
            return 3;
        }
    }

    static int Run(string[] args)
    {
        if (args.Length < 1) { Console.Error.WriteLine("usage: ILPatcher <Managed dir> [--diag] [--pp-only] [--wwise-mac <file> --wwise-exports <file> --wwise-unmatched <file>]"); return 2; }
        string managed = args[0];
        bool diag = args.Contains("--diag");
        Func<string, string> opt = name => { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; };
        string wwiseMac = opt("--wwise-mac"), wwiseExports = opt("--wwise-exports"), wwiseUnmatched = opt("--wwise-unmatched");

        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(managed);
        var rp = new ReaderParameters { AssemblyResolver = resolver, ReadWrite = false, InMemory = true };

        PatchPostProcessing(managed, rp);
        if (args.Contains("--pp-only")) return 0;
        if (DecalNormalsSkip) Optional("RoR2_MAC_DECAL_NORMALS_SKIP", "decal G-buffer copies only when needed", () => PatchDecalNormals(managed, rp));
        if (SteamP2PIdle) Optional("RoR2_MAC_STEAM_P2P_IDLE", "Steam P2P polling only with a session", () => PatchSteamP2PIdle(managed, rp));
        PatchShortPaths(managed, rp);
        PatchRewiredSdl2(managed, rp);
        string ror2Path = Path.Combine(managed, "RoR2.dll");
        var ror2 = AssemblyDefinition.ReadAssembly(ror2Path, rp);
        var module = ror2.MainModule;

        var core = resolver.Resolve(AssemblyNameReference.Parse("UnityEngine.CoreModule"));
        PatchDefaultControllerMaps(module, managed, rp);
        PatchGlyphs(module, managed, rp);
        if (diag)
        {
            var diagAsm = AssemblyDefinition.ReadAssembly(Path.Combine(managed, "MacDiag.dll"), rp);
            var boot = FindMethod(FindType(diagAsm.MainModule, "MacDiag"), "Boot");
            var awake = FindMethod(FindType(module, "RoR2.RoR2Application"), "Awake");
            var getGo = module.ImportReference(FindGetter(FindType(core.MainModule, "UnityEngine.Component"), "gameObject"));
            var il = awake.Body.GetILProcessor();
            var first = awake.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Call, getGo));
            il.InsertBefore(first, il.Create(OpCodes.Call, module.ImportReference(boot)));
            Console.WriteLine("patched RoR2Application.Awake -> MacDiag.Boot");

            // RoR2Application's Print* helpers are compiled to empty bodies; route them to Debug.Log
            // so the startup checkpoints ("After PlatformSystems.Init", ...) show up in Player.log.
            var log = module.ImportReference(core.MainModule.GetType("UnityEngine.Debug").Methods
                .First(m => m.Name == "Log" && m.Parameters.Count == 1));
            var concat = module.ImportReference(typeof(string).GetMethod("Concat", new[] { typeof(object), typeof(object) }));
            var format = module.ImportReference(typeof(string).GetMethod("Format", new[] { typeof(string), typeof(object[]) }));
            foreach (var m in module.GetType("RoR2.RoR2Application").Methods.Where(m => m.Name.StartsWith("Print") && m.IsStatic && m.Parameters.Count >= 1))
            {
                m.Body.Instructions.Clear();
                var p = m.Body.GetILProcessor();
                p.Append(p.Create(OpCodes.Ldstr, "[RoR2] " + m.Name + ": "));
                p.Append(p.Create(OpCodes.Ldarg_0));
                if (m.Parameters.Count == 2) { p.Append(p.Create(OpCodes.Ldarg_1)); p.Append(p.Create(OpCodes.Call, format)); }
                p.Append(p.Create(OpCodes.Call, concat));
                p.Append(p.Create(OpCodes.Call, log));
                p.Append(p.Create(OpCodes.Ret));
            }
            Console.WriteLine("enabled RoR2Application.Print* logging");
        }

        // Steamworks: the validator checks the Windows steam_api64.dll signature; on macOS the
        // native library is libsteam_api.dylib, so report it as valid.
        ReturnConstant(module, "SteamAPIValidator.SteamApiValidator", "IsValidSteamApiDll", true);
        ReturnConstant(module, "SteamAPIValidator.SteamApiValidator", "IsValidSteamClientDll", true);

        // Steamworks: when Steam launches a game it sets SteamAppId/SteamGameId. The game deletes
        // steam_appid.txt, so provide the IDs in-process before Facepunch initializes the API.
        var setEnv = module.ImportReference(typeof(Environment).GetMethod("SetEnvironmentVariable", new[] { typeof(string), typeof(string) }));
        var ctor = FindMethod(FindType(module, "RoR2.SteamworksClientManager"), ".ctor", m => !m.IsStatic);
        var cil = ctor.Body.GetILProcessor();
        var head = ctor.Body.Instructions[0];
        foreach (var name in new[] { "SteamAppId", "SteamGameId" })
        {
            cil.InsertBefore(head, cil.Create(OpCodes.Ldstr, name));
            cil.InsertBefore(head, cil.Create(OpCodes.Ldstr, "632360"));
            cil.InsertBefore(head, cil.Create(OpCodes.Call, setEnv));
        }
        Console.WriteLine("SteamworksClientManager..ctor sets SteamAppId/SteamGameId=632360");

        // Crossplay (EOS, PlayFab Party) has no macOS libraries here, only stand-ins that report success
        // and never call back, so with crossplay on the game would wait forever at login. Turn it off at
        // every start, exactly like the game's own --disableCrossplay option. Steam lobbies, including
        // with Windows players, are unaffected.
        {
            var platforms = FindType(module, "RoR2.PlatformSystems");
            var init = FindMethod(platforms, "Init");
            var toggle = FindField(platforms, "EgsToggleConVar");
            var setValue = init.Body.Instructions.Where(i => i.OpCode == OpCodes.Callvirt).Select(i => i.Operand as MethodReference)
                .FirstOrDefault(m => m != null && m.Name == "set_value");
            if (setValue == null) throw new PatchError("RoR2: PlatformSystems.Init no longer sets EgsToggleConVar (crossplay toggle)");
            var log = module.ImportReference(FindMethod(FindType(core.MainModule, "UnityEngine.Debug"), "Log", m => m.Parameters.Count == 1));
            var pil = init.Body.GetILProcessor();
            var p0 = init.Body.Instructions[0];
            pil.InsertBefore(p0, pil.Create(OpCodes.Ldsfld, toggle));
            pil.InsertBefore(p0, pil.Create(OpCodes.Ldc_I4_0));
            pil.InsertBefore(p0, pil.Create(OpCodes.Callvirt, setValue));
            pil.InsertBefore(p0, pil.Create(OpCodes.Ldstr, "[RoR2Mac] crossplay is not available in the Mac version: using Steam lobbies"));
            pil.InsertBefore(p0, pil.Create(OpCodes.Call, log));
            Console.WriteLine("RoR2.PlatformSystems.Init turns crossplay off (Steam only)");
        }

        // Render scale: the game has a working CameraResolutionScaler (scene camera rendered into a smaller
        // texture, then stretched to the screen; the HUD stays at full resolution), but its resolution_scale
        // console variable parses the value and drops it ("Currently nonfunctional"). Make SetString call the
        // existing SetResolutionScale, and stretch with bilinear instead of point filtering. The default 1.0
        // leaves rendering exactly as it was; `resolution_scale 0.75` renders the 3D scene at 75% size.
        if (RenderScale) Optional("RoR2_MAC_RENDER_SCALE", "render scale (resolution_scale)", () =>
        {
            var scaler = FindType(module, "RoR2.CameraResolutionScaler");
            var conVar = scaler.NestedTypes.FirstOrDefault(t => t.Name == "ResolutionScaleConVar");
            if (conVar == null) throw new PatchError("RoR2.CameraResolutionScaler/ResolutionScaleConVar not found");
            var setString = FindMethod(conVar, "SetString");
            var setScale = FindMethod(scaler, "SetResolutionScale", m => m.IsStatic && m.Parameters.Count == 1);
            var ins = setString.Body.Instructions;
            int parse = ins.ToList().FindIndex(i => i.OpCode == OpCodes.Call && ((MethodReference)i.Operand).Name == "TryParseInvariant");
            if (parse < 0 || ins[parse + 1].OpCode != OpCodes.Pop || setString.Body.Variables.Count != 1)
                throw new PatchError("RoR2.CameraResolutionScaler/ResolutionScaleConVar.SetString no longer just parses its value");
            var sil = setString.Body.GetILProcessor();
            var ret = ins[parse + 2];
            sil.Replace(ins[parse + 1], sil.Create(OpCodes.Brfalse, ret));     // parsed? ...
            sil.InsertBefore(ret, sil.Create(OpCodes.Ldloc_0));                // ... SetResolutionScale(value)
            sil.InsertBefore(ret, sil.Create(OpCodes.Call, setScale));
            var apply = FindMethod(scaler, "ApplyScalingRenderTexture");
            var setFilter = apply.Body.Instructions.Where(i => i.OpCode == OpCodes.Callvirt && ((MethodReference)i.Operand).Name == "set_filterMode").ToList();
            var point = setFilter.Count == 1 ? apply.Body.Instructions.Take(apply.Body.Instructions.IndexOf(setFilter[0]))
                .LastOrDefault(i => i.OpCode == OpCodes.Ldc_I4_0) : null;
            if (point == null) throw new PatchError("RoR2.CameraResolutionScaler.ApplyScalingRenderTexture no longer sets the filter mode");
            point.OpCode = OpCodes.Ldc_I4_1;                                      // FilterMode.Bilinear when scaling down
            // Switch the camera to the small target before culling rather than before rendering:
            // PostProcessing v2 sets up its passes (and their sizes) in OnPreCull, so with the switch in
            // OnPreRender it ran at full size on a stretched frame. MacUpscale calls the renamed method
            // from Camera.onPreCull.
            FindMethod(scaler, "OnPreRender").Name = "MacApplyBeforeCull";
            Console.WriteLine("RoR2.CameraResolutionScaler: resolution_scale works (bilinear upscale)");
        });

        // The screen-damage post effect (ScreenDamagePP: desaturation and tint when hurt) is a
        // full-screen pass on every frame, also at full health, when all its strengths are 0 and its
        // shader returns the frame unchanged (~0.25 ms per frame at 1440p on an M2). Give its settings
        // an IsEnabledAndSupported override that also requires one strength to be non-zero, so PPv2
        // leaves the pass out of the chain while it would change nothing. The strengths come from the
        // volumes blended each frame, so the effect is back the moment it has something to show.
        if (Environment.GetEnvironmentVariable("RoR2_MAC_SCREEN_DAMAGE_SKIP") != "0") Optional("RoR2_MAC_SCREEN_DAMAGE_SKIP", "screen-damage pass skipped while it changes nothing", () =>
        {
            var settings = FindType(module, "ScreenDamagePP");
            var renderer = FindType(module, "ScreenDamagePPRenderer");
            var baseSettings = settings.BaseType.Resolve();
            var baseCheck = FindMethod(baseSettings, "IsEnabledAndSupported", x => x.Parameters.Count == 1);
            if (settings.Methods.Any(x => x.Name == "IsEnabledAndSupported"))
                throw new PatchError("ScreenDamagePP already overrides IsEnabledAndSupported");
            // The float-parameter conversion the game's own renderer uses (ParameterOverride<float> -> float)
            var toFloat = FindMethod(renderer, "Render").Body.Instructions
                .Where(i => i.OpCode == OpCodes.Call && ((MethodReference)i.Operand).Name == "op_Implicit" &&
                            ((MethodReference)i.Operand).ReturnType.FullName == "!0" &&
                            ((MethodReference)i.Operand).DeclaringType.FullName.EndsWith("<System.Single>"))
                .Select(i => (MethodReference)i.Operand).FirstOrDefault();
            if (toFloat == null) throw new PatchError("ScreenDamagePPRenderer.Render no longer reads float parameters");
            var strengths = new List<FieldDefinition>();
            foreach (var n in new[] { "DistortionStrength", "DesaturationStrength", "TintStrength" })
            {
                var f = settings.Fields.FirstOrDefault(x => x.Name == n);
                if (f == null) throw new PatchError("ScreenDamagePP." + n + " not found");
                strengths.Add(f);
            }
            var check = new MethodDefinition("IsEnabledAndSupported",
                MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig, module.TypeSystem.Boolean);
            check.Parameters.Add(new ParameterDefinition("context", ParameterAttributes.None, module.ImportReference(baseCheck.Parameters[0].ParameterType)));
            var sdil = check.Body.GetILProcessor();
            var no = sdil.Create(OpCodes.Ldc_I4_0);
            var yes = sdil.Create(OpCodes.Ldc_I4_1);
            sdil.Append(sdil.Create(OpCodes.Ldarg_0));
            sdil.Append(sdil.Create(OpCodes.Ldarg_1));
            sdil.Append(sdil.Create(OpCodes.Call, module.ImportReference(baseCheck)));
            sdil.Append(sdil.Create(OpCodes.Brfalse, no));
            foreach (var f in strengths)
            {
                sdil.Append(sdil.Create(OpCodes.Ldarg_0));
                sdil.Append(sdil.Create(OpCodes.Ldfld, f));
                sdil.Append(sdil.Create(OpCodes.Call, toFloat));
                sdil.Append(sdil.Create(OpCodes.Ldc_R4, 0f));
                sdil.Append(sdil.Create(OpCodes.Bne_Un, yes));                    // non-zero (or NaN): render
            }
            sdil.Append(no);
            sdil.Append(sdil.Create(OpCodes.Ret));
            sdil.Append(yes);
            sdil.Append(sdil.Create(OpCodes.Ret));
            settings.Methods.Add(check);
            Console.WriteLine("ScreenDamagePP: skipped while all its strengths are 0");
        });

        // Memory: keep at most two decompressed shader chunks per shader (Unity otherwise keeps every
        // chunk it has touched; translated Metal shaders carry MSL source, ~2x the D3D bytecode).
        int chunkLimit;
        if (!int.TryParse(Environment.GetEnvironmentVariable("RoR2_MAC_SHADER_CHUNKS") ?? "0", out chunkLimit)) chunkLimit = 0;
        if (chunkLimit > 0)
        {
            var awake2 = FindMethod(FindType(module, "RoR2.RoR2Application"), "Awake");
            var setChunks = module.ImportReference(FindMethod(FindType(core.MainModule, "UnityEngine.Shader"), "set_maximumChunksOverride"));
            var ap = awake2.Body.GetILProcessor();
            var a0 = awake2.Body.Instructions[0];
            ap.InsertBefore(a0, ap.Create(OpCodes.Ldc_I4, chunkLimit));
            ap.InsertBefore(a0, ap.Create(OpCodes.Call, setChunks));
            Console.WriteLine("RoR2Application.Awake sets Shader.maximumChunksOverride = " + chunkLimit);
        }

        // Settings and the Mac code's start-up (src/RoR2Mac/MacSettings.cs, MacFps.cs)
        {
            var macAsm = AssemblyDefinition.ReadAssembly(Path.Combine(managed, "RoR2Mac.dll"), rp);
            // Optional FPS counter (F10 / -fps), attached to the RoR2Application object at startup
            var fpsBoot = FindMethod(FindType(macAsm.MainModule, "MacFps"), "Boot");
            var appAwake = FindMethod(FindType(module, "RoR2.RoR2Application"), "Awake");
            var getGo2 = module.ImportReference(FindGetter(FindType(core.MainModule, "UnityEngine.Component"), "gameObject"));
            var ail = appAwake.Body.GetILProcessor();
            var a0 = appAwake.Body.Instructions[0];
            ail.InsertBefore(a0, ail.Create(OpCodes.Ldarg_0));
            ail.InsertBefore(a0, ail.Create(OpCodes.Call, getGo2));
            ail.InsertBefore(a0, ail.Create(OpCodes.Call, module.ImportReference(fpsBoot)));
            Console.WriteLine("patched RoR2Application.Awake -> MacFps.Boot (F10 / -fps)");
            var mac = FindType(macAsm.MainModule, "MacSettings");
            var console = FindType(module, "RoR2.Console");
            HookReturns(FindMethod(console, "LoadUserConfigFile"),
                module.ImportReference(FindMethod(mac, "AfterUserConfigLoaded")), true);
            var save = FindMethod(console, "SaveArchiveConVars");
            var sil = save.Body.GetILProcessor();
            sil.InsertBefore(save.Body.Instructions[0], sil.Create(OpCodes.Call, module.ImportReference(FindMethod(mac, "BeforeSave"))));
            HookReturns(save, module.ImportReference(FindMethod(mac, "AfterSave")), false);
            Console.WriteLine("Console config load/save hooked (launch-option render scale not saved; RoR2_MAC_LOCAL_GRAPHICS)");
            // Render scale: the scaler's final stretch to the screen goes through MacUpscale (MetalFX,
            // falling back to the same Graphics.Blit)
            if (RenderScale) Optional("RoR2_MAC_RENDER_SCALE", "render scale (upscale through MacUpscale)", () =>
            {
                var onRender = FindMethod(FindType(module, "RoR2.CameraResolutionScaler"), "OnRenderImage");
                var blits = onRender.Body.Instructions.Where(i => i.OpCode == OpCodes.Call && ((MethodReference)i.Operand).Name == "Blit"
                    && ((MethodReference)i.Operand).DeclaringType.Name == "Graphics").ToList();
                if (blits.Count != 2) throw new PatchError("RoR2.CameraResolutionScaler.OnRenderImage: expected 2 Graphics.Blit calls, found " + blits.Count);
                var oil = onRender.Body.GetILProcessor();
                oil.InsertBefore(blits[1], oil.Create(OpCodes.Ldarg_2));    // + OnRenderImage's destination
                blits[1].Operand = module.ImportReference(FindMethod(FindType(macAsm.MainModule, "MacUpscale"), "Blit"));
                Console.WriteLine("RoR2.CameraResolutionScaler.OnRenderImage upscales through MacUpscale (MetalFX)");
            });
            if (OutlineInPlace) Optional("RoR2_MAC_OUTLINE_INPLACE", "outline composited in place", () =>
            {
                // Outline composite limited to the columns its highlighted renderers can cover
                // (src/RoR2Mac/MacOutline.cs Note): OutlineHighlight.AddHighlight(Renderer, Color) reports each renderer
                var add = FindMethod(FindType(module, "RoR2.OutlineHighlight"), "AddHighlight", m => m.Parameters.Count == 2 &&
                    m.Parameters[0].ParameterType.Name == "Renderer" && m.Parameters[1].ParameterType.Name == "Color");
                var noteIl = add.Body.GetILProcessor();
                var addFirst = add.Body.Instructions[0];
                noteIl.InsertBefore(addFirst, noteIl.Create(OpCodes.Ldarg_1));
                noteIl.InsertBefore(addFirst, noteIl.Create(OpCodes.Call, module.ImportReference(FindMethod(FindType(macAsm.MainModule, "MacOutline"), "Note"))));
                Console.WriteLine("RoR2.OutlineHighlight.AddHighlight reports renderers to MacOutline (composite limited to their columns)");
            });
            if (RampFogInPlace) Optional("RoR2_MAC_RAMPFOG_INPLACE", "distance fog without a frame copy", () =>
            {
                // RampFog draws over its destination, reading its own pixels (see PatchOpaqueCopy)
                var fogRender = FindMethod(FindType(module, "RampFogRenderer"), "Render");
                var fb = fogRender.Body.Instructions.Where(i => i.OpCode == OpCodes.Call && ((MethodReference)i.Operand).Name == "BlitFullscreenTriangle").ToList();
                if (fb.Count != 1 || ((MethodReference)fb[0].Operand).Parameters.Count != 7 ||
                    ((MethodReference)fb[0].Operand).Parameters[5].ParameterType.FullName != "System.Boolean")
                    throw new PatchError("RampFogRenderer.Render: expected one BlitFullscreenTriangle(cmd, src, dst, sheet, pass, clear, viewport) call");
                fb[0].Operand = module.ImportReference(FindMethod(FindType(macAsm.MainModule, "MacRampFog"), "Draw"));
                Console.WriteLine("RampFogRenderer.Render draws in place through MacRampFog");
            });
        }

        if (wwiseMac != null)
            PatchWwise(managed, rp, core, wwiseMac, wwiseExports, wwiseUnmatched);
        else
        {
            // Audio: without the macOS Wwise library, Wwise runs through a silent stub, so soundbanks
            // never finish loading and RoR2Application.LoadGameContent would wait forever at 99%.
            ReturnConstant(module, "RoR2.WwiseUtils.SoundbankLoader", "get_doneLoading", true);
        }

        if (Skipped.Count > 0)
        {
            // (some assemblies may already hold part of a skipped patch: tools/build-mac.sh rebuilds from
            // fresh game files with these features switched off everywhere)
            var list = Environment.GetEnvironmentVariable("RoR2_MAC_SKIPPED_FILE");
            if (list != null) File.WriteAllLines(list, Skipped);
            Console.WriteLine("Optional patches that don't match this game version: " + string.Join(" ", Skipped));
            return 4;
        }
        string tmp = ror2Path + ".tmp";
        ror2.Write(tmp);
        File.Copy(tmp, ror2Path, true);
        File.Delete(tmp);
        return 0;
    }
}
