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

internal sealed record EasyTierRoom(string Name, string Secret)
{
    internal const string HostIp = "10.0.0.1";
    private const string Prefix = "sts2et1";

    internal static EasyTierRoom Create() => new(
        "sts2-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant(),
        Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant());

    public override string ToString() => "EasyTier room (credentials hidden)";

    // For matching host/guest diagnostics only. Not a credential or a join token.
    internal string CheckTag() => Convert.ToHexString(
        HMACSHA256.HashData(Convert.FromHexString(Secret),
            Encoding.ASCII.GetBytes("sts2-easytier-room-check-v1:" + Name)).AsSpan(0, 5));

    internal string Encode() => $"{Prefix}.{Name}.{Secret}";

    internal const int MaxPastedCodeLength = 2048;
    private const string CodePattern = @"sts2et1\.sts2-([a-f0-9]{24})\.([a-f0-9]{48})";
    private static readonly Regex WholeCode = new(@"\A" + CodePattern + @"\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex EmbeddedCode = new(@"(?<![a-z0-9._-])" + CodePattern + @"(?![a-z0-9_-]|\.[a-z0-9._-])",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex CheckNumber = new(@"\A[0-9a-f]{10}\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    internal static EasyTierRoom Decode(string text)
    {
        if (text.Length > MaxPastedCodeLength)
            throw new InvalidOperationException("粘贴的文字太长。请只复制房主的完整房间码。");

        // Undo common chat/paste formatting without guessing or accepting
        // missing credential characters. This does not change the wire format.
        var clean = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (c is '\u200B' or '\u2060' or '\uFEFF') continue;
            clean.Append(c switch
            {
                '．' => '.', '－' => '-',
                >= '０' and <= '９' or >= 'Ａ' and <= 'Ｚ' or >= 'ａ' and <= 'ｚ' => (char)(c - 0xFEE0),
                _ => c
            });
        }

        string code = clean.ToString().Trim();
        if (code.Length == 0)
            throw new InvalidOperationException("没读到房间码。请让房主点「复制完整房间码」，再重新复制并粘贴。");
        if (CheckNumber.IsMatch(code))
            throw new InvalidOperationException("这 10 位是房间核对号，不能加入。请让房主点「复制完整房间码」，发送以 sts2et1. 开头的整串码。");

        string alone = code.Trim(' ', '\r', '\n', '\t', '`', '"', '\'', '“', '”', '‘', '’', '「', '」');
        string compact = string.Concat(alone.Where(c => !char.IsWhiteSpace(c)));
        Match match = WholeCode.Match(compact);
        if (!match.Success)
        {
            MatchCollection embedded = EmbeddedCode.Matches(code);
            if (embedded.Count > 1)
                throw new InvalidOperationException("这段文字里有多个房间码。请只粘贴房主当前发的那个。");
            if (embedded.Count == 1) match = embedded[0];
        }

        if (!match.Success)
            throw new InvalidOperationException("没识别到完整房间码。请重新复制房主发的、以 sts2et1. 开头的整串码；不要只复制房间核对号。");
        return new EasyTierRoom("sts2-" + match.Groups[1].Value.ToLowerInvariant(),
            match.Groups[2].Value.ToLowerInvariant());
    }
}

internal static class EasyTierSession
{
    private static readonly object Gate = new();
    private static Process? _process;
    private sealed class ProcessWatch { internal volatile bool Exited; }
    private static ProcessWatch? _processWatch;
    private static EasyTierHudEndpoint? _hudEndpoint;
    private static INetGameService? _hudService;
    private static Action<NetErrorInfo>? _onDisconnected;
    private static Lease? _lease;
    private static bool _connectionEstablished;
    private static bool _stopping;
    private static long _nextStopRetryAt;
    private const long QuickHoldMs = 45_000;
    private const long GuestLobbyQuitDrainMs = 750;
    private static long _guestLobbyQuitDrainUntil;
    private sealed class QuickHold(Lease lease, INetGameService service)
    {
        internal readonly Lease Lease = lease;
        internal readonly INetGameService Service = service;
        internal readonly long ArmedUntil = Environment.TickCount64 + QuickHoldMs;
        internal long DetachedUntil;
        internal bool Detached => DetachedUntil != 0;
        internal bool Expired(long now) => now >= (Detached ? DetachedUntil : ArmedUntil);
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
    private static readonly string ModDirectory =
        Path.GetDirectoryName(typeof(EasyTierSession).Assembly.Location) ?? AppContext.BaseDirectory;

    static EasyTierSession()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Stop();
    }

    private static bool IsProcessAliveFast() =>
        _process is not null && (_processWatch is not null ? !_processWatch.Exited : !_process.HasExited);

    private static bool HasProcessExited()
    {
        if (_process is null) return true;
        if (_processWatch?.Exited == true) return true;
        if (_process.HasExited)
        {
            if (_processWatch is not null) _processWatch.Exited = true;
            return true;
        }
        return false;
    }

    internal static bool IsRunning
    {
        get
        {
            lock (Gate) return IsProcessAliveFast();
        }
    }

    internal static EasyTierHudEndpoint? GetHudEndpoint()
    {
        lock (Gate) return IsProcessAliveFast() ? _hudEndpoint : null;
    }

    // A client service remains IsConnected=false past transport ACK, until native version checks finish.
    internal static void AttachGameService(Lease lease, INetGameService service)
    {
        lock (Gate)
        {
            EnsureCurrent(lease);
            if (_hudService is not null)
                throw new InvalidOperationException("此远程房间已绑定游戏连接。");
            _hudService = service;
            _connectionEstablished = service.IsConnected;
            EasyTierDiagnostics.Note(lease.Diagnostic, $"game.service.attached connected={service.IsConnected}");
            _onDisconnected = reason =>
            {
                lock (Gate)
                {
                    if (!ReferenceEquals(lease, _lease) || !ReferenceEquals(service, _hudService)) return;
                    string reasonName = reason.GetReason().ToString();
                    EasyTierRunRecovery.ReportServiceDisconnected(service, reason);
                    EasyTierDiagnostics.Disconnected(lease.Diagnostic, reasonName, reason.SelfInitiated);
                    if (!lease.Host) lease.Progress?.NoteNativeFailure(reasonName);
                    if (!_stopping && _quickHold is { Detached: false } hold && ReferenceEquals(hold.Lease, lease)
                        && ReferenceEquals(hold.Service, service) && !hold.Expired(Environment.TickCount64)
                        && reason.GetReason() == NetError.Quit && reason.SelfInitiated == lease.Host)
                    {
                        hold.DetachedUntil = Environment.TickCount64 + QuickHoldMs;
                        DetachGameService();
                        // The adapter remembers the old native client's UDP source. Replace it
                        // on attach; keep the EasyTier child, forward port and virtual route.
                        lease.EnetPath?.Dispose();
                        lease.EnetPath = null;
                        EasyTierDiagnostics.Note(lease.Diagnostic, "easy.quick_reload.held");
                    }
                    else if (ShouldDrainGuestLobbyQuit(lease.Host, _stopping, reason.GetReason(),
                        reason.SelfInitiated, RunManager.Instance is { IsInProgress: true }))
                    {
                        // Native lobby cleanup flushes Quit into the loopback adapter, then
                        // raises this event synchronously before destroying ENet. Destroying
                        // the adapter/child now can drop that datagram and leave the host's
                        // native peer occupied until timeout. Keep only the old forwarding path.
                        _guestLobbyQuitDrainUntil = Environment.TickCount64 + GuestLobbyQuitDrainMs;
                        DetachGameService();
                        EasyTierDiagnostics.Note(lease.Diagnostic, "easy.guest_lobby_quit.draining");
                    }
                    else StopCore();
                }
            };
            service.Disconnected += _onDisconnected;
        }
    }

    internal static bool ShouldDrainGuestLobbyQuit(bool host, bool stopping, NetError reason,
        bool selfInitiated, bool runInProgress) =>
        !host && !stopping && reason == NetError.Quit && selfInitiated && !runInProgress;

    internal static bool TryArmQuickReload(INetGameService service, EasyTierRoom room)
    {
        lock (Gate)
        {
            if (_lease is not { } lease || !ReferenceEquals(lease.Room, room)
                || !ReferenceEquals(service, _hudService) || !service.IsConnected
                || HasProcessExited() || _stopping) return false;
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
            if (hold.Detached && ReferenceEquals(hold.Lease, _lease)) StopCore();
        }
    }

    internal static bool CanStartQuickReload(EasyTierRoom room, bool host)
    {
        lock (Gate)
            return !IsProcessAliveFast() || MatchesDetached(room, host);
    }

    private static bool MatchesDetached(EasyTierRoom room, bool host) =>
        !_stopping && _hudService is null && IsProcessAliveFast() &&
        _quickHold is { Detached: true } hold && !hold.Expired(Environment.TickCount64) &&
        ReferenceEquals(hold.Lease, _lease) && ReferenceEquals(room, hold.Lease.Room) && host == hold.Lease.Host;

    private static Lease? AdoptQuickReload(EasyTierRoom room, bool host)
    {
        lock (Gate)
        {
            if (_quickHold is { Detached: true } hold && hold.Expired(Environment.TickCount64)) StopCore();
            if (!MatchesDetached(room, host)) return null;
            Lease previous = _lease!;
            var fresh = new Lease(previous.ForwardPort, room, host) { Diagnostic = previous.Diagnostic };
            try
            {
                if (!host) fresh.EnetPath = new EasyTierEnetMtu(fresh.ForwardPort);
            }
            catch (SocketException)
            {
                StopCore();
                return null;
            }
            _quickHold = null;
            _lease = fresh;
            // A fresh lease fences any asynchronous Stop(oldLease) from killing the surviving core.
            EasyTierDiagnostics.Note(fresh.Diagnostic, "easy.quick_reload.reused");
            if (!host) LanQuickReloadProgress.NoteGuestRoute(room, localReady: true, enteringHandshake: true);
            return fresh;
        }
    }

    private static void DetachGameService()
    {
        if (_hudService is not null && _onDisconnected is not null)
            _hudService.Disconnected -= _onDisconnected;
        _hudService = null;
        _onDisconnected = null;
        _connectionEstablished = false;
    }

    internal static void EnsureCurrent(Lease lease)
    {
        lock (Gate)
        {
            if (!ReferenceEquals(_lease, lease) || _stopping)
                throw new OperationCanceledException("远程联机已取消。");
            if (HasProcessExited())
                throw new InvalidOperationException("EasyTier 进程已退出。");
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

    internal static void TickLifecycle()
    {
        INetGameService? serviceToDisconnect = null;
        lock (Gate)
        {
            if (_process is null) return;
            long now = Environment.TickCount64;
            if (_quickHold is { } hold && hold.Expired(now))
            {
                _quickHold = null;
                if (hold.Detached) { StopCore(); return; }
            }
            if (HasProcessExited() || _lease?.EnetPath is { IsRunning: false })
            {
                serviceToDisconnect = _hudService;
                StopCore();
            }
            else if ((_stopping && now >= _nextStopRetryAt)
                || (_guestLobbyQuitDrainUntil != 0 && now >= _guestLobbyQuitDrainUntil))
            {
                StopCore();
            }
            else if (_hudService is { } service)
            {
                bool connected = service.IsConnected;
                if (_connectionEstablished && !connected)
                    StopCore();
                else if (!_connectionEstablished && connected)
                {
                    _connectionEstablished = true;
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
    }

    internal static INetGameService? GetHudGameService()
    {
        lock (Gate)
            return _hudEndpoint is not null && IsProcessAliveFast()
                ? _hudService : null;
    }

    internal static EasyTierHudEndpoint? GetHudEndpointForService(INetGameService? service)
    {
        lock (Gate)
            return service is not null && ReferenceEquals(service, _hudService) &&
                IsProcessAliveFast() ? _hudEndpoint : null;
    }

    internal static EasyTierHudEndpoint? GetRecoveryEndpointForService(INetGameService service)
    {
        lock (Gate)
            return ReferenceEquals(service, _hudService) && IsProcessAliveFast() && !_stopping
                && !(_quickHold is { } hold && ReferenceEquals(service, hold.Service)
                    && !hold.Expired(Environment.TickCount64)) ? _hudEndpoint : null;
    }

    internal static EasyTierRoom? GetRoomForService(INetGameService service, bool host)
    {
        lock (Gate)
            return _lease is { } lease && lease.Host == host && ReferenceEquals(service, _hudService)
                && IsProcessAliveFast() && !_stopping ? lease.Room : null;
    }

    internal static async Task<Lease> StartAsync(EasyTierRoom room, bool host, bool quickReload = false,
        EasyTierConnectProgress.Operation? progress = null)
    {
        CancellationToken cancellation = progress?.Token ?? CancellationToken.None;
        cancellation.ThrowIfCancellationRequested();
        if (quickReload && AdoptQuickReload(room, host) is { } held) return held;
        EasyTierPeerSelection selection;
        try { selection = EasyTierPeerCatalog.LoadCurrent(ModDirectory); }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            throw new InvalidOperationException("无法读取 EasyTier 节点设置。请在「EasyTier 节点设置」中检查并重新保存。", ex);
        }
        string[] configuredPeers = selection.Enabled;
        // Fail before allocating ports or launching EasyTier when the player explicitly disabled all remote nodes.
        if (configuredPeers.Length == 0) throw new EasyTierNodesNotConfiguredException();
        string binary = FindBinary("easytier-core");
        string cli = FindBinary("easytier-cli");
        ushort localPort = host ? LanConnectConstants.DefaultPort : ReserveUdpPort();
        ushort rpcPort = ReserveTcpPort();
        var info = new ProcessStartInfo
        {
            FileName = binary,
            WorkingDirectory = ModDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        // Do not pass unrelated user settings or expose the password in arguments.
        EasyTierProcessEnvironment.Clean(info);
        info.Environment["ET_NETWORK_SECRET"] = room.Secret;

        void Add(params string[] args)
        {
            foreach (string arg in args) info.ArgumentList.Add(arg);
        }
        ulong steamId = SteamInitializer.Initialized ? SteamUser.GetSteamID().m_SteamID : 0;
        string token = EasyTierHudIdentity.NewToken();
        string hostname = EasyTierHudIdentity.Clean(Environment.MachineName, 55);
        if (hostname.Length == 0) hostname = "本机";
        // Use EasyTier's own default worker count; leave NAT traversal and P2P behavior unchanged.
        Add("--hostname", token, "--console-log-level", "info", "--multi-thread");
        if (selection.LatencyFirst) Add("--latency-first", "true");
        Add("--network-name", room.Name, "--no-tun", "--no-listener", "--rpc-portal", $"127.0.0.1:{rpcPort}",
            "--tcp-whitelist", "0", "--udp-whitelist", host ? LanConnectConstants.DefaultPort.ToString() : "0",
            "--peers");
        foreach (string endpoint in configuredPeers) Add(endpoint);
        if (host)
            Add("--ipv4", $"{EasyTierRoom.HostIp}/24");
        else
            Add("--dhcp", "--port-forward", $"udp://127.0.0.1:{localPort}/{EasyTierRoom.HostIp}:{LanConnectConstants.DefaultPort}");

        var lease = new Lease(localPort, room, host) { Progress = progress };
        var watch = new ProcessWatch();
        var child = new Process { StartInfo = info, EnableRaisingEvents = true };
        child.Exited += (_, _) => watch.Exited = true;
        child.OutputDataReceived += (_, e) => { if (lease.Diagnostic is { } a) EasyTierDiagnostics.CoreLine(a, e.Data); };
        child.ErrorDataReceived += (_, e) => { if (lease.Diagnostic is { } a) EasyTierDiagnostics.CoreLine(a, e.Data); };
        try
        {
            lock (Gate)
            {
                if (_process is not null && (HasProcessExited() || _stopping ||
                    (_connectionEstablished && _hudService?.IsConnected == false)))
                    StopCore();
                if (_process is not null)
                    throw new InvalidOperationException("已有远程联机网络。请先在多人菜单中选择「断开远程联机」。");
                lease.Diagnostic = EasyTierDiagnostics.Begin(host);
                EasyTierDiagnostics.Note(lease.Diagnostic, $"easy.room.check tag={room.CheckTag()}");
                EasyTierDiagnostics.Note(lease.Diagnostic, "easy.runtime mode=multi_thread");
                EasyTierDiagnostics.Note(lease.Diagnostic, $"easy.route_policy mode={(selection.LatencyFirst ? "latency_first" : "shortest_hop")}");
                if (!child.Start()) throw new InvalidOperationException("未能启动 EasyTier。");
                _process = child;
                _processWatch = watch;
                _lease = lease;
                _hudEndpoint = new EasyTierHudEndpoint(rpcPort, cli, token, hostname, steamId, configuredPeers.Length, selection.LatencyFirst, selection.RecoveryGrace);
                _hudService = null;
                EasyTierDiagnostics.Attach(lease.Diagnostic, _hudEndpoint);
                child.BeginOutputReadLine();
                child.BeginErrorReadLine();
            }

            var elapsed = Stopwatch.StartNew();
            bool lastRpc = false, lastUdp = false, lastRoute = false;
            RouteProbe lastProbe = RouteProbe.NotProbed;
            int unavailableInARow = 0;
            long routeDeadline = host ? 8_000 : 22_000;
            bool retry = false;
            while (elapsed.ElapsedMilliseconds < routeDeadline)
            {
                cancellation.ThrowIfCancellationRequested();
                EnsureRunning(child);
                bool rpc = await RpcListening(rpcPort, cancellation).ConfigureAwait(false);
                bool udp = !host && rpc && UdpListenerExists(localPort);
                int budget = (int)Math.Clamp(routeDeadline - elapsed.ElapsedMilliseconds, 1, 2000);
                RouteProbe probe = udp ? await Task.Run(() => ProbeHostRoute(cli, rpcPort, cancellation, budget), cancellation).ConfigureAwait(false)
                    : RouteProbe.NotProbed;
                cancellation.ThrowIfCancellationRequested();
                if (probe != lastProbe && probe != RouteProbe.NotProbed)
                    EasyTierDiagnostics.Note(lease.Diagnostic, $"easy.route_probe result={probe.ToString().ToLowerInvariant()}");
                lastProbe = probe;
                bool route = probe == RouteProbe.Found;
                unavailableInARow = IsUnavailable(probe) ? unavailableInARow + 1 : 0;
                bool tryNative = ShouldTryNativeFromUnknownRoute(OperatingSystem.IsWindows(),
                    host, rpc, udp, unavailableInARow, elapsed.ElapsedMilliseconds,
                    quickReload: !host && LanQuickReloadProgress.IsGuestReconnecting(room));
                if (!host) LanQuickReloadProgress.NoteGuestRoute(room, rpc && udp, route || tryNative);
                if (rpc != lastRpc || udp != lastUdp || route != lastRoute)
                {
                    EasyTierDiagnostics.Note(lease.Diagnostic, $"easy.readiness rpc={rpc} local_udp={udp} host_route={route}");
                    (lastRpc, lastUdp, lastRoute) = (rpc, udp, route);
                }
                if (rpc && lease.Diagnostic is { } a) EasyTierDiagnostics.Snapshot(a);
                if (progress is not null && !host && !retry && rpc)
                    progress.Set(EasyTierDiagnostics.HasConnectedRelay(lease.Diagnostic)
                        ? EasyTierConnectProgress.Stage.GuestRoute : EasyTierConnectProgress.Stage.GuestRelays);
                if (rpc && (host || route || tryNative))
                {
                    if (tryNative) EasyTierDiagnostics.Note(lease.Diagnostic, "easy.route_probe.native_fallback");
                    lock (Gate)
                    {
                        EnsureRunning(child);
                        if (!host)
                            lease.EnetPath ??= new EasyTierEnetMtu(localPort);
                    }
                    if (!host)
                        EasyTierDiagnostics.Note(lease.Diagnostic, $"easy.enet_datagram_limit configured={EasyTierEnetMtu.DatagramMtu}");
                    // A route is not an ENet handshake. The game still verifies protocol/mod compatibility.
                    EasyTierDiagnostics.Note(lease.Diagnostic, "easy.ready");
                    if (host) EasyTierDiagnostics.ObserveHostBootstrap(lease.Diagnostic);
                    return lease;
                }
                long pause = host ? 120 : 450;
                // Re-check only the pre-game route, in the same running core. Never restart a
                // native ENet join, retry validation, or extend the dedicated Quick SL flow.
                if (elapsed.ElapsedMilliseconds + pause >= routeDeadline && ShouldExtendGuestRoute(host, quickReload,
                    retry, rpc, udp, probe))
                {
                    retry = true;
                    const int retryWindow = 6_000;
                    routeDeadline = elapsed.ElapsedMilliseconds + retryWindow;
                    progress?.ShowRouteRetry(Environment.TickCount64 + retryWindow);
                    EasyTierDiagnostics.Note(lease.Diagnostic, $"easy.route_probe.grace wait_ms={retryWindow}");
                }
                await Task.Delay((int)Math.Clamp(routeDeadline - elapsed.ElapsedMilliseconds, 0, pause), cancellation).ConfigureAwait(false);
            }
            throw new InvalidOperationException(host
                ? "EasyTier 本地服务启动超时。请检查随包的二进制和系统防火墙。"
                : !lastRpc || !lastUdp
                    ? "EasyTier 本地服务或游戏转发未就绪。请检查随包文件及本地防火墙。"
                    : IsUnavailable(lastProbe)
                        ? "无法读取 EasyTier 路由状态。请确认房主仍在房间，并保留两端诊断日志。"
                        : $"未找到房主的 EasyTier 路由（核对号 {room.CheckTag()}）。请与房主核对当前大厅显示的号码。如果号码相同仍找不到路由，房主可以退出大厅后选「换新房间码续局」，再私下发送新码。");
        }
        catch (Exception ex)
        {
            EasyTierDiagnostics.Note(lease.Diagnostic, $"easy.start.failed kind={(ex is OperationCanceledException ? "cancelled" : "startup_or_timeout")}");
            lock (Gate)
            {
                if (ReferenceEquals(_lease, lease))
                    StopCore();
                else
                    child.Dispose();
            }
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
            _stopping = true; // fence the short window before native Quit enters our existing cleanup path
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
            _stopping = true;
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

    // Keep a failed-to-terminate child tracked (and the stop control visible) instead of
    // discarding its PID. Never look up a process by name or touch another EasyTier instance.
    private static void StopCore()
    {
        DetachGameService();
        _hudEndpoint = null;
        _quickHold = null;
        _guestLobbyQuitDrainUntil = 0;
        _lease?.EnetPath?.Dispose();
        if (_lease is not null) _lease.EnetPath = null;
        if (_process is null) return;
        _stopping = true;
        try
        {
            if (!HasProcessExited())
            {
                _process.Kill(entireProcessTree: true);
                if (!_process.WaitForExit(350))
                {
                    _nextStopRetryAt = Environment.TickCount64 + 1_500;
                    return;
                }
            }
        }
        catch (InvalidOperationException) when (_process is not null && HasProcessExited()) { }
        catch (System.ComponentModel.Win32Exception ex)
        {
            _nextStopRetryAt = Environment.TickCount64 + 1_500;
            Log.Warn($"sts2_lan_connect EasyTier process stop will retry: {ex.GetType().Name}");
            return;
        }
        if (_lease?.Diagnostic is { } a) EasyTierDiagnostics.End(a, _process.ExitCode);
        _process.Dispose();
        _process = null;
        _processWatch = null;
        _lease = null;
        _stopping = false;
        _nextStopRetryAt = 0;
    }

    private static void EnsureRunning(Process child)
    {
        lock (Gate)
        {
            if (!ReferenceEquals(_process, child) || _stopping)
                throw new OperationCanceledException("远程联机已取消。");
            if (child.HasExited)
                throw new InvalidOperationException($"EasyTier 启动后退出（退出码 {child.ExitCode}）。请使用匹配的 EasyTier 构建。");
        }
    }

    private static string FindBinary(string tool)
    {
        string platform = OperatingSystem.IsWindows() ? "win" :
            OperatingSystem.IsLinux() ? "linux" : OperatingSystem.IsMacOS() ? "osx" : "";
        string arch = RuntimeInformation.ProcessArchitecture switch { Architecture.X64 => "x64", Architecture.Arm64 => "arm64", _ => "" };
        if (platform.Length == 0 || arch.Length == 0)
            throw new InvalidOperationException("当前系统或 CPU 架构不支持随包的 EasyTier。");
        string file = OperatingSystem.IsWindows() ? tool + ".exe" : tool;
        string binary = Path.Combine(ModDirectory, "easytier", $"{platform}-{arch}", file);
        if (!File.Exists(binary))
            throw new InvalidOperationException($"缺少 EasyTier：easytier/{platform}-{arch}/{file}。");
        return binary;
    }

    private static ushort ReserveTcpPort()
    {
        using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        sock.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return (ushort)((IPEndPoint)sock.LocalEndPoint!).Port;
    }

    private static ushort ReserveUdpPort()
    {
        using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        sock.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return (ushort)((IPEndPoint)sock.LocalEndPoint!).Port;
    }

    private static async Task<bool> RpcListening(ushort port, CancellationToken cancellation)
    {
        using var client = new TcpClient(AddressFamily.InterNetwork);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(200);
        try { await client.ConnectAsync(IPAddress.Loopback, port, timeout.Token).ConfigureAwait(false); return true; }
        catch (SocketException) { return false; }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { return false; }
    }

    internal enum RouteProbe { NotProbed, Found, Missing, CommandFailed, OutputInvalid, TimedOut }

    private static bool IsUnavailable(RouteProbe state) =>
        state is RouteProbe.CommandFailed or RouteProbe.OutputInvalid or RouteProbe.TimedOut;

    internal static bool ShouldTryNativeFromUnknownRoute(bool windows, bool host, bool rpc, bool udp,
        int unavailableInARow, long elapsedMs, bool quickReload = false) => windows && !host && rpc && udp
        && unavailableInARow >= 3 && elapsedMs >= (quickReload ? 5_000 : 8_000);

    internal static bool ShouldExtendGuestRoute(bool host, bool quickReload, bool alreadyRetried,
        bool rpc, bool udp, RouteProbe state) => !host && !quickReload && !alreadyRetried && rpc && udp
        && (state == RouteProbe.Missing || IsUnavailable(state));

    private static async Task<RouteProbe> ProbeHostRoute(string cli, ushort rpcPort, CancellationToken cancellation, int budgetMs)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(budgetMs);
        var info = new ProcessStartInfo
        {
            FileName = cli, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        EasyTierProcessEnvironment.Clean(info);
        foreach (string arg in new[] { "-p", $"127.0.0.1:{rpcPort}", "-o", "json", "route", "list" })
            info.ArgumentList.Add(arg);
        try
        {
            using Process? check = Process.Start(info);
            if (check is null) return RouteProbe.CommandFailed;
            try
            {
                Task<string> output = check.StandardOutput.ReadToEndAsync(deadline.Token);
                Task drain = check.StandardError.BaseStream.CopyToAsync(Stream.Null, deadline.Token);
                await Task.WhenAll(output, drain, check.WaitForExitAsync(deadline.Token)).ConfigureAwait(false);
                return check.ExitCode == 0 ? ParseHostRoute(await output.ConfigureAwait(false)) : RouteProbe.CommandFailed;
            }
            catch (OperationCanceledException)
            {
                cancellation.ThrowIfCancellationRequested();
                return RouteProbe.TimedOut;
            }
            finally
            {
                try { if (!check.HasExited) check.Kill(entireProcessTree: true); }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return RouteProbe.CommandFailed;
        }
    }

    internal static RouteProbe ParseHostRoute(string output)
    {
        try
        {
            using JsonDocument parsed = EasyTierHudReader.ReadArray(output);
            foreach (JsonElement row in parsed.RootElement.EnumerateArray())
            {
                if (row.ValueKind == JsonValueKind.Object
                    && row.TryGetProperty("ipv4", out JsonElement ip)
                    && ip.ValueKind == JsonValueKind.String
                    && ip.GetString()?.Split('/')[0] == EasyTierRoom.HostIp
                    && row.TryGetProperty("path_len", out JsonElement hops)
                    && hops.ValueKind == JsonValueKind.Number && hops.TryGetInt32(out int count) && count > 0)
                    return RouteProbe.Found;
            }
            return RouteProbe.Missing;
        }
        catch (JsonException) { return RouteProbe.OutputInvalid; }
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
