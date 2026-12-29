using System.Reflection;
using System.Runtime.Loader;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Unlocks;
using Environment = System.Environment;
using RecoveryState = Sts2LanConnect.Scripts.EasyTierRunRecoveryState;

// Native ENet, five clients and a real combat barrier in one headless Godot
// process. This exercises recovery of the existing connection, without Steam.
public partial class Probe : Node
{
    private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Static |
        BindingFlags.Public | BindingFlags.NonPublic;
    private const string Loopback = "127.0.0.1";
    private static readonly ulong[] Seats = [1, 2, 3, 4, 5, 6];
    private static bool bound;
    private static void WatchReply<T>(NetClientGameService client, Action<string> observe)
        where T : INetMessage, new() =>
        client.RegisterMessageHandler<T>((frame, sender) =>
        {
            if (sender == client.HostNetId && (ulong)typeof(T).GetField("Attempt", Fields)!.GetValue(frame)! == 42UL)
                observe(typeof(T).GetField("Step", Fields)!.GetValue(frame)!.ToString()!);
        });

    private static void SendWaitingChat<T>(NetHostGameService host, List<NetClientGameService> clients,
        NetClientGameService observer, Action received) where T : INetMessage, new()
    {
        host.RegisterMessageHandler<T>((msg, sender) =>
        {
            if (sender != observer.NetId) return;
            Check((string?)typeof(T).GetField("text")!.GetValue(msg) == "waiting",
                "waiting spectator cannot send a combat ping before ordinary chat");
            received();
        });
        foreach (var client in clients) client.RegisterMessageHandler<T>((_, _) => { });
        var msg = new T();
        var ping = new T();
        typeof(T).GetField("text")!.SetValue(ping, "\u0001【回合 Ping】 test");
        observer.SendMessage(ping);
        typeof(T).GetField("text")!.SetValue(msg, "waiting");
        observer.SendMessage(msg);
    }

    // Only substitute the remote room lease. Exercise the real opt-in,
    // game mode, active run and lobby checks even on loopback.
    private static bool FixtureRoom<T>(INetGameService __0, bool __1, ref T? __result) where T : class
    {
        __result = __1 && ReferenceEquals(__0, RunManager.Instance.NetService)
            ? (T)Activator.CreateInstance(typeof(T), "fixture", "local")! : null;
        return false;
    }

    private static void BindLoopback(ref string __0)
    {
        __0 = Loopback;
        bound = true;
    }

    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException("FAIL " + label);
        GD.Print("PASS ", label);
    }

    private static string RequiredPath(string name) =>
        Path.GetFullPath(Environment.GetEnvironmentVariable(name) ??
            throw new InvalidOperationException($"Set {name} before starting the fixture."));

    public override async void _Ready()
    {
        try
        {
            string data = RequiredPath("FIX_GAME_DATA");
            var context = AssemblyLoadContext.GetLoadContext(typeof(Probe).Assembly)!;
            context.Resolving += (c, name) =>
            {
                string path = Path.Combine(data, name.Name + ".dll");
                return File.Exists(path) ? c.LoadFromAssemblyPath(path) : null;
            };
            var mod = context.LoadFromAssemblyPath(RequiredPath("FIX_MOD"));
            var cases = (Environment.GetEnvironmentVariable("NET_CASES") ?? "loss,burst,long,spectator,spectator-dread")
                .Split(',', StringSplitOptions.TrimEntries);
            await RunSuite(mod, cases);
            GetTree().Quit();
        }
        catch (Exception ex)
        {
            GD.PrintErr(ex.ToString());
            GetTree().Quit(1);
        }
    }

    private async Task RunSuite(Assembly mod, string[] cases)
    {
        typeof(ModManager).GetField("<State>k__BackingField", Fields)!.SetValue(null, ModManagerState.Initialized);
        if (cases.Any(c => c is "spectator" or "spectator-dread"))
        {
            var mods = (List<Mod>)typeof(ModManager).GetField("_mods", Fields)!.GetValue(null)!;
            mods.Add(new Mod { path = RequiredPath("FIX_MOD"), state = ModLoadState.Loaded, assemblies = [mod],
                manifest = new ModManifest { id = "sts2_lan_connect", name = "SpireLink", author = "fixture",
                    version = "0.2.63", affectsGameplay = true } });
        }
        AssemblyInfo.Init();
        ModelDb.Init(ModelDb.AllAbstractModelSubtypes);
        ModelIdSerializationCache.Init();
        ModelDb.InitIds();
        MessageTypes.Initialize();

        var harmony = new Harmony("spirelink.test.weak_network");
        harmony.Patch(AccessTools.Method(typeof(ENetConnection), nameof(ENetConnection.CreateHostBound)),
            prefix: new HarmonyMethod(typeof(Probe), nameof(BindLoopback)));
        Type ModType(string name) => mod.GetType("Sts2LanConnect.Scripts." + name, true)!;
        foreach (string type in new[] { "CombatSyncRecovery", "EasyTierRunRecovery", "LanHostSendGuard", "LanExpandedLobby" })
            ModType(type).GetMethod("Install", Fields)!.Invoke(null, null);

        if (cases.Any(c => c is "spectator" or "spectator-dread"))
        {
            harmony.Patch(AccessTools.Method(ModType("EasyTierSession"), "GetRoomForService"),
                prefix: new HarmonyMethod(typeof(Probe).GetMethod(nameof(FixtureRoom), Fields)!
                    .MakeGenericMethod(ModType("EasyTierRoom"))));
            foreach (var name in new[] { "LiveRejoinSession", "SpectatorSession" })
                ModType(name).GetMethod("Install", Fields)!.Invoke(null, null);
        }
        var recovery = ModType("EasyTierRunRecovery");
        foreach (string mode in cases)
            await RunCase(recovery, mode);
    }

    private async Task RunCase(Type recovery, string mode)
    {
        bool spectating = mode is "spectator" or "spectator-dread";
        var gameMode = mode == "spectator-dread" ? GameMode.Dread : GameMode.Standard;
        GD.Print("Running six seats ", mode);
        var host = new NetHostGameService(PeerVersionInfo.LocalDefault());
        var clients = new List<NetClientGameService>();
        bound = false;
        Check(host.StartENetHost(0, Seats.Length) == null && bound, "game ENet host on loopback");
        var connection = (ENetConnection)AccessTools.Field(typeof(ENetHost), "_connection").GetValue(host.NetHost)!;
        ushort port = (ushort)connection.GetLocalPort();
        using var wire = new Impairment(port, spectating ? "loss" : mode);
        Action? monitor = null;

        async Task Pump(Func<bool> done, int timeoutMs = 7_000)
        {
            long until = Environment.TickCount64 + timeoutMs;
            while (!done())
            {
                if (Environment.TickCount64 >= until)
                    throw new TimeoutException($"{mode}: ENet timed out with {host.ConnectedPeers.Count} peers, " +
                        $"{clients.Count(c => c.IsConnected)} clients.");
                wire.Tick();
                host.Update();
                foreach (var client in clients)
                    if (client.NetClient?.IsConnected == true) client.Update();
                monitor?.Invoke();
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            }
        }

        try
        {
            foreach (ulong seat in Seats[1..])
            {
                var client = new NetClientGameService(PeerVersionInfo.LocalDefault());
                var connect = new ENetClientConnectionInitializer(seat, Loopback, seat == 6 ? wire.Port : port)
                    .Connect(client, CancellationToken.None);
                await Pump(() => connect.IsCompleted);
                if (await connect is { } error) throw new InvalidOperationException("Connect failed " + error);
                clients.Add(client);
                await Pump(() => client.IsConnected && host.ConnectedPeers.Any(p => p.peerId == seat));
                host.SetPeerReadyForBroadcasting(seat);
            }
            Check(clients.Count == 5 && host.ConnectedPeers.Count == 5, "five native handshakes and six seats");
            var guest = clients[^1];
            Check((bool)recovery.GetMethod("ApplyHostGrace", Fields)!.Invoke(null, [host, 6UL])!,
                "extended host ENet for admitted seat");
            Check((bool)recovery.GetMethod("ApplyGuestGrace", Fields)!.Invoke(null, [guest])!,
                "extended guest ENet for matching host");

            if (spectating)
            {
                // Reproduce policies arriving before the guest has a RunState.
                var policies = recovery.Assembly.GetType("Sts2LanConnect.Scripts.LanClientPolicies", true)!;
                var attach = policies.GetMethod("Attach", Fields)!;
                object? Read(string key, NetClientGameService peer) =>
                    policies.GetMethod(key + "For", Fields)!.Invoke(null, [peer]);
                var sendPolicy = typeof(NetHostGameService).GetMethods().Single(m =>
                    m.Name == "SendMessage" && m.IsGenericMethod && m.GetParameters().Length == 2);
                attach.Invoke(null, [guest]);
                foreach (string key in new[] { "Proxy", "Loan" })
                {
                    var type = recovery.Assembly.GetType($"Sts2LanConnect.Scripts.Lan{key}Message", true)!;
                    var msg = Activator.CreateInstance(type)!;
                    var op = type.GetField("Op")!;
                    op.SetValue(msg, Enum.Parse(op.FieldType, "Policy"));
                    type.GetField("Flags")!.SetValue(msg, (byte)1);
                    sendPolicy.MakeGenericMethod(type).Invoke(host, [msg, guest.NetId]);
                    await Pump(() => Read(key, guest) != null);
                    var policy = Read(key, guest)!;
                    Check((bool)policy.GetType().GetProperty("Enabled")!.GetValue(policy)! &&
                        Read(key, clients[0]) == null, key + " policy survives loading for its connection only");
                }
                attach.Invoke(null, new object?[] { null });
                Check(Read("Proxy", guest) == null && Read("Loan", guest) == null,
                    "disconnected session leaves no cached policy");
            }

            LocalContext.NetId = 1;
            var unlock = new UnlockState([], [], 0, 0);
            var state = RunState.CreateForTest(Seats.Select(id =>
                Player.CreateForNewRun(ModelDb.Character<Ironclad>(), unlock, id)).ToList(), gameMode: gameMode, seed: "NATIVE");
            var load = spectating ? null : new LoadRunLobby(host, new ClosedLoadScreen(), new SerializableRun());
            if (load is not null) foreach (ulong id in Seats) load.Players.Add(new LoadRunLobbyPlayer { id = id });
            var lobby = new RunLobby(gameMode, host, null!, state, Seats.Select(id => new RunLobbyPlayer { id = id }));
            var sync = new CombatStateSynchronizer(host, lobby, state);
            try
            {
                SetManager("State", state);
                SetManager("NetService", host);
                SetManager("RunLobby", lobby);
                SetManager("CombatStateSynchronizer", sync);

                if (spectating)
                {
                    var spec = recovery.Assembly.GetType("Sts2LanConnect.Scripts.SpectatorSession", true)!;
                    var config = recovery.Assembly.GetType("Sts2LanConnect.Scripts.LanConnectConfig", true)!
                        .GetField("_data", Fields)!.GetValue(null)!;
                    var enabled = config.GetType().GetProperty("ExperimentalSpectator")!;
                    var active = spec.GetProperty("ActiveHost", Fields)!;
                    enabled.SetValue(config, false);
                    Check(active.GetValue(null) == null, $"{gameMode} spectator disabled by host");
                    enabled.SetValue(config, true);
                    Check(ReferenceEquals(active.GetValue(null), host), $"{gameMode} spectator host eligible");
                    var supported = spec.GetMethod("SupportsRun", Fields)!;
                    var custom = RunState.CreateForTest(gameMode: gameMode, isCustomGame: true, seed: "CUSTOM");
                    Check(!(bool)supported.Invoke(null, [custom])!, $"{gameMode} custom run remains excluded");
                    var dict = (System.Collections.IDictionary)spec.GetField("HostSpectators", Fields)!.GetValue(null)!;
                    var observer = new NetClientGameService(PeerVersionInfo.LocalDefault());
                    var connect = new ENetClientConnectionInitializer(7, Loopback, port).Connect(observer, CancellationToken.None);
                    await Pump(() => connect.IsCompleted);
                    Check(await connect is null, "spectator ENet transport connected");
                    clients.Add(observer);
                    await Pump(() => observer.IsConnected && dict.Contains(7UL));
                    Check(host.ConnectedPeers.Any(p => p.peerId == 7 && !p.readyForBroadcasting)
                        && !lobby.PlayerIds.Contains(7UL), "native RunLobby defers non-seat without granting gameplay");
                    string? response = null;
                    typeof(Probe).GetMethod(nameof(WatchReply), Fields)!
                        .MakeGenericMethod(recovery.Assembly.GetType("Sts2LanConnect.Scripts.SpectatorFrame", true)!)
                        .Invoke(null, [observer, (Action<string>)(value => response = value)]);
                    var send = spec.GetMethod("SendClient", Fields)!;
                    var step = send.GetParameters()[1].ParameterType;
                    send.Invoke(null, [observer, Enum.Parse(step, "Request"), 42UL, 0UL, null]);
                    await Pump(() => response == "Waiting" && dict[7UL] is { } work &&
                        (ulong)work.GetType().GetField("Attempt", Fields)!.GetValue(work)! == 42UL);
                    Check(observer.IsConnected && !host.ConnectedPeers.Single(p => p.peerId == 7).readyForBroadcasting,
                        "spectator request accepted before live rejoin filter, waits for safe map");
                    int chats = 0;
                    typeof(Probe).GetMethod(nameof(SendWaitingChat), Fields)!
                        .MakeGenericMethod(recovery.Assembly.GetType("Sts2LanConnect.Scripts.LanChatMessage", true)!)
                        .Invoke(null, [host, clients, observer, (Action)(() => chats++)]);
                    await Pump(() => chats == 1);
                    Check(chats == 1, $"{gameMode} waiting chat reaches host once");
                    // Optional replay of an existing map checkpoint through the native
                    // response codec. No save is written and no game scene is mounted.
                    if (gameMode == GameMode.Dread && Environment.GetEnvironmentVariable("FIX_DREAD_SAVE") is { } path)
                    {
                        var save = JsonSerializationUtility.FromJson<SerializableRun>(File.ReadAllText(path)).SaveData!;
                        Check(save is { GameMode: GameMode.Dread, IsCustomGame: false }, "read Dread map checkpoint");
                        SerializableRun? received = null;
                        observer.RegisterMessageHandler<ClientRejoinResponseMessage>((msg, sender) =>
                        {
                            if (sender == observer.HostNetId) received = msg.serializableRun;
                        });
                        host.SendMessage(new ClientRejoinResponseMessage { serializableRun = save }, observer.NetId);
                        await Pump(() => received != null);
                        var native = recovery.Assembly.GetType("Sts2LanConnect.Scripts.LiveRejoinNativeGuest", true)!;
                        var cursor = Activator.CreateInstance(native.GetNestedType("Cursor", Fields)!,
                            [1U, 1U, 1U, new uint[save.Players.Count], 1, 1, 2]);
                        Check(received!.GameMode == gameMode && received.Players.Select(p => p.NetId)
                            .SequenceEqual(save.Players.Select(p => p.NetId)) &&
                            (bool)native.GetMethod("CanRestore", Fields)!.Invoke(null, [received, cursor])!,
                            "Dread snapshot preserves mode and roster and passes native restore preflight");
                    }
                    if (gameMode == GameMode.Standard)
                    {
                        // A late Ready must not activate a replacement snapshot under the old attempt ID.
                        var work = dict[7UL]!;
                        work.GetType().GetField("SnapshotSent", Fields)!.SetValue(work, true);
                        work.GetType().GetField("SnapshotDeadline", Fields)!.SetValue(work, 0L);
                        send.Invoke(null, [observer, Enum.Parse(step, "Ready"), 42UL, 1UL, null]);
                        await Pump(() => !dict.Contains(7UL));
                        Check(response != "Active" && !host.ConnectedPeers.Any(p => p.peerId == 7 && p.readyForBroadcasting),
                            "expired spectator snapshot cannot activate or be reused");
                    }
                    else observer.Disconnect(NetError.Quit, true);
                    await Pump(() => !dict.Contains(7UL));
                    Check(lobby.PlayerIds.Count() == 6, "spectator departure preserves original six seats");
                    return;
                }

                int[] rng = new int[5], left = new int[5];
                foreach (var client in clients)
                {
                    int index = (int)client.NetId - 2;
                    client.RegisterMessageHandler<SyncRngMessage>((_, sender) => { if (sender == 1) rng[index]++; });
                    client.RegisterMessageHandler<PlayerLeftMessage>((m, sender) =>
                    {
                        if (sender == 1 && m.playerId == 6) left[index]++;
                    });
                    client.RegisterMessageHandler<SyncPlayerDataMessage>((_, _) => { });
                }

                // A single process has one static RunManager. Run the monitor's
                // two peer states separately with each service's actual clock.
                var ping = recovery.GetMethod("PingAfterRecovery", Fields)!;
                long next = (long)Time.GetTicksMsec();
                var hostState = new RecoveryState(next);
                var guestState = new RecoveryState(next);
                int probes = 0;
                void Sample(RecoveryState state, long now, ulong? stamp, bool hostSide)
                {
                    if (state.Sample(now, stamp is ulong t ? (long)t : null).Change != RecoveryState.Change.Recovered) return;
                    Check((bool)ping.Invoke(null, [hostSide ? 6UL : 1UL, hostSide])!, "fresh ENet probe on recovery");
                    probes++;
                }
                monitor = () =>
                {
                    long now = (long)Time.GetTicksMsec();
                    if (now < next || !guest.IsConnected || !host.ConnectedPeers.Any(p => p.peerId == 6)) return;
                    next = now + 1_000;
                    Sample(hostState, now, host.GetStatsForPeer(6)?.LastReceivedTime, true);
                    Sample(guestState, now, guest.GetStatsForPeer(guest.HostNetId)?.LastReceivedTime, false);
                };
                long start = wire.Start();
                sync.StartSync();
                var barrier = sync.WaitForSync();
                foreach (var client in clients)
                    client.SendMessage(new SyncPlayerDataMessage { player = state.GetPlayer(client.NetId)!.ToSerializable() });
                await Pump(() => Environment.TickCount64 - start > wire.DurationMs &&
                    (rng.All(x => x > 0) || !guest.IsConnected || left.Take(4).All(x => x > 0)), wire.DurationMs + 75_000);
                // Drain late packets so a duplicate RNG or a delayed departure also fails.
                long drainUntil = Environment.TickCount64 + 600;
                await Pump(() => Environment.TickCount64 >= drainUntil);

                GD.Print($"RESULT {mode} wall={Environment.TickCount64 - start}ms dropped={wire.Dropped}/{wire.Total} " +
                    $"host_peers={host.ConnectedPeers.Count} guest={guest.IsConnected} sync={barrier.IsCompletedSuccessfully} " +
                    $"rng={string.Join(',', rng)} left={string.Join(',', left)}");
                Check(wire.Dropped > 0, "the fault affected actual game traffic");
                if (mode is "long" or "blackout") Check(probes == 2, "one recovery probe on each end");
                Check(barrier.IsCompletedSuccessfully && rng.Take(4).All(x => x == 1) && clients.Take(4).All(c => c.IsConnected),
                    "four unaffected teammates proceed once");
                Check(guest.IsConnected && host.ConnectedPeers.Count == 5 && rng.All(x => x == 1) && left.Sum() == 0,
                    "original ENet recovers, zero seat loss");
            }
            finally
            {
                sync.Dispose();
                lobby.Dispose();
                load?.CleanUp(false, NetError.Quit);
            }
        }
        finally
        {
            recovery.GetMethod("Clear", Fields)!.Invoke(null, null);
            foreach (var client in clients)
                if (client.IsConnected) client.Disconnect(NetError.Quit, true);
            host.Disconnect(NetError.Quit, true);
        }
    }

    private static void SetManager(string name, object value) =>
        typeof(RunManager).GetField($"<{name}>k__BackingField", Fields)!.SetValue(RunManager.Instance, value);
}

// A load lobby still subscribed after the game has released its UI.
internal sealed class ClosedLoadScreen : ILoadRunLobbyListener
{
    public void RemotePlayerDisconnected(ulong playerId) => throw new ObjectDisposedException("MegaLabel");
    public void LocalPlayerDisconnected(NetErrorInfo reason) { }
    public void PlayerConnected(LoadRunLobbyPlayer player) { }
    public void PlayerReadyChanged(ulong playerId) { }
    public void BeginRun() { }
    public Task<bool> ShouldAllowRunToBegin() => Task.FromResult(false);
}
