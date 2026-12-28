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

// Transport timeout policy and a passive monitor for the connected EasyTier lobby or run.
internal static class EasyTierRunRecovery
{
    private static readonly Dictionary<ulong, EasyTierRunRecoveryState> Peers = new();
    private static readonly FieldInfo? GuestPeer = AccessTools.Field(typeof(ENetClient), "_peer");
    private static readonly Dictionary<ulong, ENetPacketPeer> HostPeers = new();
    private static MethodInfo? _hostConnection;
    private static FieldInfo? _hostPeer;
    private static bool _supportedHostShape;
    private static INetGameService? _active;
    private static EasyTierHudEndpoint? _endpoint;
    private static ENetPacketPeer? _extended;
    private static bool _extensionTried;
    private static bool _supportedGuestShape;
    private static bool _reportedTickIssue;
    private static long _sampleAfter;
    private static long _recoveredUntil;
    private static int _waiting;
    private static readonly EasyTierGuestRecoveryWait GuestWait = new();
    private static long _terminalUntil;

    private static bool ActiveGuestGrace => _active is NetClientGameService && _extended is not null;
    internal static string? TerminalNotice => Now < _terminalUntil
        ? "原连接已断开。可尝试「重进上次远程房间」；若无法加入，请等房主开启原存档续局。" : null;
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
            return EasyTierSteamInvites.MapRequest(_active) ?? (Now < _recoveredUntil ? "游戏连接已恢复" : null);
        }
    }

    private static long Now => (long)Time.GetTicksMsec();

    private static bool _installed;

    internal static void Install()
    {
        if (_installed) return;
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
        try { _supportedHostShape = UsesStockHostTimeout(); }
        catch { _supportedHostShape = false; }

        var harmony = new Harmony("sts2_lan_connect.run_recovery");
        var prefix = new HarmonyMethod(typeof(EasyTierRunRecovery), nameof(ObservePacket));
        var packetArgs = new[] { typeof(ulong), typeof(byte[]), typeof(NetTransferMode), typeof(int) };

        try
        {
            var clientPacket = AccessTools.DeclaredMethod(typeof(NetClientGameService), "OnPacketReceived", packetArgs);
            if (clientPacket is not null)
                harmony.Patch(clientPacket, prefix: prefix);
        }
        catch { EasyTierDiagnostics.Note(null, "game.recovery.packet_hook_unavailable"); }

        try
        {
            var hostPacket = AccessTools.DeclaredMethod(typeof(NetHostGameService), "OnPacketReceived", packetArgs);
            if (hostPacket is not null)
                harmony.Patch(hostPacket, prefix: prefix);
        }
        catch { EasyTierDiagnostics.Note(null, "game.recovery.packet_hook_unavailable"); }

        _installed = true;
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

    private static bool UsesStockHostTimeout()
    {
        _hostConnection = AccessTools.DeclaredMethod(typeof(ENetHost), "GetConnectionById", [typeof(ulong)]);
        if (_hostConnection is null || Nullable.GetUnderlyingType(_hostConnection.ReturnType) is not { } type)
            return false;
        _hostPeer = AccessTools.DeclaredField(type, "peer");
        var handshake = AccessTools.DeclaredMethod(typeof(ENetHost), "DoClientHandshake", [typeof(ENetPacketPeer)]);
        var machine = handshake?.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType;
        if (_hostPeer?.FieldType != typeof(ENetPacketPeer) || machine is null ||
            AccessTools.DeclaredMethod(machine, "MoveNext") is not { } move) return false;
        var code = PatchProcessor.GetOriginalInstructions(move);
        var indices = Enumerable.Range(0, code.Count).Where(i => code[i].operand is MethodInfo method &&
            method.DeclaringType == typeof(ENetPacketPeer) && method.Name == nameof(ENetPacketPeer.SetTimeout)).ToArray();
        return indices is [var at] && at >= 3 &&
            code[at - 3].LoadsConstant(EasyTierRunRecoveryState.NativeHostTimeoutLimit) &&
            code[at - 2].LoadsConstant(EasyTierRunRecoveryState.NativeHostTimeoutMs) &&
            code[at - 1].LoadsConstant(EasyTierRunRecoveryState.NativeHostTimeoutMs);
    }

    internal static long PacketAge(object service, ulong id, long now) =>
        ReferenceEquals(_active,service) && Peers.TryGetValue(id,out var peer) ? peer.GamePacketAge(now) : -1;

    private static void ObservePacket(object __instance, ulong __0)
    {
        if (!ReferenceEquals(_active, __instance)) return;
        EasyTierDiagnostics.PacketCall();
        if (Peers.TryGetValue(__0, out var peer)) peer.ObserveGamePacket(Now);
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
            long age = Peers.Values.Select(p => p.GamePacketAge(now)).Where(a => a >= 0).DefaultIfEmpty(-1).Min();
            bool combatWait = CombatSyncRecovery.WaitingForCombat(service);
            EasyTierDiagnostics.RecoveryEvent(endpoint, $"service_ended waiting={_waiting} last_game_packet_age_ms={age} combat_wait={combatWait}");
            if (ActiveGuestGrace && (_waiting != 0 || combatWait) && !reason.SelfInitiated &&
                ReferenceEquals(endpoint, EasyTierSession.GetRecoveryEndpointForService(service)) &&
                (reason.GetReason() is NetError.Timeout or NetError.UnknownNetworkError))
            {
                _terminalUntil = now + EasyTierGuestRecoveryWait.TerminalNoticeMs;
                EasyTierDiagnostics.RecoveryEvent(endpoint, "native_connection_lost");
            }
        }
    }

    private static INetGameService? RecoveryService()
    {
        var run = RunManager.Instance;
        if (run is { IsCleaningUp: true }) return null;
        if (run is { IsInProgress: true }) return run.HasRunEnded ? null : run.NetService;
        // A lobby can lose the native client before the relay is back. Only observe
        // an attached, version-negotiated EasyTier service, never a raw ENet handshake.
        return EasyTierSession.GetHudGameService() is { IsConnected: true } lobby ? lobby : null;
    }

    internal static void CancelGuestRecovery(EasyTierHudEndpoint? endpoint)
    {
        if (endpoint is null || !ReferenceEquals(endpoint, _endpoint) || !ShowCancel ||
            _active is not NetClientGameService client || !ReferenceEquals(client, RecoveryService()) ||
            !client.IsConnected || client.HostNetId == 0) return;

        // Equipping the button doesn't lock the player into leaving; check the newest
        // validated round trip at click time, which may have arrived since the HUD tick.
        var heartbeat = client.GetStatsForPeer(client.HostNetId)?.LastReceivedTime;
        if (!GuestWait.CanCancel(Now, heartbeat is ulong received ? (long)received : null)) return;
        EasyTierSession.CancelGuestRecovery(client, endpoint);
    }

    private static void TickCore()
    {
        var service = RecoveryService();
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

        // The native timeout continues to run even during a loading transition.
        if (endpoint.RecoveryGrace && service is NetClientGameService client && !_extensionTried)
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
            foreach (var peer in host.ConnectedPeers)
            {
                if (!peer.readyForBroadcasting || SpectatorSession.IsHostSpectator(peer.peerId)) continue;
                if (endpoint.RecoveryGrace && _supportedHostShape &&
                    (!HostPeers.TryGetValue(peer.peerId, out var current) || !Connected(current)))
                {
                    if (ApplyHostGrace(host, peer.peerId))
                        EasyTierDiagnostics.RecoveryEvent(endpoint, $"host_grace_applied {GraceLimits}");
                }
                Sample(peer.peerId);
            }
            foreach (ulong id in HostPeers.Keys)
                if (!host.ConnectedPeers.Any(p => p.peerId == id)) HostPeers.Remove(id);

            // Keep a single game's prior peer state from escaping to a kicked/replaced peer.
            if (Peers.Count > host.ConnectedPeers.Count || Peers.Keys.Any(id =>
                !host.ConnectedPeers.Any(p => p.readyForBroadcasting && !SpectatorSession.IsHostSpectator(p.peerId) && p.peerId == id)))
            {
                foreach (ulong id in Peers.Keys.Where(id => !host.ConnectedPeers.Any(p =>
                    p.readyForBroadcasting && !SpectatorSession.IsHostSpectator(p.peerId) && p.peerId == id)).ToArray())
                {
                    var previous = Peers[id];
                    if (previous.Waiting)
                    {
                        peerDropped = true;
                        EasyTierDiagnostics.RecoveryEvent(endpoint, $"peer_disconnected last_game_packet_age_ms={previous.GamePacketAge(now)}");
                    }
                    Peers.Remove(id);
                }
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
                if (change == EasyTierRunRecoveryState.Change.Recovered && endpoint.RecoveryGrace &&
                    PingAfterRecovery(id, service is NetHostGameService))
                    EasyTierDiagnostics.RecoveryEvent(endpoint, "recovery_ping_sent");
                EasyTierSession.HeartbeatChange(state.Waiting, silence, id);
                EasyTierDiagnostics.RecoveryEvent(endpoint,
                    $"{(state.Waiting ? "waiting" : "recovered")} heartbeat_gap_ms={silence} last_game_packet_age_ms={state.GamePacketAge(now)}");
            }
        }
    }

    private static bool Connected(ENetPacketPeer peer) => GodotObject.IsInstanceValid(peer) &&
        peer.GetState() == ENetPacketPeer.PeerState.Connected;

    // Heartbeats can resume while a reliable combat packet is still in
    // exponential backoff. Request one fresh transport ACK on the transition
    // back to healthy. This never replays or acknowledges game messages.
    private static bool PingAfterRecovery(ulong id, bool host)
    {
        try
        {
            var peer = host ? HostPeers.GetValueOrDefault(id) : _extended;
            if (peer is null || !Connected(peer)) return false;
            peer.Ping();
            return true;
        }
        catch (Exception) { return false; } // Peer may already be closing.
    }

    private static string GraceLimits => $"min_ms={EasyTierRunRecoveryState.GuestTimeoutMinMs} max_ms={EasyTierRunRecoveryState.GuestTimeoutMaxMs}";

    private static void Extend(ENetPacketPeer peer) =>
        peer.SetTimeout(EasyTierRunRecoveryState.GuestTimeoutLimit,
            EasyTierRunRecoveryState.GuestTimeoutMinMs, EasyTierRunRecoveryState.GuestTimeoutMaxMs);

    private static bool ApplyHostGrace(NetHostGameService host, ulong id)
    {
        if (!_supportedHostShape || host.NetHost is not ENetHost native ||
            !host.ConnectedPeers.Any(p => p.peerId == id && p.readyForBroadcasting) ||
            SpectatorSession.IsHostSpectator(id) ||
            _hostConnection!.Invoke(native, [id]) is not { } connection ||
            _hostPeer!.GetValue(connection) is not ENetPacketPeer peer || !Connected(peer)) return false;
        Extend(peer);
        HostPeers[id] = peer;
        return true;
    }

    private static bool ApplyGuestGrace(NetClientGameService service)
    {
        if (!_supportedGuestShape || service.NetClient is not ENetClient native ||
            GuestPeer?.GetValue(native) is not ENetPacketPeer peer || !Connected(peer)) return false;
        Extend(peer);
        _extended = peer;
        return true;
    }

    private static void TryExtendGuest(NetClientGameService service, EasyTierHudEndpoint endpoint)
    {
        try
        {
            if (ApplyGuestGrace(service))
            {
                _extensionTried = true;
                EasyTierDiagnostics.RecoveryEvent(endpoint, $"guest_grace_applied {GraceLimits}");
                return;
            }
            if (_supportedGuestShape && service.IsGameLoading) return;
        }
        catch { /* A future beta with incompatible internals falls back to native behavior. */ }
        _extensionTried = true;
        EasyTierDiagnostics.RecoveryEvent(endpoint, "guest_grace_unavailable");
    }

    internal static void Clear()
    {
        foreach (var hostPeer in HostPeers.Values)
        {
            try
            {
                if (Connected(hostPeer)) hostPeer.SetTimeout(EasyTierRunRecoveryState.NativeHostTimeoutLimit,
                    EasyTierRunRecoveryState.NativeHostTimeoutMs, EasyTierRunRecoveryState.NativeHostTimeoutMs);
            }
            catch { /* A transport may already have released the peer. */ }
        }
        HostPeers.Clear();
        if (_extended is { } peer)
        {
            try
            {
                if (GodotObject.IsInstanceValid(peer) && peer.GetState() == ENetPacketPeer.PeerState.Connected)
                    peer.SetTimeout(EasyTierRunRecoveryState.GuestTimeoutLimit,
                        EasyTierRunRecoveryState.NativeGuestTimeoutMinMs, EasyTierRunRecoveryState.NativeGuestTimeoutMaxMs);
            }
            catch { /* Disconnect/loading also makes native peer resources invalid. */ }
        }
        _active = null;
        _endpoint = null;
        _extended = null;
        _extensionTried = false;
        _waiting = 0;
        _sampleAfter = _recoveredUntil = 0;
        GuestWait.Clear();
        Peers.Clear();
    }
}
