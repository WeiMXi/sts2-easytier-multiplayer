using System;
using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;

namespace Sts2LanConnect.Scripts;

internal static class EasyTierNativeDiagnostics
{
    private static bool _installed;

    internal static void Install()
    {
        try
        {
            InstallHooks();
        }
        catch (Exception)
        {
            EasyTierDiagnostics.Note(null, "diagnostic.native_hook.unavailable");
        }
    }

    internal static void InstallHooks()
    {
        if (_installed) return;
        try
        {
            Log.LogCallback += Record;
            var harmony = new Harmony("sts2_lan_connect.diagnostics");
            EasyTierDiagnostics.Note(null, "diagnostic.native_hook.ready");
            var boundary = new HarmonyMethod(AccessTools.Method(typeof(EasyTierNativeDiagnostics), nameof(ObserveBoundary)));
            int count = 0;

            void TryPatch(MethodInfo? target)
            {
                if (target is null) return;
                try
                {
                    harmony.Patch(target, prefix: boundary);
                    count++;
                }
                catch { /* Remaining diagnostics can still be useful on a different beta. */ }
            }

            TryPatch(AccessTools.DeclaredMethod(typeof(NetHostGameService), "OnPeerConnected"));
            TryPatch(AccessTools.DeclaredMethod(typeof(NetHostGameService), "HandshakeSucceeded"));
            TryPatch(AccessTools.DeclaredMethod(typeof(NetHostGameService), "HandshakeFailed"));
            TryPatch(AccessTools.DeclaredMethod(typeof(NetClientGameService), "OnConnectedToHost"));
            TryPatch(AccessTools.DeclaredMethod(typeof(NetClientGameService), "HandshakeSucceeded"));
            TryPatch(AccessTools.DeclaredMethod(typeof(NetClientGameService), "HandshakeFailed"));
            if (typeof(NetHostGameService).Assembly.GetType("MegaCrit.Sts2.Core.Multiplayer.Connection.HandshakeManager") is { } handshakeManager)
            {
                TryPatch(AccessTools.DeclaredMethod(handshakeManager, "BeginHandshakeFor"));
                TryPatch(AccessTools.DeclaredMethod(handshakeManager, "HandshakeMessageReceived"));
            }
            TryPatch(AccessTools.DeclaredMethod(typeof(JoinFlow), "HandleJoinResponseMessage"));
            TryPatch(AccessTools.DeclaredMethod(typeof(JoinFlow), "HandleLoadJoinResponseMessage"));
            TryPatch(AccessTools.DeclaredMethod(typeof(JoinFlow), "HandleRejoinResponseMessage"));

            _installed = true;
            EasyTierDiagnostics.Note(null, $"diagnostic.native_boundaries hooks={count}/11");
            InstallHeartbeatObservers();
        }
        catch (Exception)
        {
            EasyTierDiagnostics.Note(null, "diagnostic.native_hook.unavailable");
        }
    }

    private static void InstallHeartbeatObservers()
    {
        var harmony=new Harmony("sts2_lan_connect.heartbeat_observers");
        var observer=new HarmonyMethod(typeof(EasyTierNativeDiagnostics),nameof(ObserveHeartbeat));
        void TryPatch(MethodInfo? method)
        {
            if (method is null) return;
            try
            {
                harmony.Patch(method,prefix:observer);
                EasyTierDiagnostics.HeartbeatHooks++;
            }
            catch (Exception) { /* Older games can omit individual observations. */ }
        }
        try
        {
            if (typeof(NetHostGameService).Assembly.GetType("MegaCrit.Sts2.Core.Multiplayer.Quality.ConnectionStats") is { } stats)
            {
                TryPatch(AccessTools.DeclaredMethod(stats,"OnPacketLost",Type.EmptyTypes));
                TryPatch(AccessTools.DeclaredMethod(stats,"GenerateHeartbeat",[typeof(ulong)]));
                TryPatch(AccessTools.DeclaredMethod(stats,"OnHeartbeatReceived"));
            }
        }
        catch (Exception)
        {
            EasyTierDiagnostics.Note(null, "diagnostic.native_hook.unavailable");
        }
    }

    private static void ObserveHeartbeat(MethodBase __originalMethod) =>
        EasyTierDiagnostics.HeartbeatCall(__originalMethod.Name);

    private static void ObserveBoundary(MethodBase __originalMethod, object __instance)
    {
        try
        {
            string? stage = (__originalMethod.DeclaringType?.Name, __originalMethod.Name) switch
            {
                ("NetHostGameService", "OnPeerConnected") => "game.enet.host_peer_connected",
                ("NetClientGameService", "OnConnectedToHost") => "game.enet.guest_ack_received",
                ("NetHostGameService", "HandshakeSucceeded") => "game.version.host_ok",
                ("NetHostGameService", "HandshakeFailed") => "game.version.host_failed",
                ("NetClientGameService", "HandshakeSucceeded") => "game.version.guest_ok",
                ("NetClientGameService", "HandshakeFailed") => "game.version.guest_failed",
                ("HandshakeManager", "BeginHandshakeFor") => "game.version.begin",
                ("HandshakeManager", "HandshakeMessageReceived") => "game.version.packet_received",
                ("JoinFlow", "HandleJoinResponseMessage") => "game.lobby.join_response",
                ("JoinFlow", "HandleLoadJoinResponseMessage") => "game.lobby.load_response",
                ("JoinFlow", "HandleRejoinResponseMessage") => "game.lobby.rejoin_response",
                _ => null
            };
            if (stage is "game.enet.guest_ack_received" or "game.version.guest_ok")
                EasyTierSession.ObserveNativeGuest(__instance, stage == "game.version.guest_ok");
            if (stage is not null) EasyTierDiagnostics.Boundary(stage);
        }
        catch { /* Diagnostics cannot affect original methods. */ }
    }

    private static void Record(LogLevel level, string message, int frame)
    {
        try
        {
            if(message.StartsWith("Attempted to play card ",StringComparison.Ordinal) &&
                message.Contains("no target was passed",StringComparison.Ordinal))
            {
                EasyTierDiagnostics.Trace("game.combat.missing_target");
                return;
            }
            if (message.StartsWith("GameAction ", StringComparison.Ordinal))
            {
                EasyTierDiagnostics.NativeCombatAction(message, frame);
                return;
            }
            if (message.Length == 0 || message[0] != '[') return;
            int end = message.IndexOf(']');
            if (end < 2 || end > 24) return;
            EasyTierDiagnostics.Native(message[1..end], message[(end + 1)..]);
        }
        catch { /* An observer cannot throw into the game's logger. */ }
    }
}
