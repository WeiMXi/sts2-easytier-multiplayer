using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Sts2LanConnect.Scripts;

internal sealed class EasyTierHudEndpoint(string token, string hostname, ulong steamId, int configuredPeerCount = 0, bool latencyFirst = false, bool recoveryGrace = false)
{
    internal Func<EasyTierHudSnapshot>? ManagedSnapshot { get; init; }
    internal string Token { get; } = token;
    internal string Hostname { get; } = hostname;
    internal ulong SteamId { get; } = steamId;
    // The source catalog, room code and this client's selected links are different sets.
    internal int EnabledSourceCount { get; init; }
    internal int ResolvedRelayCount { get; init; }
    internal int RoomRelayCount { get; init; }
    internal int ConfiguredPeerCount { get; } = configuredPeerCount;
    internal bool LatencyFirst { get; } = latencyFirst;
    internal bool RecoveryGrace { get; } = recoveryGrace;
}

internal sealed record EasyTierHudPeer(
    uint Id, string Name, ulong SteamId, ulong GameId, string? Token, string? Ip, bool Local, bool Public,
    uint NextHop, int Hops, double? LinkMs, ulong? RxPackets, ulong? TxPackets, ulong? RxBytes, ulong? TxBytes)
{
    internal string? Version { get; init; }
    internal string? Nat { get; init; }
    internal string? Tunnel { get; init; }
    internal double? LinkLoss { get; init; }
    internal string? ManagedDetail { get; init; }
    internal string? PacketStrategy { get; init; }
    internal bool ManagedFirstHop { get; init; }
    internal string Received => Traffic(RxPackets, RxBytes);
    internal string Sent => Traffic(TxPackets, TxBytes);
    private static string Traffic(ulong? packets, ulong? bytes) =>
        $"{(packets.HasValue ? packets.Value.ToString("N0", CultureInfo.InvariantCulture) : "—")} 包 / {FormatBytes(bytes)}";
    private static readonly string[] SizeUnits = ["B", "KiB", "MiB", "GiB", "TiB"];
    internal static string FormatBytes(ulong? bytes)
    {
        if (!bytes.HasValue) return "—";
        double value = bytes.Value;
        int unit = 0;
        while (value >= 1024 && unit < SizeUnits.Length - 1) { value /= 1024; unit++; }
        return value.ToString(unit == 0 ? "0" : "0.0", CultureInfo.InvariantCulture) + " " + SizeUnits[unit];
    }
}

internal enum EasyTierHudIssue { None, TimedOut, SnapshotUnavailable, OutputInvalid }

internal sealed class EasyTierHudReadException(EasyTierHudIssue overview, EasyTierHudIssue detail)
    : IOException("EasyTier peer snapshot unavailable.")
{
    internal EasyTierHudIssue Overview { get; } = overview;
    internal EasyTierHudIssue Detail { get; } = detail;

    internal string StatusHint
    {
        get
        {
            string Explain(EasyTierHudIssue issue) => issue switch
            {
                EasyTierHudIssue.TimedOut => "本机查询超时",
                EasyTierHudIssue.SnapshotUnavailable => "本机查询返回错误",
                EasyTierHudIssue.OutputInvalid => "返回格式异常",
                _ => "原因未分类"
            };
            return Overview == Detail ? Explain(Overview)
                : $"概况：{Explain(Overview)}；详情：{Explain(Detail)}";
        }
    }
}

internal sealed record EasyTierHudSnapshot(IReadOnlyList<EasyTierHudPeer> Peers)
{
    internal EasyTierHudIssue OverviewIssue { get; init; }
    internal EasyTierHudIssue DetailIssue { get; init; }
    internal string Path(EasyTierHudPeer peer)
    {
        if (peer.Local) return "本机";
        if (peer.Hops == 1) return $"本机 → {peer.Name}（直连）";
        if (peer.ManagedFirstHop && peer.NextHop!=0)
            return $"本机 → {Peers.FirstOrDefault(n=>n.Id==peer.NextHop)?.Name??"未知中继"} → … → {peer.Name}（只确认首跳）";
        if (peer.Hops < 1) return "路径未上报";
        string hop = (peer.NextHop == 0 ? null : Peers.FirstOrDefault(n => n.Id == peer.NextHop)?.Name) ?? "未知下一跳";
        return $"本机 → {hop}{(peer.Hops > 2 ? " → …" : "")} → {peer.Name}（{peer.Hops} 跳）";
    }
}

internal static class EasyTierHudReader
{
    internal static Task<EasyTierHudSnapshot> ReadAsync(EasyTierHudEndpoint endpoint)
    {
        if(endpoint.ManagedSnapshot is not { } managed)
            return Task.FromException<EasyTierHudSnapshot>(new EasyTierHudReadException(
                EasyTierHudIssue.SnapshotUnavailable,EasyTierHudIssue.SnapshotUnavailable));
        try{return Task.FromResult(managed());}
        catch(Exception e){return Task.FromException<EasyTierHudSnapshot>(e);}
    }
}
