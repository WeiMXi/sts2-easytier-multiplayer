using System;
using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;

namespace Sts2LanConnect.Scripts;

internal static class EasyTierNativeDiagnostics
{
    internal static void Install()
    {
        try
        {
            EasyTierDiagnostics.Initialize(ProjectSettings.GlobalizePath("user://logs/" + EasyTierDiagnostics.FileName));
            InstallHooks();
        }
        catch (Exception)
        {
            EasyTierDiagnostics.Note(null, "diagnostic.native_hook.unavailable");
        }
    }

    internal static void InstallHooks()
    {
        try
        {
            Log.LogCallback += Record;
            var harmony = new Harmony("sts2_lan_connect.diagnostics");
            EasyTierDiagnostics.Note(null, "diagnostic.native_hook.ready");
            var boundary = new HarmonyMethod(AccessTools.Method(typeof(EasyTierNativeDiagnostics), nameof(ObserveBoundary)));
            int count = 0;
            foreach ((string type, string method) in new[]
            {
                ("MegaCrit.Sts2.Core.Multiplayer.NetHostGameService", "OnPeerConnected"),
                ("MegaCrit.Sts2.Core.Multiplayer.NetHostGameService", "HandshakeSucceeded"),
                ("MegaCrit.Sts2.Core.Multiplayer.NetHostGameService", "HandshakeFailed"),
                ("MegaCrit.Sts2.Core.Multiplayer.NetClientGameService", "OnConnectedToHost"),
                ("MegaCrit.Sts2.Core.Multiplayer.NetClientGameService", "HandshakeSucceeded"),
                ("MegaCrit.Sts2.Core.Multiplayer.NetClientGameService", "HandshakeFailed"),
                ("MegaCrit.Sts2.Core.Multiplayer.Connection.HandshakeManager", "BeginHandshakeFor"),
                ("MegaCrit.Sts2.Core.Multiplayer.Connection.HandshakeManager", "HandshakeMessageReceived"),
                ("MegaCrit.Sts2.Core.Multiplayer.Game.JoinFlow", "HandleJoinResponseMessage"),
                ("MegaCrit.Sts2.Core.Multiplayer.Game.JoinFlow", "HandleLoadJoinResponseMessage"),
                ("MegaCrit.Sts2.Core.Multiplayer.Game.JoinFlow", "HandleRejoinResponseMessage")
            })
            {
                try
                {
                    if (AccessTools.TypeByName(type) is not { } t || AccessTools.DeclaredMethod(t, method) is not { } m) continue;
                    harmony.Patch(m, prefix: boundary);
                    count++;
                }
                catch { /* Remaining diagnostics can still be useful on a different beta. */ }
            }
            EasyTierDiagnostics.Note(null, $"diagnostic.native_boundaries hooks={count}/11");
        }
        catch (Exception)
        {
            EasyTierDiagnostics.Note(null, "diagnostic.native_hook.unavailable");
        }
    }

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
            if (message.StartsWith("GameAction ", StringComparison.Ordinal))
            {
                EasyTierDiagnostics.NativeCombatAction(message, frame);
                return;
            }
            if (message.Length == 0 || message[0] != '[') return;
            int end = message.IndexOf(']');
            if (end < 2 || end > 24) return;
            ReadOnlySpan<char> tag = message.AsSpan(1, end - 1);
            string? context = tag switch
            {
                "ENetClient" => "ENetClient",
                "ENetHost" => "ENetHost",
                "HandshakeManager" => "HandshakeManager",
                "JoinFlow" => "JoinFlow",
                _ => null
            };
            if (context is null) return;
            EasyTierDiagnostics.Native(context, message[(end + 1)..]);
        }
        catch { /* An observer cannot throw into the game's logger. */ }
    }
}
