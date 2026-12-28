using MegaCrit.Sts2.Core.Multiplayer;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MegaCrit.Sts2.Core.Platform.Steam;
using Steamworks;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Game;

using MegaCrit.Sts2.Core.Runs;

namespace Sts2LanConnect.Scripts;

internal static class EasyTierSession
{
    private static readonly object Gate = new();
    private static readonly Dictionary<ulong,(uint Target, ManagedProof.ManagedDirectRendezvous Pair,long Started)> DirectPairs = new();

    private static readonly Dictionary<ulong, ManagedProof.DirectRetry> Retries = new();
    private static long _addressChanged;
    private static long _lastNetworkChange = -12000;
    private static bool _watchingNetwork;
    private static void AddressChanged(object? sender, EventArgs args) =>
        Interlocked.Exchange(ref _addressChanged, Environment.TickCount64);

    private static MessageHandlerDelegate<ManagedProof.ManagedDirectControl>? _directHandler;

    private static void ClearDirectPairs()
    {
        foreach(var entry in DirectPairs.Values) entry.Pair.Dispose();
        DirectPairs.Clear();
        Retries.Clear();
        _lastNetworkChange = -12000;
        if (_watchingNetwork)
        {
            NetworkChange.NetworkAddressChanged -= AddressChanged;
            _watchingNetwork = false;
        }
        Interlocked.Exchange(ref _addressChanged, 0);
    }

    internal static void TickDirectConnections()
    {
        lock(Gate)
        {
            if (Lifecycle.Phase != SessionPhase.Active || _process is not { } transport) return;
            long now = Environment.TickCount64;
            long changed = Interlocked.Read(ref _addressChanged);
            if (changed != 0 && now - changed >= 1500 &&
                Interlocked.CompareExchange(ref _addressChanged, 0, changed) == changed)
            {
                _lastNetworkChange = now;
                if (transport.Bond is { } active)
                {
                    active.RecheckCandidates();
                    foreach (var link in active.Links) link.Peer.NetworkChanged(changed);
                }
                else transport.Peer?.NetworkChanged(changed);
                foreach (var retry in Retries.Values) retry.NetworkChanged(now);
            }
            if (!transport.DirectEnabled || transport.Bond is not { } bond ||
                _hudEndpoint is not {} hud || _hudService is not {IsConnected:true} service) return;
#if STS2_DIRECT_LAB
            if (ManagedProof.ManagedStun.FixtureServer is null) return; // no public egress in lab builds
#endif
            var peers = service is NetHostGameService host
                ? host.ConnectedPeers.Where(p=>p.readyForBroadcasting && !SpectatorSession.IsHostSpectator(p.peerId)).Select(p=>p.peerId).Take(15).ToArray()
                : service is NetClientGameService {HostNetId:not 0} guest && !SpectatorSession.IsBusy ? new[]{guest.HostNetId} : [];
            foreach (ulong id in Retries.Keys.Where(id => !peers.Contains(id)).ToArray()) Retries.Remove(id);
            foreach(ulong id in DirectPairs.Keys.Where(id=>!peers.Contains(id)).ToArray())
            {
                DirectPairs[id].Pair.Dispose();DirectPairs.Remove(id);
            }
            foreach(ulong id in peers)
            {
                if(!DirectPairs.TryGetValue(id,out var entry))
                {
                    Retries.TryGetValue(id, out var waiting);
                    // Hosts must always be ready to receive a new guest hello.
                    if (service is NetClientGameService && waiting is not null && now < waiting.Due) continue;
                    uint target=bond.ResolveDirectTarget(EasyTierHudRoster.DirectToken(hud,id));
                    if(target==0 || DirectPairs.Values.Any(pair=>pair.Target==target)) continue;
                    var pair=new ManagedProof.ManagedDirectRendezvous(service,bond,id,target,waiting?.Failures ?? 0)
                        { ExperimentalDirect = transport.ExperimentalDirect };
                    DirectPairs[id]=entry=(target,pair,now);
                    bond.NoteStage(target,pair.Progress,begin:true);
                }
                if (entry.Pair.Revoked) { bond.NoteStage(entry.Target,entry.Pair.Progress); continue; }
                entry.Pair.Tick();
                bond.NoteStage(entry.Target,entry.Pair.Progress);
                bond.ObserveDirect(entry.Target);
                if (bond.IsDirectReady(entry.Target))
                {
                    Retries.Remove(id);
                    continue;
                }
                if (!entry.Pair.Failed) continue;
                string failure=entry.Pair.Progress;
                entry.Pair.Dispose();
                DirectPairs.Remove(id);
                if (!Retries.TryGetValue(id, out var retry)) Retries[id] = retry = new();
                retry.Failed(now, Random.Shared.Next(1501),entry.Pair.Negotiated && !bond.ProbePressure(entry.Target) ? now-entry.Started : 0);
                if (now - _lastNetworkChange < 12000) retry.NetworkChanged(now);
                if (service is NetClientGameService) bond.NoteStage(entry.Target,failure,retry.Due);
            }
        }
    }

    private static TransportSession? _process;
    private static (string Name, ManagedProof.AdaptiveAvailability State)? _guestAvailability;

    private static ManagedProof.AdaptiveAvailability GuestAvailability(EasyTierRoom room)
    {
        lock (Gate)
        {
            if (_guestAvailability is { } current && current.Name == room.Name) return current.State;
            var state = new ManagedProof.AdaptiveAvailability();
            _guestAvailability = (room.Name, state);
            return state;
        }
    }
    private static EasyTierHudEndpoint? _hudEndpoint;
    private static INetGameService? _hudService;
    private static Action<NetErrorInfo>? _onDisconnected;
    private static readonly SessionLifecycle<Lease> Lifecycle = new();
    private static Lease? _lease => Lifecycle.Owner;
    private static CancellationTokenSource? _startup;
    private const long QuickHoldMs = 20_000;
    private const long GuestLobbyQuitDrainMs = 750;
    private static long _guestLobbyQuitDrainUntil;
    private sealed class QuickHold(Lease lease, INetGameService service)
    {
        internal readonly Lease Lease = lease;
        internal readonly INetGameService Service = service;
        internal long Deadline = Environment.TickCount64 + QuickHoldMs;
        internal bool Expired(long now) => now >= Deadline;
    }
    private static QuickHold? _quickHold;
    internal sealed class Lease(ushort port, EasyTierRoom room, bool host)
    {
        internal ushort ForwardPort { get; } = port;
        internal ushort Port => EnetPath?.Port ?? ForwardPort;
        internal EasyTierEnetMtu? EnetPath { get; set; }
        internal EasyTierRoom Room { get; } = room;
        internal bool Host { get; } = host;
        internal EasyTierDiagnostics.Attempt? Diagnostic { get; set; }
        internal EasyTierConnectProgress.Operation? Progress { get; set; }
    }

    internal static bool IsRunning
    {
        get
        {
            lock (Gate) return _lease is not null;
        }
    }

    internal static ManagedProof.BondTransport? DiagnosticsBond
    {
        get { lock (Gate) return _process is { HasExited: false } ? _process.Bond : null; }
    }

    internal static EasyTierHudEndpoint? GetHudEndpoint()
    {
        lock (Gate) return _process is not null && !_process.HasExited ? _hudEndpoint : null;
    }

    // A client service remains IsConnected=false past transport ACK, until native version checks finish.
    internal static void AttachGameService(Lease lease, INetGameService service)
    {
        lock (Gate)
        {
            EnsureCurrent(lease);
            if (_hudService is not null || !Lifecycle.Move(lease,
                    service.IsConnected ? SessionPhase.Active : SessionPhase.Handshake))
                throw new InvalidOperationException("此远程房间已绑定游戏连接。");
            _hudService = service;
            RoomTopologySession.Attach(service);
            RunNetworkAwards.Attach(service, lease.Room);
            SteamBackupSession.Attach(service, _process?.Bond);
            InPlaceReloadSession.Attach(service);
            LanClientPolicies.Attach(service as NetClientGameService);
            if (service is NetHostGameService hosted) LanHostSendGuard.Track(hosted);
            // Register before either peer starts probing. Early hellos are retried by the
            // sender. Only a locally verified pair can process a control message.
            _directHandler = (message, sender) =>
            {
                lock (Gate)
                {
                    if (ReferenceEquals(_hudService, service) && DirectPairs.TryGetValue(sender, out var pair))
                        pair.Pair.Handle(message, sender);
                }
            };
            service.RegisterMessageHandler(_directHandler);
            if (_process is not null)
            {
                try
                {
                    NetworkChange.NetworkAddressChanged += AddressChanged;
                    _watchingNetwork = true;
                }
                catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException or SocketException)
                {
                    // Time-based recovery remains available without OS notifications.
                }
            }
            EasyTierDiagnostics.Note(lease.Diagnostic, $"game.service.attached connected={service.IsConnected}");
            _onDisconnected = reason =>
            {
                lock (Gate)
                {
                    if (!ReferenceEquals(lease, _lease) || !ReferenceEquals(service, _hudService)) return;
                    string reasonName = reason.GetReason().ToString();
                    if (EasyTierSteamInvites.Unexpected(reason)) ArmUnexpectedLoss(service);
                    EasyTierRunRecovery.ReportServiceDisconnected(service, reason);
                    EasyTierDiagnostics.Disconnected(lease.Diagnostic, reasonName, reason.SelfInitiated);
                    if (!lease.Host)
                    {
                        lease.Progress?.NoteNativeFailure(reasonName);
                        if (!Lifecycle.Stopping && Lifecycle.Phase == SessionPhase.Active &&
                            !reason.SelfInitiated && reason.GetReason() is NetError.Timeout or NetError.UnknownNetworkError &&
                            _guestAvailability is { } adaptive && adaptive.Name == lease.Room.Name)
                            adaptive.State.MarkDisconnected(Environment.TickCount64);
                        else if (reason.SelfInitiated && reason.GetReason() == NetError.Quit &&
                            _quickHold is null && _guestAvailability is { } voluntary && voluntary.Name == lease.Room.Name)
                            _guestAvailability = null;
                    }
                    if (_quickHold is { } hold && ReferenceEquals(hold.Lease, lease)
                        && ReferenceEquals(hold.Service, service) && !hold.Expired(Environment.TickCount64)
                        && reason.GetReason() == NetError.Quit && reason.SelfInitiated == lease.Host && Lifecycle.Move(lease, SessionPhase.Held))
                    {
                        hold.Deadline = Environment.TickCount64 + QuickHoldMs;
                        DetachGameService();
                        // The adapter remembers the old native client's UDP source. Replace it
                        // on attach; keep the EasyTier child, forward port and virtual route.
                        lease.EnetPath?.Dispose();
                        lease.EnetPath = null;
                        if (_process is not null) _process.SourcePort = 0;
                        EasyTierDiagnostics.Note(lease.Diagnostic, "easy.quick_reload.held");
                    }
                    else if (ShouldDrainGuestLobbyQuit(lease.Host, Lifecycle.Stopping, reason.GetReason(),
                        reason.SelfInitiated, RunManager.Instance is { IsInProgress: true }) &&
                        Lifecycle.Move(lease, SessionPhase.Draining))
                    {
                        // Native lobby cleanup flushes Quit into the loopback adapter, then
                        // raises this event synchronously before destroying ENet. Destroying
                        // the adapter/child now can drop that datagram and leave the host's
                        // native peer occupied until timeout. Keep only the old forwarding path.
                        _quickHold = null;
                        _guestLobbyQuitDrainUntil = Environment.TickCount64 + GuestLobbyQuitDrainMs;
                        // Quit may already be in the selected P2P lane's async queue.
                        // StopCore releases the lane once the same drain deadline expires.
                        DetachGameService(drainDirect:true);
                        EasyTierDiagnostics.Note(lease.Diagnostic, "easy.guest_lobby_quit.draining");
                    }
                    else StopCore();
                }
            };
            service.Disconnected += _onDisconnected;
        }
    }

    internal static bool AwardsQuickReloadHeld { get { lock (Gate) return _quickHold is not null; } }

    internal static bool ShouldDrainGuestLobbyQuit(bool host, bool stopping, NetError reason,
        bool selfInitiated, bool runInProgress) =>
        !host && !stopping && reason == NetError.Quit && selfInitiated && !runInProgress;

    internal static bool TryArmQuickReload(INetGameService service, EasyTierRoom room)
    {
        lock (Gate)
        {
            if (_lease is not { } lease || !ReferenceEquals(lease.Room, room)
                || !ReferenceEquals(service, _hudService) || !service.IsConnected
                || _process is not { HasExited: false } || Lifecycle.Stopping) return false;
            // Native validation can finish between two lifecycle ticks.
            if (Lifecycle.Phase == SessionPhase.Handshake) Lifecycle.Move(lease, SessionPhase.Active);
            if (Lifecycle.Phase != SessionPhase.Active) return false;
            _quickHold = new QuickHold(lease, service);
            return true;
        }
    }

    internal static void CancelQuickReload(INetGameService service, EasyTierRoom room)
    {
        lock (Gate)
        {
            if (_quickHold is not { } hold || !ReferenceEquals(hold.Service, service)
                || !ReferenceEquals(hold.Lease.Room, room)) return;
            _quickHold = null;
            if (Lifecycle.Phase == SessionPhase.Held && ReferenceEquals(hold.Lease, _lease)) StopCore();
        }
    }

    internal static bool CanStartQuickReload(EasyTierRoom room, bool host)
    {
        lock (Gate)
            return _process is null or { HasExited: true } || MatchesDetached(room, host);
    }

    private static bool MatchesDetached(EasyTierRoom room, bool host) =>
        Lifecycle.Phase == SessionPhase.Held && _hudService is null && _process is { HasExited: false } &&
        _quickHold is { } hold && !hold.Expired(Environment.TickCount64) &&
        ReferenceEquals(hold.Lease, _lease) && ReferenceEquals(room, hold.Lease.Room) && host == hold.Lease.Host;

    private static Lease? AdoptQuickReload(EasyTierRoom room, bool host)
    {
        lock (Gate)
        {
            if (Lifecycle.Phase == SessionPhase.Held && _quickHold is { } hold && hold.Expired(Environment.TickCount64)) StopCore();
            if (!MatchesDetached(room, host)) return null;
            Lease previous = _lease!;
            var fresh = new Lease(previous.ForwardPort, room, host) { Diagnostic = previous.Diagnostic };
            try
            {
                if (!host) { fresh.EnetPath = new EasyTierEnetMtu(fresh.ForwardPort); _process!.SourcePort = fresh.EnetPath.Port; }
            }
            catch (SocketException)
            {
                StopCore();
                return null;
            }
            _quickHold = null;
            if (!Lifecycle.Adopt(previous, fresh)) throw new InvalidOperationException("快速重载会话已失效。");
            // A fresh lease fences any asynchronous Stop(oldLease) from killing the surviving core.
            _process?.Bond?.ResumeExpansion();
            EasyTierDiagnostics.Note(fresh.Diagnostic, "easy.quick_reload.reused");
            if (!host) LanQuickReloadProgress.NoteGuestRoute(room, localReady: true, enteringHandshake: true);
            return fresh;
        }
    }

    private static void DetachGameService(bool drainDirect=false)
    {
        if (_hudService is not null && _directHandler is not null)
            _hudService.UnregisterMessageHandler(_directHandler);
        _directHandler = null;
        if (!drainDirect) ClearDirectPairs();
        if (_hudService is not null && _onDisconnected is not null)
            _hudService.Disconnected -= _onDisconnected;
        RoomTopologySession.Attach(null);
        RunNetworkAwards.Attach(null, null);
        InPlaceReloadSession.Attach(null);
        LanClientPolicies.Attach(null);
        if (drainDirect) SteamBackupSession.DrainGuestQuit();
        else SteamBackupSession.Attach(null, null);
        _hudService = null;
        _onDisconnected = null;
    }

    internal static void EnsureCurrent(Lease lease)
    {
        lock (Gate)
        {
            if (!ReferenceEquals(_lease, lease) || Lifecycle.Stopping)
                throw new OperationCanceledException("远程联机已取消。");
            if (_process is null || _process.HasExited)
                throw new InvalidOperationException("远程联机传输已停止。");
            if (lease.EnetPath is { IsRunning: false })
                throw new InvalidOperationException("EasyTier 本地 ENet 转发已退出。");
        }
    }

    internal static void ObserveNativeGuest(object service, bool versionValidated)
    {
        lock (Gate)
        {
            if (_lease is not { Host: false } guest || !ReferenceEquals(_hudService, service)) return;
            guest.Progress?.AdvanceGuest(versionValidated ? EasyTierConnectProgress.Stage.GuestRoster
                : EasyTierConnectProgress.Stage.GuestVersion);
            if (versionValidated) LanQuickReloadProgress.NoteGuestRoster(guest.Room);
        }
    }

    private static void ArmUnexpectedLoss(INetGameService service)
    {
        if (_lease is { Host: false } joined && !Lifecycle.Stopping && Lifecycle.Phase == SessionPhase.Active &&
            _quickHold is null && _hudEndpoint?.RecoveryGrace == true)
            EasyTierSteamInvites.ArmRecovery(service, joined.Room);
    }

    internal static void TickLifecycle()
    {
        INetGameService? serviceToDisconnect = null;
        lock (Gate)
        {
            if (_process is null) return;
            if (_quickHold is { } hold && hold.Expired(Environment.TickCount64))
            {
                _quickHold = null;
                if (Lifecycle.Phase == SessionPhase.Held) { StopCore(); return; }
            }
            if ((_hudEndpoint is not null && _process.HasExited) || _lease?.EnetPath is { IsRunning: false })
            {
                serviceToDisconnect = _hudService;
                if (serviceToDisconnect is { IsConnected: true }) ArmUnexpectedLoss(serviceToDisconnect);
                StopCore();
            }
            else if (Lifecycle.Stopping || (Lifecycle.Phase == SessionPhase.Draining &&
                Environment.TickCount64 >= _guestLobbyQuitDrainUntil))
            {
                StopCore();
            }
            else if (_hudService is { } service)
            {
                bool connected = service.IsConnected;
                if (Lifecycle.Phase == SessionPhase.Active && !connected)
                    StopCore();
                else if (connected && Lifecycle.Phase == SessionPhase.Handshake && Lifecycle.Move(_lease!, SessionPhase.Active))
                {
                    EasyTierDiagnostics.Note(_lease?.Diagnostic, "game.service.version_validated");
                    if (_lease is { Host: false } joined)
                    {
                        joined.Progress?.AdvanceGuest(EasyTierConnectProgress.Stage.GuestRoster);
                        LanQuickReloadProgress.NoteGuestRoster(joined.Room);
                    }
                }
            }
        }
        DisconnectGame(serviceToDisconnect);
        if (RoomTopologySession.NeedsTick)
            RoomTopologySession.Tick(GetHudGameService(), GetHudEndpoint());
    }

    internal static INetGameService? GetHudGameService()
    {
        lock (Gate)
            return _hudEndpoint is not null && _process is not null && !_process.HasExited
                ? _hudService : null;
    }

    internal static EasyTierHudEndpoint? GetHudEndpointForService(INetGameService? service)
    {
        lock (Gate)
            return service is not null && ReferenceEquals(service, _hudService) &&
                _process is not null && !_process.HasExited ? _hudEndpoint : null;
    }

    internal static EasyTierHudEndpoint? GetRecoveryEndpointForService(INetGameService service)
    {
        lock (Gate)
            return ReferenceEquals(service, _hudService) && _process is { HasExited: false } && !Lifecycle.Stopping
                && !(_quickHold is { } hold && ReferenceEquals(service, hold.Service)
                    && !hold.Expired(Environment.TickCount64)) ? _hudEndpoint : null;
    }

    internal static EasyTierRoom? GetRoomForService(INetGameService service, bool host)
    {
        lock (Gate)
            return _lease is { } lease && lease.Host == host && ReferenceEquals(service, _hudService)
                && _process is { HasExited: false } && !Lifecycle.Stopping ? lease.Room : null;
    }

    internal static string RelayKey(Uri uri)
    {
        var key = uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0,8)).ToLowerInvariant();
    }

    internal static async Task<ManagedProof.RelayDiscovery.Endpoint[]> SelectRelays(
        IEnumerable<string> enabled, bool host, string? relayKey, CancellationToken ct)
    {
        if (!host && relayKey is null)
            throw new InvalidOperationException("此房间码未包含中继标识。请向房主索取新版房间码。");
        var entries=enabled.ToArray();
        var relays=await ManagedProof.RelayDiscovery.ResolveFiltered(entries,ct,EasyTierPeerCatalog.DiscoveryFilter(entries,[]));
        ct.ThrowIfCancellationRequested();
        if (!host)
        {
            var matching=relays.FirstOrDefault(r=>RelayKey(r.Uri)==relayKey);
            if (matching is null) throw new InvalidOperationException("本机启用的节点中未找到房主选用的中继。请检查节点订阅或向房主索取当前房间码。");
            return [matching];
        }
        if (relays.Length==0) throw new EasyTierNodesNotConfiguredException();
        return relays.OrderByDescending(r=>RelayKey(r.Uri)==relayKey).ToArray();
    }

    internal static async Task<Lease> StartAsync(EasyTierRoom room, bool host, bool quickReload = false,
        EasyTierConnectProgress.Operation? progress = null)
    {
        CancellationToken token = progress?.Token ?? CancellationToken.None;
        token.ThrowIfCancellationRequested();
        if (quickReload && AdoptQuickReload(room, host) is { } held) return held;
        var selection = EasyTierPeerCatalog.LoadCurrent();
        ushort port = host ? LanConnectConstants.DefaultPort : ReserveUdpPort();
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
        token = startup.Token;
        var lease = new Lease(port, room, host) { Progress = progress };
        lock (Gate)
        {
            if (_process is { HasExited: true }) StopCore();
            if (!Lifecycle.Begin(lease)) throw new InvalidOperationException("已有远程联机网络。");
            _startup = startup;
            lease.Diagnostic = EasyTierDiagnostics.Begin(host);
        }
        var stats = host ? Hosting : Joining;
        long began = Environment.TickCount64;
        try
        {
            if (!host) progress?.AdvanceGuest(EasyTierConnectProgress.Stage.GuestRelays);
            var filter=EasyTierPeerCatalog.DiscoveryFilter(selection.Enabled,selection.Custom);
            var sources=ManagedProof.RelayPool.Sources(selection,room.RelayKeys,RelayKey);
            var resolved = (await ManagedProof.RelayDiscovery.ResolveFiltered(sources,token,filter))
                .DistinctBy(e => RelayKey(e.Uri)).ToArray();
            token.ThrowIfCancellationRequested();
            bool reuse = room.RelayKey is not null;
            ManagedProof.RelayDiscovery.Endpoint[] candidates;
            string[] keys;
            void PoolLog(string line)=>EasyTierDiagnostics.Note(lease.Diagnostic,line);
            if (host && !reuse)
            {
                if (resolved.Length == 0) throw new EasyTierNodesNotConfiguredException();
                candidates = await ManagedProof.RelayPool.Pick(resolved,selection,false,token,PoolLog);
                keys = candidates.Select(r => RelayKey(r.Uri)).ToArray();
                // Retain bounded input framing, not a truncated per-room relay list.
                if (86 + 17 * keys.Length > EasyTierRoom.MaxPastedCodeLength)
                    throw new InvalidOperationException("节点列表太大，无法生成完整房间码。");
            }
            else
            {
                if (!reuse) throw new InvalidOperationException("请向房主索取新版房间码。");
                keys = room.RelayKeys;
                var laneByKey = keys.Select((key, i) => (key, i)).ToDictionary(x => x.key, x => x.i);
                candidates = resolved.Where(e => laneByKey.ContainsKey(RelayKey(e.Uri)))
                    .OrderBy(e => laneByKey[RelayKey(e.Uri)]).ToArray();
                if (candidates.Length == 0) throw new InvalidOperationException(host
                    ? "旧房间码的中继不在本机当前节点列表。请恢复原节点，或选择更新房间码后重开续局；游戏存档不受影响。"
                    : "当前节点列表没有匹配这个房间码的中继。请核对双方节点设置，或向房主索取新房间码。");
            }
            if(reuse)
                candidates=await ManagedProof.RelayPool.Pick(candidates,selection,true,token,PoolLog);
            PoolLog($"relay.pool.mode automatic={selection.AutoManage} sources={selection.Enabled.Length} queried={sources.Length} resolved={resolved.Length} active_slots={candidates.Length} room_keys={keys.Length} reuse={reuse}");
            token.ThrowIfCancellationRequested();
            bool useNewSingle = keys.Length == 1 && (room.BondSingle || host && !reuse);
            bool bond = keys.Length > 1 || useNewSingle;
            var links = candidates.Select(r => (Lane: Array.IndexOf(keys, RelayKey(r.Uri)),
                Key: RelayKey(r.Uri), Endpoint: r)).ToArray();
            int initialCount=links.Length;
            if(selection.AutoManage && bond)
            {
                // Direct entries skipped during fast join remain available locally.
                // Never fetch discovery URLs supplied by another member.
                var local=resolved.Concat(selection.Enabled.Select(s=>new Uri(s))
                    .Where(u=>ManagedProof.RelayDiscovery.Direct(u,true))
                    .Select(u=>new ManagedProof.RelayDiscovery.Endpoint(u,false)));
                links=ManagedProof.Expansion.Extend(links,room.Name,keys,local,RelayKey);
                PoolLog($"relay.pool.dynamic base={initialCount} standby={links.Length-initialCount}");
            }
            var managed = new TransportSession(room,host,host?ManagedProof.LoopbackTransport.HostIp:0,port,
                links,bond,selection.RedundantGamePackets,selection.EffectiveMode,message =>
            {
                if (!host && message.StartsWith("handshake relay=", StringComparison.Ordinal))
                    progress?.AdvanceGuest(EasyTierConnectProgress.Stage.GuestRoute);
                if (message.StartsWith("P2P · ",StringComparison.Ordinal))
                    Log.Info("SpireLink "+message);
                if (message.StartsWith("direct.",StringComparison.Ordinal) ||
                    message.StartsWith("relay.",StringComparison.Ordinal) ||
                    message.StartsWith("managed.relay.",StringComparison.Ordinal) ||
                    message.StartsWith("route.",StringComparison.Ordinal) ||
                    message.StartsWith("P2P · ",StringComparison.Ordinal))
                    EasyTierDiagnostics.Note(lease.Diagnostic,message);
            },selection.DirectEnabled,selection.EffectivePackets switch
            {
                ManagedProof.PacketPolicy.Single => ManagedProof.PacketPolicy.Economy120,
                ManagedProof.PacketPolicy.DualPath => ManagedProof.PacketPolicy.Dual120,
                _ => selection.EffectivePackets,
            },
                !host && selection.EffectivePackets == ManagedProof.PacketPolicy.Smart ? GuestAvailability(room) : null)
                { ExperimentalDirect = selection.ExperimentalDirect, InitialLinks = selection.AutoManage && bond ? initialCount : 0 };
            Task starting;
            bool assigned = false;
            try
            {
                lock (Gate)
                {
                    token.ThrowIfCancellationRequested();
                    if (!Lifecycle.Move(lease, SessionPhase.Starting)) throw new OperationCanceledException();
                    _process = managed;
                    assigned = true;
                    starting = managed.Start(token);
                }
            }
            catch
            {
                if (!assigned) managed.Stop();
                throw;
            }
            await starting;
            lock(Gate)
            {
                token.ThrowIfCancellationRequested();
                EnsureCurrent(lease);
                if (!Lifecycle.Move(lease, SessionPhase.Ready)) throw new OperationCanceledException();
                _startup = null;
                if (host)
                {
                    room.RelayKey=keys[0]; room.BackupKey=keys.ElementAtOrDefault(1); room.BondSingle=useNewSingle;
                    room.ExtraKeys=keys.Length>2?string.Join(".",keys.Skip(2)):null;
                }
                var steamId=SafeLocalSteamId();
                EasyTierHudEndpoint ep = null!;
                ep = new EasyTierHudEndpoint(0,"",managed.Token,SafeMachineName(),steamId,candidates.Length,selection.EffectiveMode == ManagedProof.RoutingMode.LowLatency,selection.RecoveryGrace)
                    {
                        EnabledSourceCount = selection.Enabled.Length,
                        ResolvedRelayCount = resolved.Length,
                        RoomRelayCount = keys.Length,
                        ManagedSnapshot = () => managed.Snapshot(ep)
                    };
                _hudEndpoint = ep;
                if (!host)
                {
                    lease.EnetPath = new EasyTierEnetMtu(port);
                    managed.SourcePort = lease.EnetPath.Port;
                }
                if (lease.Diagnostic is { } attempt)
                {
                    EasyTierDiagnostics.Attach(attempt, ep);
                    EasyTierDiagnostics.Note(attempt, "easy.ready");
                    if (host) EasyTierDiagnostics.ObserveHostBootstrap(attempt);
                }
                stats.Attempts++;
                stats.Ready++;
                stats.TotalMs += Environment.TickCount64 - began;
            }
            return lease;
        }
        catch
        {
            if (!token.IsCancellationRequested)
                lock (Gate) stats.Attempts++;
            Stop(lease);
            throw;
        }
    }

    internal static void Stop()
    {
        lock (Gate) StopCore();
    }

    // Async setup from a previous session can only clean up the process it owns.
    internal static void Stop(Lease? lease)
    {
        if (lease is null) return;
        lock (Gate)
            if (ReferenceEquals(_lease, lease))
                StopCore();
    }

    private static ulong SafeLocalSteamId()
    {
        if (!SteamInitializer.Initialized) return 0UL;
        try { return SteamUser.GetSteamID().m_SteamID; }
        catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException
            or EntryPointNotFoundException or TypeInitializationException) { return 0UL; }
    }

    private static string SafeMachineName()
    {
        try { return EasyTierHudIdentity.Clean(Environment.MachineName, 55); }
        catch (InvalidOperationException) { return string.Empty; }
    }

    internal static bool CancelGuestRecovery(INetGameService expectedService, EasyTierHudEndpoint expectedEndpoint)
    {
        Lease lease;
        lock (Gate)
        {
            if (_lease is not { Host: false } current || !expectedEndpoint.RecoveryGrace ||
                !ReferenceEquals(expectedService, _hudService) ||
                !ReferenceEquals(expectedEndpoint, GetRecoveryEndpointForService(expectedService)) ||
                !expectedService.IsConnected) return false;
            lease = current;
            if (!Lifecycle.Stop(current)) return false;
            EasyTierDiagnostics.Note(lease.Diagnostic, "game.recovery.cancelled_by_guest");
        }
        return DisconnectAndStop(lease);
    }

    internal static bool DisconnectAndStop(Lease? expected = null)
    {
        Lease? lease;
        INetGameService? service;
        lock (Gate)
        {
            lease = _lease;
            if (lease is null || (expected is not null && !ReferenceEquals(expected, lease))) return false;
            service = _hudService;
            Lifecycle.Stop(lease);
        }

        // Give the game a chance to perform its own ENet disconnect first. Its event may stop
        // the process synchronously; Stop(lease) below remains safe in either case.
        DisconnectGame(service);
        Stop(lease);
        lock (Gate) return !ReferenceEquals(_lease, lease);
    }

    private static void DisconnectGame(INetGameService? service)
    {
        try { if (service?.IsConnected == true) service.Disconnect(NetError.Quit, now: true); }
        catch (Exception ex) { Log.Warn($"sts2_lan_connect disconnect failed: {ex.GetType().Name}"); }
    }

    // Process-local counters only. No room IDs, contacts, addresses or external telemetry.
    private sealed class StartupStats
    {
        internal long Attempts, Ready, TotalMs;
        internal string Summary(string label) => $"{label} {Ready}/{Attempts} 次"
            + (Ready > 0 ? $" · 平均 {TotalMs / Ready} ms" : "");
    }
    private static readonly StartupStats Hosting = new(), Joining = new();
    private static long heartbeatGaps, heartbeatRecoveries, lastGapMs;

    // A guest keeps the same host target while its rendezvous is between retries.
    private static uint PressureTarget(ulong id)
    {
        if (DirectPairs.TryGetValue(id, out var pair)) return pair.Target;
        return Retries.ContainsKey(id) && _hudService is NetClientGameService client && client.HostNetId == id
            ? ManagedProof.LoopbackTransport.HostIp : 0;
    }

    internal static void ObservePressure(INetGameService service, ulong id, bool high)
    {
        lock (Gate)
        {
            if (!ReferenceEquals(_hudService, service)) return;
            uint target = PressureTarget(id);
            if (target != 0) _process?.Bond?.ObservePressure(target, high);
        }
    }

    internal static void HeartbeatChange(bool waiting, long gapMs, ulong id)
    {
        lock (Gate)
        {
            if (waiting)
            {
                heartbeatGaps++;
                uint target = PressureTarget(id);
                if (target != 0) _process?.Bond?.ReduceProbes(target);
            }
            else { heartbeatRecoveries++; lastGapMs = gapMs; }
        }
    }

    internal static string LocalStatistics()
    {
        lock (Gate)
            return "本次游戏网络就绪（不含取消和快速复用） · " + Hosting.Summary("建房") + " · " + Joining.Summary("加入")
                + $"\n游戏心跳恢复 {heartbeatRecoveries}/{heartbeatGaps} 次"
                + (heartbeatRecoveries == 0 ? "" : $" · 上次间隔 {lastGapMs} ms");
    }

    private static ManagedProof.RouteHistory.Snapshot[] _lastHistory = [];
    internal static ManagedProof.RouteHistory.Snapshot[] ReportHistory()
    {
        lock (Gate) return _process is null ? _lastHistory : _process.Bond?.Histories().ToArray() ?? [];
    }

    private static void StopCore()
    {
        if (_lease is not { } lease) return;
        Lifecycle.Stop(lease);
        var startup = _startup;
        _startup = null;
        try { startup?.Cancel(); } catch (ObjectDisposedException) { }
        var transport = _process;
        try
        {
            DetachGameService();
            if (transport is not null) _lastHistory = transport.Bond?.Histories().ToArray() ?? [];
            if (lease.Diagnostic is { } attempt)
                EasyTierDiagnostics.End(attempt, transport?.Completion.IsFaulted == true ? 1 : 0);
        }
        finally
        {
            _hudEndpoint = null;
            _quickHold = null;
            _guestLobbyQuitDrainUntil = 0;
            _process = null;
            Lifecycle.Clear();
            var path = lease.EnetPath;
            lease.EnetPath = null;
            try { path?.Dispose(); }
            finally { transport?.Stop(); }
        }
    }

    private static ushort ReserveUdpPort()
    {
        using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        sock.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return (ushort)((IPEndPoint)sock.LocalEndPoint!).Port;
    }

    internal static bool UdpListenerExists(ushort port)
    {
        try
        {
            foreach (var ep in IPGlobalProperties.GetIPGlobalProperties().GetActiveUdpListeners())
                if (ep.Port == port && (ep.Address.Equals(IPAddress.Loopback) || ep.Address.Equals(IPAddress.Any)))
                    return true;
            return false;
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException)
        {
            return ProbeByBind(port);
        }
    }

    private static bool ProbeByBind(ushort port)
    {
        using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try { sock.Bind(new IPEndPoint(IPAddress.Loopback, port)); return false; }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse) { return true; }
    }
}
