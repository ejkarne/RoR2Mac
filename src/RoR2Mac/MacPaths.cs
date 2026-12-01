// Long install paths: Unity's player can't open an asset bundle whose full path is longer than about
// 260 characters ("Unable to open archive file"). Inside Steam's own game folder
// (~/Library/Application Support/Steam/steamapps/common/Risk of Rain 2/Risk of Rain 2.app/...) three
// DLC bundles with long names cross that, the content they hold is missing and loading stops at 99%.
//
// When the app's bundle folder (StreamingAssets/aa) is on a long path, a short link to it is made in
// ~/Library/Caches/RoR2Mac/links/ and bundles load through it. src/ILPatcher makes Addressables'
// ResourceManager.TransformInternalId (the one place every load path passes through) return
// Transform(<its result>), so it applies from the very first load, mods' included (they can load
// bundles before RoR2Application starts), and whatever InternalIdTransformFunc a mod sets. Nothing
// changes for short paths. RoR2_MAC_SHORT_PATHS=0 turns it off.
using System;
using System.IO;
using System.Runtime.InteropServices;
using UnityEngine;

public static class MacPaths
{
    [DllImport("libc")] static extern int symlink(string target, string link);
    [DllImport("libc")] static extern int unlink(string path);
    [DllImport("libc")] static extern IntPtr realpath(string path, IntPtr resolved);
    [DllImport("libc")] static extern void free(IntPtr p);

    // Longest bundle path this allows: well under Unity's limit, with room for the longest bundle names
    const int Limit = 250, LongestBundleName = 140;
    const string Marker = "StreamingAssets/aa/";

    static readonly object gate = new object();
    static volatile bool ready;
    static string link;   // null: nothing to change
    static int logged;

    // Called by ResourceManager.TransformInternalId with the location's id (any thread)
    public static string Transform(string id)
    {
        if (!ready) Init();
        if (link == null || id == null) return id;
        // (the catalog's paths may be written with another prefix than streamingAssetsPath, e.g.
        // relative or as a file:// URL: match the bundle folder itself)
        int at = id.IndexOf(Marker, StringComparison.Ordinal);
        if (at < 0 || !id.EndsWith(".bundle", StringComparison.Ordinal)) return id;
        string to = link + "/" + id.Substring(at + Marker.Length);
        if (logged < 2) { logged++; Debug.Log("[RoR2Mac] short path: " + id + " -> " + to); }
        return to;
    }

    public static void Init()
    {
        lock (gate)
        {
            if (ready) return;
            try { link = MakeLink(); }
            catch (Exception e) { Debug.Log("[RoR2Mac] short paths: " + e.Message); }
            ready = true;
        }
    }

    static string MakeLink()
    {
        if (Environment.GetEnvironmentVariable("RoR2_MAC_SHORT_PATHS") == "0") return null;
        // <app>/Contents/Resources/Data/Managed/RoR2Mac.dll -> <app>/Contents/Resources/Data/StreamingAssets
        // (no Unity call: the first load may come from a loading thread)
        string managed = Path.GetDirectoryName(typeof(MacPaths).Assembly.Location);
        string aa = Path.Combine(Path.GetDirectoryName(managed), "StreamingAssets") + "/aa";
        if (aa.Length + 1 + "StandaloneWindows64".Length + 1 + LongestBundleName <= Limit) return null;
        string home = Environment.GetEnvironmentVariable("HOME");
        if (string.IsNullOrEmpty(home)) return null;
        string dir = home + "/Library/Caches/RoR2Mac/links";
        Directory.CreateDirectory(dir);
        // One link per app location, so two copies of the app don't share one
        string l = dir + "/aa-" + ((uint)aa.GetHashCode()).ToString("x8");
        if (Resolve(l) != Resolve(aa))
        {
            unlink(l);
            if (symlink(aa, l) != 0) { Debug.Log("[RoR2Mac] could not link " + l + " to " + aa); return null; }
        }
        Debug.Log("[RoR2Mac] long install path: asset bundles load through " + l);
        return l;
    }

    static string Resolve(string path)
    {
        IntPtr p = realpath(path, IntPtr.Zero);
        if (p == IntPtr.Zero) return null;
        string s = Marshal.PtrToStringAnsi(p);
        free(p);
        return s;
    }
}
