// The Mac counterpart of BepInEx's FixPluginTypesSerialization (which every RoR2 BepInExPack install
// has, and which only works with Windows' UnityPlayer.dll).
//
// Unity reads the serialized fields of script types only for the assemblies in its script assembly
// list (Data/ScriptingAssemblies.json, held in the global m_ScriptingAssemblies). Mod assemblies aren't
// in it, so data of mod-defined types in asset bundles (ScriptableObjects, [Serializable] fields of mod
// components) loads empty: Starstorm 2's content loading stopped at 56% on an empty MSU UberSkinDef.
// Same fix as on Windows, in the same three places of Unity 2021.3:
//   MonoManager::AwakeFromLoad    adds every .NET assembly under BepInEx/plugins to the list first
//   MonoManager::IsAssemblyCreated  answers "created" for the added entries
//   ConvertSeparatorsToPlatform   points the path Unity loads an added assembly from (Managed/<name>)
//                                 at the file in BepInEx/plugins
//   ScriptingManager::~ScriptingManager  puts Unity's own list back before Unity frees it
// The functions are found by name in the player's debug symbols at build time (tools/unity-hooks.py
// writes Data/ror2mac-unity-hooks.txt with the player's UUID); nothing here depends on a mod. Before it
// changes anything it checks the loaded player is that build, that the hooked functions start with
// instructions that can be moved (libror2macjit's ror2mac_hook), and that the list reads as Unity's
// strings of assembly file names; if not, mods start without it, as before. RoR2_MAC_PLUGIN_TYPES=0
// turns it off.
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

static unsafe class MacPluginTypes
{
    [DllImport("libror2macjit")] static extern IntPtr ror2mac_image(string name, byte[] uuidHex);
    [DllImport("libror2macjit")] static extern IntPtr ror2mac_hook(IntPtr target, IntPtr replacement, out int error);

    delegate void AwakeFromLoadFn(IntPtr monoManager, int mode);
    [return: MarshalAs(UnmanagedType.U1)] delegate bool IsAssemblyCreatedFn(IntPtr monoManager, int index);
    delegate void DestructorFn(IntPtr scriptingManager);
    delegate void ConvertSeparatorsFn(IntPtr path);
    delegate IntPtr MallocFn(ulong size, ulong align, int label, int options, IntPtr file, int line);
    delegate void FreeFn(IntPtr p, int label, IntPtr file, int line);
    static ConvertSeparatorsFn separatorsHook, separatorsOriginal;
    static MallocFn unityMalloc;
    static FreeFn unityFree;
    static Dictionary<string, string> pluginPaths;

    // (kept for the life of the process: native code calls them)
    static AwakeFromLoadFn awakeHook, awakeOriginal;
    static IsAssemblyCreatedFn createdHook, createdOriginal;
    static DestructorFn destructorHook, destructorOriginal;

    // Unity 2021.3 layouts (the same on Windows and Mac; checked against the Mac player's DWARF):
    // dynamic_array_data { void* ptr; MemLabelId label (int); size_t size; size_t capacity }
    // core::string (40 bytes): heap { char* data; size_t capacity; size_t size } or 25 bytes inline,
    // representation at 32 (0 heap, 1 inline, 2 external; one byte on the Mac player, the rest of the
    // int is left over), memory label at 36 (taken from Unity's own entries)
    [StructLayout(LayoutKind.Sequential)]
    struct DynamicArray { public IntPtr ptr; public int label; public ulong size; public ulong capacity; }
    const int StringSize = 40, ReprOffset = 32, LabelOffset = 36;

    static IntPtr scriptingAssemblies;   // RuntimeStatic<ScriptingAssemblies>: its first field points to it
    static List<string> pluginFiles;
    static int vanillaCount = int.MaxValue;
    static DynamicArray unityList;
    static bool replaced;

    static void Log(string s) { Doorstop.ModLog.Write("plugin types: " + s); }

    public static void Install(string pluginDir, string hooksFile)
    {
        if (Environment.GetEnvironmentVariable("RoR2_MAC_PLUGIN_TYPES") == "0") { Log("off (RoR2_MAC_PLUGIN_TYPES=0)"); return; }
        if (!File.Exists(hooksFile)) { Log("not available: this build has no " + Path.GetFileName(hooksFile)); return; }
        var offsets = new Dictionary<string, long>();
        string uuid = null;
        foreach (var line in File.ReadAllLines(hooksFile))
        {
            var p = line.Split(' ');
            if (p.Length != 2 || line.StartsWith("#")) continue;
            if (p[0] == "uuid") uuid = p[1];
            else offsets[p[0]] = Convert.ToInt64(p[1], 16);
        }
        var hex = new byte[33];
        IntPtr player = ror2mac_image("UnityPlayer.dylib", hex);
        string loaded = System.Text.Encoding.ASCII.GetString(hex, 0, 32);
        if (player == IntPtr.Zero || uuid == null || loaded != uuid) { Log("not available: the loaded Unity player isn't the one " + Path.GetFileName(hooksFile) + " was made for"); return; }

        pluginFiles = new List<string>();
        pluginPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(pluginDir))
            foreach (var f in Directory.GetFiles(pluginDir, "*.dll", SearchOption.AllDirectories))
            {
                try
                {
                    AssemblyName.GetAssemblyName(f);
                    if (pluginPaths.ContainsKey(Path.GetFileName(f))) continue;   // (the first of two same-named files, as on Windows)
                    pluginFiles.Add(Path.GetFileName(f)); pluginPaths[Path.GetFileName(f)] = Path.GetFullPath(f);
                }
                catch (Exception) { }   // (native libraries)
            }
        scriptingAssemblies = Add(player, offsets["scripting_assemblies"]);

        unityMalloc = (MallocFn)Marshal.GetDelegateForFunctionPointer(Add(player, offsets["malloc_internal"]), typeof(MallocFn));
        unityFree = (FreeFn)Marshal.GetDelegateForFunctionPointer(Add(player, offsets["free_alloc_internal"]), typeof(FreeFn));
        awakeHook = OnAwakeFromLoad; createdHook = OnIsAssemblyCreated; destructorHook = OnDestructor; separatorsHook = OnConvertSeparators;
        IntPtr sep = Hook(Add(player, offsets["convert_separators"]), separatorsHook, "ConvertSeparatorsToPlatform");
        if (sep == IntPtr.Zero) return;
        separatorsOriginal = (ConvertSeparatorsFn)Marshal.GetDelegateForFunctionPointer(sep, typeof(ConvertSeparatorsFn));
        IntPtr a = Hook(Add(player, offsets["awake_from_load"]), awakeHook, "MonoManager::AwakeFromLoad");
        if (a == IntPtr.Zero) return;
        awakeOriginal = (AwakeFromLoadFn)Marshal.GetDelegateForFunctionPointer(a, typeof(AwakeFromLoadFn));
        IntPtr c = Hook(Add(player, offsets["is_assembly_created"]), createdHook, "MonoManager::IsAssemblyCreated");
        if (c != IntPtr.Zero) createdOriginal = (IsAssemblyCreatedFn)Marshal.GetDelegateForFunctionPointer(c, typeof(IsAssemblyCreatedFn));
        IntPtr d = Hook(Add(player, offsets["scripting_manager_dtor"]), destructorHook, "ScriptingManager::~ScriptingManager");
        if (d != IntPtr.Zero) destructorOriginal = (DestructorFn)Marshal.GetDelegateForFunctionPointer(d, typeof(DestructorFn));
        if (createdOriginal == null || destructorOriginal == null) { pluginFiles = null; Log("left out (see above)"); return; }   // (AwakeFromLoad then changes nothing)
        Log("installed for " + pluginFiles.Count + " plugin assemblies");
    }

    static IntPtr Add(IntPtr p, long offset) { return new IntPtr(p.ToInt64() + offset); }

    static IntPtr Hook(IntPtr target, Delegate hook, string name)
    {
        int error;
        IntPtr t = ror2mac_hook(target, Marshal.GetFunctionPointerForDelegate(hook), out error);
        if (t == IntPtr.Zero)
            Log(name + " not hooked: " + (error == 1 ? "its first instructions can't be moved (another player build?)" : error == 2 ? "no code memory" : "its code couldn't be written"));
        return t;
    }

    // Unity's list must read as assembly file names, or this player's layout isn't the one expected
    static string ReadName(IntPtr s)
    {
        int repr = Marshal.ReadByte(s, ReprOffset);
        string name;
        if (repr == 1) name = Marshal.PtrToStringAnsi(s);
        else if (repr == 0 || repr == 2)
        {
            IntPtr data = Marshal.ReadIntPtr(s);
            long size = Marshal.ReadInt64(s, 16);
            if (data == IntPtr.Zero || size <= 0 || size > 4096) return null;
            name = Marshal.PtrToStringAnsi(data, (int)size);
        }
        else return null;
        return name != null && name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? name : null;
    }

    static void OnAwakeFromLoad(IntPtr monoManager, int mode)
    {
        try
        {
            IntPtr sa = pluginFiles == null || pluginFiles.Count == 0 ? IntPtr.Zero : Marshal.ReadIntPtr(scriptingAssemblies);
            if (sa != IntPtr.Zero)
            {
                var names = (DynamicArray*)sa;   // ScriptingAssemblies.names, its first field
                var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                bool ok = names->ptr != IntPtr.Zero && names->size > 0 && names->size < 10000;
                for (ulong i = 0; ok && i < names->size; i++)
                {
                    string n = ReadName(Add(names->ptr, (long)i * StringSize));
                    if (n == null) ok = false; else known.Add(n);
                }
                if (!ok)
                {
                    Log("left out: Unity's assembly list doesn't read as expected (" + names->size + " entries at 0x" + names->ptr.ToString("x") + ")");
                    if (names->ptr != IntPtr.Zero && names->size > 0 && names->size < 10000)
                        for (ulong i = 0; i < Math.Min(names->size, 3UL); i++)
                        {
                            var raw = new byte[StringSize];
                            Marshal.Copy(Add(names->ptr, (long)i * StringSize), raw, 0, StringSize);
                            Log("  entry " + i + ": " + BitConverter.ToString(raw));
                        }
                }
                else
                {
                    var add = pluginFiles.FindAll(f => !known.Contains(f));
                    int label = Marshal.ReadInt32(names->ptr, LabelOffset);
                    int count = (int)names->size + add.Count;
                    IntPtr list = Marshal.AllocHGlobal(count * StringSize);
                    var copy = new byte[(int)names->size * StringSize];
                    Marshal.Copy(names->ptr, copy, 0, copy.Length);
                    Marshal.Copy(copy, 0, list, copy.Length);
                    for (int i = 0; i < add.Count; i++)
                    {
                        IntPtr s = Add(list, (long)(names->size + (ulong)i) * StringSize);
                        var bytes = System.Text.Encoding.UTF8.GetBytes(add[i]);
                        IntPtr data = Marshal.AllocHGlobal(bytes.Length + 1);
                        Marshal.Copy(bytes, 0, data, bytes.Length);
                        Marshal.WriteByte(data, bytes.Length, 0);
                        for (int k = 0; k < StringSize; k += 4) Marshal.WriteInt32(s, k, 0);
                        Marshal.WriteIntPtr(s, 0, data);
                        Marshal.WriteInt64(s, 8, bytes.Length);    // capacity
                        Marshal.WriteInt64(s, 16, bytes.Length);   // size
                        Marshal.WriteInt32(s, ReprOffset, 0);      // heap
                        Marshal.WriteInt32(s, LabelOffset, label);
                    }
                    unityList = *names;
                    vanillaCount = (int)names->size;
                    names->ptr = list;
                    names->size = names->capacity = (ulong)count;
                    replaced = true;
                    Log(add.Count + " plugin assemblies added to Unity's " + vanillaCount + " script assemblies");
                }
            }
        }
        catch (Exception e) { Log("left out: " + e); }
        awakeOriginal(monoManager, mode);
    }

    // Unity loads every script assembly from Data/Managed/<name>: the added ones are in BepInEx/plugins
    static void OnConvertSeparators(IntPtr path)
    {
        try
        {
            if (replaced)
            {
                string p = ReadString(path);
                string full;
                if (p != null && pluginPaths.TryGetValue(Path.GetFileName(p), out full) && p != full && !File.Exists(p))
                {
                    var bytes = System.Text.Encoding.UTF8.GetBytes(full);
                    int label = Marshal.ReadInt32(path, LabelOffset);
                    IntPtr data = unityMalloc((ulong)bytes.Length + 1, 16, label, 0, IntPtr.Zero, 0);
                    if (data != IntPtr.Zero)
                    {
                        Marshal.Copy(bytes, 0, data, bytes.Length);
                        Marshal.WriteByte(data, bytes.Length, 0);
                        if (Marshal.ReadByte(path, ReprOffset) == 0) unityFree(Marshal.ReadIntPtr(path), label, IntPtr.Zero, 0);
                        Marshal.WriteIntPtr(path, 0, data);
                        Marshal.WriteInt64(path, 8, bytes.Length);
                        Marshal.WriteInt64(path, 16, bytes.Length);
                        Marshal.WriteByte(path, ReprOffset, 0);
                    }
                }
            }
        }
        catch (Exception e) { Log("path: " + e.Message); }
        separatorsOriginal(path);
    }

    static string ReadString(IntPtr s)
    {
        int repr = Marshal.ReadByte(s, ReprOffset);
        if (repr == 1) return Marshal.PtrToStringAnsi(s);
        if (repr != 0) return null;   // (external strings aren't Unity's to change)
        IntPtr data = Marshal.ReadIntPtr(s);
        long size = Marshal.ReadInt64(s, 16);
        return data == IntPtr.Zero || size <= 0 || size > 4096 ? null : Marshal.PtrToStringAnsi(data, (int)size);
    }

    static bool OnIsAssemblyCreated(IntPtr monoManager, int index)
    {
        return index >= vanillaCount || createdOriginal(monoManager, index);
    }

    static void OnDestructor(IntPtr scriptingManager)
    {
        try
        {
            if (replaced)
            {
                // Unity frees its own list; ours (and its strings) stay until the process ends
                var names = (DynamicArray*)Marshal.ReadIntPtr(scriptingAssemblies);
                if (names != null) *names = unityList;
                replaced = false;
            }
        }
        catch (Exception) { }
        destructorOriginal(scriptingManager);
    }
}
