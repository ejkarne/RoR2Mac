// Test tool: list / extract / replace Unity asset bundles embedded as resources in a mod DLL.
//   ResBundle.exe list <dll> | extract <dll> <dir> | replace <dll> <dir> <out dll>
using System; using System.IO; using System.Linq; using Mono.Cecil;
static class ResBundle
{
    static bool IsBundle(byte[] b) => b.Length > 8 && System.Text.Encoding.ASCII.GetString(b, 0, 7) == "UnityFS";
    static int Main(string[] a)
    {
        AssemblyDefinition asm;
        // (a native DLL has nothing to list: that's not a failure)
        try { asm = AssemblyDefinition.ReadAssembly(a[1], new ReaderParameters { InMemory = true }); }
        catch (BadImageFormatException) { if (a[0] == "list") return 0; throw; }
        var res = asm.MainModule.Resources.OfType<EmbeddedResource>().ToList();
        if (a[0] == "list") { foreach (var r in res) { var d = r.GetResourceData(); Console.WriteLine((IsBundle(d) ? "bundle " : "other  ") + d.Length + " " + r.Name); } return 0; }
        if (a[0] == "extract") { Directory.CreateDirectory(a[2]); foreach (var r in res) { var d = r.GetResourceData(); if (IsBundle(d)) File.WriteAllBytes(Path.Combine(a[2], r.Name), d); } return 0; }
        if (a[0] == "replace")
        {
            var mod = asm.MainModule;
            foreach (var r in res)
            {
                var f = Path.Combine(a[2], r.Name);
                if (!File.Exists(f)) continue;
                int i = mod.Resources.IndexOf(r);
                mod.Resources[i] = new EmbeddedResource(r.Name, r.Attributes, File.ReadAllBytes(f));
                Console.WriteLine("replaced " + r.Name);
            }
            asm.Write(a[3]);
            return 0;
        }
        return 2;
    }
}
