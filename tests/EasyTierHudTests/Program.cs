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

var cadence = new RuntimeCadence();
int lifeCount = 0, routeCount = 0, uiCount = 0, collisions = 0;
for (int i = 0; i < 600; i++)
{
    var step = cadence.Advance(1d / 60);
    if (step.Lifecycle) lifeCount++;
    if (step.Routes) routeCount++;
    if (step.Ui) uiCount++;
    if (step.Lifecycle && step.Routes || step.Routes && step.Ui || step.Ui && step.Lifecycle) collisions++;
}
Check(lifeCount == 41 && routeCount == 40 && uiCount == 40 && collisions == 0,
    "initial lifecycle check plus staggered 4 Hz work over ten seconds");
Check(cadence.Advance(4.75) == (true, true, true) && cadence.Advance(0) == (false, false, false),
    "long frame does not queue duplicate catch-up work");
var poll = new EasyTierHudPollCadence();
Check(poll.PaintDelay(-1, true, true) == .2 && poll.PaintDelay(.13, true, true) == .13 &&
    poll.PaintDelay(.13, false, false) == .05 && poll.PaintDelay(.02, false, false) == .02,
    "nearby quality updates merge with pending polls without delaying navigation");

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
    && EasyTierHudRoster.Find(endpoint, remote) == new EasyTierHudMember("朋友的主机", remoteSteam, 41)
    && !EasyTierHudRoster.HasObservedNoSteam(endpoint, 41)
    && !EasyTierHudRoster.HasObservedNoSteam(endpoint, 999)
    && !EasyTierHudRoster.HasObservedNoSteam(null, 41),
    "map room profile to opaque peer token and distinguish Steam peers from non-Steam peers");
EasyTierHudRoster.Observe(endpoint, remoteToken, "collision", "", 42);
Check(EasyTierHudRoster.Find(endpoint, remote)?.GameId == 41, "different sender cannot replace active token");
string newToken = "s2hud-00000000000000000003";
var rotatedRemote = remote with { Token = newToken };
Check(EasyTierHudRoster.Observe(endpoint, newToken, "重连", "", 41, at: 1000)
    && EasyTierHudRoster.Find(endpoint, remote, at: 1000) is null
    && EasyTierHudRoster.HasObservedNoSteam(endpoint, 41, at: 1000),
    "replacement of the same LAN identity evicts its old token immediately and tracks non-Steam profile");
Check(EasyTierHudRoster.Find(endpoint, rotatedRemote, at: 180999)?.Name == "重连"
    && EasyTierHudRoster.HasObservedNoSteam(endpoint, 41, at: 180999)
    && EasyTierHudRoster.Find(endpoint, rotatedRemote, at: 181000) is null
    && !EasyTierHudRoster.HasObservedNoSteam(endpoint, 41, at: 181000),
    "HUD identity and non-Steam flag remain for 180 seconds, then expire exactly");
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
    && EasyTierHudText.DockQuality(true, 2, 128.5, null) == "最高 129 ms"
    && EasyTierHudText.DockQuality(false, 1, null, null) == "房主 —  ·  丢包 —",
    "closed HUD labels host versus guest correctly");

Check(EasyTierHudText.RosterQuality(false, 128.5, .023) == "129 ms / 2.3%"
    && EasyTierHudText.RosterQuality(false, null, null) == "— ms / —%"
    && EasyTierHudText.RosterQuality(false, 2500, 1) == "2.5 s / 100.0%"
    && EasyTierHudText.RosterQuality(true, 25, 1) == "本机 · 房主",
    "native roster distinguishes local, measured, unknown and long RTT");
Check(EasyTierHudText.HostSummary(2, 128.5, .023).Contains("最高延迟 129 ms · 最高丢包 2.3%")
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

Check(EasyTierHudIdentity.Clean("a😀b\u202E", 3) == "a😀", "preserve UTF-16 pairs");
Check(EasyTierHudIdentity.Clean("abcdef", 0) == "", "zero length limit");
var managed = EasyTierHudReader.Parse(summary, verbose);
int callerThread = Environment.CurrentManagedThreadId;
int snapshotThread = callerThread;
var endpoint211 = new EasyTierHudEndpoint(0, "", localToken, "本机", localId)
{
    ManagedSnapshot = () => { snapshotThread = Environment.CurrentManagedThreadId; return managed; }
};
Check(ReferenceEquals(await EasyTierHudReader.ReadAsync(endpoint211), managed), "use live managed snapshot");
Check(snapshotThread != callerThread, "managed snapshot runs off caller thread");
try
{
    await EasyTierHudReader.ReadAsync(fastEndpoint);
    throw new Exception("missing provider should fail");
}
catch (EasyTierHudReadException e)
{
    Check(e.Overview == EasyTierHudIssue.RpcFailed && e.Detail == EasyTierHudIssue.RpcFailed,
        "no CLI fallback without a managed provider");
}

// --- PR 2 UI helper unit & negative regression tests ---

// 1. Run roster & compact tab formatting (host vs client)
Check(EasyTierHudText.RunRosterQuality(true, 31.2, 0.025) == "房主 · 31.2 ms"
    && EasyTierHudText.RunRosterQuality(true, 128.5, 0) == "房主 · 129 ms"
    && EasyTierHudText.RunRosterQuality(true, 2500, 0) == "房主 · 2.5 s"
    && EasyTierHudText.RunRosterQuality(true, null, null) == "房主 · — ms"
    && EasyTierHudText.RunRosterQuality(true, double.NaN, 0.1) == "房主 · — ms"
    && EasyTierHudText.RunRosterQuality(true, -5, 0) == "房主 · — ms"
    && EasyTierHudText.RunRosterQuality(false, 128.5, .023) == EasyTierHudText.RosterQuality(false, 128.5, .023)
    && EasyTierHudText.RunRosterQuality(false, null, null) == "— ms / —%",
    "run roster formats client host row and teammate rows consistently");

Check(EasyTierHudText.LocalDisplayName(null) == "本机"
    && EasyTierHudText.LocalDisplayName("") == "本机"
    && EasyTierHudText.LocalDisplayName("   ") == "本机"
    && EasyTierHudText.LocalDisplayName("玩家甲") == "玩家甲",
    "blank local display name falls back to 本机");

Check(EasyTierHudText.ShouldUseGameCompact(hasFrame: true, isHost: true, hasSnapshot: true, hasHostQualityMap: false)
    && EasyTierHudText.ShouldUseGameCompact(hasFrame: true, isHost: false, hasSnapshot: false, hasHostQualityMap: false)
    && EasyTierHudText.ShouldUseGameCompact(hasFrame: true, isHost: false, hasSnapshot: true, hasHostQualityMap: true)
    && !EasyTierHudText.ShouldUseGameCompact(hasFrame: true, isHost: false, hasSnapshot: true, hasHostQualityMap: false)
    && !EasyTierHudText.ShouldUseGameCompact(hasFrame: false, isHost: true, hasSnapshot: false, hasHostQualityMap: true),
    "non-host compact tab stays on game compact when hostQualityMap is available even after snapshot loads");

Check(EasyTierHudText.CompactFooter(true, isHost: false, hasHostQualityMap: true).Contains("队友数据来自房主上报", StringComparison.Ordinal)
    && !EasyTierHudText.CompactFooter(true, isHost: true, hasHostQualityMap: false).Contains("房主上报", StringComparison.Ordinal)
    && EasyTierHudText.CompactFooter(false, isHost: false, hasHostQualityMap: false).Contains("直连链路", StringComparison.Ordinal),
    "compact footer clarifies host-reported teammate data on clients");

Check(EasyTierHudText.SupportsSteamBackupDisplay(isLocal: false, isPublic: false, isHost: true, peerGameId: 202, clientHostNetId: 0)
    && !EasyTierHudText.SupportsSteamBackupDisplay(isLocal: true, isPublic: false, isHost: true, peerGameId: 101, clientHostNetId: 0)
    && !EasyTierHudText.SupportsSteamBackupDisplay(isLocal: false, isPublic: true, isHost: true, peerGameId: 0, clientHostNetId: 0)
    && EasyTierHudText.SupportsSteamBackupDisplay(isLocal: false, isPublic: false, isHost: false, peerGameId: 101, clientHostNetId: 101)
    && !EasyTierHudText.SupportsSteamBackupDisplay(isLocal: false, isPublic: false, isHost: false, peerGameId: 202, clientHostNetId: 101)
    && !EasyTierHudText.SupportsSteamBackupDisplay(isLocal: false, isPublic: false, isHost: false, peerGameId: 0, clientHostNetId: 101)
    && !EasyTierHudText.SupportsSteamBackupDisplay(isLocal: false, isPublic: false, isHost: false, peerGameId: 101, clientHostNetId: 0),
    "Steam backup row only displays on host or on clients for the host peer");

Check(EasyTierHudText.HostReportedMiniLink(1, 1, false) == "直连房主"
    && EasyTierHudText.HostReportedMiniLink(2, 3, true) == "中继房主"
    && EasyTierHudText.HostReportedMiniLink(2, 3, false) == "中继房主"
    && EasyTierHudText.HostReportedMiniLink(0, 0, false) is null
    && EasyTierHudText.HostReportedMiniLink(2, 0, true) is null,
    "mini-card host-reported route maps direct, relayed, and unknown hops");

// 2. Topology top-down overlap hit-test
var overlapBoxes = new EasyTierGraphCamera.HitBox[]
{
    new(1, IsPlayer: false, 0, 0, 240, 158),   // local (bottom)
    new(2, IsPlayer: true, 100, 100, 240, 158), // Player A
    new(3, IsPlayer: false, 120, 110, 240, 158), // Relay dragged on top of Player A
    new(4, IsPlayer: true, 180, 130, 240, 158), // Player B dragged on top of Relay & Player A
};
var relayOverA = new System.Numerics.Vector2(140, 120); // inside A(2) and Relay(3), outside B(4)
var bOverRelayAndA = new System.Numerics.Vector2(200, 150); // inside A(2), Relay(3), and B(4)
Check(EasyTierGraphCamera.HitTestTopNode(overlapBoxes, relayOverA) == 3
    && EasyTierGraphCamera.HitTestTopPlayer(overlapBoxes, relayOverA) == 2
    && EasyTierGraphCamera.ResolveClickedPlayer(overlapBoxes, pressedNodeId: 3, relayOverA, moved: false) is null,
    "clicking relay dragged over player does not open hidden player underneath");
Check(EasyTierGraphCamera.HitTestTopNode(overlapBoxes, bOverRelayAndA) == 4
    && EasyTierGraphCamera.HitTestTopPlayer(overlapBoxes, bOverRelayAndA) == 4
    && EasyTierGraphCamera.ResolveClickedPlayer(overlapBoxes, pressedNodeId: 4, bOverRelayAndA, moved: false) == 4
    && EasyTierGraphCamera.ResolveClickedPlayer(overlapBoxes, pressedNodeId: 4, bOverRelayAndA, moved: true) is null
    && EasyTierGraphCamera.ResolveClickedPlayer(overlapBoxes, pressedNodeId: 2, relayOverA, moved: false) is null
    && EasyTierGraphCamera.HitTestTopNode(overlapBoxes, new System.Numerics.Vector2(float.NaN, 120)) is null,
    "top-down overlap hit-test selects topmost player and rejects mismatched or dragged releases");

// 3. 5px drag deadzone gating
var pressed = new System.Numerics.Vector2(100, 100);
var prevPos = pressed;
bool moved = false;
Check(!EasyTierGraphCamera.TryConsumeDragDelta(pressed, prevPos, new System.Numerics.Vector2(103, 102), ref moved, out var d0)
    && !moved && d0 == System.Numerics.Vector2.Zero
    && !EasyTierGraphCamera.TryConsumeDragDelta(pressed, prevPos, new System.Numerics.Vector2(105, 100), ref moved, out var d1)
    && !moved && d1 == System.Numerics.Vector2.Zero,
    "sub-threshold and exact 5px jitter does not drift nodes or mark moved");
Check(EasyTierGraphCamera.TryConsumeDragDelta(pressed, prevPos, new System.Numerics.Vector2(106, 102), ref moved, out var d2)
    && moved && d2 == new System.Numerics.Vector2(6, 2),
    "crossing 5px deadzone applies full accumulated delta from press point");
prevPos = new System.Numerics.Vector2(106, 102);
Check(EasyTierGraphCamera.TryConsumeDragDelta(pressed, prevPos, new System.Numerics.Vector2(110, 105), ref moved, out var d3)
    && d3 == new System.Numerics.Vector2(4, 3)
    && !EasyTierGraphCamera.TryConsumeDragDelta(pressed, prevPos, new System.Numerics.Vector2(float.NaN, 105), ref moved, out _),
    "post-threshold drag applies incremental deltas and ignores non-finite motion");

// 4. Zero-scale, NaN, and unbounded NodeOffsets sanitization
Check(!EasyTierGraphCamera.TryScreenToGraph(new(50, 50), System.Numerics.Vector2.Zero, System.Numerics.Vector2.Zero, out _)
    && !EasyTierGraphCamera.TryScreenToGraph(new(50, 50), System.Numerics.Vector2.Zero, new(0f, 1f), out _)
    && !EasyTierGraphCamera.TryScreenToGraph(new(50, 50), System.Numerics.Vector2.Zero, new(-1f, 1f), out _)
    && !EasyTierGraphCamera.TryScreenToGraph(new(50, 50), System.Numerics.Vector2.Zero, new(float.NaN, 1f), out _)
    && !EasyTierGraphCamera.TryScreenDeltaToGraph(new(10, 10), System.Numerics.Vector2.Zero, out _)
    && !EasyTierGraphCamera.TryScreenDeltaToGraph(new(float.PositiveInfinity, 10), System.Numerics.Vector2.One, out _)
    && EasyTierGraphCamera.TryScreenToGraph(new(60, 40), new(10, 20), new(2, 2), out var mappedPt)
    && mappedPt == new System.Numerics.Vector2(25, 10)
    && EasyTierGraphCamera.TryScreenDeltaToGraph(new(10, -6), new(2, 2), out var mappedDelta)
    && mappedDelta == new System.Numerics.Vector2(5, -3),
    "screen-to-graph coordinate and delta conversion guards zero, negative, and non-finite scales");

var offsetCam = new EasyTierGraphCamera();
Check(!offsetCam.SetNodeOffset(1, new(float.NaN, 10), out _)
    && !offsetCam.SetNodeOffset(1, new(10, float.PositiveInfinity), out _)
    && offsetCam.NodeOffsets.Count == 0
    && offsetCam.SetNodeOffset(1, new(999999f, -999999f), out var clampedOff)
    && clampedOff == new System.Numerics.Vector2(EasyTierGraphCamera.MaxNodeOffset, -EasyTierGraphCamera.MaxNodeOffset)
    && offsetCam.NodeOffsets[1] == clampedOff,
    "NodeOffsets rejects NaN/Infinity and clamps unbounded coordinates");
var rosterCamera = new EasyTierGraphCamera();
rosterCamera.BindPlayers(new() { [100] = 10, [101] = 11 });
rosterCamera.NodeOffsets[100] = new(5, 7);
rosterCamera.NodeOffsets[101] = new(8, 9);
rosterCamera.BindPlayers(new() { [100] = 10, [101] = 12 });
Check(rosterCamera.NodeOffsets.ContainsKey(100) && !rosterCamera.NodeOffsets.ContainsKey(101),
    "reassigned graph slots lose drag offsets while unchanged players retain theirs");
offsetCam.NodeOffsets[2] = new(float.NaN, 0);
offsetCam.NodeOffsets[3] = new(50, 60);
offsetCam.NodeOffsets[4] = new(99999f, 20);
offsetCam.PruneNodeOffsets(new System.Collections.Generic.HashSet<uint> { 1, 2, 4 });
Check(offsetCam.NodeOffsets.Count == 2 && !offsetCam.NodeOffsets.ContainsKey(2) && !offsetCam.NodeOffsets.ContainsKey(3)
    && offsetCam.NodeOffsets[4] == new System.Numerics.Vector2(EasyTierGraphCamera.MaxNodeOffset, 20),
    "PruneNodeOffsets drops stale/non-finite entries and clamps oversized survivors");
Check(offsetCam.SetNodeOffset(1, System.Numerics.Vector2.Zero, out _) && !offsetCam.NodeOffsets.ContainsKey(1),
    "zero node offset removes entry cleanly");
offsetCam.Resize(new(600, 400), new(800, 500));
var beforeBadCam = (offsetCam.Zoom, offsetCam.Offset);
offsetCam.Pan(new(float.NaN, 5));
offsetCam.ZoomAt(new(float.PositiveInfinity, 10), 1.2f);
offsetCam.ZoomAt(new(100, 100), 0f);
Check((offsetCam.Zoom, offsetCam.Offset) == beforeBadCam, "camera ignores non-finite pan/zoom inputs");

// 5. Responsive banner, modal, and tooltip clamping
Check(EasyTierHudText.ResponsiveWidth(1920, 24, 240, 460) == 460f
    && EasyTierHudText.ResponsiveWidth(400, 24, 240, 460) == 376f
    && EasyTierHudText.ResponsiveWidth(200, 24, 240, 460) == 240f
    && EasyTierHudText.ResponsiveWidth(0, 24, 240, 460) == 240f
    && EasyTierHudText.ResponsiveWidth(float.NaN, 24, 240, 460) == 240f,
    "responsive banner width clamps viewport.X - 24 into [240, 460]");

var modalNormal = EasyTierHudText.ClampCenteredModal(1280, 720, 380, 400, 10);
var modalSmall = EasyTierHudText.ClampCenteredModal(300, 240, 380, 400, 10);
var modalTiny = EasyTierHudText.ClampCenteredModal(12, 12, 380, 400, 10);
Check(modalNormal == (380f, 400f, 450f, 160f)
    && modalSmall == (280f, 220f, 10f, 10f)
    && modalTiny.Width >= 1f && modalTiny.Height >= 1f,
    "history modal clamps and centers across normal, small, and tiny viewports");

var tipAbove = EasyTierHudText.ClampTooltipAboveOrBelow(500, 400, 64, 64, 248, 140, 1920, 1080, 12);
var tipFlippedAndClamped = EasyTierHudText.ClampTooltipAboveOrBelow(10, 40, 64, 64, 248, 220, 400, 280, 12);
var tipShortScreen = EasyTierHudText.ClampTooltipAboveOrBelow(350, 20, 64, 64, 248, 300, 400, 200, 12);
Check(tipAbove.Y == 248f
    && tipFlippedAndClamped.X == 12f && tipFlippedAndClamped.Y == 48f
    && tipShortScreen.X == 140f && tipShortScreen.Y == 12f,
    "award hover tooltip flips below near top and clamps both X and Y inside viewport");

// 6. Peer history sample sanitization & chart plotting
Check(EasyTierHudText.FormatNonNegativeBytes(-1) == "0 B"
    && EasyTierHudText.FormatNonNegativeBytes(long.MinValue) == "0 B"
    && EasyTierHudText.FormatNonNegativeBytes(0) == "0 B"
    && EasyTierHudText.FormatNonNegativeBytes(2048) == "2.0 KiB",
    "peer history byte formatter clamps negative values to 0 B");

var dirtySamples = new double?[] { null, 20, double.NaN, double.PositiveInfinity, double.NegativeInfinity, -10, 40 };
var stats = EasyTierHudText.SummarizeDelaySamples(dirtySamples);
Check(stats.Count == 2 && Math.Abs(stats.Average - 30.0) < 1e-6 && Math.Abs(stats.Max - 40.0) < 1e-6
    && Math.Abs(EasyTierHudText.ChartTopMs(dirtySamples) - 40.0) < 1e-6
    && EasyTierHudText.SummarizeDelaySamples([null, double.NaN, -1]).Count == 0
    && Math.Abs(EasyTierHudText.ChartTopMs([null, double.NaN]) - 10.0) < 1e-6,
    "peer history delay summary and chart top ignore nulls, negatives, NaN, and Infinity");

Check(!EasyTierHudText.TryPlotDelayPoint(20, 0, 10, 6, 56, 40, out _, out _)
    && !EasyTierHudText.TryPlotDelayPoint(20, 0, 10, 100, 8, 40, out _, out _)
    && !EasyTierHudText.TryPlotDelayPoint(double.NaN, 0, 10, 100, 56, 40, out _, out _)
    && !EasyTierHudText.TryPlotDelayPoint(-5, 0, 10, 100, 56, 40, out _, out _)
    && EasyTierHudText.TryPlotDelayPoint(20, 0, 1, 106, 56, 40, out float singleX, out float singleY)
    && MathF.Abs(singleX - 3f) < 1e-4f && MathF.Abs(singleY - 28f) < 1e-4f
    && EasyTierHudText.TryPlotDelayPoint(40, 9, 10, 106, 56, 40, out float lastX, out float lastY)
    && MathF.Abs(lastX - 103f) < 1e-4f && MathF.Abs(lastY - 4f) < 1e-4f,
    "peer history chart guards small plot sizes and non-finite points, scaling X by length - 1");

// 7. RelicSeats(0) / negative count & positive template size fallback
Check(EasyTierHudText.ComputeRelicSeats(0, 900, 580).Length == 0
    && EasyTierHudText.ComputeRelicSeats(-5, 900, 580).Length == 0,
    "RelicSeats returns empty for zero and negative counts without throwing");
var relic16 = EasyTierHudText.ComputeRelicSeats(16, 0, 0);
Check(relic16.Length == 16 && relic16.All(s => s.Width > 0 && s.Height > 0 && s.X >= 0 && s.X + s.Width <= 1920.1f),
    "RelicSeats falls back to 1920x1080 on non-positive viewport and fits 16 relics");
Check(EasyTierHudText.ResolvePositiveSize(160, 140, 80, 80, 128, 128) == (160f, 140f)
    && EasyTierHudText.ResolvePositiveSize(0, -1, 90, 0, 128, 128) == (90f, 128f)
    && EasyTierHudText.ResolvePositiveSize(float.NaN, float.PositiveInfinity, 0, -2, 128, 128) == (128f, 128f),
    "relic template size resolution falls back cleanly from invalid/zero sizes");
