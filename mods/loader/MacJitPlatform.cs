// MonoMod native detour backend for Apple Silicon (arm64 macOS).
//
// MonoMod 22 (BepInEx 5) writes its jumps by mprotect()ing the target to RWX, which macOS refuses for
// MAP_JIT memory (where Mono keeps compiled code): every detour, and so every Harmony/MonoMod hook,
// fails. This backend lets MonoMod's own ARM platform produce the jump in a scratch buffer (its
// AArch64 jump is position independent: LDR X16, #8; BR X16; <address>) and copies it into place in
// native code (libror2macjit.dylib), which switches the thread to writing MAP_JIT memory and back.
using System;
using System.Runtime.InteropServices;
using MonoMod.RuntimeDetour;
using MonoMod.RuntimeDetour.Platforms;

public class MacJitPlatform : IDetourNativePlatform
{
    [DllImport("libror2macjit")] static extern int ror2mac_code_write(IntPtr dst, IntPtr src, UIntPtr n);
    [DllImport("libror2macjit")] static extern void ror2mac_icache_flush(IntPtr p, UIntPtr n);

    readonly IDetourNativePlatform inner;
    public MacJitPlatform(IDetourNativePlatform inner) { this.inner = inner; }

    static void Write(IntPtr dst, IntPtr src, uint size)
    {
        if (ror2mac_code_write(dst, src, (UIntPtr)size) != 0)
            throw new InvalidOperationException("could not write code at 0x" + dst.ToString("x"));
    }

    public NativeDetourData Create(IntPtr from, IntPtr to, byte? type) { return inner.Create(from, to, type); }
    public void Free(NativeDetourData detour) { inner.Free(detour); }

    public void Apply(NativeDetourData detour)
    {
        IntPtr scratch = Marshal.AllocHGlobal((int)detour.Size + 16);
        try
        {
            var built = detour;
            built.Method = scratch;
            inner.Apply(built);
            Write(detour.Method, scratch, detour.Size);
        }
        finally { Marshal.FreeHGlobal(scratch); }
    }

    public void Copy(IntPtr src, IntPtr dst, byte type)
    {
        uint size = inner.Create(IntPtr.Zero, IntPtr.Zero, type).Size;
        Write(dst, src, size);
    }

    // Writes go through ror2mac_code_write, which handles the memory protection itself
    public void MakeWritable(IntPtr src, uint size) { }
    public void MakeExecutable(IntPtr src, uint size) { }
    public void MakeReadWriteExecutable(IntPtr src, uint size) { }
    public void FlushICache(IntPtr src, uint size) { ror2mac_icache_flush(src, (UIntPtr)size); }
    public IntPtr MemAlloc(uint size) { return inner.MemAlloc(size); }
    public void MemFree(IntPtr ptr) { inner.MemFree(ptr); }

    // Installs the backend; call before anything uses MonoMod's detours
    public static bool Install()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.Arm64 || !RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) return false;
        DetourHelper.Native = new MacJitPlatform(new DetourNativeARMPlatform());
        return true;
    }
}
