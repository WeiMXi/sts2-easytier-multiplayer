using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Sts2LanConnect.Scripts;

internal sealed class EasyTierHudEndpoint(int port, string cliPath, string token, string hostname, ulong steamId, int configuredPeerCount = 0)
{
    internal int Port { get; } = port;
    internal string CliPath { get; } = cliPath;
    internal string Token { get; } = token;
    internal string Hostname { get; } = hostname;
    internal ulong SteamId { get; } = steamId;
    internal int ConfiguredPeerCount { get; } = configuredPeerCount;
}

internal sealed record EasyTierHudPeer(
    uint Id, string Name, ulong SteamId, ulong GameId, string? Token, string? Ip, bool Local, bool Public,
    uint NextHop, int Hops, double? LinkMs, ulong? RxPackets, ulong? TxPackets, ulong? RxBytes, ulong? TxBytes)
{
    internal string? Version { get; init; }
    internal string? Nat { get; init; }
    internal string? Tunnel { get; init; }
    internal double? LinkLoss { get; init; }
    internal string Received => Traffic(RxPackets, RxBytes);
    internal string Sent => Traffic(TxPackets, TxBytes);
    private static string Traffic(ulong? packets, ulong? bytes) =>
        $"{(packets.HasValue ? packets.Value.ToString("N0", CultureInfo.InvariantCulture) : "—")} 包 / {Size(bytes)}";
    private static string Size(ulong? bytes)
    {
        if (!bytes.HasValue) return "—";
        double value = bytes.Value;
        string[] units = { "B", "KiB", "MiB", "GiB", "TiB" };
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return value.ToString(unit == 0 ? "0" : "0.0", CultureInfo.InvariantCulture) + " " + units[unit];
    }
}

internal sealed record EasyTierHudSnapshot(IReadOnlyList<EasyTierHudPeer> Peers)
{
    internal string Path(EasyTierHudPeer peer)
    {
        if (peer.Local) return "本机";
        if (peer.Hops == 1) return $"本机 → {peer.Name}（直连）";
        if (peer.Hops < 1) return "路径未上报";
        string hop = Peers.FirstOrDefault(n => n.Id == peer.NextHop)?.Name ?? "未知下一跳";
        return $"本机 → {hop}{(peer.Hops > 2 ? " → …" : "")} → {peer.Name}（{peer.Hops} 跳）";
    }
}

internal static class EasyTierHudReader
{
    private const int MaxJson = 1_048_576;
    private static readonly ConditionalWeakTable<EasyTierHudEndpoint, SnapshotQuery> Queries = new();

    private sealed class SnapshotQuery
    {
        internal Task<EasyTierHudSnapshot>? Job;
        internal long CompletedAt;
    }

    internal static Task<EasyTierHudSnapshot> ReadAsync(EasyTierHudEndpoint endpoint)
    {
        var state = Queries.GetValue(endpoint, _ => new SnapshotQuery());
        lock (state)
        {
            if (state.Job is { } current && (!current.IsCompleted ||
                (current.IsCompletedSuccessfully && Environment.TickCount64 - state.CompletedAt < 1_800))) return current;
            // Process.Start synchronously spawns the executable even in an async method;
            // put launch, pipes, and JSON work entirely off the game thread.
            state.Job = Task.Run(async () =>
            {
                try
                {
                    // Avoid two simultaneous CLI spawn bursts. Diagnostics and the HUD
                    // share this same in-flight batch instead of starting their own.
                    string overview = await Query(endpoint, false).ConfigureAwait(false);
                    string verbose = await Query(endpoint, true).ConfigureAwait(false);
                    return Parse(overview, verbose);
                }
                finally { lock (state) state.CompletedAt = Environment.TickCount64; }
            });
            return state.Job;
        }
    }

    private static async Task<string> Query(EasyTierHudEndpoint endpoint, bool verbose)
    {
        var info = new ProcessStartInfo
        {
            FileName = endpoint.CliPath, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string key in new List<string>(info.Environment.Keys))
            if (key.StartsWith("ET_", StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, "RUST_LOG", StringComparison.OrdinalIgnoreCase))
                info.Environment.Remove(key);
        foreach (string arg in new[] { "-p", $"127.0.0.1:{endpoint.Port}", "-o", "json" })
            info.ArgumentList.Add(arg);
        if (verbose) info.ArgumentList.Add("-v");
        info.ArgumentList.Add("peer");
        info.ArgumentList.Add("list");
        using Process child = Process.Start(info) ?? throw new IOException("Cannot run EasyTier CLI.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            Task<string> output = ReadLimited(child.StandardOutput, timeout.Token);
            Task drain = child.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
            await Task.WhenAll(output, drain, child.WaitForExitAsync(timeout.Token)).ConfigureAwait(false);
            if (child.ExitCode != 0) throw new IOException("EasyTier RPC failed.");
            return await output.ConfigureAwait(false);
        }
        finally
        {
            try { if (!child.HasExited) child.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
    }

    private static async Task<string> ReadLimited(StreamReader reader, CancellationToken token)
    {
        var buffer = new char[8192];
        var text = new StringBuilder();
        int n;
        while ((n = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) > 0)
        {
            if (text.Length + n > MaxJson) throw new IOException("EasyTier snapshot exceeds limit.");
            text.Append(buffer, 0, n);
        }
        return text.ToString();
    }

    internal static EasyTierHudSnapshot Parse(string summaryJson, string detailsJson)
    {
        using JsonDocument summary = JsonDocument.Parse(summaryJson);
        using JsonDocument details = JsonDocument.Parse(detailsJson);
        if (summary.RootElement.ValueKind != JsonValueKind.Array || details.RootElement.ValueKind != JsonValueKind.Array)
            throw new JsonException("Unexpected EasyTier data shape.");

        var peers = new Dictionary<uint, EasyTierHudPeer>();
        foreach (JsonElement row in summary.RootElement.EnumerateArray().Take(128))
        {
            if (!UInt(Field(row, "id"), out uint id) || id == 0) continue;
            string raw = Text(Field(row, "hostname"));
            string? token = EasyTierHudIdentity.IsToken(raw) ? raw : null;
            bool local = Text(Field(row, "cost")) == "Local";
            string? ip = null;
            if (IPAddress.TryParse(Text(Field(row, "ipv4")), out IPAddress? parsed) &&
                parsed.AddressFamily == AddressFamily.InterNetwork) ip = parsed.ToString();
            peers[id] = new EasyTierHudPeer(id, Friendly(raw, token, id), 0, 0, token, ip, local,
                raw.StartsWith("PublicServer_", StringComparison.Ordinal), 0, local ? 0 : -1,
                null, null, null, null, null) {
                    Version = Meta(row, "version"), Nat = Meta(row, "nat_type")
                };
        }

        foreach (JsonElement item in details.RootElement.EnumerateArray().Take(128))
        {
            JsonElement route = Field(item, "route");
            if (!UInt(Field(route, "peer_id"), out uint id) || id == 0) continue;
            string raw = Text(Field(route, "hostname"));
            string? token = EasyTierHudIdentity.IsToken(raw) ? raw : null;
            uint next = UInt(Field(route, "next_hop_peer_id"), out uint nextId) ? nextId : 0;
            JsonElement hopsField = Field(route, "cost");
            int hops = hopsField.ValueKind == JsonValueKind.Number && hopsField.TryGetInt32(out int count) && count > 0 ? count : -1;

            JsonElement vpnAddr = Field(Field(Field(route, "ipv4_addr"), "address"), "addr");
            string? ip = UInt(vpnAddr, out uint packed) && packed != 0
                ? $"{packed >> 24}.{(packed >> 16) & 255}.{(packed >> 8) & 255}.{packed & 255}" : null;
            JsonElement flags = Field(route, "feature_flag");
            bool isPublic = Field(flags, "is_public_server").ValueKind == JsonValueKind.True
                || peers.GetValueOrDefault(id)?.Public == true;
            ulong? rxP = null, txP = null, rxB = null, txB = null;
            double? delay = null, loss = null;
            string? tunnel = null;
            JsonElement conns = Field(Field(item, "peer"), "conns");
            if (conns.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement conn in conns.EnumerateArray().Take(64))
                {
                    if (Field(conn, "is_closed").ValueKind == JsonValueKind.True) continue;
                    JsonElement stats = Field(conn, "stats");
                    Add(ref rxP, Field(stats, "rx_packets")); Add(ref txP, Field(stats, "tx_packets"));
                    Add(ref rxB, Field(stats, "rx_bytes")); Add(ref txB, Field(stats, "tx_bytes"));
                    JsonElement latency = Field(stats, "latency_us");
                    if (latency.ValueKind == JsonValueKind.Number && latency.TryGetDouble(out double us)
                        && double.IsFinite(us) && us > 0 && (delay is null || us / 1000.0 < delay.Value))
                    {
                        delay = us / 1000.0;
                        loss = null;
                        var rate = Field(conn, "loss_rate");
                        if (rate.ValueKind == JsonValueKind.Number && rate.TryGetDouble(out double ratio)
                            && EasyTierHudText.ValidLoss(ratio)) loss = ratio;
                        tunnel = Meta(Field(conn, "tunnel"), "tunnel_type");
                    }
                }
            }
            if (peers.GetValueOrDefault(id)?.Local == true) continue;
            var overview = peers.GetValueOrDefault(id);
            peers[id] = new EasyTierHudPeer(id, Friendly(raw, token, id), 0, 0, token, ip,
                false, isPublic, next, hops, delay, rxP, txP, rxB, txB) {
                    Version = Meta(route, "version") ?? overview?.Version,
                    Nat = overview?.Nat, Tunnel = tunnel, LinkLoss = loss
                };
        }
        return new EasyTierHudSnapshot(peers.Values.OrderBy(p => p.Local ? 0 : p.Public ? 2 : 1)
            .ThenBy(p => p.Hops).ThenBy(p => p.Id).ToArray());
    }

    private static string Friendly(string name, string? token, uint id)
    {
        if (token is not null) return $"玩家节点 {id}";
        name = EasyTierHudIdentity.Clean(name, 60);
        if (name.StartsWith("PublicServer_", StringComparison.Ordinal)) name = name["PublicServer_".Length..];
        return name.Length != 0 ? name : $"节点 {id}";
    }

    private static string? Meta(JsonElement row, string key)
    {
        string v = EasyTierHudIdentity.Clean(Text(Field(row, key)), 34);
        return v is "" or "-" or "Unknown" or "unknown" ? null : v;
    }

    private static JsonElement Field(JsonElement row, string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out JsonElement result) ? result : default;
    private static string Text(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
    private static bool UInt(JsonElement v, out uint n)
    {
        n = 0;
        return v.ValueKind == JsonValueKind.Number ? v.TryGetUInt32(out n)
            : v.ValueKind == JsonValueKind.String && uint.TryParse(v.GetString(), NumberStyles.None,
                CultureInfo.InvariantCulture, out n);
    }
    private static void Add(ref ulong? total, JsonElement v)
    {
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetUInt64(out ulong value)) return;
        ulong old = total ?? 0;
        total = ulong.MaxValue - old < value ? ulong.MaxValue : old + value;
    }
}
