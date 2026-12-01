// Steam P2P polling only while a P2P session can exist.
//
// Facepunch.Steamworks' Networking.Update asks Steam, 60 times a second and for every listened channel,
// whether a P2P packet is waiting (ISteamNetworking::IsP2PPacketAvailable). Each call is a round trip to
// the Steam client process: about 2% of the main thread, also in single player.
//
// A packet can only be waiting once a P2P session exists, and every way to one goes through Facepunch's
// internal SteamNative.SteamNetworking: a peer's session request (Networking.onP2PConnectionRequest,
// then AcceptP2PSessionWithUser) or our own SendP2PPacket. The IL patcher (src/ILPatcher/ILPatcher.cs,
// PatchSteamP2PIdle) calls Active() at the start of those (and of ReadP2PPacket), and makes
// Networking.Update return early while ShouldPoll() is false. Until something networks, Update still
// polls once a second, as a safety net; after that everything is as before for the rest of the session.
// RoR2_MAC_STEAM_P2P_IDLE=0 turns it off (at build time: no patch; at run time: always poll).
using System.Diagnostics;

public static class MacSteamP2P
{
    static bool active = System.Environment.GetEnvironmentVariable("RoR2_MAC_STEAM_P2P_IDLE") == "0";
    static readonly Stopwatch idle = Stopwatch.StartNew();
    public static int SkippedPolls;

    public static void Active()
    {
        if (!active) { active = true; UnityEngine.Debug.Log("[RoR2Mac] Steam P2P in use: packet polling at the normal rate"); }
    }

    public static bool ShouldPoll()
    {
        if (active) return true;
        if (idle.ElapsedMilliseconds >= 1000) { idle.Reset(); idle.Start(); return true; }
        SkippedPolls++;
        return false;
    }
}
