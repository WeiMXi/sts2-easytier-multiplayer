using System.Reflection;
using System.Runtime.CompilerServices;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2LanConnect.Scripts;

// Transport timeout policy and a passive monitor for the currently playing EasyTier run.
internal static class EasyTierRunRecovery
{
    private static readonly Dictionary<ulong, EasyTierRunRecoveryState> Peers = new();
    private static readonly HashSet<ulong> ActivePeerIds = new();
    private static readonly List<ulong> DroppedPeerIds = new();
    private static readonly FieldInfo? GuestPeer = AccessTools.Field(typeof(ENetClient), "_peer");
    private static INetGameService? _active;
    private static EasyTierHudEndpoint? _endpoint;
    private static ENetPacketPeer? _extended;
    private static bool _extensionTried;
    private static int _extensionRetries;
    private static bool _supportedGuestShape;
    private static bool _reportedTickIssue;
    private static long _sampleAfter;
    private static long _recoveredUntil;
    private static int _waiting;
    private static readonly EasyTierGuestRecoveryWait GuestWait = new();
    private static long _terminalUntil;

    private static bool ActiveGuestGrace => _active is NetClientGameService && _extended is not null;
    internal static string? TerminalNotice => Now < _terminalUntil
        ? "原连接已断开。可尝试「重联上次房间」；若无法加入，请等房主开启原存档续局。" : null;
    internal static bool ShowCancel => ActiveGuestGrace && _waiting != 0;
    internal static long? SecondsUntilCancel => ShowCancel ? GuestWait.SecondsUntilCancel(Now) : null;

    internal static string? Notice
    {
        get
        {
            if (_active is null) return null;
            if (_waiting != 0)
            {
                if (ActiveGuestGrace && GuestWait.ElapsedSeconds(Now) is long elapsed)
                    return $"正在尝试恢复原连接 · {elapsed} 秒";
                return _active is NetHostGameService
                    ? $"暂时未收到 {_waiting} 位队友的心跳回应，等待网络恢复"
                    : "暂时未收到房主的心跳回应，等待网络恢复";
            }
            return Now < _recoveredUntil ? "游戏连接已恢复" : null;
        }
    }

    private static long Now => (long)Time.GetTicksMsec();

    internal static void Install()
    {
        try
        {
            var connect = AccessTools.DeclaredMethod(typeof(ENetClient), nameof(ENetClient.ConnectToHost));
            var machine = connect?.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType;
            // This build has no explicit native guest timeout. Don't overwrite a later beta's
            // explicit timeout or guess on a changed transport shape.
            _supportedGuestShape = machine is not null && GuestPeer?.FieldType == typeof(ENetPacketPeer)
                && UsesStockGuestTimeout(machine);
        }
        catch { _supportedGuestShape = false; }

        var harmony = new Harmony("sts2_lan_connect.run_recovery");
        foreach (Type service in new[] { typeof(NetClientGameService), typeof(NetHostGameService) })
        {
            try
            {
                var packet = AccessTools.DeclaredMethod(service, "OnPacketReceived",
                    [typeof(ulong), typeof(byte[]), typeof(NetTransferMode), typeof(int)]);
                if (packet is not null)
                    harmony.Patch(packet, prefix: new HarmonyMethod(typeof(EasyTierRunRecovery), nameof(ObservePacket)));
            }
            catch { EasyTierDiagnostics.Note(null, "game.recovery.packet_hook_unavailable"); }
        }
    }

    private static bool UsesStockGuestTimeout(Type machine)
    {
        var move = AccessTools.DeclaredMethod(machine, "MoveNext");
        var update = AccessTools.DeclaredMethod(typeof(ENetClient), nameof(ENetClient.Update));
        var ack = AccessTools.DeclaredMethod(typeof(ENetClient), "SendAndWaitForNetIdAck")
            ?.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType;
        var ackMove = ack is null ? null : AccessTools.DeclaredMethod(ack, "MoveNext");
        if (move is null || update is null || ackMove is null) return false;
        var instructions = HarmonyLib.PatchProcessor.GetOriginalInstructions(move);
        return instructions.Any(i => i.operand is MethodInfo m && m.DeclaringType == typeof(ENetConnection)
                   && m.Name == nameof(ENetConnection.ConnectToHost))
            && instructions.Concat(HarmonyLib.PatchProcessor.GetOriginalInstructions(ackMove))
                .Concat(HarmonyLib.PatchProcessor.GetOriginalInstructions(update))
                .All(i => i.operand is not MethodInfo m || m.DeclaringType != typeof(ENetPacketPeer)
                    || m.Name != nameof(ENetPacketPeer.SetTimeout));
    }

    private static void ObservePacket(object __instance, ulong __0)
    {
        if (ReferenceEquals(_active, __instance) && Peers.TryGetValue(__0, out var peer))
            peer.ObserveGamePacket(Now);
    }

    internal static void Tick()
    {
        try { TickCore(); }
        catch
        {
            if (!_reportedTickIssue)
            {
                _reportedTickIssue = true;
                EasyTierDiagnostics.Note(null, "game.recovery.monitor_unavailable");
            }
            Clear();
        }
    }

    internal static void ReportServiceDisconnected(INetGameService service, NetErrorInfo reason)
    {
        if (ReferenceEquals(service, _active) && _endpoint is { } endpoint)
        {
            long now = Now;
            long age = -1;
            foreach (var p in Peers.Values)
            {
                long a = p.GamePacketAge(now);
                if (a >= 0 && (age < 0 || a < age)) age = a;
            }
            EasyTierDiagnostics.RecoveryEvent(endpoint, $"service_ended waiting={_waiting} last_game_packet_age_ms={age}");
            if (ActiveGuestGrace && !reason.SelfInitiated &&
                ReferenceEquals(endpoint, EasyTierSession.GetRecoveryEndpointForService(service)) &&
                (reason.GetReason() is NetError.Timeout or NetError.UnknownNetworkError))
            {
                _terminalUntil = now + EasyTierGuestRecoveryWait.TerminalNoticeMs;
                EasyTierDiagnostics.RecoveryEvent(endpoint, "native_timeout_rejoin_manually");
            }
        }
    }

    private static INetGameService? ActiveRunService()
    {
        var run = RunManager.Instance;
        return run is { IsInProgress: true, HasRunEnded: false, IsCleaningUp: false } ? run.NetService : null;
    }

    internal static void CancelGuestRecovery(EasyTierHudEndpoint? endpoint)
    {
        if (endpoint is null || !ReferenceEquals(endpoint, _endpoint) || !ShowCancel ||
            _active is not NetClientGameService client || !ReferenceEquals(client, ActiveRunService()) ||
            !client.IsConnected || client.HostNetId == 0) return;

        // Equipping the button doesn't lock the player into leaving; check the newest
        // validated round trip at click time, which may have arrived since the HUD tick.
        var heartbeat = client.GetStatsForPeer(client.HostNetId)?.LastReceivedTime;
        if (!GuestWait.CanCancel(Now, heartbeat is ulong received ? (long)received : null)) return;
        EasyTierSession.CancelGuestRecovery(client, endpoint);
    }

    private static void TickCore()
    {
        var service = ActiveRunService();
        // A Quick SL hold belongs to intentional teardown, not a transient lost route.
        var endpoint = service is { IsConnected: true } ? EasyTierSession.GetRecoveryEndpointForService(service) : null;
        if (endpoint is null || service is not (NetClientGameService or NetHostGameService))
        {
            Clear();
            return;
        }

        long now = Now;
        if (!ReferenceEquals(_active, service) || !ReferenceEquals(_endpoint, endpoint))
        {
            Clear();
            _active = service;
            _endpoint = endpoint;
            _terminalUntil = 0;
            EasyTierDiagnostics.RecoveryEvent(endpoint, "monitor_armed");
            EasyTierDiagnostics.RecoverySnapshot(endpoint);
        }

        // The native host already allows 20 s. Never replace it with a shorter timeout.
        if (endpoint.RecoveryGrace && service is NetClientGameService client && !_extensionTried
            && !service.IsGameLoading)
            TryExtendGuest(client, endpoint);

        int waiting = 0;
        bool recovered = false, peerDropped = false;
        if (service is NetClientGameService guest)
        {
            if (ActiveGuestGrace && !GuestWait.ShouldCheck(now)) return;
            if (guest.HostNetId != 0) Sample(guest.HostNetId);
            if (ActiveGuestGrace) GuestWait.SetWaiting(waiting != 0, now);
        }
        else if (service is NetHostGameService host)
        {
            ActivePeerIds.Clear();
            foreach (var peer in host.ConnectedPeers)
            {
                if (!peer.readyForBroadcasting) continue;
                ActivePeerIds.Add(peer.peerId);
                Sample(peer.peerId);
            }

            // Keep a single game's prior peer state from escaping to a kicked/replaced peer.
            if (Peers.Count > 0)
            {
                DroppedPeerIds.Clear();
                foreach (ulong id in Peers.Keys)
                {
                    if (!ActivePeerIds.Contains(id)) DroppedPeerIds.Add(id);
                }
                foreach (ulong id in DroppedPeerIds)
                {
                    var previous = Peers[id];
                    if (previous.Waiting)
                    {
                        peerDropped = true;
                        EasyTierDiagnostics.RecoveryEvent(endpoint, $"peer_disconnected last_game_packet_age_ms={previous.GamePacketAge(now)}");
                    }
                    Peers.Remove(id);
                }
                DroppedPeerIds.Clear();
            }
        }

        if (waiting != 0)
        {
            _recoveredUntil = 0;
            if (now >= _sampleAfter && EasyTierDiagnostics.RecoverySnapshot(endpoint))
                _sampleAfter = now + 2500;
        }
        else if (_waiting != 0 && recovered && !peerDropped)
        {
            _recoveredUntil = now + EasyTierRunRecoveryState.RecoveredNoticeMs;
            EasyTierDiagnostics.RecoverySnapshot(endpoint);
        }
        _waiting = waiting;

        void Sample(ulong id)
        {
            var stats = service.GetStatsForPeer(id);
            if (stats is null) return;
            if (!Peers.TryGetValue(id, out var state))
                Peers[id] = state = new(now);
            var (change, silence) = state.Sample(now, stats.LastReceivedTime is ulong received ? (long)received : null);
            if (state.Waiting) waiting++;
            if (change != EasyTierRunRecoveryState.Change.None)
            {
                recovered |= change == EasyTierRunRecoveryState.Change.Recovered;
                EasyTierDiagnostics.RecoveryEvent(endpoint,
                    $"{(state.Waiting ? "waiting" : "recovered")} heartbeat_gap_ms={silence} last_game_packet_age_ms={state.GamePacketAge(now)}");
            }
        }
    }

    private static void TryExtendGuest(NetClientGameService service, EasyTierHudEndpoint endpoint)
    {
        if (!_supportedGuestShape)
        {
            _extensionTried = true;
            EasyTierDiagnostics.RecoveryEvent(endpoint, "guest_grace_unavailable");
            return;
        }
        try
        {
            if (service.NetClient is ENetClient native && GuestPeer?.GetValue(native) is ENetPacketPeer peer
                && GodotObject.IsInstanceValid(peer))
            {
                if (peer.GetState() == ENetPacketPeer.PeerState.Connected)
                {
                    peer.SetTimeout(EasyTierRunRecoveryState.GuestTimeoutLimit,
                        EasyTierRunRecoveryState.GuestTimeoutMinMs, EasyTierRunRecoveryState.GuestTimeoutMaxMs);
                    _extended = peer;
                    _extensionTried = true;
                    EasyTierDiagnostics.RecoveryEvent(endpoint, "guest_grace_applied min_ms=15000 max_ms=30000");
                    return;
                }
                if (++_extensionRetries < 8) return;
            }
        }
        catch { /* A future beta with incompatible internals falls back to native behavior. */ }
        _extensionTried = true;
        EasyTierDiagnostics.RecoveryEvent(endpoint, "guest_grace_unavailable");
    }

    internal static void Clear()
    {
        if (_extended is { } peer)
        {
            try
            {
                if (GodotObject.IsInstanceValid(peer) && peer.GetState() == ENetPacketPeer.PeerState.Connected)
                    peer.SetTimeout(EasyTierRunRecoveryState.GuestTimeoutLimit,
                        EasyTierRunRecoveryState.NativeGuestTimeoutMinMs, EasyTierRunRecoveryState.GuestTimeoutMaxMs);
            }
            catch { /* Disconnect/loading also makes native peer resources invalid. */ }
        }
        _active = null;
        _endpoint = null;
        _extended = null;
        _extensionTried = false;
        _extensionRetries = 0;
        _waiting = 0;
        _sampleAfter = _recoveredUntil = 0;
        GuestWait.Clear();
        Peers.Clear();
        ActivePeerIds.Clear();
        DroppedPeerIds.Clear();
    }
}
