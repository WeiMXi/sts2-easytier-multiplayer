using System.Text;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;

namespace Sts2LanConnect.Scripts;

// Current-room, host-originated view only. No endpoint, IP address, room key,
// nickname or Steam account is serialized. Player IDs already exist in the native room.
internal sealed class RoomTopologyMessage : INetMessage
{
    internal const int MaxRelays = 16, MaxGuests = 15, LabelBytes = 21, StrategyBytes = 21;
    internal readonly record struct Relay(uint Id, string Label, ushort Rtt);
    internal readonly record struct Player(ulong Id, uint Relay, bool Direct, ushort Rtt, ushort Loss, string Strategy, uint BackupRelay, bool BackupDirect)
    {
        public Player(ulong id, uint relay, bool direct, ushort rtt, ushort loss, string strategy)
            : this(id, relay, direct, rtt, loss, strategy, 0, false) { }
    }
    internal ulong Sequence;
    internal string HostStrategy = "";
    internal Relay[] Relays = [];
    internal Player[] Players = [];
    internal bool Valid;
    public bool ShouldBroadcast => false;
    public bool ShouldBuffer => false;
    public NetTransferMode Mode => NetTransferMode.Unreliable;
    public LogLevel LogLevel => LogLevel.Debug;

    internal static string Clean(string? value, int maxBytes)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var result = new StringBuilder();
        int used = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            // Published labels contain only display text, not address syntax.
            if (!Rune.IsLetterOrDigit(rune) && rune.Value is not (' ' or '·' or '.' or '×' or '%' or '/' or '-')) continue;
            if (used + rune.Utf8SequenceLength > maxBytes) break;
            result.Append(rune.ToString());
            used += rune.Utf8SequenceLength;
        }
        return result.ToString();
    }

    private static void WriteText(PacketWriter writer, string value, int max)
    {
        byte[] data = Encoding.UTF8.GetBytes(Clean(value, max));
        writer.WriteByte((byte)data.Length, 8);
        foreach (byte b in data) writer.WriteByte(b, 8);
    }

    private static bool HasBytes(PacketReader reader, int count) =>
        (long)reader.Buffer.Length * 8 - reader.BitPosition >= count * 8;

    private static string? ReadText(PacketReader reader, int max)
    {
        int length = reader.ReadByte(8);
        if (length > max || !HasBytes(reader, length)) return null;
        Span<byte> data = stackalloc byte[length];
        for (int i=0; i<length; i++) data[i] = reader.ReadByte(8);
        return Clean(Encoding.UTF8.GetString(data), max);
    }

    public void Serialize(PacketWriter writer)
    {
        writer.WriteULong(Sequence, 64);
        WriteText(writer, HostStrategy, StrategyBytes);
        writer.WriteByte((byte)Relays.Length, 8);
        foreach (var relay in Relays)
        {
            writer.WriteULong(relay.Id, 32);
            writer.WriteULong(relay.Rtt, 16);
            WriteText(writer, relay.Label, LabelBytes);
        }
        writer.WriteByte((byte)Players.Length, 8);
        foreach (var player in Players)
        {
            writer.WriteULong(player.Id, 64);
            writer.WriteULong(player.Relay, 32);
            writer.WriteULong(player.BackupRelay, 32);
            byte flags = (byte)((player.Direct ? 1 : 0) | (player.BackupDirect ? 2 : 0));
            writer.WriteByte(flags, 8);
            writer.WriteULong(player.Rtt, 16);
            writer.WriteULong(player.Loss, 16);
            WriteText(writer, player.Strategy, StrategyBytes);
        }
    }

    public void Deserialize(PacketReader reader)
    {
        Valid = false;
        if (!HasBytes(reader, 9)) return;
        Sequence = reader.ReadULong(64);
        string? hostStrategy = ReadText(reader, StrategyBytes);
        if (hostStrategy is null) return;
        if (!HasBytes(reader, 1)) return;
        int count = reader.ReadByte(8);
        if (Sequence == 0 || count > MaxRelays) return;
        var relays = new Relay[count];
        var relayIds = new HashSet<uint>();
        for (int i=0; i<count; i++)
        {
            if (!HasBytes(reader, 7)) return;
            uint id = (uint)reader.ReadULong(32);
            ushort rtt = (ushort)reader.ReadULong(16);
            string? name = ReadText(reader, LabelBytes);
            if (id == 0 || !relayIds.Add(id) || name is null) return;
            relays[i] = new(id, name, rtt);
        }
        if (!HasBytes(reader, 1)) return;
        count = reader.ReadByte(8);
        if (count > MaxGuests) return;
        var players = new Player[count];
        var playerIds = new HashSet<ulong>();
        for (int i=0; i<count; i++)
        {
            if (!HasBytes(reader, 22)) return;
            ulong id = reader.ReadULong(64);
            uint relay = (uint)reader.ReadULong(32);
            uint backupRelay = (uint)reader.ReadULong(32);
            byte flags = reader.ReadByte(8);
            bool direct = (flags & 1) != 0;
            bool backupDirect = (flags & 2) != 0;
            ushort rtt = (ushort)reader.ReadULong(16), loss = (ushort)reader.ReadULong(16);
            string? strategy = ReadText(reader, StrategyBytes);
            if (id == 0 || !playerIds.Add(id) || flags > 3 ||
                relay != 0 && (!relayIds.Contains(relay) || direct) ||
                backupRelay != 0 && (!relayIds.Contains(backupRelay) || backupDirect) ||
                direct && backupDirect ||
                loss > 10_000 && loss != ushort.MaxValue || strategy is null) return;
            players[i] = new(id, relay, direct, rtt, loss, strategy, backupRelay, backupDirect);
        }
        HostStrategy = hostStrategy;
        Relays = relays;
        Players = players;
        Valid = true;
    }

    internal static string CompactStrategy(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        string first = value.Split('\n', 2)[0];
        string routing = first.Contains("优先稳定") ? "稳" : first.Contains("优先低延迟") ? "快" :
            first.Contains("优先直连") ? "直" : "自";
        if (first.Contains("发包按成员设置")) return routing + " · 按成员";
        string tier = first.Contains("智能加速") ? "智能" : first.Contains("高可用") ? "高可用" :
            first.Contains("主备") ? "主备" : first.Contains("节省流量") ? "节流" : "单发";
        int marker = first.IndexOf("路 ", StringComparison.Ordinal);
        string multiplier = marker >= 0 ? new string(first[(marker+2)..].TakeWhile(ch=>char.IsAsciiDigit(ch) || ch=='.').ToArray()) : "";
        return Clean(routing + " · " + tier + (multiplier.Length == 0 ? "" : " " + multiplier + "×") +
            (first.Contains("等待恢复") ? " 待恢复" : ""), StrategyBytes);
    }

    internal static ushort Metric(double? value, double scale = 1) =>
        value is double v && double.IsFinite(v) && v >= 0 && v*scale < ushort.MaxValue
            ? (ushort)Math.Round(v*scale) : ushort.MaxValue;
    internal static double? Metric(ushort value, double scale = 1) =>
        value == ushort.MaxValue ? null : value / scale;
}

internal static class RoomTopologySession
{
    private const long Interval = 4_000, Ttl = 12_000;
    private static INetGameService? _service;
    private static RoomTopologyMessage? _latest;
    private static long _lastReceive, _nextSend;
    private static ulong _serial;
    private static readonly MessageHandlerDelegate<RoomTopologyMessage> Handler = Receive;

    internal static void Attach(INetGameService? service)
    {
        if (ReferenceEquals(service, _service)) return;
        if (_service is NetClientGameService old) old.UnregisterMessageHandler(Handler);
        _service = service;
        _latest = null;
        _nextSend = 0;
        if (_service is NetClientGameService guest) guest.RegisterMessageHandler(Handler);
    }

    private static void Receive(RoomTopologyMessage message, ulong source)
    {
        if (_service is not NetClientGameService { IsConnected:true } guest || source != guest.HostNetId ||
            !message.Valid || message.Players.Any(p => p.Id == source) ||
            _latest is { } old && message.Sequence <= old.Sequence) return;
        _latest = message;
        _lastReceive = Environment.TickCount64;
    }

    internal static bool NeedsTick => _service is NetHostGameService && Environment.TickCount64 >= _nextSend;

    internal static void Tick(INetGameService? current, EasyTierHudEndpoint? endpoint)
    {
        if (current is not NetHostGameService { IsConnected:true } host || !ReferenceEquals(current, _service) ||
            endpoint?.ManagedSnapshot is not { } take) return;
        long now = Environment.TickCount64;
        if (now < _nextSend) return;
        _nextSend = now + Interval;
        var members = host.ConnectedPeers.Where(x=>x.readyForBroadcasting && x.peerId != 0 && !SpectatorSession.IsHostSpectator(x.peerId))
            .Select(x=>x.peerId).Distinct().Order().Take(RoomTopologyMessage.MaxGuests).ToArray();
        if (members.Length == 0) return;
        try
        {
            var rows = take().Peers;
            var relays = rows.Where(p=>p.Public && p.Id != 0).DistinctBy(p=>p.Id).Take(RoomTopologyMessage.MaxRelays)
                .Select(p=>new RoomTopologyMessage.Relay(p.Id, RoomTopologyMessage.Clean(p.Name, RoomTopologyMessage.LabelBytes),
                    RoomTopologyMessage.Metric(p.LinkMs))).ToArray();
            var relayIds = relays.Select(p=>p.Id).ToHashSet();
            var routes = rows.Where(p=>!p.Public && !p.Local)
                .Select(p=>(Peer:p, Member:EasyTierHudRoster.Find(endpoint,p)))
                .Where(x=>x.Member is not null).DistinctBy(x=>x.Member!.GameId)
                .ToDictionary(x=>x.Member!.GameId,x=>x.Peer);
            var packet = new RoomTopologyMessage
            {
                Sequence = ++_serial,
                HostStrategy = RoomTopologyMessage.CompactStrategy(rows.FirstOrDefault(p=>p.Local)?.PacketStrategy),
                Relays = relays,
                Players = members.Select(id=>
                {
                    routes.TryGetValue(id, out var peer);
                    var quality = EasyTierNetworkHud.SampleGame(host, id, (long)Godot.Time.GetTicksMsec());
                    bool isDirect = peer?.Hops == 1;
                    bool isBackupDirect = !isDirect && peer is not null && peer.BackupHop == peer.Id && peer.Id != 0;
                    uint backupRelay = !isBackupDirect && peer is not null && relayIds.Contains(peer.BackupHop) ? peer.BackupHop : 0;
                    return new RoomTopologyMessage.Player(id,
                        peer is { Hops: not 1 } && relayIds.Contains(peer.NextHop) ? peer.NextHop : 0,
                        isDirect, RoomTopologyMessage.Metric(quality.Rtt), RoomTopologyMessage.Metric(quality.Loss, 10_000),
                        RoomTopologyMessage.CompactStrategy(peer?.PacketStrategy),
                        backupRelay, isBackupDirect);
                }).ToArray(),
            };
            foreach (ulong id in members) host.SendMessage(packet, id);
        }
        catch (InvalidOperationException) { /* The optional HUD must not interrupt the game. */ }
        catch (KeyNotFoundException) { }
    }

    internal static EasyTierHudPeer[]? Read(INetGameService? current)
    {
        if (current is not NetClientGameService { IsConnected:true } guest || !ReferenceEquals(guest,_service) ||
            _latest is not { } packet || Environment.TickCount64 - _lastReceive >= Ttl) return null;
        // Synthetic graph IDs are local to this view, in namespaces that cannot collide.
        var relayIds = packet.Relays.Select((r,i)=>(r.Id,IdOnGraph:(uint)i+2)).ToDictionary(x=>x.Id,x=>x.IdOnGraph);
        var result = new List<EasyTierHudPeer>(1 + packet.Relays.Length + packet.Players.Length)
        {
            new(1,"房主",0,guest.HostNetId,null,null,true,false,0,0,null,null,null,null,null) { PacketStrategy = packet.HostStrategy }
        };
        foreach (var relay in packet.Relays)
            result.Add(new(relayIds[relay.Id],relay.Label.Length > 0 ? relay.Label : "中继",
                0,0,null,null,false,true,1,1,RoomTopologyMessage.Metric(relay.Rtt),null,null,null,null));
        int index = 0;
        foreach (var player in packet.Players)
        {
            uint graphId = (uint)100 + (uint)index;
            uint hop = player.Direct ? 1 : relayIds.GetValueOrDefault(player.Relay);
            uint backupHop = player.BackupDirect ? graphId : relayIds.GetValueOrDefault(player.BackupRelay);
            result.Add(new(graphId,"玩家 "+(++index),0,player.Id,null,null,false,false,hop,
                player.Direct ? 1 : hop != 0 ? 2 : 0,RoomTopologyMessage.Metric(player.Rtt),null,null,null,null)
            {
                LinkLoss = RoomTopologyMessage.Metric(player.Loss,10_000),
                ManagedFirstHop = hop != 0 && !player.Direct,
                BackupHop = backupHop,
                PacketStrategy = player.Strategy,
            });
        }
        return result.ToArray();
    }

    internal static EasyTierNetworkHud.Quality? ReadHostQualityForPlayer(INetGameService? current, ulong playerId)
    {
        if (current is not NetClientGameService { IsConnected:true } guest || !ReferenceEquals(guest,_service) ||
            _latest is not { } packet || Environment.TickCount64 - _lastReceive >= Ttl) return null;
        foreach (var player in packet.Players)
        {
            if (player.Id == playerId)
                return new(RoomTopologyMessage.Metric(player.Rtt), RoomTopologyMessage.Metric(player.Loss, 10_000), true);
        }
        return null;
    }

    internal static Dictionary<ulong, EasyTierNetworkHud.Quality>? ReadHostQualityMap(INetGameService? current)
    {
        if (current is not NetClientGameService { IsConnected:true } guest || !ReferenceEquals(guest,_service) ||
            _latest is not { } packet || Environment.TickCount64 - _lastReceive >= Ttl) return null;
        var map = new Dictionary<ulong, EasyTierNetworkHud.Quality>(packet.Players.Length);
        foreach (var player in packet.Players)
            map[player.Id] = new(RoomTopologyMessage.Metric(player.Rtt), RoomTopologyMessage.Metric(player.Loss, 10_000), true);
        return map;
    }
}
