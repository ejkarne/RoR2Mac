// Compile-time stand-in for the few MonoMod.RuntimeDetour (22.x, BepInEx 5) types the mod loader uses,
// so tools/build-mac.sh can build RoR2Mac.ModLoader.dll into the app without BepInEx. At run time the
// real MonoMod.RuntimeDetour.dll from the player's BepInEx/core is loaded in its place: MonoMod isn't
// strong-named, so Mono binds by name, and members are found by name and signature. Must match MonoMod's
// signatures exactly; a changed MonoMod shows as "detour backend not installed" in BepInEx's log.
using System;
using System.Reflection;
[assembly: AssemblyVersion("22.1.29.2")]

namespace MonoMod.RuntimeDetour
{
    public struct NativeDetourData
    {
        public IntPtr Method;
        public IntPtr Target;
        public byte Type;
        public uint Size;
        public IntPtr Extra;
    }

    public interface IDetourNativePlatform
    {
        NativeDetourData Create(IntPtr from, IntPtr to, byte? type = null);
        void Free(NativeDetourData detour);
        void Apply(NativeDetourData detour);
        void Copy(IntPtr src, IntPtr dst, byte type);
        void MakeWritable(IntPtr src, uint size);
        void MakeExecutable(IntPtr src, uint size);
        void MakeReadWriteExecutable(IntPtr src, uint size);
        void FlushICache(IntPtr src, uint size);
        IntPtr MemAlloc(uint size);
        void MemFree(IntPtr ptr);
    }

    public static class DetourHelper
    {
        public static IDetourNativePlatform Native { get { return null; } set { } }
    }

    public class Detour
    {
        public Detour(MethodBase from, MethodBase to) { }
    }
}

namespace MonoMod.RuntimeDetour.Platforms
{
    public class DetourNativeARMPlatform : IDetourNativePlatform
    {
        public NativeDetourData Create(IntPtr from, IntPtr to, byte? type = null) { return default(NativeDetourData); }
        public void Free(NativeDetourData detour) { }
        public void Apply(NativeDetourData detour) { }
        public void Copy(IntPtr src, IntPtr dst, byte type) { }
        public void MakeWritable(IntPtr src, uint size) { }
        public void MakeExecutable(IntPtr src, uint size) { }
        public void MakeReadWriteExecutable(IntPtr src, uint size) { }
        public void FlushICache(IntPtr src, uint size) { }
        public IntPtr MemAlloc(uint size) { return IntPtr.Zero; }
        public void MemFree(IntPtr ptr) { }
    }
}
