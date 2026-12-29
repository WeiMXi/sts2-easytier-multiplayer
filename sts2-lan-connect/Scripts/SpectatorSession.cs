using System.Buffers.Binary;
using System.Reflection;
using System.Security.Cryptography;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace Sts2LanConnect.Scripts;

// Experimental Phase-1 native 3D read-only spectator mode.
// Host-side opt-in (LanConnectConfig.ExperimentalSpectator). Enters only at a
// quiescent map checkpoint, streams native broadcasts to read-only spectators
// without adding them to RunLobby/RunState, and strictly fences all spectator
// gameplay inputs and outbound packets.
internal static class SpectatorSession
{
    internal const int MaxSpectators = 4;
    private const int RequestWindowMs = 10_000;
    private const int CommitWindowMs = 20_000;
    private const string PatchId = "sts2_lan_connect.experimental_spectator";

    private static readonly FieldInfo? HostBus = AccessTools.Field(typeof(NetHostGameService), "_messageBus");
    private static bool _installed;

    // Host state
    private static NetHostGameService? _host;
    private static RunState? _hostState;
    private static readonly Dictionary<ulong, HostSpectator> HostSpectators = new();

    private sealed class HostSpectator(ulong peer, ulong attempt)
    {
        internal readonly ulong Peer = peer;
        // A zero attempt reserves an unready connection until its first request.
        internal readonly ulong Attempt = attempt;
        internal readonly long RequestDeadline = Now + RequestWindowMs;
        internal long SnapshotDeadline, NextCapture;
        internal bool SnapshotSent;
        internal bool Active, Closing;
        internal LiveRejoinNativeGuest.Cursor Cursor;
        internal byte[] Fingerprint = [];
    }

    // Spectator client state
    private static bool _spectating;
    private static bool _waiting;
    private static bool _connecting;
    private static int _leaving;
    private static int _cancelRequested;
    private static ulong _watchedSeat;
    private static NetClientGameService? _client;
    private static EasyTierSession.Lease? _lease;
    private static CancellationTokenSource? _waitCancel;
    private static int _allowOutbound;

    internal static bool IsSpectating => Volatile.Read(ref _spectating);
    internal static bool IsWaiting => Volatile.Read(ref _waiting);
    internal static bool IsLeaving => Volatile.Read(ref _leaving) != 0;
    internal static bool IsCancelRequested => Volatile.Read(ref _cancelRequested) != 0;
    internal static bool IsConnecting => Volatile.Read(ref _connecting);
    internal static bool IsBusy => IsConnecting || IsWaiting || IsSpectating || IsLeaving;
    internal static ulong WatchedSeat => Volatile.Read(ref _watchedSeat);
    internal static int ActiveHostSpectatorCount => HostSpectators.Values.Count(s => s.Active);
    internal static bool IsHostSpectator(ulong peerId) => HostSpectators.ContainsKey(peerId);

    internal static bool IsWaitingPeer(NetHostGameService host, ulong id) =>
        ReferenceEquals(_host, host) && HostSpectators.TryGetValue(id, out var peer) &&
        peer.Attempt != 0 && !peer.Active && !peer.Closing;

    private static long Now => System.Environment.TickCount64;

    // Admission and snapshot delivery must agree on the supported room modes.
    private static bool SupportsRun(RunState state) =>
        !state.IsCustomGame && state.GameMode is GameMode.Standard or GameMode.Dread;

    internal static NetHostGameService? ActiveHost =>
        _installed && LanConnectConfig.ExperimentalSpectator &&
        RunManager.Instance is { IsInProgress: true, HasRunEnded: false } run &&
        run.DebugOnlyGetState() is { } state && SupportsRun(state) &&
        run.NetService is NetHostGameService { IsConnected: true } h &&
        EasyTierSession.GetRoomForService(h, true) is not null ? h : null;

    internal static void Install()
    {
        if (_installed) return;
        var runConnected = AccessTools.DeclaredMethod(typeof(RunLobby), "OnConnectedToClientAsHost", [typeof(ulong)]);
        var hostPacket = AccessTools.DeclaredMethod(typeof(NetHostGameService), nameof(NetHostGameService.OnPacketReceived),
            [typeof(ulong), typeof(byte[]), typeof(NetTransferMode), typeof(int)]);
        var localNetId = AccessTools.PropertyGetter(typeof(LocalContext), nameof(LocalContext.NetId));
        var clientSend = AccessTools.DeclaredMethod(typeof(ENetClient), nameof(ENetClient.SendMessageToHost),
            [typeof(byte[]), typeof(int), typeof(NetTransferMode), typeof(int)]);
        var enqueue = AccessTools.DeclaredMethod(typeof(ActionQueueSynchronizer), nameof(ActionQueueSynchronizer.RequestEnqueue),
            [typeof(GameAction)]);
        var mapVote = AccessTools.DeclaredMethod(typeof(MapSelectionSynchronizer), nameof(MapSelectionSynchronizer.OnLocalPlayerVotedFor),
            [typeof(MapCoord)]);
        var localChoice = AccessTools.DeclaredMethod(typeof(PlayerChoiceSynchronizer), nameof(PlayerChoiceSynchronizer.SyncLocalChoice),
            [typeof(Player), typeof(uint), typeof(PlayerChoiceResult)]);
        var mapClick = AccessTools.DeclaredMethod(typeof(NMapScreen), nameof(NMapScreen.OnMapPointSelectedLocally),
            [typeof(NMapPoint)]);
        var cardSelect = AccessTools.DeclaredMethod(typeof(CardSelectCmd), "ShouldSelectLocalCard", [typeof(Player)]);
        if (runConnected is null || hostPacket is null || localNetId is null || clientSend is null || HostBus is null) return;

        var harmony = new Harmony(PatchId);
        try
        {
            harmony.Patch(runConnected, prefix: new HarmonyMethod(typeof(SpectatorSession), nameof(BeforeRunConnected)));
            harmony.Patch(hostPacket, prefix: new HarmonyMethod(typeof(SpectatorSession), nameof(BeforeHostPacket))
            {
                priority = Priority.First,
                before = ["sts2_lan_connect.live_rejoin"]
            });
            harmony.Patch(localNetId, prefix: new HarmonyMethod(typeof(SpectatorSession), nameof(OverrideLocalNetId)));
            harmony.Patch(clientSend, prefix: new HarmonyMethod(typeof(SpectatorSession), nameof(FilterSpectatorOutbound)));
            if (enqueue is not null)
                harmony.Patch(enqueue, prefix: new HarmonyMethod(typeof(SpectatorSession), nameof(BlockWhenSpectating)));
            if (mapVote is not null)
                harmony.Patch(mapVote, prefix: new HarmonyMethod(typeof(SpectatorSession), nameof(BlockWhenSpectating)));
            if (localChoice is not null)
                harmony.Patch(localChoice, prefix: new HarmonyMethod(typeof(SpectatorSession), nameof(BlockWhenSpectating)));
            if (mapClick is not null)
                harmony.Patch(mapClick, prefix: new HarmonyMethod(typeof(SpectatorSession), nameof(BlockWhenSpectating)));
            if (cardSelect is not null)
                harmony.Patch(cardSelect, postfix: new HarmonyMethod(typeof(SpectatorSession), nameof(ForceRemoteCardChoice)));
            _installed = true;
        }
        catch (Exception ex)
        {
            harmony.UnpatchAll(PatchId);
            Log.Warn("SpireLink experimental spectator hooks unavailable: " + ex.GetType().Name);
        }
    }

    internal static void RunAllowedOutbound(Action action)
    {
        Interlocked.Increment(ref _allowOutbound);
        try { action(); }
        finally { Interlocked.Decrement(ref _allowOutbound); }
    }

    private static bool OverrideLocalNetId(ref ulong? __result)
    {
        if (!IsSpectating) return true;
        ulong seat = WatchedSeat;
        if (seat == 0) return true;
        __result = seat;
        return false;
    }

    private static bool FilterSpectatorOutbound() =>
        !IsSpectating || Volatile.Read(ref _allowOutbound) > 0;

    private static bool BlockWhenSpectating() => !IsSpectating;

    private static void ForceRemoteCardChoice(ref bool __result)
    {
        if (IsSpectating) __result = false;
    }

    // The native lobby rejects non-roster peers immediately after the version
    // handshake, before their first application message can arrive. Hold only
    // such peers, without adding them to the roster or enabling broadcasts.
    private static bool BeforeRunConnected(RunLobby __instance, ulong __0)
    {
        if (!ReferenceEquals(RunManager.Instance?.RunLobby, __instance) || !RefreshHost() ||
            _host is not { } host || _hostState is not { } state || __0 == 0 || __0 == host.NetId ||
            state.Players.Any(p => p.NetId == __0) ||
            !host.ConnectedPeers.Any(p => p.peerId == __0 && !p.readyForBroadcasting) ||
            HostSpectators.Count >= MaxSpectators) return true;

        Log.Info($"SpireLink spectator handshake opened in {state.GameMode}.");
        HostSpectators[__0] = new HostSpectator(__0, 0);
        return false;
    }

    private static void OnPeerLeft(ulong peer, NetErrorInfo _) => HostSpectators.Remove(peer);

    private static bool RefreshHost()
    {
        var next = ActiveHost;
        var manager = RunManager.Instance;
        var nextState = next is null || manager is null ? null : manager.DebugOnlyGetState();
        if (!ReferenceEquals(_host, next) || !ReferenceEquals(_hostState, nextState))
        {
            if (_host is { IsConnected: true } oldHost && HostSpectators.Count > 0)
            {
                foreach (ulong peerId in HostSpectators.Keys.ToArray())
                {
                    try { oldHost.DisconnectClient(peerId, NetError.Quit, false, "Spectator mode ended."); }
                    catch { }
                }
            }
            if (_host is not null) _host.ClientDisconnected -= OnPeerLeft;
            HostSpectators.Clear();
            (_host, _hostState) = (next, nextState);
            if (_host is not null) _host.ClientDisconnected += OnPeerLeft;
        }
        return _host is not null && _hostState is not null;
    }

    // Intercepts packets from known spectators (active or waiting) AND SpectatorFrame requests
    // from newly connected non-player peers. Spectators may only send SpectatorFrame, chat,
    // or profile sync. Never forward native gameplay actions or votes.
    private static bool BeforeHostPacket(NetHostGameService __instance, ulong __0, byte[] __1, NetTransferMode __2)
    {
        bool knownSpectator = ReferenceEquals(_host, __instance) && HostSpectators.ContainsKey(__0);
        bool unreadyPeer = !knownSpectator && __instance.ConnectedPeers.Any(p => p.peerId == __0 && !p.readyForBroadcasting);
        if (!knownSpectator && !unreadyPeer) return true;
        if (!ReferenceEquals(__instance, ActiveHost)) return !knownSpectator;
        int maxPacketSize = knownSpectator ? 4096 : 192;
        if (__1.Length < 1 || __1.Length > maxPacketSize) return !knownSpectator;

        try
        {
            if (HostBus?.GetValue(__instance) is not NetMessageBus bus ||
                !bus.TryDeserializeMessage(__1, out var message, out var routed) ||
                (routed.HasValue && routed.Value != __0))
                return !knownSpectator;

            if (message is SpectatorFrame frame)
            {
                HandleHostFrame(frame, __0);
                return false;
            }
            if (knownSpectator)
                return HostSpectators[__0] is { Attempt: not 0, Closing: false } && message is (LanChatMessage { IsTurnPing: false } or LanPlayerProfileMessage);
        }
        catch (Exception ex)
        {
            if (knownSpectator)
            {
                Log.Warn("SpireLink discarded malformed spectator packet: " + ex.GetType().Name);
                return false;
            }
        }
        return true;
    }

    private static void HandleHostFrame(SpectatorFrame frame, ulong sender)
    {
        if (!frame.Valid || !RefreshHost() || _host is not { } h || _hostState is not { } state) return;
        if (state.Players.Any(p => p.NetId == sender))
        {
            SendHost(h, sender, SpectatorStep.Rejected, frame.Attempt);
            return;
        }

        if (!HostSpectators.TryGetValue(sender, out var peer) || peer.Closing) return;
        if (frame.Step == SpectatorStep.Request)
        {
            if (peer.Attempt != 0) return;
            if (Now >= peer.RequestDeadline)
            {
                RejectHostSpectator(h, sender, frame.Attempt);
                return;
            }
            HostSpectators[sender] = new HostSpectator(sender, frame.Attempt);
            Log.Info($"SpireLink spectator accepted in {state.GameMode}, waiting for a safe map.");
            SendHost(h, sender, SpectatorStep.Waiting, frame.Attempt);
            return;
        }

        if (frame.Step == SpectatorStep.Ready &&
            peer.SnapshotSent && !peer.Active && peer.Attempt == frame.Attempt)
        {
            var work = peer;
            var manager = RunManager.Instance;
            if (!state.Players.Any(p => p.NetId == frame.WatchedSeat) ||
                Now >= work.SnapshotDeadline || manager is null || !SafeMap() ||
                !LiveRejoinNativeGuest.TryReadSpectatorCursor(manager, out var cursor) ||
                !SameCursor(work.Cursor, cursor) || !StillMatchesSnapshot(manager, work))
            {
                // Ready identifies an attempt, not a particular snapshot. Never
                // replace a snapshot in flight under the same attempt ID.
                RejectHostSpectator(h, sender, work.Attempt);
                return;
            }
            Log.Info($"SpireLink spectator activated in {state.GameMode}.");
            work.Active = true;
            h.SetPeerReadyForBroadcasting(sender);
            SendHost(h, sender, SpectatorStep.Active, work.Attempt);
        }
    }

    internal static void MirrorChatToWaitingSpectators(ulong senderId, string text)
    {
        if (!_installed || !RefreshHost() || _host is not { IsConnected: true } h || HostSpectators.Count == 0) return;
        foreach (var work in HostSpectators.Values)
        {
            if (work.Attempt == 0 || work.Active || work.Closing || work.Peer == senderId) continue;
            try { h.SendMessage(new LanChatMessage { text = text }, work.Peer); }
            catch { }
        }
    }

    private static void RejectHostSpectator(NetHostGameService h, ulong peer, ulong attempt)
    {
        if (!HostSpectators.TryGetValue(peer, out var work) || work.Closing) return;
        work.Closing = true;
        // Retain the read-only filter until the transport confirms departure.
        try { SendHost(h, peer, SpectatorStep.Rejected, attempt); } catch { }
        try { h.DisconnectClient(peer, NetError.InvalidJoin, false, "Spectator handshake failed or expired."); } catch { }
    }

    private static bool HasPeer(NetHostGameService host, ulong id)
    {
        foreach (var peer in host.ConnectedPeers)
            if (peer.peerId == id) return true;
        return false;
    }

    internal static void Tick()
    {
        if (!_installed) return;

        // Pump NetClientGameService during handshake/asset preload before RunManager mounts NRun.
        if (Volatile.Read(ref _connecting) && _client is { } connectingClient &&
            !ReferenceEquals(RunManager.Instance?.NetService, connectingClient))
        {
            try { connectingClient.Update(); } catch { }
        }

        // Clean up spectator client state if disconnected or returned to main menu (only after restore completes).
        if (IsSpectating && !Volatile.Read(ref _connecting))
        {
            var manager = RunManager.Instance;
            if (_client is not { IsConnected: true } || (manager is not null && !manager.IsInProgress && !manager.IsCleaningUp))
                DisarmClient();
        }

        if (!RefreshHost() || _host is not { } h || HostSpectators.Count == 0) return;

        // A disconnect callback can remove another peer inside this loop.
        Span<ulong> ids = stackalloc ulong[MaxSpectators];
        int count = 0;
        foreach (var id in HostSpectators.Keys) ids[count++] = id;
        foreach (var peerId in ids[..count])
        {
            if (!HostSpectators.TryGetValue(peerId, out var work)) continue;
            if (!HasPeer(h, peerId))
            {
                HostSpectators.Remove(peerId);
                continue;
            }
            if (work.Active || work.Closing) continue;
            if (work.Attempt == 0)
            {
                if (Now >= work.RequestDeadline)
                    h.DisconnectClient(peerId, NetError.RunInProgress, false, "Spectator request timed out.");
                continue;
            }
            if (work.SnapshotSent)
            {
                if (Now >= work.SnapshotDeadline || !SafeMap())
                    RejectHostSpectator(h, peerId, work.Attempt);
                continue;
            }

            if (Now < work.NextCapture) continue;
            work.NextCapture = Now + 200;
            try
            {
                var manager = RunManager.Instance;
                if (manager is null || !SafeMap() ||
                    !LiveRejoinNativeGuest.TryCaptureForSpectator(manager, out var save, out var cursor)) continue;
                work.Cursor = cursor;
                work.Fingerprint = Fingerprint(save);
                work.SnapshotDeadline = Now + CommitWindowMs;
                Log.Info("SpireLink spectator map snapshot ready.");
                work.SnapshotSent = true;
                SendHost(h, peerId, SpectatorStep.Snapshot, work.Attempt, PackCursor(cursor));
                h.SendMessage(new ClientRejoinResponseMessage { serializableRun = save }, peerId);
            }
            catch (Exception ex)
            {
                Log.Warn("SpireLink spectator snapshot failed: " + ex.GetType().Name);
                RejectHostSpectator(h, peerId, work.Attempt);
            }
        }
    }

    internal static async Task SpectateAsync(EasyTierRoom room)
    {
        if (IsBusy) throw new InvalidOperationException("当前正在观战或连接中。");
        if (!_installed) throw new InvalidOperationException("当前游戏版本未能启用实验性观战功能。");
        if (!LanExpandedLobby.CheckAvailable()) return;
        if (RunManager.Instance is { IsInProgress: true })
            throw new InvalidOperationException("请先返回主菜单再进入观战。");

        Volatile.Write(ref _cancelRequested, 0);
        Volatile.Write(ref _connecting, true);
        EasyTierSession.Lease? lease = null;
        NetClientGameService? client = null;
        using var waitCancel = new CancellationTokenSource();
        _waitCancel = waitCancel;
        using var progress = EasyTierConnectProgress.Begin(false, EasyTierConnectProgress.Stage.GuestLocal);
        using var combined = CancellationTokenSource.CreateLinkedTokenSource(progress.Token, waitCancel.Token);
        try
        {
            lease = await EasyTierSession.StartAsync(room, host: false, progress: progress);
            combined.Token.ThrowIfCancellationRequested();

            client = new NetClientGameService(PeerVersionInfo.LocalDefault());
            var initializer = new EasyTierClientInitializer(LanConnectConfig.ClientNetId, lease);
            var snapshotCursor = new TaskCompletionSource<LiveRejoinNativeGuest.Cursor>(TaskCreationOptions.RunContinuationsAsynchronously);
            var snapshotRun = new TaskCompletionSource<SerializableRun>(TaskCreationOptions.RunContinuationsAsynchronously);
            var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var rejected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            ulong attempt = BitConverter.ToUInt64(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8)) | 1;

            // A native lobby (including a host without spectator support) may
            // send its decision before the transport disconnect arrives.
            void OnInitialInfo(InitialGameInfoMessage info, ulong sender)
            {
                if (sender != client.HostNetId) return;
                if (info.connectionFailureReason is { } reason)
                    rejected.TrySetResult($"房主拒绝了观战（{reason}）。请确认房主开启了观战且双方使用相同内测包。");
                else if (info.sessionState != RunSessionState.Running)
                    rejected.TrySetResult("房主尚未进入对局，请在开局后再观战。");
                else
                    rejected.TrySetResult("当前连接进入了普通重连流程，请确认观战账号不占用原玩家席位。");
            }

            void OnSpectatorFrame(SpectatorFrame frame, ulong sender)
            {
                if (sender != client.HostNetId || !frame.Valid || frame.Attempt != attempt) return;
                switch (frame.Step)
                {
                    case SpectatorStep.Waiting:
                        accepted.TrySetResult();
                        Volatile.Write(ref _waiting, true);
                        progress.FinishCancelled();
                        break;
                    case SpectatorStep.Snapshot:
                        if (TryUnpackCursor(frame.Data, out var cursor)) snapshotCursor.TrySetResult(cursor);
                        else rejected.TrySetResult("观战快照游标格式无效。");
                        break;
                    case SpectatorStep.Active:
                        activated.TrySetResult();
                        break;
                    case SpectatorStep.Rejected:
                        rejected.TrySetResult(snapshotCursor.Task.IsCompleted
                            ? "观战快照已失效，请在房主停留在选路地图时重新加入。"
                            : "房主未开启实验性观战、观战人数已满，或对局已结束。");
                        break;
                }
            }

            void OnRunSnapshot(ClientRejoinResponseMessage msg, ulong sender)
            {
                if (sender == client.HostNetId && msg.serializableRun is { } run) snapshotRun.TrySetResult(run);
            }

            void OnDisconnected(NetErrorInfo reason)
            {
                rejected.TrySetResult(reason.GetReason() switch
                {
                    NetError.ModMismatch => "观战需要与房主使用相同版本的联机模组和玩法模组。",
                    NetError.RunInProgress => "房主未接受观战，请确认已开启允许观战、使用相同内测包且观战人数未满。",
                    _ => $"与房主的观战连接已断开（{reason.GetReason()}）。"
                });
            }

            client.RegisterMessageHandler<InitialGameInfoMessage>(OnInitialInfo);
            client.RegisterMessageHandler<SpectatorFrame>(OnSpectatorFrame);
            client.RegisterMessageHandler<ClientRejoinResponseMessage>(OnRunSnapshot);
            client.Disconnected += OnDisconnected;
            try
            {
                _client = client;
                _lease = lease;
                var connectResult = await initializer.Connect(client, combined.Token);
                if (connectResult is not null)
                    throw new InvalidOperationException($"未能连接房主进行观战（{connectResult.Value.GetReason()}）。");

                // Pump until the native version handshake finishes and client.IsConnected becomes true.
                using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(combined.Token);
                handshakeCts.CancelAfter(10_000);
                try
                {
                    while (!client.IsConnected && !rejected.Task.IsCompleted)
                    {
                        handshakeCts.Token.ThrowIfCancellationRequested();
                        client.Update();
                        await Task.Delay(16, handshakeCts.Token);
                    }
                }
                catch (OperationCanceledException) when (!combined.Token.IsCancellationRequested)
                {
                    throw new TimeoutException("连接房主进行观战超时，请确认房主仍在进行对局并已开启「允许观战」。");
                }
                if (rejected.Task.IsCompleted)
                    throw new InvalidOperationException(await rejected.Task);

                SendClient(client, SpectatorStep.Request, attempt);

                var response = await Task.WhenAny(accepted.Task, rejected.Task, Task.Delay(RequestWindowMs, combined.Token));
                combined.Token.ThrowIfCancellationRequested();
                if (response == rejected.Task) throw new InvalidOperationException(await rejected.Task);
                if (response != accepted.Task) throw new TimeoutException("未收到房主观战确认，请检查双方版本和观战设置。");

                // Wait automatically with no arbitrary timeout: the spectator is already in the room
                // and can chat while waiting for the host's next safe map checkpoint.
                await Task.WhenAny(snapshotCursor.Task, rejected.Task, Task.Delay(Timeout.Infinite, combined.Token));
                combined.Token.ThrowIfCancellationRequested();
                if (rejected.Task.IsCompleted) throw new InvalidOperationException(await rejected.Task);
                var cursor = await snapshotCursor.Task;

                // Bound the snapshot body, native preload and activation together.
                // During preload the manager owns the service before NRun pumps it.
                var game = NGame.Instance;
                var load = new LiveRejoinLoad(Now + CommitWindowMs,
                    () => ReferenceEquals(_client, client) && ReferenceEquals(game, NGame.Instance) &&
                        client.IsConnected && !combined.IsCancellationRequested && !rejected.Task.IsCompleted &&
                        (RunManager.Instance.NetService is not { } current || ReferenceEquals(current, client)),
                    () => client.Update());
                try
                {
                    await load.WaitAsync(snapshotRun.Task);
                    var save = await snapshotRun.Task;
                    if (save.Players is not { Count: > 0 })
                        throw new InvalidOperationException("房主快照中没有可观战的玩家角色。");

                    ulong watched = save.Players[0].NetId;
                    Volatile.Write(ref _waiting, false);
                    Volatile.Write(ref _watchedSeat, watched);
                    Volatile.Write(ref _spectating, true);

                    await LiveRejoinNativeGuest.RestoreForSpectator(client, save, cursor, watched, load);
                    load.Check();
                    SendClient(client, SpectatorStep.Ready, attempt, watched);

                    await load.WaitAsync(activated.Task);
                }
                catch (OperationCanceledException) when (!combined.IsCancellationRequested)
                {
                    throw new InvalidOperationException(rejected.Task.IsCompleted
                        ? await rejected.Task : "观战连接或对局已变更，请重新加入。");
                }
                catch (TimeoutException)
                {
                    throw new TimeoutException("观战快照载入超时，请在房主停留在选路地图时重试。");
                }

                progress.FinishJoin(true);
            }
            finally
            {
                client.UnregisterMessageHandler<InitialGameInfoMessage>(OnInitialInfo);
                client.UnregisterMessageHandler<SpectatorFrame>(OnSpectatorFrame);
                client.UnregisterMessageHandler<ClientRejoinResponseMessage>(OnRunSnapshot);
                client.Disconnected -= OnDisconnected;
            }
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException) progress.FinishCancelled();
            else progress.FinishJoin(false);
            var mounted = RunManager.Instance?.NetService;
            DisarmClient();
            try { client?.Disconnect(NetError.Quit); } catch { }
            if (lease is not null) EasyTierSession.DisconnectAndStop(lease);
            if (client is not null && ReferenceEquals(mounted, client) &&
                RunManager.Instance is { IsCleaningUp: false } manager &&
                (manager.NetService is null || ReferenceEquals(manager.NetService, client)) &&
                NGame.Instance is { } game && GodotObject.IsInstanceValid(game))
            {
                try { await LiveRejoinLoad.ReturnToMenuAsync(game.ReturnToMainMenu()); }
                catch (Exception leaveEx) { Log.Warn("SpireLink spectator recovery return failed: " + leaveEx.GetType().Name); }
            }
            throw;
        }
        finally
        {
            if (ReferenceEquals(_waitCancel, waitCancel)) _waitCancel = null;
            Volatile.Write(ref _cancelRequested, 0);
            Volatile.Write(ref _waiting, false);
            Volatile.Write(ref _connecting, false);
        }
    }

    internal static void CancelWaiting()
    {
        Volatile.Write(ref _cancelRequested, 1);
        try { _waitCancel?.Cancel(); } catch (ObjectDisposedException) { }
    }

    internal static string WatchedPlayerName()
    {
        ulong seat = WatchedSeat;
        if (seat == 0) return "—";
        return LanPlayerProfileRegistry.GetKnownName(seat) ?? (seat == LanConnectConstants.LanHostNetId ? "房主" : $"玩家 {seat}");
    }

    internal static void CycleWatchedSeat()
    {
        if (!IsSpectating || RunManager.Instance?.DebugOnlyGetState() is not { Players.Count: > 1 } state) return;
        ulong current = WatchedSeat;
        int idx = 0;
        for (int i = 0; i < state.Players.Count; i++)
        {
            if (state.Players[i].NetId == current) { idx = i; break; }
        }
        ulong next = state.Players[(idx + 1) % state.Players.Count].NetId;
        Volatile.Write(ref _watchedSeat, next);
    }

    internal static async Task LeaveSpectateAsync()
    {
        if (IsConnecting)
        {
            CancelWaiting();
            return;
        }
        if (Interlocked.Exchange(ref _leaving, 1) != 0) return;
        try
        {
            var client = _client;
            var lease = _lease;
            DisarmClient();
            try { client?.Disconnect(NetError.Quit); } catch { }
            if (lease is not null) EasyTierSession.DisconnectAndStop(lease);
            if (NGame.Instance is { } game && GodotObject.IsInstanceValid(game))
            {
                try { await game.ReturnToMainMenu(); }
                catch (Exception ex) { Log.Warn("SpireLink spectator exit failed: " + ex.GetType().Name); }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _leaving, 0);
        }
    }

    internal static void Shutdown()
    {
        CancelWaiting();
        DisarmClient();
        if (_host is not null) _host.ClientDisconnected -= OnPeerLeft;
        HostSpectators.Clear();
        _host = null;
        _hostState = null;
    }

    private static void DisarmClient()
    {
        Volatile.Write(ref _cancelRequested, 0);
        Volatile.Write(ref _waiting, false);
        Volatile.Write(ref _spectating, false);
        Volatile.Write(ref _watchedSeat, 0);
        _client = null;
        _lease = null;
    }

    private static bool SafeMap()
    {
        var r = RunManager.Instance;
        return r is not null && _hostState is { } run && SupportsRun(run) &&
            !r.IsChangingRooms && !r.IsCleaningUp && !r.ActionExecutor.IsRunning && r.ActionQueueSet.IsEmpty &&
            NMapScreen.Instance is { IsOpen: true, IsTravelEnabled: true, IsTraveling: false } &&
            run.Players.All(p => r.MapSelectionSynchronizer.GetVote(p) is null);
    }

    private static void SendHost(NetHostGameService host, ulong peer, SpectatorStep step, ulong attempt, byte[]? data = null) =>
        host.SendMessage(new SpectatorFrame { Step = step, Attempt = attempt, Data = data ?? [] }, peer);

    private static void SendClient(NetClientGameService client, SpectatorStep step, ulong attempt, ulong watched = 0, byte[]? data = null) =>
        RunAllowedOutbound(() => client.SendMessage(new SpectatorFrame
        {
            Step = step, Attempt = attempt, WatchedSeat = watched, Data = data ?? []
        }, client.HostNetId));

    internal static byte[] PackCursor(LiveRejoinNativeGuest.Cursor c)
    {
        byte[] bytes = new byte[28 + c.ChoiceIds.Length * 4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0), c.NextActionId);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), c.NextHookId);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), c.NextChecksumId);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(12), c.MapGeneration);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), c.CurrentRoomId);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(20), c.NextRoomId);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(24), c.ChoiceIds.Length);
        for (int i = 0; i < c.ChoiceIds.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28 + i * 4), c.ChoiceIds[i]);
        return bytes;
    }

    internal static bool TryUnpackCursor(byte[] bytes, out LiveRejoinNativeGuest.Cursor cursor)
    {
        cursor = default;
        if (bytes.Length < 28) return false;
        int count = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(24));
        if (count is < 2 or > 16 || bytes.Length != 28 + count * 4) return false;
        var choices = new uint[count];
        for (int i = 0; i < count; i++)
            choices[i] = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(28 + i * 4));
        cursor = new LiveRejoinNativeGuest.Cursor(
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(0)),
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4)),
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8)),
            choices,
            BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(12)),
            BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(16)),
            BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(20)));
        return cursor.MapGeneration > 0 && cursor.CurrentRoomId >= 0 && cursor.NextRoomId > cursor.CurrentRoomId;
    }

    private static bool SameCursor(LiveRejoinNativeGuest.Cursor a, LiveRejoinNativeGuest.Cursor b) =>
        a.NextActionId == b.NextActionId && a.NextHookId == b.NextHookId && a.NextChecksumId == b.NextChecksumId &&
        a.MapGeneration == b.MapGeneration && a.CurrentRoomId == b.CurrentRoomId && a.NextRoomId == b.NextRoomId &&
        a.ChoiceIds.SequenceEqual(b.ChoiceIds);

    private static bool StillMatchesSnapshot(RunManager manager, HostSpectator work)
    {
        if (work.Fingerprint.Length != 32 || !LiveRejoinNativeGuest.TryCaptureForSpectator(manager, out var current, out _))
            return false;
        return CryptographicOperations.FixedTimeEquals(work.Fingerprint, Fingerprint(current));
    }

    private static byte[] Fingerprint(SerializableRun save)
    {
        long saveTime = save.SaveTime, runTime = save.RunTime;
        var drawings = save.MapDrawings;
        save.SaveTime = 0;
        save.RunTime = 0;
        save.MapDrawings = null;
        try
        {
            var writer = new PacketWriter { WarnOnGrow = false };
            save.Serialize(writer);
            int length = (writer.BitPosition + 7) / 8;
            if (length is <= 0 or > 512 * 1024)
                throw new InvalidDataException("Spectator snapshot size out of bounds.");
            return SHA256.HashData(writer.Buffer.AsSpan(0, length));
        }
        finally
        {
            save.SaveTime = saveTime;
            save.RunTime = runTime;
            save.MapDrawings = drawings;
        }
    }
}
