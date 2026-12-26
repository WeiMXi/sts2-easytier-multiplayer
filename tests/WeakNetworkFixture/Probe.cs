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
            var cases = (Environment.GetEnvironmentVariable("NET_CASES") ?? "loss,burst,long")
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

        var recovery = ModType("EasyTierRunRecovery");
        foreach (string mode in cases)
            await RunCase(recovery, mode);
    }

    private async Task RunCase(Type recovery, string mode)
    {
        GD.Print("Running six seats ", mode);
        var host = new NetHostGameService(PeerVersionInfo.LocalDefault());
        var clients = new List<NetClientGameService>();
        bound = false;
        Check(host.StartENetHost(0, Seats.Length) == null && bound, "game ENet host on loopback");
        var connection = (ENetConnection)AccessTools.Field(typeof(ENetHost), "_connection").GetValue(host.NetHost)!;
        ushort port = (ushort)connection.GetLocalPort();
        using var wire = new Impairment(port, mode);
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

            LocalContext.NetId = 1;
            var unlock = new UnlockState([], [], 0, 0);
            var state = RunState.CreateForTest(Seats.Select(id =>
                Player.CreateForNewRun(ModelDb.Character<Ironclad>(), unlock, id)).ToList(), seed: "NATIVE");
            var load = new LoadRunLobby(host, new ClosedLoadScreen(), new SerializableRun());
            foreach (ulong id in Seats) load.Players.Add(new LoadRunLobbyPlayer { id = id });
            var lobby = new RunLobby(GameMode.Standard, host, null!, state, Seats.Select(id => new RunLobbyPlayer { id = id }));
            var sync = new CombatStateSynchronizer(host, lobby, state);
            try
            {
                SetManager("State", state);
                SetManager("NetService", host);
                SetManager("RunLobby", lobby);
                SetManager("CombatStateSynchronizer", sync);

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
                load.CleanUp(false, NetError.Quit);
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
