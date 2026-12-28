using System.Net;
using System.Net.Sockets;
using ManagedProof;
using Sts2LanConnect.Scripts;

static void Check(bool ok, string name)
{
    if (!ok) throw new InvalidOperationException(name);
    Console.WriteLine($"PASS {name}");
}

if (args is ["--stress", var seedText, var secondsText])
{
    int seed = int.Parse(seedText);
    var duration = TimeSpan.FromSeconds(int.Parse(secondsText));
    var timer = System.Diagnostics.Stopwatch.StartNew();
    do { LocalStress.Run(seed++); } while (timer.Elapsed < duration);
    return;
}
await JointDirectChecks.Run(Check);
await LearningChecks.Run(Check);
await SmartRoutingChecks.Run(Check);
await RelayPoolChecks.Run(Check);
await BondTransport.CheckRoomExchange(Check);
await BondTransport.CheckExpansion(Check);
SessionChecks.Run(Check);
DiscoveryChecks.Run(Check);
TransportAuditChecks.Run(Check);
await NetworkStabilityChecks.RunAsync(Check);
var timeline = new PathSelection();
PathQuality?[] routes215 = [new PathQuality(42, 1, 0, 4), null];
timeline.Update(routes215, RoutingMode.Automatic, 0);
timeline.History.Sent(120);
timeline.History.Received(80);
timeline.Update(routes215, RoutingMode.Automatic, 1000);
var rates = timeline.History.Read(1000);
Check(rates.UpRate == 120 && rates.DownRate == 80 && rates.Events.Length == 1, "logical traffic rates and stable route");
routes215[1] = new PathQuality(18, 1, 0, 4);
timeline.Update(routes215, RoutingMode.Automatic, 2000);
timeline.Update(routes215, RoutingMode.Automatic, 10000);
var switched = timeline.History.Read(10000);
Check(switched.Backup == "中继 1" && switched.Current == "P2P" && switched.Events[0].Contains("评分"), "selected and backup routes with switch reason");
routes215[1] = null;
timeline.Update(routes215, RoutingMode.Automatic, 11000);
Check(timeline.History.Read(11000).Events[0].Contains("不可用"), "unavailable direct route classified separately");
timeline.Update(routes215, RoutingMode.Automatic, 80000);
var gap = timeline.History.Read(80000);
Check(gap.Delay.Length == 60 && gap.Delay.Count(x => x != null) == 1 && gap.Up == 120 && gap.UpRate == 0, "gap clears stale samples but retains cumulative traffic");
for (int i = 0; i < 30; i++)
{
    routes215[0] = i % 2 == 0 ? null : new PathQuality(i, 1, 0, 3);
    timeline.Update(routes215, RoutingMode.Automatic, 81000 + 1000 * i);
}
Check(timeline.History.Read(110000).Events.Length == 12 && gap.Events.Length == 3, "event ring bounded and snapshots independent");

var sampleRoom = EasyTierRoom.Create();
string checkTag = sampleRoom.CheckTag();
Check(checkTag.Length == 10 && checkTag.All(Uri.IsHexDigit)
    && EasyTierRoom.Decode(sampleRoom.Encode()).CheckTag() == checkTag,
    "copied room code gives matching, short diagnostic tag");
Check(checkTag != (sampleRoom with { Secret = EasyTierRoom.Create().Secret }).CheckTag()
    && checkTag != (sampleRoom with { Name = EasyTierRoom.Create().Name }).CheckTag(),
    "check tag separates wrong room name and wrong secret without logging them");
bool tagRejected = false;
try { EasyTierRoom.Decode(checkTag); } catch (InvalidOperationException) { tagRejected = true; }
Check(tagRejected, "diagnostic tag cannot be used to join");
string fullCode = sampleRoom.Encode();
Check(fullCode.Length == 86 && fullCode.StartsWith("sts2et1.") &&
    EasyTierRoom.Decode(fullCode) == sampleRoom, "host emits the original 86-character room code");
string wide = new string(fullCode.Select(c => (char)(c + 0xFEE0)).ToArray());
var pasteSamples = new[] {
    $"房主发来的房间码：`{fullCode}`",
    $"房间码：{fullCode}，收到后再加入。",
    $"「{fullCode.ToUpperInvariant()}」",
    "\uFEFF" + fullCode.Insert(11, "\u200B"),
    fullCode.Insert(44, "\r\n "),
    wide
};
foreach (string text in pasteSamples)
    Check(EasyTierRoom.Decode(text) == sampleRoom, "chat formatting still yields exactly the original credentials");
static bool Rejects(string? input, string classification)
{
    try { EasyTierRoom.Decode(input); return false; }
    catch (InvalidOperationException ex) { return ex.Message.Contains(classification); }
}
Check(Rejects(null, "没读到") && Rejects("", "没读到") && Rejects(checkTag, "核对号"),
    "null, blank and check-only clipboard have distinct feedback");
Check(Rejects(fullCode[..^1], "没识别到") && Rejects(fullCode + "a", "没识别到")
    && Rejects("X" + fullCode, "没识别到"), "truncated, extended and embedded-in-token inputs cannot join");
Check(Rejects(fullCode + " " + EasyTierRoom.Create().Encode(), "多个") &&
    Rejects(new string('x', EasyTierRoom.MaxPastedCodeLength + 1) + fullCode, "太长"),
    "multiple credentials and oversized paste rejected");

var connect = new byte[52];
connect[0] = 0x8f; connect[1] = 0xff; connect[4] = 0x82; connect[5] = 0xff;
System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(connect.AsSpan(12, 4), 1400);
var expectedOffer = (byte[])connect.Clone();
System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(expectedOffer.AsSpan(12, 4), 1200);
Check(EasyTierEnetMtu.ClampConnectOffer(connect) && connect.SequenceEqual(expectedOffer),
    "exact native ENet CONNECT lower MTU with no other byte changes");
System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(connect.AsSpan(12, 4), 1000);
var smallOffer = (byte[])connect.Clone();
Check(EasyTierEnetMtu.ClampConnectOffer(connect) && connect.SequenceEqual(smallOffer),
    "already low native ENet offer is not increased");
connect[4] = 0x83;
var otherCommand = (byte[])connect.Clone();
Check(!EasyTierEnetMtu.ClampConnectOffer(connect) && connect.SequenceEqual(otherCommand) &&
      !EasyTierEnetMtu.ClampConnectOffer(connect.AsSpan(0, 51)),
    "unrecognized or truncated packet is not rewritten");

using (var op = EasyTierConnectProgress.Begin(false, EasyTierConnectProgress.Stage.GuestLocal))
{
    op.ShowRouteRetry(Environment.TickCount64 + 6000);
    Check(op.CanCancel && op.Text(Environment.TickCount64).Contains("秒"), "guest route grace exposes countdown and cancellation");
    op.Cancel();
    Check(op.Token.IsCancellationRequested && !op.IsVisible(Environment.TickCount64), "cancellation stops and hides route progress");
}
using (var op = EasyTierConnectProgress.Begin(false, EasyTierConnectProgress.Stage.GuestLocal))
{
    op.MarkNativeEntry();
    op.AdvanceGuest(EasyTierConnectProgress.Stage.GuestRoster);
    op.AdvanceGuest(EasyTierConnectProgress.Stage.GuestVersion);
    op.FinishJoin(false);
    Check(op.Current == EasyTierConnectProgress.Stage.GuestRosterFailed && !op.CanCancel,
        "late transport milestones cannot overwrite roster validation or retry the native join");
}

const string sensitive = "SYNTHETIC-PRIVATE-DATA";
Check(EasyTierDiagnostics.ClassifyCore("get_redirected_url: https://example.invalid/" + sensitive)
    == "core.https.discovery", "HTTPS discovery logged as a category, not a URL");
Check(EasyTierDiagnostics.ClassifyCore("get txt record: " + sensitive) == "core.txt.answer", "TXT phase classified");
Check(EasyTierDiagnostics.ClassifyCore("srv_lookup response: " + sensitive) == "core.srv.answer", "SRV phase classified");
Check(EasyTierDiagnostics.ClassifyNative("ENetHost", "Acknowledging handshake for peer with ID " + sensitive)
    == "game.enet.host_ack_attempt", "native host ACK classified");
Check(EasyTierDiagnostics.ClassifyNative("UnrelatedMod", "Sending handshake with net ID " + sensitive) is null,
    "unrelated log ignored");
Check(EasyTierDiagnostics.ClassifyNative("NetMessageBus","MapDrawingMessage: Player "+sensitive+" is not currently in a drawing mode")=="game.map.invalid_drawing_mode",
    "map diagnostics discard player details");
var quality = new EasyTierDiagnostics.QualityWindow();
Check(quality.Add(0, 1, null, null) is null && quality.Add(500, 1, 51.1, 0) is null,
    "unknown and initial game quality are not reported as latency");
Check(quality.Add(6000, 1, 915.8, 0.013) is null, "quality window keeps brief delay spikes");
Check(quality.Add(10000, 1, 99.0, 0) is { Players: 1, Observations: 3, MinRtt: 51, MaxRtt: 916, MaxLossBp: 130 },
    "quality window reports measured extrema and bounded loss without player identity");
Check(quality.Add(10100, 1, 44, null) is null && quality.Add(10200, 0, null, null) is null
    && quality.Add(20000, 1, 52, null) is null
    && quality.Add(30000, 1, 60, null) is { MinRtt: 52, MaxRtt: 60, MaxLossBp: -1 },
    "disconnected intervals discard old measurements and do not invent packet loss");

foreach (int rtt in new[] { 300, 500, 800, 1100, 1101 })
{
    // No network traffic. Feed the encrypted probe frames directly between the two peers.
    var a = new IPEndPoint(IPAddress.Parse("1.1.1.1"), 30001);
    var b = new IPEndPoint(IPAddress.Parse("8.8.8.8"), 30002);
    using var host = new ManagedDirectPath([b], new byte[32], new byte[32], true);
    using var guest = new ManagedDirectPath([a], new byte[32], new byte[32], false);
    var reply = guest.Receive(host.Probe(0)!, a, rtt / 2).Reply!;
    for (int t = 250; t <= rtt; t += 250) host.Probe(t);
    host.Receive(reply, b, rtt);
    Check(host.Rtt(rtt) == (rtt <= 1100 ? rtt : -1), $"direct probe RTT {rtt} ms");
    host.Receive(reply, b, rtt + 1);
    Check(!host.Ready(rtt + ManagedDirectPath.HealthyMs + 1), "duplicate does not renew the path");
}

{
    // Two-stage timeout (Suspect + Healthy), passive keepalive on authenticated Game frames,
    // one-way stall protection, and 50ms warmup probing before selection.
    var a = new IPEndPoint(IPAddress.Parse("1.1.1.1"), 31001);
    var b = new IPEndPoint(IPAddress.Parse("8.8.8.8"), 31002);
    using var host = new ManagedDirectPath([b], new byte[32], new byte[32], true);
    using var guest = new ManagedDirectPath([a], new byte[32], new byte[32], false);
    Check(host.Probe(0) is not null && host.Probe(49) is null && host.Probe(50) is not null,
        "warmup window probes at 50 ms before selection");
    var p0 = host.Probe(100)!;
    var e0 = guest.Receive(p0, a, 110).Reply!;
    host.Receive(e0, b, 120);
    Check(host.Ready(120) && !host.Suspect(120) && host.Quality(2000).Loss == 0,
        "pre-selection warmup probes do not pollute loss after connect");
    Check(!host.Suspect(120 + ManagedDirectPath.SuspectMs) &&
          host.Suspect(120 + ManagedDirectPath.SuspectMs + 1) &&
          host.Ready(120 + ManagedDirectPath.SuspectMs + 1) &&
          host.Rtt(120 + 3001) == -1 &&
          !host.Ready(120 + ManagedDirectPath.HealthyMs + 1),
        "direct path enters Suspect at 1500 ms, reports unknown RTT after 3000 ms, and expires at 4000 ms");

    // Establish guest->host Game frames and verify passive keepalive without masking one-way stall.
    var gp = guest.Probe(120)!;
    var ge = host.Receive(gp, b, 130).Reply!;
    guest.Receive(ge, a, 140);
    var p1 = host.Probe(400)!;
    var e1 = guest.Receive(p1, a, 410).Reply!;
    host.Receive(e1, b, 420);
    var g1 = guest.Game([1, 2, 3], 1800)!;
    var (_, dec1) = host.Receive(g1, b, 1820);
    Check(dec1 is not null && host.Ready(3000) && !host.Suspect(3000),
        "authenticated Game frame keeps direct path out of Suspect");
    var g2 = guest.Game([4, 5, 6], 3200)!;
    var (_, dec2) = host.Receive(g2, b, 3220);
    Check(dec2 is not null && host.Ready(4421) && host.Suspect(4421),
        "one-way Game traffic still marks Suspect once Echo exceeds HealthyMs");
}

{
    var peerPressure = new DirectPressure();
    var anotherPeer = new DirectPressure();
    peerPressure.Observe(0,true);
    peerPressure.Observe(1000,false);
    peerPressure.Observe(2000,true);
    peerPressure.Observe(8000,true);
    Check(!peerPressure.Active(8001),"isolated and stale spikes do not reduce probes");
    peerPressure.Observe(9000,true);
    Check(peerPressure.Active(18999) && !anotherPeer.Active(9001) && !peerPressure.Active(19000),
        "peerPressure expires independently per target");
    peerPressure.Hold(21000);
    Check(peerPressure.Active(21000),"heartbeat gap reduces probes immediately");
    var gone = new RelayHealth();
    gone.Failure(100,410);
    Check(gone.Delay(true)==900000 && gone.Delay(false)==1000,"410 keeps the last viable path");
    var circuit = new RelayCircuit();
    circuit.Interrupted(30000,30000,true);
    Check(circuit.Prepare(true)==30, "one WSS interruption cannot trigger an experiment");
    circuit.Interrupted(61000,30015,true);
    Check(circuit.Prepare(false)==30 && circuit.Prepare(true)==15 && circuit.Prepare(true)==15,
        "no trial without backup, failed handshakes do not consume a trial");
    circuit.Connected();
    circuit.Interrupted(80000,15000,true);
    Check(circuit.Prepare(true)==45,"second trial changes framework cadence");
    circuit.Connected();
    circuit.Interrupted(126000,45000,true);
    Check(circuit.Prepare(true)==0,"last trial disables framework control frames");
    circuit.Connected();
    circuit.Interrupted(157000,30000,true);
    Check(circuit.Prepare(true)==30 && circuit.RetryRemaining(157001,true)==599999 &&
        circuit.RetryRemaining(157001,false)==0 && circuit.RetryRemaining(757000,true)==0,
        "short lived links cool down only with a viable backup");
    circuit.Interrupted(800000,30000,true);
    circuit.Interrupted(900000,30000,true);
    Check(circuit.Remaining(900000)==900000,"repeated failures extend isolation");
    circuit.Reset();
    Check(circuit.Remaining(900000)==0 && circuit.Prepare(true)==30,"network change resets circuit");
    for(int i=0;i<5;i++) circuit.Interrupted(1000000+i*30000,30000,false);
    Check(circuit.Prepare(true)==30 && circuit.Remaining(1120000)>0,"TCP isolation without WSS trials");
    circuit.Interrupted(1300000,92000,false);
    Check(circuit.Remaining(1300000)==0,"long healthy link clears isolation");
    var budget = new DirectBudget();
    const NatMappingKind randomNat = NatMappingKind.SymmetricRandom;
    foreach(int expected in new[]{1,1,2,2,2,1,4,4,4,1})
    {
        Check(budget.Begin(randomNat,randomNat)==expected,"silent direct rounds reduce probe load with periodic full attempts");
        budget.Complete(false);
    }
    budget.Complete(true);
    Check(budget.Begin(randomNat,randomNat)==1,"authenticated reply restores normal effort");
    var mirror = new DirectBudget();
    foreach (var kind in new[]{randomNat,randomNat,randomNat,NatMappingKind.SymmetricLinear,randomNat,NatMappingKind.Cone})
    {
        int effort = budget.Begin(randomNat,kind);
        Check(effort==mirror.Begin(kind,randomNat) && (kind==randomNat || effort==1),
            "both peers boost on favorable NAT changes");
        budget.Complete(false);
        mirror.Complete(false);
    }
    var prolongedRetry = new DirectRetry();
    for(int i=0;i<20;i++) prolongedRetry.Failed(0,0);
    Check(prolongedRetry.Due==60000,"retries remain bounded and continue");
    prolongedRetry.Failed(100000,500,25500);
    Check(prolongedRetry.Due==115500,"long attempts count toward retry cadence with bounded credit");
    prolongedRetry.NetworkChanged(100);
    prolongedRetry.Failed(100,0);
    Check(prolongedRetry.Due==10100,"new network resets retry escalation");
    Check(EasyTierDiagnostics.UnderPressure(80,.89) && EasyTierDiagnostics.UnderPressure(250,null)
        && !EasyTierDiagnostics.UnderPressure(double.NaN,1.1),"low latency loss triggers pressure, invalid samples ignored");
    var window = new EasyTierDiagnostics.QualityWindow();
    window.Add(0,1,70,.89);
    window.Add(5000,1,70,null);
    Check(window.Add(10000,1,80,.01) is {LossCount:2, MeanLossBp:4500, HighLoss:1, MaxLossBp:8900},
        "loss average excludes missing measurements and preserves spikes");
}

var schedule = new DirectRetry();
foreach (int seconds in new[] { 10, 20, 30, 45, 45 })
{
    schedule.Failed(100, 250);
    Check(schedule.Due == seconds * 1000 + 350, $"retry after {seconds}s with jitter");
}
for(int n=5;n<=10;n++) schedule.Failed(100,0);
Check(schedule.Due==60100 && DirectRetry.Divisor(schedule.Failures)==8,"persistent failures use sparse attempts");
Check(DirectRetry.Divisor(1)==1 && DirectRetry.Divisor(2)==2 && DirectRetry.Divisor(5)==4,"progressive optional probe reduction");
schedule.Failed(100,1500);
Check(schedule.Due==58600,"maximum retry still staggers simultaneous guests within 60s");
int waves=0, initialWaves=0;
for(long t=0;t<ManagedDirectLane.BirthdayWindowMs;t+=ManagedDirectLane.AuxiliaryDelayMs(t))
{
    if(t<1500) initialWaves++;
    waves++;
}
Check(initialWaves==25 && waves==58,"preserve initial auxiliary burst and taper repeated waves");
schedule.NetworkChanged(500);
Check(schedule.Failures==0,"address change restores full probe allowance");
var poolBudget=new RoomProbeBudget();
int grants=0;
Parallel.For(0,6000,_=>{if(poolBudget.Take(1000))Interlocked.Increment(ref grants);});
Check(grants==RoomProbeBudget.Burst && !poolBudget.Take(999),"concurrent room probes share a bounded burst");
Check(Enumerable.Range(0,1000).Count(i=>poolBudget.Take(1001+i))==1000 && poolBudget.Take(2001),"room probe allowance refills over time");
Check(schedule.Due == 2500, "address change shortens backoff");
schedule.ResetNow(600);
Check(schedule.Due == 600, "ResetNow schedules immediate retry");
schedule.Connected();
schedule.Failed(0, 0);
Check(schedule.Due == 10000, "a confirmed path resets backoff");

var pool = new Peer.PeerIdentity(LoopbackTransport.HostIp);
uint protectedIp = pool.Lease(1, 0);
uint busyIp = pool.Lease(2, 0);
for (uint id = 3; id <= 184; id++) CheckLease(pool.Lease(id, 0));
static void CheckLease(uint address)
{
    if (address == 0) throw new InvalidOperationException("allocation failed");
}
int retired = 0;
pool.Sweep(119999, _ => false, _ => retired++);
Check(retired == 0 && pool.Lease(185, 119999) == 0, "never evict an active lease under pressure");
Check(pool.Owns(2, busyIp, 119999), "inbound activity refreshes lease");
pool.Sweep(120000, ip => ip == protectedIp, _ => retired++);
Check(retired == 182 && pool.Owns(1, protectedIp) && pool.Owns(2, busyIp), "preserve direct and recently active guests");
uint recycled = pool.Lease(185, 120001);
Check(recycled != 0 && !pool.Owns(3, recycled) && pool.Owns(185, recycled), "recycled address rejects previous identity");
for (uint id = 186; id < 600; id++)
{
    long now = id * 120001L;
    pool.Sweep(now, _ => false, _ => retired++);
    CheckLease(pool.Lease(id, now));
}
Check(retired > 500, "more than 500 successive guests fit in the bounded pool");

var probes = new ProbeWindow<long>(1800, (a,b) => a == b);
for (int i = 1; i <= 4; i++) probes.Issue(i, (i - 1) * 500);
Check(probes.Consume(3, 1550, out long delay) && delay == 550 &&
    probes.Consume(1, 1600, out delay) && delay == 1600 &&
    !probes.Consume(1, 1601, out _) && !probes.Consume(2, 2301, out _) &&
    !probes.Consume(9, 2302, out _), "relay accepts reordered echoes once and rejects expired or unknown echoes");

// Last slot represents the direct lane. Each peer owns independent selection state.
var fast = new PathQuality(30, 2, 0, 10);
var slow = new PathQuality(100, 2, 0, 10);
var lossy = new PathQuality(25, 5, .1, 10);
var noisy = new PathQuality(30, 25, 0, 10);
var auto = RoutingMode.Automatic;
var choice = new PathSelection();
Check(choice.Update([slow, null], auto, 0) == 0, "only a verified relay is used");
Check(choice.Update([slow, fast], auto, 1599) == 0, "hold prevents an immediate switch");
Check(choice.Update([slow, fast with { Samples = 2 }], auto, 1600) == 0, "challenger needs three samples");
Check(choice.Update([slow, fast], auto, 1700) == 0, "better P2P must sustain the lead");
Check(choice.Update([slow, fast], auto, 4199) == 0, "P2P waits for 2.5s upgrade lead");
Check(choice.Update([slow, fast], auto, 4200) == 1, "healthy P2P upgrades quickly in 2.5s");
Check(choice.Update([fast with { Rtt = 15 }, fast], auto, 11000) == 1, "small change does not flap");
Check(choice.Update([slow, lossy], auto, 14000) == 1, "temporary loss does not cause oscillation");
Check(choice.Update([slow, fast], auto, 14500) == 1, "recovery cancels pending quality switch");
Check(choice.Update([slow, lossy], auto, 21000) == 1 &&
      choice.Update([slow, lossy], auto, 27000) == 0, "sustained stable relay wins after lead");
{
    // Healthy direct gets -15 score bias in Automatic mode and upgrades in 2.5s.
    var relayClose = new PathQuality(32, 1, 0, 10);
    var directClose = new PathQuality(25, 5, 0, 10);
    var bias = new PathSelection();
    Check(bias.Update([relayClose, null], auto, 0) == 0 &&
          bias.Update([relayClose, directClose], auto, 500) == 0 &&
          bias.Update([relayClose, directClose], auto, 3000) == 1,
        "healthy direct bias wins close Automatic tie in 2.5s");
    // Healthy direct converges Smart policy to 1.2x single-lane light copy (tier 4).
    Check(BondTransport.DirectHealthyLightCopy(new PathQuality(25, 10, 0.01, 6)) &&
          !BondTransport.DirectHealthyLightCopy(new PathQuality(25, 10, 0.01, 5)) &&
          !BondTransport.DirectHealthyLightCopy(new PathQuality(25, 10, 0.03, 10)) &&
          !BondTransport.DirectHealthyLightCopy(new PathQuality(25, 35, 0.0, 10)),
        "healthy direct light-copy threshold gates Smart redundancy to 1.2x");

    // ManagedDirectLane isolates extra copies at Busy (32) while reserving slots 32..63 for primary frames.
    using var laneCts = new CancellationTokenSource();
    var laneUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    var lane = new ManagedDirectLane([new IPEndPoint(IPAddress.Parse("8.8.8.8"), 42000)],
        new byte[32], new byte[32], host: true, (_, _) => Task.FromResult(true), laneCts.Token, laneUdp, initialDelayMs: 250);
    var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
    var proof = (ManagedDirectPath)typeof(ManagedDirectLane).GetField("_proof", flags)!.GetValue(lane)!;
    typeof(ManagedDirectPath).GetField("validUntil", flags)!.SetValue(proof, Environment.TickCount64 + 60_000);
    typeof(ManagedDirectPath).GetField("selected", flags)!.SetValue(proof, new IPEndPoint(IPAddress.Parse("8.8.8.8"), 42000));
    int admittedPrimary = 0, admittedExtraBeforeBusy = 0, admittedExtraAfterBusy = 0;
    for (int i = 0; i < 32; i++)
        if (lane.TrySend([1, 2, 3], isExtra: i % 2 == 1))
        {
            if (i % 2 == 1) admittedExtraBeforeBusy++;
            else admittedPrimary++;
        }
    bool busyAt32 = lane.Busy;
    for (int i = 0; i < 4; i++)
        if (lane.TrySend([4, 5, 6], isExtra: true)) admittedExtraAfterBusy++;
    for (int i = 0; i < 32; i++)
        if (lane.TrySend([7, 8, 9], isExtra: false)) admittedPrimary++;
    bool fullAt64 = !lane.TrySend([10], isExtra: false);
    await lane.DisposeAsync();
    Check(admittedExtraBeforeBusy == 16 && busyAt32 && admittedExtraAfterBusy == 0 && admittedPrimary == 48 && fullAt64,
        "ManagedDirectLane 64-slot queue rejects extra copies at Busy (32) while preserving primary slots");
}
Check(choice.Update([null, slow], auto, 27001) == 1, "failure bypasses hold");
Check(choice.Update([null, null], auto, 27002) == -1, "no path available");
Check(choice.Update([slow, fast, lossy], auto, 27003) == 1, "recover onto best verified path");
Check(new PathSelection().Update([fast, slow], RoutingMode.PreferDirect, 0) == 1, "explicit P2P preference");
Check(new PathSelection().Update([slow, fast, null], RoutingMode.PreferDirect, 0) == 1, "relay only still ranks relays");
Check(new PathSelection().Update([slow, noisy], RoutingMode.Stable, 0) == 0 &&
    new PathSelection().Update([slow, noisy], RoutingMode.LowLatency, 0) == 1, "stable and latency modes differ");
Check(choice.Routes == (1, 0), "publish the selected and next best distinct route together");
Check(new PathSelection().Routes == (-1, -1), "no cached route before first evaluation");
var only = new PathSelection();
only.Update([null, fast, null], auto, 0);
Check(only.Routes == (1, -1), "one usable relay never duplicated");
only.Update([null, null, null], auto, 1);
Check(only.Routes == (-1, -1), "clear both indexes on outage");
Check(Peer.RetryDelay(20, false) == 1000 && Peer.RetryDelay(0, true) == 1000 &&
    Peer.RetryDelay(2, true) == 2000 && Peer.RetryDelay(20, true) == 8000,
    "back off repeated failures only with a working alternate");
Check(Peer.RemainingRetry(1100, 8, true, false) == 6900 &&
    Peer.RemainingRetry(1100, 8, false, false) == 0 &&
    Peer.RemainingRetry(100, 8, true, true) == 0, "loss of alternate or address change wakes retry");
Check(!Peer.KeepaliveExpired(5000, 1000, 500) && Peer.KeepaliveExpired(5000, 1000, 1100) &&
    !Peer.KeepaliveExpired(5000, 2500, 2000) && Peer.KeepaliveExpired(7600, 1000, 0),
    "address change shortens silent-link timeout only until a new pong");
var oscillation = new PathSelection();
oscillation.Update([fast, slow, null], auto, 0);
for (int i=1; i<=1200; i++)
    oscillation.Update(i%2 == 0 ? [fast, slow, null] : [slow, fast, null], auto, i*500L);
Check(oscillation.History.Read(600000).Switches == 0 &&
    oscillation.Update([null, slow, null], auto, 600001) == 1,
    "ten minutes of alternating scores causes no switching, but hard failure still switches immediately");
var weak = new PathSelection();
var prefer = RoutingMode.PreferDirect;
var bad = fast with { Loss = .35 };
Check(weak.Update([slow, fast], prefer, 0) == 1 && weak.Update([slow, bad], prefer, 500) == 0,
    "degraded direct gives way to verified relay even in prefer-direct mode");
Check(weak.Update([slow, fast], prefer, 3500) == 0 && weak.Update([slow, fast], prefer, 4500) == 0 &&
    weak.Update([slow, fast], prefer, 10500) == 1, "cooldown avoids immediate P2P rebound");
Check(weak.Update([null,bad], prefer, 11000) == 1 && weak.Update([null,null], prefer, 11200) == -1,
    "degraded last path remains usable until unavailable");
Check(weak.History.Read(12200).WaitingMs == 1000 && weak.Update([slow,null], prefer, 13000) == 0 &&
    weak.History.Read(13000) is { Interruptions:1, Recoveries:1, Switches:2, LastRecoveryMs:1800, WaitingMs:-1 },
    "complete outage and direct switches counted separately");
var unaffected = new PathSelection();
for (int n = 0; n < 21600; n++)
{
    unaffected.Update([slow,fast], prefer, n * 500L);
    weak.Update([slow, n%2 == 0 ? bad : null], prefer, n * 500L + 14000);
}
Check(unaffected.History.Read(10800000) is { Switches:0, Interruptions:0, Delay.Length:60 } &&
    unaffected.Current == 1 && weak.Current == 0, "three simulated hours isolate one weak peer from a healthy peer");
RelayLearningChecks.Run(Check);

PathQuality?[] remaining = [slow, null, fast];
Check(PathSelection.TakeBest(remaining, auto) == 2 && PathSelection.TakeBest(remaining, auto) == 0 &&
    PathSelection.TakeBest(remaining, auto) == -1, "enqueue fallback never repeats a route");

var warmup = new ProbeWindow<long>(1800, (a,b) => a == b);
warmup.Issue(1, 0, countTimeout: false);
warmup.Issue(2, 500);
warmup.Consume(2, 530, out _);
Check(warmup.Quality(1801).Loss == 0, "pre-admission discovery does not bias relay quality");
var metrics = new ProbeWindow<long>(1100, (a, b) => a == b);
metrics.Issue(1, 0);
metrics.Issue(2, 250);
metrics.Consume(2, 300, out _);
metrics.Issue(3, 500);
metrics.Consume(3, 590, out _);
Check(metrics.Quality(1100) is { Rtt: 60, Jitter: 10, Loss: 0, Samples: 2 }, "pending probe not counted as lost");
Check(metrics.Quality(1101).Loss == 1d / 3 && !metrics.Consume(1, 1102, out _) &&
    metrics.Quality(1103).Loss == 1d / 3, "timeout counted once, even with late echo");
for (int i = 0; i < 20; i++)
{
    metrics.Issue(10 + i, 1200 + 250 * i);
    metrics.Consume(10 + i, 1250 + 250 * i, out _);
}
Check(metrics.Quality(6100).Loss == 0 && metrics.Quality(10000).Samples == 0, "old loss and stale timing age out");

sampleRoom.RelayKey = "0123456789abcdef";
sampleRoom.BondSingle = true;
EasyTierRememberedRooms.RememberGuest(sampleRoom);
EasyTierRememberedRooms.RememberGuest(sampleRoom);
Check(EasyTierRememberedRooms.Current.Guests.Length == 1, "session guest cache deduplicates");
// A loopback listener that never answers the handshake. No relay or game install required.
using var silent = new TcpListener(IPAddress.Loopback, 0);
silent.Start();
var endpoint = new RelayDiscovery.Endpoint(new Uri($"tcp://{silent.LocalEndpoint}"), false);
foreach (bool cancel in new[] { true, false })
{
    var session = new TransportSession(sampleRoom, true, LoopbackTransport.HostIp, 33771,
        [(0, sampleRoom.RelayKey, endpoint)], true, false, RoutingMode.Automatic, _ => {});
    using var user = new CancellationTokenSource();
    if (cancel) user.CancelAfter(100);
    try
    {
        await session.Start(user.Token);
        throw new Exception("silent relay cannot open a room");
    }
    catch (OperationCanceledException) when (cancel && user.IsCancellationRequested)
    {
        Check(true, "user cancellation remains cancellation");
    }
    catch (TimeoutException ex) when (!cancel)
    {
        Check(ex.Message.Contains("中继超时"), "host timeout gives a visible relay error");
    }
    finally
    {
        session.Stop();
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(3));
    }
}

TransportSession SilentSession() => new(sampleRoom, true, LoopbackTransport.HostIp, 33771,
    [(0, sampleRoom.RelayKey!, endpoint)], true, false, RoutingMode.Automatic, _ => {});
var stopped = SilentSession();
stopped.Stop();
try { await stopped.Start(default); throw new Exception("restarted stopped transport"); }
catch (OperationCanceledException) { Check(stopped.HasExited, "stop before start is terminal"); }
for (int i = 0; i < 20; i++)
{
    var pending = SilentSession();
    var starting = Task.Run(() => pending.Start(default));
    await Task.WhenAll(Task.Run(pending.Stop), Task.Run(pending.Stop));
    try { await starting.WaitAsync(TimeSpan.FromSeconds(3)); throw new Exception("silent relay joined"); }
    catch (OperationCanceledException) { }
    await pending.Completion.WaitAsync(TimeSpan.FromSeconds(3));
}
Check(true, "20 concurrent startup and repeated stop cycles complete cleanly");

var attempt = EasyTierDiagnostics.Begin(true);
EasyTierDiagnostics.Attach(attempt, new EasyTierHudEndpoint(0,"","test","local",0));
EasyTierDiagnostics.End(attempt,0);
for (int i=0; i<530; ++i) EasyTierDiagnostics.Note(null, "test.overflow");
WorkshopStorage.Data.RejectWrite = true;
EasyTierDiagnostics.Tick();
await EasyTierDiagnostics.CurrentWork.WaitAsync(TimeSpan.FromSeconds(5));
Check(WorkshopStorage.Data.ReadText("log.txt") is null, "failed background batch remains pending");
WorkshopStorage.Data.RejectWrite = false;
await EasyTierDiagnostics.SaveReportAsync("health summary");
var written = WorkshopStorage.Data.ReadText("log.txt") ?? "";
static string Unpack(byte[] bytes)
{
    using var zip=new System.IO.Compression.GZipStream(new MemoryStream(bytes),System.IO.Compression.CompressionMode.Decompress);
    using var reader=new StreamReader(zip);
    return reader.ReadToEnd();
}
Check(Unpack(Convert.FromBase64String(WorkshopStorage.Data.ReadText("trace-1-00.txt.gz")!)).Contains("easy.stop"), "binary ModStorage archive checkpoint");
var replay=new EasyTierDiagnostics.TraceArchive();
replay.Append("first");
await replay.FlushAsync(10);
replay.Append("second");
await replay.FlushAsync(20000);
string Archived() => Unpack(Convert.FromBase64String(WorkshopStorage.Data.ReadText("trace-2-00.txt.gz")!));
Check(!Archived().Contains("second"),"short batches do not rewrite the current page immediately");
WorkshopStorage.Data.RejectWrite=true;
await replay.FlushAsync(30010);
WorkshopStorage.Data.RejectWrite=false;
await replay.FlushAsync(30011);
Check(!Archived().Contains("second"),"failed binary checkpoint backs off without discarding the batch");
await replay.FlushAsync(40010);
Check(Archived().EndsWith("first\nsecond\n"),"idle checkpoint retries atomically after storage recovery");
var fullPage=new string('x',EasyTierDiagnostics.TraceArchive.PageBytes);
for(int i=0;i<65;i++){ replay.Append(fullPage); await replay.FlushAsync(50000+i); }
Check(Archived().Contains(" page=64\n"),"actual storage slot rolls to the next absolute page");
var pages=new Dictionary<string,byte[]>();
for(int i=0;i<130;i++) pages[EasyTierDiagnostics.PageName(3,i)]=EasyTierDiagnostics.PackPage("123",i,$"队友 {i}\n");
Check(pages.Count==64 && Enumerable.Range(66,64).All(i=>Unpack(pages[EasyTierDiagnostics.PageName(3,i)])==$"trace.v4 generation=123 page={i}\n队友 {i}\n"),"two wraps retain latest 64 pages with UTF-8 and absolute sequence");
Check(written.Contains("easy.config") && written.Contains("easy.stop"), "ModStorage receives diagnostic session boundaries");

Check(written.Contains("game.digest") && EasyTierDiagnostics.Summary().Contains("诊断归纳"), "session summary retained after stop");
Check(written.Contains("diagnostic.queue_overflow dropped=21"), "ModStorage reports the exact overflow without losing the first events");

var reportText = WorkshopStorage.Data.ReadText(EasyTierDiagnostics.ReportName)!;
Check(reportText.Contains("health summary") && reportText.Contains("easy.stop"), "failed log batch retried and exported");
try { await EasyTierDiagnostics.SaveReportAsync(new string('测', 24000)); throw new Exception("Expected size rejection"); }
catch (IOException) { }
Check(WorkshopStorage.Data.ReadText(EasyTierDiagnostics.ReportName)==reportText,"oversize UTF-8 report leaves prior export intact");
var owner = Environment.CurrentManagedThreadId;
var writes = new List<int>();
WorkshopStorage.Data.OnWrite = () => writes.Add(Environment.CurrentManagedThreadId);
try { GameContext.Run(() => EasyTierDiagnostics.SaveReportAsync("next report")); }
finally { WorkshopStorage.Data.OnWrite = null; }
Check(writes.Count == 3 && writes.All(id => id == owner),
    "batch, GZip checkpoint and report all write on the game context");
Check(!WorkshopStorage.Data.ReadText(EasyTierDiagnostics.ReportName)!.Contains("health summary"), "latest report replaces old summary");
var surge = new DiagnosticQueue<int>();
for (int i = 0; i < 600; ++i) surge.Note(i, bulk:true);
for (int i = 0; i < 64; ++i) surge.Note(1000 + i);
Check(surge.Reader.Count==512 && surge.TakeDropped()==152, "a route burst leaves space for critical events");
for(int i=0; i<512; ++i)
    if (!surge.Reader.TryRead(out int sample) || sample != (i < 448 ? i : i-448+1000))
        throw new Exception("critical event was lost or reordered");
var pressure = new DiagnosticQueue<int>();
for (int i = 0; i < 512; i++) pressure.Note(i);
Parallel.For(0, 4096, i => pressure.Note(i));
long missed = pressure.TakeDropped();
Check(missed == 4096 && pressure.TakeDropped() == 0, "count concurrent overflow once");
pressure.Note(999);
pressure.RestoreDropped(missed);
Check(pressure.TakeDropped() == 4097, "failed summary survives concurrent drops");
var barrier = pressure.BarrierAsync(512, CancellationToken.None);
Check(!barrier.IsCompleted, "only flush waits when diagnostic queue is full");
for (int i = 0; i < 512; i++)
    if (!pressure.Reader.TryRead(out int actual) || actual != i) throw new Exception("log order changed");
await barrier.AsTask().WaitAsync(TimeSpan.FromSeconds(3));
Check(pressure.Reader.TryRead(out int last) && last == 512 && pressure.TakeDropped() == 0,
    "backlog drains in order and flush is not lost");

var replayWindow = new BondTransport.SequenceWindow();
Check(replayWindow.Accept(150) && replayWindow.Accept(23) && !replayWindow.Accept(23) &&
    !replayWindow.Accept(22) && !replayWindow.Accept(0) && replayWindow.Accept(500) &&
    !replayWindow.Accept(150), "128-slot receive window handles reordering, duplicates and stale data");

var pacing24 = new PacketPacing();
int Level(double loss,long at,bool busy=false,double rtt=80) =>
    pacing24.Copies(PacketPolicy.Smart,new PathQuality(rtt,5,loss,12),at,busy);
Check(Level(0,0)==1 && Level(.08,1000)==2 && Level(.21,2000)==3 &&
    Level(0,3000)==3 && Level(0,5100)==1, "smart packet recovery holds then backs off");
Check(Level(.25,6000,true)==1 && Level(.25,7000,false,900)==1 && Level(.6,8000)==1,
    "busy or severely degraded paths suppress extra copies");
var tri = new PathSelection();
var q32 = new PathQuality(60,3,0,9);
tri.Update([q32,q32,q32,null],RoutingMode.Automatic,0);
Check(tri.Plan==(0,1,2),"third verified standby published in one snapshot");
tri.Update([null,null,q32,null],RoutingMode.Automatic,500);
Check(tri.Plan==(2,-1,-1),"two failed paths retain last live relay");
tri.Update([q32 with {Rtt=10},null,q32,null],RoutingMode.Automatic,2500);
Check(tri.Current==2,"flapping relay held during recovery");
tri.Update([q32,null,null,null],RoutingMode.Automatic,2600);
Check(tri.Current==0,"last working relay bypasses cooldown");
var adapt=new PacketPacing();
var medium=q32 with {Loss=.1};
Check(!adapt.UseParity(PacketPolicy.Smart,q32,0) && adapt.UseParity(PacketPolicy.Smart,medium,100)
    && !adapt.UseParity(PacketPolicy.Smart,medium,8300),"smart FEC stops unproductive trials");
adapt.Repaired();
Check(adapt.FeedbackDue(9000) && adapt.FeedbackDue(9500),"retry after unavailable relay");
for (int reportAttempt = 0; reportAttempt < 3; reportAttempt++)
{
    Check(adapt.BeginFeedback(9500) && !adapt.FeedbackDue(9500) && !adapt.BeginFeedback(9500),
        "only one queued report per peer");
    adapt.FinishFeedback(false, 9500);
}
Check(adapt.BeginFeedback(9600), "failed attempts leave report pending without cooldown");
adapt.Repaired();
adapt.FinishFeedback(true, 9700);
Check(!adapt.FeedbackDue(19699) && adapt.BeginFeedback(19700),"repair during send survives exact cooldown");
adapt.FinishFeedback(true, 19700);
Check(!adapt.FeedbackDue(29700),"successful delivery consumes pending report");
var blockedReport = new PacketPacing();
var reportLimiter = new ExtraLimiter();
blockedReport.Repaired();
for (int nReport = 0; nReport < 50; nReport++)
    if (!reportLimiter.Reserve(blockedReport.Budget,1,true,0)) throw new Exception("report budget setup");
Check(blockedReport.FeedbackDue(0) && !reportLimiter.Reserve(blockedReport.Budget,1,true,0)
    && blockedReport.FeedbackDue(500) && reportLimiter.Reserve(blockedReport.Budget,1,true,500),
    "exhausted packet budget refills without another repair");
int reportWinners = 0;
Parallel.For(0,64,_ => { if (blockedReport.BeginFeedback(500)) Interlocked.Increment(ref reportWinners); });
Check(reportWinners==1, "concurrent report claims have one winner");
blockedReport.FinishFeedback(true,501);
var smartRepair = new PacketPacing();
var firstRepair = BondTransport.Frame([1,2],1);
var nextRepair = BondTransport.Frame([3],2);
Check(smartRepair.SmartRepeat(firstRepair,medium,0,false)==firstRepair &&
    PacketRepair.IsParity(smartRepair.SmartRepeat(nextRepair,medium,1,false)), "smart repeat produces parity on moderate loss");
smartRepair.SmartRepeat(BondTransport.Frame(new byte[1200],3),medium,2,true);
var fullPair = BondTransport.Frame([4],4);
Check(smartRepair.SmartRepeat(fullPair,medium,3,true)==fullPair,"oversized parity preserves direct repeat");
Check(smartRepair.SmartRepeat(firstRepair,medium,9000,false)==firstRepair &&
    smartRepair.SmartRepeat(nextRepair,medium,9001,false)==nextRepair,"unproductive trial backs off");
smartRepair.Benefit(9002);
smartRepair.SmartRepeat(firstRepair,medium,9003,false);
Check(PacketRepair.IsParity(smartRepair.SmartRepeat(nextRepair,medium,9004,false)), "feedback renews smart repair");
adapt.Benefit(9001);
Check(adapt.UseParity(PacketPolicy.Smart,medium,9500) && !adapt.UseParity(PacketPolicy.Smart,q32,9600)
    && adapt.UseParity(PacketPolicy.Smart,medium,40000) && !adapt.UseParity(PacketPolicy.Smart,medium,49000),"smart FEC renews after real benefit and backs off");
Check(TransportSession.RelayTitle(new Uri("tcp://et1.fuis.top:11010"),0)=="上海中继 · 火山云" &&
    TransportSession.RelayTitle(new Uri("tcp://127.0.0.1:10101"),2)=="自定义中继 3","relay title from catalog, never invent custom location");
var smarter = new AdaptiveAvailability();
smarter.Observe(false, 20);
smarter.Observe(true, 1000);
Check(smarter.Tier == 8 && smarter.Interval == 300000, "adaptive starts at 2x without charging initial join");
smarter.Observe(true, 300999);
Check(smarter.Tier == 8, "adaptive waits five connected minutes");
smarter.Observe(true, 301000);
Check(smarter.Tier == 7, "adaptive steps down to 1.75x");
smarter.Observe(true, 601000);
Check(smarter.Tier == 6, "adaptive steps down to 1.5x");
smarter.Observe(true, 901000);
Check(smarter.Tier == 5, "adaptive steps from 1.5x into two-path 1.2x");
smarter.Observe(true, 1201000);
Check(smarter.Tier == 4, "adaptive steps into one-path 1.2x");
smarter.Observe(false, 1205000);
smarter.Observe(true, 1206000);
Check(smarter.Tier == 4 && smarter.Interval == 300000, "short route transition does not double timer");
smarter.Observe(false, 1210000);
smarter.Observe(false, 1212000);
smarter.Observe(true, 1220000);
Check(smarter.Tier == 8 && smarter.Interval == 600000, "restored outage resets to 2x and doubles subsequent interval once");
smarter.Observe(true, 1819999);
Check(smarter.Tier == 8, "doubled ten-minute timer holds 2x");
smarter.Observe(true, 1820000);
Check(smarter.Tier == 7, "next reduction after ten connected minutes");
smarter.MarkDisconnected(1820001);
smarter.Observe(false, 1820002);
smarter.Observe(true, 1820020);
Check(smarter.Tier == 8 && smarter.Interval == 1200000, "native disconnect held across reconnect doubles to twenty minutes");
smarter.MarkDisconnected(1820030);
smarter.Observe(true,1821030);
Check(smarter.Tier == 9 && smarter.Interval == 2400000 && smarter.Snapshot(1821030) == (9,2400000L,false),
    "outage at 2x raises rather than resets the active tier");
for (long time=1822030;time<1827030;time+=1000)
{
    smarter.MarkDisconnected(time);
    smarter.Observe(true,time+1);
}
Check(smarter.Tier == 12, "repeated outages raise a quarter step up to 3x, never beyond");
RelayNamingChecks.Run();
for (int q=6;q<=12;q++)
{
    var fixedPolicy = (PacketPolicy)((int)PacketPolicy.Stable150+q-6);
    Check(AdaptiveAvailability.FixedQuarters(fixedPolicy) == q &&
        Enumerable.Range(0,3).All(lane => Enumerable.Range(0,4)
            .Sum(seq => AdaptiveAvailability.TargetCopies(q,(ulong)seq,lane)) == q),
        $"quarter-step target across each of three lanes: {q}/4");
}
Check(Enumerable.Range(0,2).All(lane => Enumerable.Range(0,5)
    .Sum(seq => AdaptiveAvailability.LightCopies((ulong)seq,lane)) == 6),
    "1.2x sends six copies per five originals on each participating lane");
var unlimitedHost = new ExtraLimiter(applyAggregate:false);
var hostPeers = Enumerable.Range(0,15).Select(_ => new ExtraLimiter.Share()).ToArray();
Check(hostPeers.Sum(s => Enumerable.Range(0,60).Count(_ => unlimitedHost.Reserve(s,48,true,0))) == 750,
    "host accepts 750 extras in the burst without bypassing its per-peer 50-packet burst");
var hostBytes = new ExtraLimiter(applyAggregate:false);
Check(Enumerable.Range(0,15).Sum(_ => {
    var s = new ExtraLimiter.Share();
    return Enumerable.Range(0,16).Count(_ => hostBytes.Reserve(s,1400,true,0));
}) == 195, "host retains each peer byte cap without applying any aggregate cap");
var limit26 = new ExtraLimiter();
var share26 = new ExtraLimiter.Share();
Check(Enumerable.Range(0,13).All(_ => limit26.Reserve(share26,1400,true,0)) && !limit26.Reserve(share26,1400,true,0) &&
    limit26.Reserve(share26,500,true,100), "count encapsulation when limiting relay extras");
Check(limit26.Reserve(share26,1400,false,100), "relay byte cap does not consume direct budget");

var encoder25 = new PacketRepair.Encoder();
byte[] odd25 = BondTransport.Frame([1, 0, 255], 1);
byte[] even25 = BondTransport.Frame(Enumerable.Range(0,1400).Select(i=>(byte)i).ToArray(), 2);
encoder25.Push(odd25,1);
byte[] parity25 = encoder25.Push(even25,2)!;
foreach (bool parityFirst in new[]{true,false})
foreach (bool missingOdd in new[]{true,false})
{
    var rx = new PacketRepair.Receiver();
    var known = missingOdd ? even25 : odd25;
    var missing = missingOdd ? odd25 : even25;
    rx.Admit(parityFirst ? parity25 : known,true,3);
    var output = rx.Admit(parityFirst ? known : parity25,true,4);
    Check(output.Repaired!.SequenceEqual(missing) && rx.Admit(missing,true,5).Duplicate &&
        rx.Admit(parity25,true,6).Repaired==null, $"FEC lengths and exactly-once: parityFirst={parityFirst}, missingOdd={missingOdd}");
}
var stale25 = new PacketRepair.Receiver();
stale25.Admit(odd25,true,0);
Check(stale25.Admit(parity25,true,1300).Repaired==null && stale25.Admit(parity25,false,1400).Original==null,
    "expired or disabled parity cannot become game data");
encoder25.Push(odd25,1);
Check(encoder25.Push(even25,400)==null,"sparse game traffic never waits for a parity group");

// Cross-lane GF(256) K+M (K=2..4, M=2) systematic block FEC verification.
{
    var payloads = new[]
    {
        new byte[] { 0x42 },
        Enumerable.Range(0, 17).Select(i => (byte)(i * 13 + 7)).ToArray(),
        Enumerable.Range(0, 513).Select(i => (byte)(i * 31 ^ 0xA5)).ToArray(),
        Enumerable.Range(0, 1400).Select(i => (byte)((i * 7 + 3) & 0xFF)).ToArray(),
    };
    var blockFrames = payloads.Select((p, idx) => BondTransport.Frame(p, (ulong)(idx + 1))).ToArray();

    // Test K=2, 3, 4: losing ANY 2 frames (including consecutive burst loss) recovers both from any K received packets across lanes.
    for (int k = 2; k <= 4; k++)
    {
        var enc = new PacketRepair.BlockEncoder();
        for (int i = 0; i < k; i++) enc.Record(blockFrames[i], 100 + i * 10);
        byte[] p0 = enc.TryMakeParity((ulong)k, 100 + k * 10)!;
        byte[] p1 = enc.TryMakeParity((ulong)k, 100 + k * 10)!;
        Check(PacketRepair.IsBlockParity(p0) && PacketRepair.IsBlockParity(p1) &&
              enc.TryMakeParity((ulong)k, 100 + k * 10) is null,
            $"GF(256) K={k} emits exactly two independent block parities");

        // Every pair of missing frames (i, j) recovers byte-for-byte with p0 + p1 (in both parity-first and data-first order).
        for (int missA = 0; missA < k; missA++)
        for (int missB = missA + 1; missB < k; missB++)
        foreach (bool parityFirst in new[] { false, true })
        {
            var rx = new PacketRepair.Receiver();
            var received = new Dictionary<ulong, byte[]>();
            var feed = new List<byte[]>();
            if (parityFirst) { feed.Add(p0); feed.Add(p1); }
            for (int r = 0; r < k; r++)
                if (r != missA && r != missB) feed.Add(blockFrames[r]);
            if (!parityFirst) { feed.Add(p0); feed.Add(p1); }

            int totalRecovered = 0;
            long t = 200;
            foreach (var pkt in feed)
            {
                var delivered = new List<byte[]>();
                rx.AdmitAll(pkt, fec: true, t++, delivered, out int rec);
                totalRecovered += rec;
                foreach (var d in delivered)
                    received[PacketRepair.Number(d)] = d;
            }
            Check(totalRecovered == 2 && received.Count == k &&
                  received[(ulong)(missA + 1)].SequenceEqual(blockFrames[missA]) &&
                  received[(ulong)(missB + 1)].SequenceEqual(blockFrames[missB]),
                $"GF(256) K={k} recovers double loss ({missA},{missB}) parityFirst={parityFirst}");
        }

        // Single loss recovers using p1 alone (non-XOR Vandermonde row).
        var rxP1 = new PacketRepair.Receiver();
        var gotP1 = new Dictionary<ulong, byte[]>();
        for (int r = 1; r < k; r++)
        {
            var d = new List<byte[]>();
            rxP1.AdmitAll(blockFrames[r], true, 300 + r, d, out _);
            foreach (var f in d) gotP1[PacketRepair.Number(f)] = f;
        }
        var dOut = new List<byte[]>();
        rxP1.AdmitAll(p1, true, 350, dOut, out int recP1);
        foreach (var f in dOut) gotP1[PacketRepair.Number(f)] = f;
        Check(recP1 == 1 && gotP1[1].SequenceEqual(blockFrames[0]),
            $"GF(256) K={k} recovers single loss using Vandermonde p1 alone");
    }

    // Sparse traffic & direct MTU safety via PacketPacing.BlockRepeat.
    var bp = new PacketPacing();
    var sparse1 = BondTransport.Frame([1, 2, 3], 10);
    bp.RecordOutgoingFrame(sparse1, 1000);
    Check(ReferenceEquals(bp.BlockRepeat(sparse1, 10, 1000, direct: false), sparse1),
        "sparse single frame falls back to original repeat without waiting");
    var bigDirect = BondTransport.Frame(new byte[1200], 11);
    bp.RecordOutgoingFrame(bigDirect, 1010);
    Check(ReferenceEquals(bp.BlockRepeat(bigDirect, 11, 1010, direct: true), bigDirect),
        "oversized block parity preserves direct UDP 1212-byte MTU");
    var relayParity = bp.BlockRepeat(bigDirect, 11, 1010, direct: false);
    Check(PacketRepair.IsBlockParity(relayParity),
        "same burst emits block parity on relay lane with larger MTU");

    // Disabled/expired/malformed BlockParity cannot become game data.
    var guardRx = new PacketRepair.Receiver();
    var guardEnc = new PacketRepair.BlockEncoder();
    guardEnc.Record(blockFrames[0], 0);
    guardEnc.Record(blockFrames[1], 10);
    byte[] gp0 = guardEnc.TryMakeParity(2, 10)!;
    var guardOut = new List<byte[]>();
    guardRx.AdmitAll(blockFrames[0], fec: true, 20, guardOut, out _);
    guardOut.Clear();
    guardRx.AdmitAll(gp0, fec: false, 30, guardOut, out int disabledRec);
    Check(disabledRec == 0 && guardOut.Count == 0, "disabled FEC rejects SBT5 block parity");
    guardRx.AdmitAll(gp0, fec: true, 1500, guardOut, out int expiredRec);
    Check(expiredRec == 0 && guardOut.Count == 0, "expired SBT5 block parity cannot recover stale data");

    // SteamBackupPipe accepts and carries SBT5 BlockParity as a single copy.
    Guid sa = Guid.NewGuid(), sb = Guid.NewGuid();
    var spOut = new SteamBackupPipe(2, sa, sb);
    var spIn = new SteamBackupPipe(1, sb, sa);
    spOut.Receive(2, spIn.Receive(1, spOut.Probe(500)!, 500).Reply!, 500);
    spIn.Receive(1, spOut.Receive(2, spIn.Probe(500)!, 500).Reply!, 500);
    Check(spOut.Offer(gp0, 500), "SteamBackupPipe accepts SBT5 block parity frame");
    var steamReceived = new List<byte[]>();
    int steamSent = spOut.Pump(500, 8, wire =>
    {
        var (_, frame) = spIn.Receive(1, wire, 500);
        if (frame is not null) steamReceived.Add(frame);
        return true;
    });
    Check(steamSent == 1 && steamReceived.Count == 1 && steamReceived[0].SequenceEqual(gp0),
        "SteamBackupPipe carries SBT5 block parity intact as 1 copy");
}

WeakLinkChecks.Run();

RelaySoakChecks.Run();


// Simulate a frame loop with a single owning thread for the game storage API.
sealed class GameContext : SynchronizationContext
{
    private readonly System.Collections.Concurrent.BlockingCollection<Action> posted = new();
    public override void Post(SendOrPostCallback callback, object? state) => posted.Add(() => callback(state));

    internal static void Run(Func<Task> start)
    {
        var previous = Current;
        var game = new GameContext();
        SetSynchronizationContext(game);
        try
        {
            var work = start();
            while (!work.IsCompleted)
            {
                if (!game.posted.TryTake(out var step, 5000)) throw new TimeoutException("Game context stalled");
                step();
            }
            work.GetAwaiter().GetResult();
        }
        finally
        {
            SetSynchronizationContext(previous);
            game.posted.Dispose();
        }
    }
}
