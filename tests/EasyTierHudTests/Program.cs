using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Sts2LanConnect.Scripts;

const string localToken = "s2hud-00000000000000000001";
const string remoteToken = "s2hud-00000000000000000002";
const ulong localId = 76561198087654321, remoteSteam = 76561198012345678;
static void Check(bool pass, string name)
{
    if (!pass) throw new Exception(name);
    Console.WriteLine("PASS " + name);
}

if (args is ["tags"])
{
    Console.WriteLine(remoteToken);
    Console.WriteLine(localToken);
    return;
}
if (args is ["windows-capture", var winOverview, var winDetails, ..])
{
    var snapshot = EasyTierHudReader.Parse(File.ReadAllText(winOverview), File.ReadAllText(winDetails));
    Check(snapshot.Peers.Any(p => p.Local) &&
        snapshot.Peers.Any(p => !p.Local && !p.Public && p.Hops > 0) &&
        (args.Length < 4 || snapshot.Peers.Any(p => p.Name.Any(c => c > 127))),
        "real bundled Windows CLI captured via redirected UTF-8 pipes");
    return;
}
if (args is [var summaryPath, var verbosePath])
{
    var actual = EasyTierHudReader.Parse(File.ReadAllText(summaryPath), File.ReadAllText(verbosePath));
    var relay = actual.Peers.Single(p => p.Public);
    var player = actual.Peers.Single(p => p.Token == remoteToken);
    Check(actual.Peers.Single(p => p.Local).Token == localToken, "EasyTier preserves opaque hostname");
    Check(relay.Ip is null && relay.RxPackets.HasValue && relay.TxBytes.HasValue, "real no-IP relay counters");
    Check(player.Ip == "10.0.0.1" && player.Hops == 2 && player.NextHop == relay.Id &&
        actual.Path(player).Contains("2 跳", StringComparison.Ordinal), "real two-hop route");
    Check(player.RxPackets is null && player.LinkMs is null, "real relayed player has no direct measurements");
    return;
}

var poll = new EasyTierHudPollCadence();
Check(!poll.TryTake(expanded: false, pending: false) && poll.TryTake(expanded: true, pending: false),
    "collapsed network panel does not start a CLI query, but first open is immediate");
poll.Advance(2);
Check(!poll.TryTake(expanded: true, pending: false), "changing detail tabs inside the old two-second interval does not schedule another query");
poll.Advance(1.75);
Check(!poll.TryTake(expanded: true, pending: false), "all network panel views wait for the four-second sample interval");
poll.Advance(.25);
Check(!poll.TryTake(expanded: true, pending: true) && poll.TryTake(expanded: true, pending: false),
    "four-second deadline queues one query once the prior request completes");
poll.Advance(10);
Check(!poll.TryTake(expanded: false, pending: false) && poll.TryTake(expanded: true, pending: false),
    "reopening after the cooldown refreshes immediately without polling while closed");
poll.Reset();
Check(poll.TryTake(expanded: true, pending: false) && EasyTierHudPollCadence.RefreshMs == 4000,
    "a replacement room gets an initial refresh rather than waiting for the old room's timer");

Check(EasyTierHudIdentity.IsToken(EasyTierHudIdentity.NewToken()), "hostname token fits format and EasyTier limit");
Check(!EasyTierHudIdentity.IsToken("s2hud-abcdef") && !EasyTierHudIdentity.IsToken("random"),
    "malformed token rejected");
Check(EasyTierHudIdentity.Clean("relay\u202Ex\n", 55) == "relayx", "untrusted hostname sanitized");
Check(EasyTierHudIdentity.ReadMember(remoteToken,"guest","123",1) is null, "invalid Steam ID rejected");

Check(new EasyTierHudReadException(EasyTierHudIssue.TimedOut, EasyTierHudIssue.TimedOut).StatusHint
        == "本机查询超时", "same HUD failure displays one localized reason");
Check(new EasyTierHudReadException(EasyTierHudIssue.RpcFailed, EasyTierHudIssue.OutputInvalid).StatusHint
        == "概况：本机查询返回错误；详情：返回格式异常", "distinct HUD failures display only safe categories");

string summary = JsonSerializer.Serialize(new object[] {
    new { id = "11", ipv4 = "10.0.0.2", hostname = localToken, cost = "Local" },
    new { id = "22", ipv4 = "", hostname = "PublicServer_relay", cost = "p2p", nat_type="Symmetric", version="2.6.4" },
    new { id = "33", ipv4 = "10.0.0.1", hostname = remoteToken, cost = "relay(3)" }
});
string verbose = JsonSerializer.Serialize(new object[] {
    new { route = new { peer_id = 22, cost = 1, next_hop_peer_id = 22, hostname = "PublicServer_relay", ipv4_addr = (string?)null },
        peer = new { conns = new [] {
            new { is_closed = false, loss_rate=.023, tunnel=new { tunnel_type="tcp" }, stats = new { rx_packets = 3, tx_packets = 6, rx_bytes = 1200, tx_bytes = 900, latency_us = 1200 } },
            new { is_closed = false, loss_rate=.006, tunnel=new { tunnel_type="udp" }, stats = new { rx_packets = 2, tx_packets = 1, rx_bytes = 400, tx_bytes = 50, latency_us = 2600 } },
            new { is_closed = true, loss_rate=0.0, tunnel=new { tunnel_type="quic" }, stats = new { rx_packets = 900, tx_packets = 900, rx_bytes = 900, tx_bytes = 900, latency_us = 100 } }
        } } },
    new { route = new { peer_id = 33, cost = 3, next_hop_peer_id = 22, hostname = remoteToken,
        ipv4_addr = new { address = new { addr = 167772161 }, network_length = 24 }, path_latency = 1500 },
        peer = (string?)null }
});
var result = EasyTierHudReader.Parse(summary, verbose);
var local = result.Peers.Single(p => p.Local);
var direct = result.Peers.Single(p => p.Public);
var remote = result.Peers.Single(p => p.Id == 33);
Check(result.Peers.Count == 3 && local.Token == localToken, "local node retained");
Check(direct.Ip is null && direct.RxPackets == 5 && direct.TxPackets == 7 && direct.RxBytes == 1600 &&
    direct.TxBytes == 950 && direct.LinkMs is > 1.19 and < 1.21, "counter aggregates only open direct tunnels");
Check(remote.Ip == "10.0.0.1" && remote.LinkMs is null && remote.RxBytes is null && remote.RxPackets is null,
    "route cost is not misrepresented as ping or zero counts");
Check(result.Path(remote).Contains(" → relay → … → ") && result.Path(remote).Contains("3 跳"), "unknown hops omitted");
Check(EasyTierHudReader.Parse("[]", "[]").Peers.Count == 0, "empty snapshot");
var endpoint = new EasyTierHudEndpoint(1, "test", localToken, "本机", localId);
EasyTierHudRoster.Observe(endpoint, remoteToken, "朋友的主机", remoteSteam.ToString(CultureInfo.InvariantCulture), 41);
Check(EasyTierHudRoster.Find(endpoint, local)?.SteamId == localId
    && EasyTierHudRoster.Find(endpoint, remote) == new EasyTierHudMember("朋友的主机", remoteSteam, 41),
    "map room profile to opaque peer token");
EasyTierHudRoster.Observe(endpoint, remoteToken, "collision", "", 42);
Check(EasyTierHudRoster.Find(endpoint, remote)?.GameId == 41, "different sender cannot replace active token");
string newToken = "s2hud-00000000000000000003";
var rotatedRemote = remote with { Token = newToken };
Check(EasyTierHudRoster.Observe(endpoint, newToken, "重连", "", 41, at: 1000)
    && EasyTierHudRoster.Find(endpoint, remote, at: 1000) is null,
    "replacement of the same LAN identity evicts its old token immediately");
Check(EasyTierHudRoster.Find(endpoint, rotatedRemote, at: 180999)?.Name == "重连"
    && EasyTierHudRoster.Find(endpoint, rotatedRemote, at: 181000) is null,
    "HUD identity remains for 180 seconds, then expires exactly");
EasyTierHudRoster.Observe(endpoint, newToken, "重连", "", 41, at: 190000);
EasyTierHudRoster.Clear();
Check(EasyTierHudRoster.Find(endpoint, rotatedRemote, at: 190001) is null
    && EasyTierHudRoster.Find(endpoint, local, at: 190001)?.Name == "本机",
    "true service disconnect or Quick SL reset clears remote mappings even if the EasyTier endpoint survives");
EasyTierHudRoster.Observe(endpoint, remoteToken, "朋友的主机", "", 41);
var secondRoom = new EasyTierHudEndpoint(2, "test", localToken, "本机", localId);
Check(EasyTierHudRoster.Find(secondRoom, remote) is null, "room change discards old associations");

Check(EasyTierHudText.Participant("好友备注", "Steam 名", "游戏名", "主机") == "好友备注", "local Steam alias wins");
Check(EasyTierHudText.Participant(null, "[unknown]", "游戏名", "主机") == "游戏名", "unknown Steam persona falls back to game name");
Check(EasyTierHudText.Participant(null, "Steam\u202E 名", "游戏名", "主机") == "Steam 名", "Steam persona is sanitized");
Check(EasyTierHudText.Participant(null, null, "", "主机") == "主机", "hostname fallback never displays raw Steam ID");
Check(EasyTierHudText.Latency(true, 10, 4) == "本机" &&
    EasyTierHudText.Latency(false, 25.25, 1.2) == "25.3 ms" &&
    EasyTierHudText.Latency(false, double.NaN, direct.LinkMs) == "1.2 ms" &&
    EasyTierHudText.Latency(false, null, remote.LinkMs) == "—", "same RTT rules across the views");

Check(direct.LinkLoss == .023 && direct.Tunnel == "tcp" && direct.Nat == "Symmetric"
    && direct.Version == "2.6.4" && remote.LinkLoss is null,
    "loss and tunnel match the selected direct RTT sample, not relay guesses");
Check(EasyTierHudText.Loss(.023) == "2.3%" && EasyTierHudText.Loss(0) == "0.0%" &&
    EasyTierHudText.Loss(null) == "—" && EasyTierHudText.Loss(-.5) == "—" &&
    EasyTierHudText.Loss(1.01) == "—", "loss ratio format, invalid data and unknown versus zero");
Check(EasyTierHudText.DockQuality(true, 0, null, null) == "等待玩家"
    && EasyTierHudText.DockQuality(true, 2, 128.5, null) == "最高 128.5 ms"
    && EasyTierHudText.DockQuality(false, 1, null, null) == "房主 —  ·  丢包 —",
    "closed HUD labels host versus guest correctly");

Check(EasyTierHudText.RosterQuality(false, 128.5, .023) == "129 ms / 2.3%"
    && EasyTierHudText.RosterQuality(false, null, null) == "— ms / —%"
    && EasyTierHudText.RosterQuality(false, 2500, 1) == "2.5 s / 100.0%"
    && EasyTierHudText.RosterQuality(true, 25, 1) == "本机 · 房主",
    "native roster distinguishes local, measured, unknown and long RTT");
Check(EasyTierHudText.HostSummary(2, 128.5, .023).Contains("最高延迟 128.5 ms · 最高丢包 2.3%")
    && EasyTierHudText.HostSummary(0,null,null).Contains("等待玩家"), "host expanded summary includes both metrics");

var camera = new EasyTierGraphCamera();
camera.Resize(new System.Numerics.Vector2(600,400), new System.Numerics.Vector2(800,500));
var anchor = new System.Numerics.Vector2(300,200);
var from = (anchor - camera.Offset) / camera.Zoom;
camera.ZoomAt(anchor, 1.2f);
Check(System.Numerics.Vector2.Distance((anchor-camera.Offset)/camera.Zoom, from)<0.01f, "graph zoom preserves cursor point");
var zoomedOffset = camera.Offset;
camera.Resize(new System.Numerics.Vector2(600,400), new System.Numerics.Vector2(800,500));
Check(System.Numerics.Vector2.Distance(camera.Offset,zoomedOffset)<0.01f, "graph same-size refresh does not reset camera");
camera.Pan(new System.Numerics.Vector2(100000, 100000));
Check(camera.Offset.X < 600 && camera.Offset.Y < 400, "graph cannot be dragged entirely out of view");
camera.Reset();
Check(camera.Zoom is > .70f and < .73f, "graph fit resets");

string actualPolicyDetails = """
[{"route":{"peer_id":33,"hostname":"s2hud-00000000000000000002","cost":2,"next_hop_peer_id":22,
"cost_latency_first":3,"next_hop_peer_id_latency_first":44}}]
""";
var fastEndpoint = new EasyTierHudEndpoint(99, "test", localToken, "本机", localId, latencyFirst:true);
var fastPath = EasyTierHudReader.Parse(summary, actualPolicyDetails, fastEndpoint).Peers.Single(p => p.Id == 33);
Check(fastPath.Hops == 3 && fastPath.NextHop == 44 && fastPath.Ip == "10.0.0.1", "latency-priority uses active path and retains valid IP");
Check(EasyTierHudReader.Parse(summary, actualPolicyDetails).Peers.Single(p => p.Id == 33).Hops == 2,
    "normal policy keeps least-hop route");
Check(EasyTierHudReader.Parse("\uFEFF\r\n" + summary, verbose).Peers.Count == 3, "accept BOM with Windows line endings");

if (!OperatingSystem.IsWindows())
{
    string scratch = Path.Combine(Path.GetTempPath(), "sts2-hud-read-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(scratch);
    try
    {
        const string brief = """
[{"id":"11", "hostname":"s2hud-00000000000000000001","cost":"Local","ipv4":"10.0.0.2"},
 {"id":"22", "hostname":"PublicServer_中继","cost":"p2p","ipv4":"0.0.0.0","lat_ms":"1.20","loss_rate":"2.3%","tunnel_proto":"tcp"},
 {"id":"33", "hostname":"s2hud-00000000000000000002","cost":"relay(2)","ipv4":"10.0.0.1","lat_ms":"99","loss_rate":"0.0%"}]
""";
        File.WriteAllText(Path.Combine(scratch, "summary"), brief);
        File.WriteAllText(Path.Combine(scratch, "details"), verbose);
        Check(EasyTierHudIdentity.Clean("a😀b\u202E", 3) == "a😀",
            "Clean preserves UTF-16 pairs without splitting");
        Check(EasyTierHudIdentity.Clean("abcdef", 0) == string.Empty,
            "Clean returns an empty string for a zero length limit");
        string cli = Path.Combine(scratch, "easytier-cli");
        File.WriteAllText(cli,
            "#!/bin/sh\ncd \"$(dirname \"$0\")\" || exit 2\n" +
            "case \"$2\" in\n" +
            "127.0.0.1:1) if [ \"$5\" = -v ]; then printf 'bad JSON'; else cat summary; fi;;\n" +
            "127.0.0.1:2) if [ \"$5\" = -v ]; then cat details; else exit 1; fi;;\n" +
            "127.0.0.1:3) if [ \"$5\" = -v ]; then printf 'bad JSON'; else exit 1; fi;;\n" +
            "*) exit 2;;\nesac\n");
        File.SetUnixFileMode(cli, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        EasyTierHudEndpoint Make(int port, bool latencyFirst = false) =>
            new(port, cli, localToken, "本机", localId, latencyFirst: latencyFirst);
        var summaryOnly = await EasyTierHudReader.ReadAsync(Make(1));
        var relay = summaryOnly.Peers.Single(p => p.Public);
        var relayed = summaryOnly.Peers.Single(x => x.Id == 33);
        Check(relay.Ip is null && relay.Name == "中继" && relay.LinkMs == 1.20 && relay.LinkLoss == .023
            && relay.RxPackets is null && relayed.Hops == 2 && relayed.NextHop == 0
            && relayed.LinkMs is null && relayed.LinkLoss is null
            && summaryOnly.DetailIssue == EasyTierHudIssue.OutputInvalid,
            "broken verbose keeps useful overview without faking missing counters, routes or RTT");
        var early = await EasyTierHudReader.ReadAsync(Make(1, latencyFirst:true));
        Check(early.Peers.Single(x => x.Id == 33).Hops == -1, "overview must not claim least-hop as active latency-first path");
        var detailOnly = await EasyTierHudReader.ReadAsync(Make(2));
        var localFallback = detailOnly.Peers.Single(p => p.Local);
        Check(localFallback.Id == 0 && localFallback.Token == localToken &&
            detailOnly.Peers.Single(p => p.Public).RxPackets == 5 && detailOnly.OverviewIssue == EasyTierHudIssue.RpcFailed,
            "broken overview keeps real verbose path and counters, plus known local identity");

        string trace = Path.Combine(scratch, "diag-calls");
        string diagCli = Path.Combine(scratch, "diag-cli");
        File.WriteAllText(diagCli,
            $"#!/bin/sh\ncd \"$(dirname \"$0\")\" || exit 2\nprintf x >> '{trace}'\n" +
            "if [ \"$5\" = -v ]; then cat details; else cat summary; fi\n");
        File.SetUnixFileMode(diagCli, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var diagEndpoint = new EasyTierHudEndpoint(4, diagCli, localToken, "本机", localId);
        var diagSnap = await EasyTierHudReader.ReadDiagnosticsAsync(diagEndpoint);
        Check(diagSnap.Peers.Any(p => p.Public && p.RxPackets == 5) && File.ReadAllText(trace) == "x",
            "diagnostics snapshot spawns only verbose peer list once");

        string bigCli = Path.Combine(scratch, "big-cli");
        File.WriteAllText(bigCli, "#!/bin/sh\ndd if=/dev/zero bs=65536 count=20 2>/dev/null | tr '\\0' ' '\nsleep 5\n");
        File.SetUnixFileMode(bigCli, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            _ = await EasyTierHudReader.ReadDiagnosticsAsync(new EasyTierHudEndpoint(5, bigCli, localToken, "本机", localId));
            throw new Exception("oversized output must fail");
        }
        catch (EasyTierHudReadException e)
        {
            sw.Stop();
            Check(e.Detail == EasyTierHudIssue.OutputTooLarge && sw.ElapsedMilliseconds < 2500,
                "oversized CLI output cancels immediately without waiting for timeout");
        }

        try
        {
            _ = await EasyTierHudReader.ReadAsync(new EasyTierHudEndpoint(6, Path.Combine(scratch, "missing-cli"), localToken, "本机", localId));
            throw new Exception("missing binary must fail");
        }
        catch (EasyTierHudReadException e)
        {
            Check(e.Overview == EasyTierHudIssue.StartFailed && e.Detail == EasyTierHudIssue.StartFailed,
                "missing CLI reports StartFailed for both queries");
        }

        string timeoutCli = Path.Combine(scratch, "timeout-cli");
        File.WriteAllText(timeoutCli,
            "#!/bin/sh\ncd \"$(dirname \"$0\")\" || exit 2\n" +
            "if [ \"$5\" = -v ]; then cat details; else exec sleep 10; fi\n");
        File.SetUnixFileMode(timeoutCli, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var timedOutOverview = await EasyTierHudReader.ReadAsync(
            new EasyTierHudEndpoint(7, timeoutCli, localToken, "本机", localId));
        var timedOutLocal = timedOutOverview.Peers.Single(p => p.Local);
        Check(timedOutOverview.OverviewIssue == EasyTierHudIssue.TimedOut
            && timedOutOverview.DetailIssue == EasyTierHudIssue.None
            && timedOutLocal.Token == localToken
            && timedOutOverview.Peers.Single(p => p.Public).RxPackets == 5
            && timedOutOverview.Peers.Single(p => p.Id == 33).NextHop == 22,
            "timed out overview still runs verbose query independently and keeps real peer data");

        try
        {
            _ = await EasyTierHudReader.ReadAsync(Make(3));
            throw new Exception("two broken CLI queries must not report success");
        }
        catch (EasyTierHudReadException e)
        {
            Check(e.Overview == EasyTierHudIssue.RpcFailed && e.Detail == EasyTierHudIssue.OutputInvalid,
                "two broken queries are reported separately without raw output");
        }
    }
    finally { Directory.Delete(scratch, recursive: true); }
}
