// Doorstop entry for mods on the Mac version (BepInEx 5): installs the Apple Silicon detour backend
// (MacJitPlatform) into BepInEx's MonoMod, then starts BepInEx's own preloader, unchanged.
//
// Built into the app (Data/Managed/RoR2Mac.ModLoader.dll, against mods/loader/MonoModRef.cs). Doorstop
// (Contents/PlugIns/libdoorstop.dylib, inserted by the RoR2Mac tool when the game folder has BepInEx)
// runs Doorstop.Entrypoint.Start() of the assembly in DOORSTOP_TARGET_ASSEMBLY, i.e. this one.
// RoR2MAC_BEPINEX_PRELOADER names BepInEx's preloader, as doorstop_config.ini's target does on Windows
// (default: BepInEx/core/BepInEx.Preloader.dll in the working folder, Steam's game folder).
using System;
using System.IO;
using System.Reflection;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Doorstop
{
    // The loader's messages: also in ~/Library/Logs/RoR2Mac/mod-loader.log, since at Doorstop time (before
    // BepInEx and Unity's log exist) the console goes nowhere
    public static class ModLog
    {
        static string file;
        public static void Write(string s)
        {
            s = "[RoR2Mac] mods: " + s;
            Console.WriteLine(s);
            try
            {
                if (file == null)
                {
                    string dir = Path.Combine(Environment.GetEnvironmentVariable("HOME") ?? "/tmp", "Library/Logs/RoR2Mac");
                    Directory.CreateDirectory(dir);
                    file = Path.Combine(dir, "mod-loader.log");
                    File.WriteAllText(file, "");
                }
                File.AppendAllText(file, DateTime.Now.ToString("HH:mm:ss ") + s + "\n");
            }
            catch (Exception) { }
        }
    }

    public static class Entrypoint
    {
        static string core;

        public static void Start()
        {
            string preloader = Environment.GetEnvironmentVariable("RoR2MAC_BEPINEX_PRELOADER");
            if (string.IsNullOrEmpty(preloader)) preloader = Path.Combine(Directory.GetCurrentDirectory(), "BepInEx/core/BepInEx.Preloader.dll");
            preloader = Path.GetFullPath(preloader);
            core = Path.GetDirectoryName(preloader);
            AppDomain.CurrentDomain.AssemblyResolve += Resolve;
            try { Install(); }
            catch (Exception e) { ModLog.Write("detour backend not installed: " + e); }
            // Mod-defined serialized types in Unity's script assembly list (Windows: FixPluginTypesSerialization)
            try
            {
                MacPluginTypes.Install(Path.Combine(Path.GetDirectoryName(core), "plugins"),
                    Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(typeof(Entrypoint).Assembly.Location)), "ror2mac-unity-hooks.txt"));
            }
            catch (Exception e) { ModLog.Write("plugin types: not installed: " + e); }
            // (mscorlib types only in this handler: it also runs for System.Core etc. while they load)
            MacModFixes.Init(Path.GetDirectoryName(core), core);
            AppDomain.CurrentDomain.AssemblyLoad += (s, e) => MacModFixes.OnLoad(e.LoadedAssembly);
            // BepInEx finds its folders from the path of the assembly Doorstop started
            Environment.SetEnvironmentVariable("DOORSTOP_INVOKE_DLL_PATH", preloader);
            Assembly.LoadFrom(preloader).GetType("Doorstop.Entrypoint", true)
                .GetMethod("Start", BindingFlags.Public | BindingFlags.Static).Invoke(null, null);
        }

        // (separate, never inlined: MonoMod's types must load only once the resolver is in place)
        [MethodImpl(MethodImplOptions.NoInlining)]
        static void Install() { MacJitPlatform.Install(); }

        static Assembly Resolve(object sender, ResolveEventArgs args)
        {
            string path = Path.Combine(core, new AssemblyName(args.Name).Name + ".dll");
            return File.Exists(path) ? Assembly.LoadFrom(path) : null;
        }
    }

    // Windows-only code in mods and mod libraries that stops them on the Mac, found by what it does
    // rather than by name, so it keeps working when a mod changes: a method that searches the process's
    // loaded native modules (Process.Modules) for a Windows .dll by name exists only to patch that
    // Windows library in memory (RoR2BepInExPack's FrankenMono stack overflow fix looks up
    // mono-2.0-bdwgc.dll and threw, which stopped the pack's Awake and every fix it brings;
    // FixPluginTypesSerialization looks up UnityPlayer.dll, and MacPluginTypes does its work here). Such
    // a method returning nothing becomes a no-op as soon as its assembly loads.
    //
    // Assemblies under the BepInEx folder (not its core) are read as files with BepInEx's own Mono.Cecil,
    // never through reflection: Mono would resolve their references while BepInEx can't find them yet
    // (Unity loads plugin assemblies before the chainloader starts) and remember the failure. A quick
    // byte search skips files that don't mention get_Modules and a ".dll" string. Nothing here can stop
    // the game: every failure only leaves that assembly as it is.
    static class MacModFixes
    {
        static readonly List<object> keep = new List<object>();
        static readonly List<Assembly> pending = new List<Assembly>();
        static readonly Dictionary<string, bool> seen = new Dictionary<string, bool>();
        static string root, core;
        static bool busy;

        public static void Init(string bepinexRoot, string coreDir) { root = Path.GetFullPath(bepinexRoot) + "/"; core = Path.GetFullPath(coreDir) + "/"; }

        public static void OnLoad(Assembly a)
        {
            try
            {
                string loc = a.IsDynamic ? null : a.Location;
                if (root == null || string.IsNullOrEmpty(loc) || !loc.StartsWith(root) || loc.StartsWith(core) || seen.ContainsKey(loc)) return;
                seen[loc] = true;
                pending.Add(a);
                if (busy) return;   // (assemblies loaded meanwhile: next in line)
                busy = true;
                try { while (pending.Count > 0) { var next = pending[0]; pending.RemoveAt(0); Scan(next); } }
                finally { busy = false; }
            }
            catch (Exception e) { ModLog.Write("Windows-only code check failed: " + e.Message); }
        }

        static bool Mentions(byte[] f, byte[] what)
        {
            for (int i = 0; i + what.Length <= f.Length; i++)
            {
                int k = 0;
                while (k < what.Length && (f[i + k] | 0x20) == (what[k] | 0x20)) k++;   // (ASCII, any case)
                if (k == what.Length) return true;
            }
            return false;
        }
        static readonly byte[] getModules = System.Text.Encoding.ASCII.GetBytes("get_Modules");
        static readonly byte[] dllUtf16 = { (byte)'.', 0, (byte)'d', 0, (byte)'l', 0, (byte)'l', 0 };

        // (by name, most derived first: Cecil types redeclare some properties, which GetProperty calls ambiguous)
        static object Get(object o, string property)
        {
            if (o == null) return null;
            for (var t = o.GetType(); t != null; t = t.BaseType)
            {
                var p = t.GetProperty(property, BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                if (p != null) return p.GetValue(o, null);
            }
            throw new MissingMemberException(o.GetType().FullName, property);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void Scan(Assembly a)
        {
            try
            {
                byte[] file = File.ReadAllBytes(a.Location);
                if (!Mentions(file, getModules) || !Mentions(file, dllUtf16)) return;
                var cecil = Type.GetType("Mono.Cecil.AssemblyDefinition, Mono.Cecil", true).Assembly;
                var asm = cecil.GetType("Mono.Cecil.AssemblyDefinition").GetMethod("ReadAssembly", new[] { typeof(Stream) })
                    .Invoke(null, new object[] { new MemoryStream(file) });
                var module = Get(asm, "MainModule");
                // per method: does it call Process.get_Modules, does it hold a ".dll" string, which methods
                // does it make delegates of (the name test is often in a lambda)
                var dll = new Dictionary<string, bool>();
                var lookups = new List<KeyValuePair<object, List<string>>>();
                foreach (var t in (System.Collections.IEnumerable)module.GetType().GetMethod("GetTypes").Invoke(module, null))
                    foreach (var m in (System.Collections.IEnumerable)Get(t, "Methods"))
                    {
                        if (!(bool)Get(m, "HasBody")) continue;
                        bool modules = false, name = false;
                        List<string> delegates = null;
                        foreach (var ins in (System.Collections.IEnumerable)Get(Get(m, "Body"), "Instructions"))
                        {
                            string op = (string)Get(Get(ins, "OpCode"), "Name");
                            object operand = Get(ins, "Operand");
                            if (op == "ldstr") { var str = operand as string; if (str != null && str.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) name = true; }
                            else if (op == "call" || op == "callvirt")
                                modules |= (string)Get(operand, "Name") == "get_Modules" && (string)Get(Get(operand, "DeclaringType"), "FullName") == "System.Diagnostics.Process";
                            else if (op == "ldftn" || op == "ldvirtftn")
                            { if (delegates == null) delegates = new List<string>(); delegates.Add((string)Get(operand, "FullName")); }
                        }
                        if (name) dll[(string)Get(m, "FullName")] = true;
                        if (modules) lookups.Add(new KeyValuePair<object, List<string>>(m, delegates));
                    }
                foreach (var l in lookups)
                {
                    bool windows = dll.ContainsKey((string)Get(l.Key, "FullName"));
                    if (!windows && l.Value != null) foreach (var d in l.Value) if (dll.ContainsKey(d)) windows = true;
                    if (!windows) continue;
                    string label = (string)Get(Get(l.Key, "DeclaringType"), "FullName") + "." + (string)Get(l.Key, "Name");
                    if ((string)Get(Get(l.Key, "ReturnType"), "FullName") != "System.Void")
                    { ModLog.Write("Windows-only " + label + " left as it is (it returns a value)"); continue; }
                    int token = (int)Get(l.Key, "MetadataToken").GetType().GetMethod("ToInt32").Invoke(Get(l.Key, "MetadataToken"), null);
                    Skip(a, token, label);
                }
            }
            catch (Exception e) { ModLog.Write("Windows-only code check left " + a.GetName().Name + " as it is: " + (e.InnerException ?? e).Message); }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void Skip(Assembly a, int token, string label)
        {
            try
            {
                var m = (MethodInfo)a.ManifestModule.ResolveMethod(token);
                // a no-op with the same parameters (an instance method's object first)
                var ps = m.GetParameters();
                int extra = m.IsStatic ? 0 : 1;
                var types = new Type[ps.Length + extra];
                if (extra == 1) types[0] = m.DeclaringType.IsValueType ? m.DeclaringType.MakeByRefType() : m.DeclaringType;
                for (int i = 0; i < ps.Length; i++) types[i + extra] = ps[i].ParameterType;
                var nothing = new System.Reflection.Emit.DynamicMethod("RoR2Mac_skip_" + m.Name, typeof(void), types, typeof(MacModFixes).Module, true);
                nothing.GetILGenerator().Emit(System.Reflection.Emit.OpCodes.Ret);
                keep.Add(new MonoMod.RuntimeDetour.Detour(m, nothing));
                ModLog.Write("skipping Windows-only " + label + " (looks up a Windows .dll among the loaded native modules)");
            }
            catch (Exception e) { ModLog.Write("could not skip Windows-only " + label + ": " + (e.InnerException ?? e).Message); }
        }
    }
}
