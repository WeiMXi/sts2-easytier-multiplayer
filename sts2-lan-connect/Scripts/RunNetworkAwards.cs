using System.Buffers.Binary;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Runs;
using ManagedProof;

namespace Sts2LanConnect.Scripts;

internal sealed class RunNetworkAwardsMessage : INetMessage
{
    internal const int MaxRows = 15;
    internal bool Valid;
    internal ulong Key, Serial;
    internal RunNetworkAwardRow[] Rows = [];
    public bool ShouldBroadcast => false;
    public bool ShouldBuffer => false;
    public NetTransferMode Mode => NetTransferMode.Reliable;
    public LogLevel LogLevel => LogLevel.Debug;

    public void Serialize(PacketWriter writer)
    {
        writer.WriteULong(Key,64);
        writer.WriteULong(Serial,64);
        writer.WriteByte((byte)Rows.Length,8);
        foreach (var r in Rows)
        {
            writer.WriteULong(r.Id,64); writer.WriteULong(r.Delay,32); writer.WriteULong(r.Loss,32);
            writer.WriteULong(r.Switches,32); writer.WriteULong(r.Disconnects,32);
            writer.WriteULong(r.Bytes,64); writer.WriteULong(r.Hops,32);
        }
    }

    public void Deserialize(PacketReader reader)
    {
        Valid = false;
        Rows = [];
        const int headerBits = 64 + 64 + 8;
        const int rowBits = 64 + 4 * 32 + 64 + 32;
        if ((long)reader.Buffer.Length * 8 - reader.BitPosition < headerBits) return;
        Key = reader.ReadULong(64);
        Serial = reader.ReadULong(64);
        int count = reader.ReadByte(8);
        if (count > MaxRows || Key == 0 || Serial == 0 ||
            (long)reader.Buffer.Length * 8 - reader.BitPosition < count * rowBits) return;
        var rows = new RunNetworkAwardRow[count];
        var ids = new HashSet<ulong>();
        for (int i=0; i<count; i++)
        {
            ulong id = reader.ReadULong(64);
            uint delay = (uint)reader.ReadULong(32), loss = (uint)reader.ReadULong(32),
                switches = (uint)reader.ReadULong(32), disconnected = (uint)reader.ReadULong(32);
            ulong bytes = reader.ReadULong(64);
            uint hops = (uint)reader.ReadULong(32);
            if (id == 0 || !ids.Add(id) ||
                delay != uint.MaxValue && delay > 6000000 ||
                loss != uint.MaxValue && loss > 10000 ||
                hops != uint.MaxValue && hops is <100 or >200) return;
            rows[i] = new(id,delay,loss,switches,disconnected,bytes,hops);
        }
        Rows = rows;
        Valid = true;
    }
}

internal static class RunNetworkAwards
{
    private sealed record Scope(string Room, string Seed, long Start, bool Host);
    private static readonly FieldInfo? StartTime = typeof(RunManager).GetField("_startTime", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly Dictionary<ulong,(RunNetworkAwardCounter Counter, string Name)> Members = [];
    private static readonly HashSet<ulong> Present = [];
    private static readonly MessageHandlerDelegate<RunNetworkAwardsMessage> Handler = Receive;
    private static INetGameService? _attached;
    private static string? _room;
    private static Scope? _scope;
    private static RunState? _run;
    private static long _nextSample;
    private static ulong _wireKey, _serial, _localPlayerId;
    private static bool _initialRosterObserved;
    private static RunNetworkAwardsMessage? _remote;
    private static RunNetworkAwardResult[]? _final;

    internal static void Attach(INetGameService? service, EasyTierRoom? room)
    {
        if (ReferenceEquals(service,_attached)) return;
        if (_attached is NetHostGameService oldHost) oldHost.ClientDisconnected -= OnClientDisconnected;
        if (_attached is NetClientGameService oldGuest) oldGuest.UnregisterMessageHandler(Handler);
        _attached = service;
        _room = room?.Name;
        if (service is NetHostGameService host) host.ClientDisconnected += OnClientDisconnected;
        if (service is NetClientGameService guest)
        {
            guest.RegisterMessageHandler(Handler);
        }
    }

    private static bool MatchCurrent(out INetGameService service, out RunState state, out Scope scope)
    {
        service = null!; state = null!; scope = null!;
        var manager = RunManager.Instance;
        if (manager is null || _attached is not { } attached || _room is null ||
            !ReferenceEquals(manager.NetService,attached) ||
            manager.DebugOnlyGetState() is not { } run ||
            StartTime?.GetValue(manager) is not long start || start < 0) return false;
        service = attached; state = run;
        scope = new(_room,run.Rng.StringSeed,start,attached is NetHostGameService);
        return true;
    }

    private static void Enter(Scope scope, RunState state, ulong localPlayerId)
    {
        _run = state;
        _localPlayerId = localPlayerId;
        if (_scope == scope) return;
        _scope = scope; _nextSample = 0; _initialRosterObserved = false;
        _final = null; _remote = null; Members.Clear(); Present.Clear();
        _wireKey = BinaryPrimitives.ReadUInt64LittleEndian(
            SHA256.HashData(Encoding.UTF8.GetBytes(scope.Room+"\0"+scope.Seed))) | 1;
    }

    private static void OnClientDisconnected(ulong id, NetErrorInfo reason)
    {
        if (RunManager.Instance is not { } manager) return;
        if (_attached is not NetHostGameService || _final is not null || !ReferenceEquals(_run, manager.DebugOnlyGetState())
            || manager.HasRunEnded || !Members.TryGetValue(id, out var current)) return;
        bool network = !reason.SelfInitiated && reason.GetReason() is NetError.Timeout or NetError.UnknownNetworkError;
        if (network) { current.Counter.Left(true); Present.Remove(id); }
        else if (reason.GetReason() == NetError.Kicked ||
            (reason.GetReason() == NetError.Quit && manager.IsInProgress && !EasyTierSession.AwardsQuickReloadHeld))
        {
            current.Counter.Left(false);
            Present.Remove(id);
        }
    }

    internal static void Tick()
    {
        try
        {
            var manager = RunManager.Instance;
            if (manager is null || !MatchCurrent(out var service,out var state,out var scope)) return;
            Enter(scope,state,service.NetId);
            if (manager.HasRunEnded) { FinishHost(service); return; }
            if (!manager.IsInProgress || manager.IsCleaningUp || service is not NetHostGameService { IsConnected:true } host) return;
            long now = Environment.TickCount64;
            if (now < _nextSample) return;
            _nextSample = now + EasyTierHudPollCadence.RefreshMs;

            var roster = state.Players.Select(p=>p.NetId).ToHashSet();
            var admitted = host.ConnectedPeers.Where(p=>p.readyForBroadcasting && roster.Contains(p.peerId)).Select(p=>p.peerId)
                .Distinct().Where(id=>id!=0 && id!=host.NetId).Take(RunNetworkAwardsMessage.MaxRows).ToArray();
            bool first = !_initialRosterObserved;
            _initialRosterObserved |= admitted.Length != 0;
            var admittedSet = admitted.ToHashSet();
            foreach (var (id, member) in Members)
                if (!admittedSet.Contains(id)) member.Counter.MissedPath();
            Present.Clear();
            var endpoint=EasyTierSession.GetHudEndpointForService(host);
            var bonded=EasyTierSession.DiagnosticsBond;
            // Read only bounded, authenticated member routes and counters. No rendered HUD,
            // JSON/platform CLI, history copy, or network probe is involved.
            var routes = bonded is not null && endpoint is not null
                ? bonded.AwardTargets(admitted.Select(id=>EasyTierHudRoster.DirectToken(endpoint,id)).OfType<string>())
                : null;
            foreach (ulong id in admitted)
            {
                Present.Add(id);
                if (!Members.TryGetValue(id,out var member))
                {
                    if (Members.Count >= RunNetworkAwardsMessage.MaxRows) continue;
                    member=(new(first),Name(id));
                    Members.Add(id,member);
                }
                var quality = EasyTierGameQuality.Current is { } q && ReferenceEquals(q.Service,host)
                    ? q.For(id) : EasyTierNetworkHud.SampleGame(host,id,(long)Godot.Time.GetTicksMsec());
                member.Counter.Sample(quality.Rtt,quality.Loss);
                if (routes is not null && endpoint is not null && EasyTierHudRoster.DirectToken(endpoint,id) is { } token &&
                    routes.TryGetValue(token,out uint target) && bonded?.TryAwardCounters(target) is { } path)
                    member.Counter.Path(path.Identity,path.Bytes,path.Switches,path.Hops,path.Interruptions);
                else
                    member.Counter.MissedPath();
            }
        }
        catch (InvalidOperationException) { }
        catch (KeyNotFoundException) { }
    }

    private static void FinishHost(INetGameService? service)
    {
        if (_scope?.Host != true || _final is not null || Members.Count == 0) return;
        var host = service as NetHostGameService;
        var rows = Members.OrderBy(x=>x.Key).Select(p=>p.Value.Counter.Result(p.Key,Present.Contains(p.Key))).ToArray();
        _final = RunNetworkAwardRanking.Rank(rows, Name);
        if (host is not { IsConnected:true }) return;
        var packet = new RunNetworkAwardsMessage { Key = _wireKey, Serial = ++_serial, Rows = rows };
        foreach (ulong id in host.ConnectedPeers.Where(p=>p.readyForBroadcasting && Members.ContainsKey(p.peerId)).Select(p=>p.peerId).Distinct().Take(RunNetworkAwardsMessage.MaxRows))
        {
            try { host.SendMessage(packet,id); }
            catch (InvalidOperationException) { }
            catch (KeyNotFoundException) { }
        }
    }

    private static void Receive(RunNetworkAwardsMessage message, ulong source)
    {
        if (_attached is not NetClientGameService guest || guest.HostNetId != source || !message.Valid ||
            !MatchCurrent(out _,out var state,out var scope)) return;
        Enter(scope,state,guest.NetId);
        if (message.Key != _wireKey || _remote is { } prior && message.Serial <= prior.Serial) return;
        var ids = state.Players.Select(p=>p.NetId).ToHashSet();
        if (message.Rows.Any(r=>r.Id==source || !ids.Contains(r.Id))) return;
        _remote = message;
    }

    internal static RunNetworkAwardResult[] Snapshot(RunState? endedRun = null)
    {
        try
        {
            var manager = RunManager.Instance;
            // The native Game Over screen retains its RunState even when the
            // native service or RunManager has already begun teardown. Never
            // reuse awards for a different run shown by the same UI node type.
            if (endedRun is null)
            {
                if (manager is null || !manager.HasRunEnded) return [];
                endedRun = manager.DebugOnlyGetState();
            }
            if (endedRun is null || !ReferenceEquals(endedRun,_run)) return [];
            FinishHost(_attached);
            return _final ?? (_remote is { } report ? RunNetworkAwardRanking.Rank(report.Rows,Name) : []);
        }
        catch (InvalidOperationException) { return []; }
        catch (KeyNotFoundException) { return []; }
    }

    internal static RunNetworkAwardResult[] SelectForPlayer(IEnumerable<RunNetworkAwardResult> awards, ulong playerId)
        => playerId == 0 ? [] : awards.Where(a => a.PlayerId == playerId)
            .DistinctBy(a => a.Award).OrderBy(a => a.Award).ToArray();

    internal static RunNetworkAwardResult[] SnapshotForLocalPlayer(RunState endedRun)
    {
        // Snapshot also finalizes/broadcasts on the host, even though the
        // host's own socket is not a competitor against its clients.
        var awards = Snapshot(endedRun);
        return ReferenceEquals(endedRun,_run) ? SelectForPlayer(awards,_localPlayerId) : [];
    }

    private static string Name(ulong id)
    {
        if (LanPlayerProfileRegistry.GetKnownName(id) is { } known) return known;
        if (Members.TryGetValue(id,out var saved)) return saved.Name;
        int ordinal = 0;
        if (_run is { } run)
            foreach (var player in run.Players)
            {
                ordinal++;
                if (player.NetId == id) return $"玩家 {ordinal}";
            }
        return "队友";
    }
}
