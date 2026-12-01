// Test plugin: does Harmony / MonoMod (Hook, ILHook) patching work on the Mac (arm64 Mono)?
using System;
using System.Reflection;
using BepInEx;
using HarmonyLib;
using MonoMod.RuntimeDetour;
using MonoMod.Cil;
using Mono.Cecil.Cil;

[BepInPlugin("ror2mac.hooktest", "RoR2Mac HookTest", "1.0.0")]
public class HookTest : BaseUnityPlugin
{
    static int harmonyCalls, hookCalls, ilCalls;
    static BepInEx.Logging.ManualLogSource log;
    Hook hook; ILHook ilHook;

    void Awake()
    {
        log = Logger;
        Logger.LogInfo("HookTest Awake on " + (IntPtr.Size * 8) + "-bit, " + System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture);
        var app = Type.GetType("RoR2.RoR2Application, RoR2");
        Try("Harmony prefix on RoR2Application.Update", () => {
            new Harmony("ror2mac.hooktest").Patch(app.GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public),
                prefix: new HarmonyMethod(typeof(HookTest).GetMethod("Prefix", BindingFlags.Static | BindingFlags.NonPublic)));
        });
        Try("MonoMod Hook on RoR2Application.FixedUpdate", () => {
            var m = app.GetMethod("FixedUpdate", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            hook = new Hook(m, typeof(HookTest).GetMethod("FixedUpdateHook", BindingFlags.Static | BindingFlags.NonPublic));
        });
        Try("MonoMod ILHook on RoR2Application.LateUpdate", () => {
            var m = app.GetMethod("LateUpdate", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (m == null) throw new Exception("no LateUpdate");
            ilHook = new ILHook(m, il => {
                var c = new ILCursor(il);
                c.EmitDelegate<Action>(() => ilCalls++);
            });
        });
    }

    static void Try(string what, Action a)
    {
        try { a(); log.LogInfo("OK   " + what); }
        catch (Exception e) { log.LogError("FAIL " + what + ": " + e); }
    }

    static void Prefix() { harmonyCalls++; }
    static void FixedUpdateHook(Action<object> orig, object self) { hookCalls++; orig(self); }

    float next;
    void Update()
    {
        if (UnityEngine.Time.realtimeSinceStartup < next) return;
        next = UnityEngine.Time.realtimeSinceStartup + 5;
        Logger.LogInfo("calls so far: harmony " + harmonyCalls + ", hook " + hookCalls + ", ilhook " + ilCalls);
    }
}
