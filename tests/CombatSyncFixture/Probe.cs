using System.Reflection;
using System.Runtime.Loader;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Unlocks;

// Six real players, both native lobbies and the real combat barrier. Only the
// transport and the old screen listener are simulated. No Steam or sockets.
public partial class Probe : Godot.Node
{
    const BindingFlags Fields = BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    static int checks;

    public override void _Ready()
    {
        try
        {
            string data = Path.GetFullPath(Environment.GetEnvironmentVariable("FIX_GAME_DATA")!);
            string mod = Path.GetFullPath(Environment.GetEnvironmentVariable("FIX_MOD")!);
            var context = AssemblyLoadContext.GetLoadContext(typeof(Probe).Assembly)!;
            context.Resolving += (c, name) =>
            {
                string path = Path.Combine(data, name.Name + ".dll");
                return File.Exists(path) ? c.LoadFromAssemblyPath(path) : null;
            };
            RunSuite(context, mod);
            Godot.GD.Print($"PASS all {checks} combat sync checks");
            GetTree().Quit();
        }
        catch (Exception ex)
        {
            Godot.GD.PrintErr(ex.ToString());
            GetTree().Quit(1);
        }
    }

    static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException("FAIL " + label);
        ++checks;
        Godot.GD.Print("PASS ", label);
    }

    static void RunSuite(AssemblyLoadContext context, string path)
    {
        typeof(ModManager).GetField("<State>k__BackingField", Fields)!.SetValue(null, ModManagerState.Initialized);
        AssemblyInfo.Init();
        ModelDb.Init(ModelDb.AllAbstractModelSubtypes);
        ModelIdSerializationCache.Init();
        ModelDb.InitIds();

        // Reproduce the old host failure before installing the Harmony prefix.
        var baseline = new Scenario(host: true);
        baseline.ReceiveFour();
        try { baseline.Disconnect(); }
        catch (ObjectDisposedException) { }
        Check(baseline.View.Calls == 1 && baseline.Pending && baseline.Lobby.Players.Count == 6 &&
              baseline.Wire.Sent.Single() is PlayerLeftMessage,
              "control: stale listener interrupts the host after PlayerLeft and before RNG");

        var client = new Scenario(host: false);
        client.ReceiveFour();
        try { client.Disconnect(); }
        catch (TargetInvocationException ex) when (ex.InnerException is ObjectDisposedException) { }
        Check(client.View.Calls == 1 && client.Pending, "control: stale guest listener touches disposed UI");

        var recovery = context.LoadFromAssemblyPath(path).GetType("Sts2LanConnect.Scripts.CombatSyncRecovery", true)!;
        recovery.GetMethod("Install", Fields)!.Invoke(null, null);
        CheckManualRemoval(recovery);
        foreach (bool host in new[] { true, false })
        {
            string side = host ? "host" : "guest";
            var current = new Scenario(host);
            SetManager("RunLobby", null);
            current.View.Expired = false;
            current.Disconnect();
            Check(current.View.Calls == 1 && current.Load.Players.Count == 5, side + " active load lobby keeps its callbacks");

            var other = new Scenario(host);
            _ = new Scenario(host);
            other.View.Expired = false;
            other.Disconnect();
            Check(other.View.Calls == 1 && other.Load.Players.Count == 5, side + " different service keeps its callbacks");

            var late = new Scenario(host);
            late.ReceiveFour();
            Check(late.Pending && late.Wire.Sent.Count == 0, side + " waits at four of five remote messages");
            late.ReceivePlayer(6);
            if (host)
                Check(late.Complete && late.Wire.Sent.Single() is SyncRngMessage, "host emits RNG once after late arrival");
            else
            {
                Check(late.Pending, "guest still waits for RNG after late arrival");
                late.ReceiveRng();
                Check(late.Complete && late.Wire.Sent.Count == 0, "guest completes after all players and RNG");
            }

            var quit = new Scenario(host);
            quit.ReceiveFour();
            quit.Disconnect();
            Check(quit.View.Calls == 0 && quit.Lobby.PlayerIds.SequenceEqual(new ulong[] { 1, 2, 3, 4, 5 }),
                side + " skips stale UI and RunLobby removes only the departed seat");
            if (host)
                Check(quit.Complete && quit.Wire.Sent is [PlayerLeftMessage { playerId: 6 }, SyncRngMessage],
                    "host broadcasts exactly one PlayerLeft followed by one RNG");
            else
            {
                Check(quit.Pending, "guest does not fabricate RNG on disconnect");
                quit.ReceiveRng();
                Check(quit.Complete && quit.Wire.Sent.Count == 0, "guest completes on receiving RNG");
            }

            // Data and departure may reach the lobby in either order.
            var early = new Scenario(host);
            early.Disconnect();
            Check(early.Pending, side + " still needs data from connected peers after early departure");
            early.ReceiveFour();
            if (!host) early.ReceiveRng();
            Check(early.Complete, side + " early departure also recovers");
        }
    }

    static void CheckManualRemoval(Type recovery)
    {
        var removed = new Scenario(host: true);
        removed.ReceiveFour();
        recovery.GetMethod("RemoveDelayedPeer", Fields)!.Invoke(null, [removed.Wire, 6UL]);
        Check(removed.Wire.Removal is (6, NetError.Kicked, false) && removed.Complete &&
            removed.Wire.Sent is [PlayerLeftMessage { playerId: 6 }, SyncRngMessage],
            "manual removal delivers the kick reason before closing and releases combat exactly once");

        // The native host and guest both report SelfInitiated=false on this path.
        var kicked = new NetErrorInfo(removed.Wire.Removal!.Value.Reason, false);
        var timeout = new NetErrorInfo(NetError.Timeout, false);
        Type ModType(string name) => recovery.Assembly.GetType("Sts2LanConnect.Scripts." + name, true)!;
        var unexpected = ModType("EasyTierSteamInvites").GetMethod("Unexpected", Fields)!;
        Check(!(bool)unexpected.Invoke(null, [kicked])! && (bool)unexpected.Invoke(null, [timeout])!,
            "a kick cannot arm automatic rejoin, a real timeout still can");

        // Give the real award callback one member with enough samples to
        // qualify for full attendance, then simulate that member returning.
        var awards = ModType("RunNetworkAwards");
        var members = (System.Collections.IDictionary)awards.GetField("Members", Fields)!.GetValue(null)!;
        var counterType = ModType("RunNetworkAwardCounter");
        var counter = Activator.CreateInstance(counterType, Fields, null, [true], null)!;
        for (int i = 0; i < 3; ++i) counterType.GetMethod("Sample", Fields)!.Invoke(counter, [20d, 0d]);
        uint Count()
        {
            var row = counterType.GetMethod("Result", Fields)!.Invoke(counter, [6UL, true])!;
            return (uint)row.GetType().GetProperty("Disconnects")!.GetValue(row)!;
        }
        var callback = awards.GetMethod("OnClientDisconnected", Fields)!;
        var member = Activator.CreateInstance(members.GetType().GetGenericArguments()[1], [counter, "Player"]);
        members.Add(6UL, member);
        awards.GetField("_attached", Fields)!.SetValue(null, new NetHostGameService(PeerVersionInfo.LocalDefault()));
        awards.GetField("_run", Fields)!.SetValue(null, RunManager.Instance.DebugOnlyGetState());
        Check(Count() == 0, "admitted player starts eligible for full attendance");
        callback.Invoke(null, [6UL, kicked]);
        Check(Count() == uint.MaxValue, "kicked player earns neither full attendance nor a disconnect");
        callback.Invoke(null, [6UL, timeout]);
        Check(Count() == 1, "a subsequent true timeout still counts exactly once");
        members.Clear();
        awards.GetField("_attached", Fields)!.SetValue(null, null);
        awards.GetField("_run", Fields)!.SetValue(null, null);
    }

    static void SetManager(string name, object? value) =>
        typeof(RunManager).GetField($"<{name}>k__BackingField", Fields)!.SetValue(RunManager.Instance, value);

    sealed class Scenario
    {
        public readonly RunLobby Lobby;
        public readonly LoadRunLobby Load;
        public readonly WireProxy Wire;
        public readonly LoadScreen View = new();
        readonly RunState state;
        readonly Task result;
        public bool Pending => !result.IsCompleted;
        public bool Complete => result.IsFaulted ? throw result.Exception! : result.IsCompletedSuccessfully;

        public Scenario(bool host)
        {
            INetGameService net = host ? DispatchProxy.Create<IHostWire, WireProxy>()
                : DispatchProxy.Create<INetGameService, WireProxy>();
            Wire = (WireProxy)(object)net;
            Wire.Host = host;
            ulong[] ids = [1, 2, 3, 4, 5, 6];
            LocalContext.NetId = net.NetId;
            var unlock = new UnlockState([], [], 0, 0);
            var players = ids.Select(id => Player.CreateForNewRun(ModelDb.Character<Ironclad>(), unlock, id)).ToList();
            state = RunState.CreateForTest(players, seed: "SYNCTEST");

            // LoadRunLobby is still subscribed while RunLobby takes over the same service.
            Load = new LoadRunLobby(net, View, new SerializableRun());
            foreach (ulong id in ids) Load.Players.Add(new LoadRunLobbyPlayer { id = id });
            Lobby = new RunLobby(GameMode.Standard, net, null!, state, ids.Select(id => new RunLobbyPlayer { id = id }));
            var sync = new CombatStateSynchronizer(net, Lobby, state);
            SetManager("State", state);
            SetManager("NetService", net);
            SetManager("RunLobby", Lobby);
            SetManager("CombatStateSynchronizer", sync);
            sync.StartSync();
            if (Wire.Sent.Single() is not SyncPlayerDataMessage) throw new Exception("Missing local sync");
            Wire.Sent.Clear();
            result = sync.WaitForSync();
        }

        public void ReceiveFour()
        {
            for (ulong id = 1; id < 6; id++) if (id != Wire.LocalId) ReceivePlayer(id);
        }

        public void ReceivePlayer(ulong id) =>
            Wire.Emit(new SyncPlayerDataMessage { player = state.GetPlayer(id)!.ToSerializable() }, id);

        public void ReceiveRng() => Wire.Emit(new SyncRngMessage
        {
            rng = state.Rng.ToSerializable(), sharedRelicGrabBag = state.SharedRelicGrabBag.ToSerializable()
        }, 1);

        public void Disconnect()
        {
            if (Wire.Host) Wire.Left!(6, new NetErrorInfo(NetError.Timeout, false));
            else Wire.Emit(new PlayerLeftMessage(6), 1);
        }
    }
}

public interface IHostWire : INetGameService, INetHostGameService { }

public class WireProxy : DispatchProxy
{
    public bool Host;
    public (ulong Id, NetError Reason, bool Now)? Removal;
    public ulong LocalId => Host ? 1UL : 2UL;
    public Action<ulong, NetErrorInfo>? Left;
    public readonly List<object> Sent = [];
    readonly Dictionary<Type, List<Delegate>> handlers = [];

    public void Emit<T>(T message, ulong sender)
    {
        foreach (var callback in handlers[typeof(T)]) callback.DynamicInvoke(message, sender);
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        switch (method?.Name)
        {
            case "get_NetId": return LocalId;
            case "get_Type": return Host ? NetGameType.Host : NetGameType.Client;
            case "get_IsConnected": return true;
            case "DisconnectClient":
                Removal = ((ulong)args![0]!, (NetError)args[1]!, (bool)args[2]!);
                Left!(Removal.Value.Id, new NetErrorInfo(Removal.Value.Reason, false));
                return null;
            case "add_ClientDisconnected": Left += (Action<ulong, NetErrorInfo>)args![0]!; return null;
            case "RegisterMessageHandler":
                var type = method.GetGenericArguments()[0];
                if (!handlers.TryGetValue(type, out var list)) handlers.Add(type, list = []);
                list.Add((Delegate)args![0]!);
                return null;
            case "SendMessage": Sent.Add(args![0]!); return null;
            default:
                if (method?.Name.StartsWith("add_") == true) return null;
                throw new NotSupportedException(method?.Name);
        }
    }
}

sealed class LoadScreen : ILoadRunLobbyListener
{
    public int Calls;
    public bool Expired = true;
    public void RemotePlayerDisconnected(ulong playerId)
    {
        ++Calls;
        if (Expired) throw new ObjectDisposedException("MegaLabel");
    }
    public void LocalPlayerDisconnected(NetErrorInfo reason) { }
    public void PlayerConnected(LoadRunLobbyPlayer player) { }
    public void PlayerReadyChanged(ulong playerId) { }
    public void BeginRun() { }
    public Task<bool> ShouldAllowRunToBegin() => Task.FromResult(false);
}
