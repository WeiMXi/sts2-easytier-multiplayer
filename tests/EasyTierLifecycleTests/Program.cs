using System.Diagnostics;
using System.Reflection;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using Sts2LanConnect.Scripts;

// Stage the Linux x64 EasyTier core/CLI beside this test in easytier/linux-x64 before running.
// Refuse non-loopback peers: this fixture exercises a real child process without using public relays.
if (!File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "easytier", "peers.txt"))
        .SequenceEqual(new[] { "tcp://127.0.0.1:2" }))
    throw new InvalidOperationException("Create peers.txt containing only tcp://127.0.0.1:2.");

if (File.Exists(EasyTierPeerCatalog.PreferencesPath()))
    throw new InvalidOperationException("Use an isolated XDG_DATA_HOME with no saved EasyTier settings.");

static void Check(bool ok, string name)
{
    if (!ok) throw new InvalidOperationException(name);
    Console.WriteLine($"PASS {name}");
}

static Process CurrentProcess() => (Process)typeof(EasyTierSession)
    .GetField("_process", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;

static bool IsAlive(int pid)
{
    try { using var process = Process.GetProcessById(pid); return !process.HasExited; }
    catch (ArgumentException) { return false; }
}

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
static bool Rejects(string input, string classification)
{
    try { EasyTierRoom.Decode(input); return false; }
    catch (InvalidOperationException ex) { return ex.Message.Contains(classification); }
}
Check(Rejects("", "没读到") && Rejects(checkTag, "核对号"), "blank and check-only clipboard have distinct feedback");
Check(Rejects(fullCode[..^1], "没识别到") && Rejects(fullCode + "a", "没识别到")
    && Rejects("X" + fullCode, "没识别到"), "truncated, extended and embedded-in-token inputs cannot join");
Check(Rejects(fullCode + " " + EasyTierRoom.Create().Encode(), "多个") &&
    Rejects(new string('x', EasyTierRoom.MaxPastedCodeLength + 1) + fullCode, "太长"),
    "multiple credentials and oversized paste rejected");


var startInfo = new ProcessStartInfo();
startInfo.Environment["ET_TEST"] = "must not leak";
startInfo.Environment["RUST_LOG"] = "debug";
startInfo.Environment["KEEP_ENV_TEST"] = "keep";
EasyTierProcessEnvironment.Clean(startInfo);
Check(!startInfo.Environment.ContainsKey("ET_TEST") && !startInfo.Environment.ContainsKey("RUST_LOG")
    && startInfo.Environment["KEEP_ENV_TEST"] == "keep", "child filters EasyTier and Rust overrides only");
using (var wrong = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork,
    System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp))
{
    wrong.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Parse("127.0.0.2"), 0));
    ushort port = (ushort)((System.Net.IPEndPoint)wrong.LocalEndPoint!).Port;
    Check(!EasyTierSession.UdpListenerExists(port), "wrong loopback alias is not a ready EasyTier forwarder");
    using var expected = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork,
        System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
    expected.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, port));
    Check(EasyTierSession.UdpListenerExists(port), "correct loopback detects the existing forwarder");
}

if (OperatingSystem.IsLinux())
{
    string scratch = Path.Combine(Path.GetTempPath(), "sts2-snapshot-test-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(scratch);
    try
    {
        string trace = Path.Combine(scratch, "calls");
        string cli = Path.Combine(scratch, "fake-cli");
        await File.WriteAllTextAsync(cli, $"#!/bin/sh\nprintf x >> '{trace}'\nsleep 0.2\nprintf '[]'\n");
        File.SetUnixFileMode(cli, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var endpoint = new EasyTierHudEndpoint(1, cli, "", "", 0, 0);
        var one = EasyTierHudReader.ReadAsync(endpoint);
        var two = EasyTierHudReader.ReadAsync(endpoint);
        Check(!one.IsCompleted && ReferenceEquals(one, two), "HUD and diagnostics share one background snapshot");
        await Task.WhenAll(one, two);
        Check(ReferenceEquals(one, EasyTierHudReader.ReadAsync(endpoint))
            && File.ReadAllText(trace) == "xx", "finished snapshot reused without another CLI spawn");
        string bad = Path.Combine(scratch, "fake-recovering-cli");
        string permit = Path.Combine(scratch, "ready");
        await File.WriteAllTextAsync(bad, $$"""
            #!/bin/sh
            if [ ! -f '{{permit}}' ]; then exit 1; fi
            for arg in "$@"; do
                if [ "$arg" = "-v" ]; then exit 1; fi
            done
            printf '%s' '[{"id":"22","hostname":"PublicServer_厦门节点","cost":"p2p"}]'
            """);
        File.SetUnixFileMode(bad, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var recovering = new EasyTierHudEndpoint(1, bad, "", "", 0);
        bool failed = false;
        try { await EasyTierHudReader.ReadAsync(recovering); }
        catch (EasyTierHudReadException) { failed = true; }
        Check(failed, "total CLI failure yields a categorized error");
        await File.WriteAllTextAsync(permit, "ok");
        await Task.Delay(500);
        var partial = await EasyTierHudReader.ReadAsync(recovering);
        Check(partial.DetailIssue == EasyTierHudIssue.RpcFailed
            && partial.Peers.Any(p => p.Public && p.Name == "厦门节点"),
            "a partial UTF-8 snapshot can recover after only the brief failure cooldown");
    }
    finally { Directory.Delete(scratch, recursive: true); }
}
try
{
    EasyTierPeerCatalog.SaveCurrent(new([], []));
    foreach (bool host in new[] { true, false })
    {
        bool rejected = false;
        try { await EasyTierSession.StartAsync(EasyTierRoom.Create(), host); }
        catch (EasyTierNodesNotConfiguredException) { rejected = true; }
        Check(rejected && !EasyTierSession.IsRunning, host
            ? "explicitly disabled remote host does not launch an EasyTier process"
            : "explicitly disabled remote guest does not launch an EasyTier process");
    }
}
finally { File.Delete(EasyTierPeerCatalog.PreferencesPath()); }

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

Check(EasyTierSession.ParseHostRoute("[]") == EasyTierSession.RouteProbe.Missing
    && EasyTierSession.ParseHostRoute("non-json") == EasyTierSession.RouteProbe.OutputInvalid
    && EasyTierSession.ParseHostRoute("""[{"ipv4":"10.0.0.1/24","path_len":2}]""") == EasyTierSession.RouteProbe.Found,
    "route CLI outage, absent host, and present host are distinct");
Check(EasyTierSession.ShouldTryNativeFromUnknownRoute(true, false, true, true, 3, 8_000)
    && !EasyTierSession.ShouldTryNativeFromUnknownRoute(false, false, true, true, 3, 8_000)
    && !EasyTierSession.ShouldTryNativeFromUnknownRoute(true, true, true, true, 3, 8_000)
    && !EasyTierSession.ShouldTryNativeFromUnknownRoute(true, false, true, false, 3, 8_000)
    && !EasyTierSession.ShouldTryNativeFromUnknownRoute(true, false, true, true, 2, 8_000)
    && !EasyTierSession.ShouldTryNativeFromUnknownRoute(true, false, true, true, 3, 7_999),
    "only a Windows guest with a ready local forward and repeated CLI failure tries native ENet directly");
Check(EasyTierSession.ShouldTryNativeFromUnknownRoute(true, false, true, true, 3, 5_000, quickReload: true)
    && !EasyTierSession.ShouldTryNativeFromUnknownRoute(true, false, true, true, 3, 4_999, quickReload: true)
    && !EasyTierSession.ShouldTryNativeFromUnknownRoute(true, false, true, true, 3, 5_000)
    && !EasyTierSession.ShouldTryNativeFromUnknownRoute(true, false, true, true, 0, 6_000, quickReload: true),
    "only quick reload uses the earlier fallback; confirmed missing routes still wait");

Check(EasyTierSession.ShouldExtendGuestRoute(false, false, false, true, true, EasyTierSession.RouteProbe.Missing)
    && EasyTierSession.ShouldExtendGuestRoute(false, false, false, true, true, EasyTierSession.RouteProbe.OutputInvalid)
    && !EasyTierSession.ShouldExtendGuestRoute(false, false, true, true, true, EasyTierSession.RouteProbe.Missing)
    && !EasyTierSession.ShouldExtendGuestRoute(false, true, false, true, true, EasyTierSession.RouteProbe.Missing)
    && !EasyTierSession.ShouldExtendGuestRoute(true, false, false, true, true, EasyTierSession.RouteProbe.Missing)
    && !EasyTierSession.ShouldExtendGuestRoute(false, false, false, true, false, EasyTierSession.RouteProbe.Missing)
    && !EasyTierSession.ShouldExtendGuestRoute(false, false, false, true, true, EasyTierSession.RouteProbe.Found),
    "only one normal guest route grace period, never for a ready route, host, failed local start or Quick SL");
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

string log = Path.Combine(Path.GetTempPath(), "sts2-diag-" + Guid.NewGuid(), EasyTierDiagnostics.FileName);
EasyTierDiagnostics.Initialize(log);
const string sensitive = "SYNTHETIC-PRIVATE-DATA";
Check(EasyTierDiagnostics.ClassifyCore("get_redirected_url: https://example.invalid/" + sensitive)
    == "core.https.discovery", "HTTPS discovery logged as a category, not a URL");
Check(EasyTierDiagnostics.ClassifyCore("get txt record: " + sensitive) == "core.txt.answer", "TXT phase classified");
Check(EasyTierDiagnostics.ClassifyCore("srv_lookup response: " + sensitive) == "core.srv.answer", "SRV phase classified");
Check(EasyTierDiagnostics.ClassifyCore("thread 'tokio-runtime-worker' panicked at " + sensitive) == "core.panic",
    "core panic classified separately from generic warnings");
Check(EasyTierDiagnostics.ClassifyCore("2026-12-08 WARN " + sensitive) == "core.warning_or_error",
    "core warnings keep warning classification");
Check(EasyTierDiagnostics.ClassifyNative("ENetHost", "Acknowledging handshake for peer with ID " + sensitive)
    == "game.enet.host_ack_attempt", "native host ACK classified");
Check(EasyTierDiagnostics.ClassifyNative("UnrelatedMod", "Sending handshake with net ID " + sensitive) is null,
    "unrelated log ignored");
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
try
{
    var originalRoom = EasyTierRoom.Create();
    var first = await EasyTierSession.StartAsync(originalRoom, host: true);
    EasyTierDiagnostics.CoreLine(first.Diagnostic!, "get txt record: " + sensitive + originalRoom.Encode());
    EasyTierDiagnostics.Native("ENetHost", "Acknowledging handshake for peer with ID " + sensitive);
    EasyTierDiagnostics.Boundary("game.version.begin");
    EasyTierDiagnostics.CombatPhase("round", 4);
    EasyTierDiagnostics.NativeCombatAction($"GameAction PlayCardAction card: {sensitive} (99999) index: 133 targetid: {sensitive} finished execution, but was in state Canceled!", 120);
    await EasyTierDiagnostics.FlushAsync();
    string recorded = File.ReadAllText(log);
    Check(recorded.Contains("easy.ready") && recorded.Contains("core.txt.answer") &&
        recorded.Contains("game.enet.host_ack_attempt") && recorded.Contains("game.version.begin"),
        "real process and simulated game phases reach separate diagnostic file");
    Check(recorded.Contains("game.combat.action_cancelled type=play_card sequence=133 frame=120 round=4"),
        "combat cancellation records a sequence number and round, not action payload");
    Check(!recorded.Contains(originalRoom.Name) && !recorded.Contains(originalRoom.Secret) && !recorded.Contains(sensitive),
        "room name, secret and raw input omitted");
    int firstPid = CurrentProcess().Id;
    var hostArgs = CurrentProcess().StartInfo.ArgumentList;
    Check(hostArgs.Count(a => a == "--multi-thread") == 1
        && !hostArgs.Contains("--multi-thread-count")
        && !hostArgs.Any(a => a.Contains("hole-punch") || a.Contains("p2p")),
        "real packaged host starts in multithreaded mode with default workers and unchanged NAT/P2P flags");
    var firstService = new FakeGameService { IsConnected = true };
    EasyTierSession.AttachGameService(first, firstService);
    Check(EasyTierSession.GetHudEndpointForService(firstService) is not null, "service attached to live child");
    Check(!EasyTierSession.CancelGuestRecovery(firstService, EasyTierSession.GetHudEndpoint()!),
        "recovery cancellation never owns the host session");
    bool rejected = false;
    try { await EasyTierSession.StartAsync(EasyTierRoom.Create(), host: true); }
    catch (InvalidOperationException) { rejected = true; }
    Check(rejected && IsAlive(firstPid), "duplicate creation leaves active room intact");
    Check(ReferenceEquals(originalRoom, EasyTierSession.GetRoomForService(firstService, host: true))
        && EasyTierSession.GetRoomForService(firstService, host: false) is null,
        "only the active host service can retrieve its current code");
    var lateCallback = firstService.Handlers;
    firstService.Disconnect(NetError.Quit);
    Check(!IsAlive(firstPid) && !EasyTierSession.IsRunning, "native disconnect stops and reaps exact child");
    Check(firstService.Handlers is null && EasyTierSession.GetHudEndpoint() is null, "stopping releases callback and HUD endpoint");

    var second = await EasyTierSession.StartAsync(originalRoom, host: true);
    var secondService = new FakeGameService(); // Client binding occurs before network connect.
    int secondPid = CurrentProcess().Id;
    var initializer = new EasyTierClientInitializer(42, second);
    var result = await initializer.Connect(secondService, CancellationToken.None);
    Check(result is null && !secondService.IsConnected && IsAlive(secondPid),
        "transport ACK with game validation pending succeeds without killing real EasyTier child");
    await EasyTierDiagnostics.FlushAsync();
    Check(File.ReadAllText(log).Contains("game.transport.ready"), "transport-ready phase is logged before version validation");
    Check(secondPid != firstPid && ReferenceEquals(originalRoom, EasyTierSession.GetRoomForService(secondService, host: true))
        && EasyTierSession.GetRoomForService(firstService, host: true) is null,
        "fresh host process reuses code without allowing old service to control it");
    lateCallback?.Invoke(new(NetError.Quit));
    EasyTierSession.Stop(first);
    EasyTierSession.TickLifecycle();
    Check(IsAlive(secondPid), "stale callback and old setup cleanup cannot stop new room; connecting client stays up");
    secondService.IsConnected = true;
    EasyTierSession.TickLifecycle();
    await EasyTierDiagnostics.FlushAsync();
    Check(IsAlive(secondPid) && File.ReadAllText(log).Contains("game.service.version_validated"),
        "watchdog observes native version validation before monitoring disconnect");
    secondService.IsConnected = false; // Simulate game teardown with no event.
    EasyTierSession.TickLifecycle();
    Check(!IsAlive(secondPid), "watchdog stops after missed native disconnect event");

    var held = await EasyTierSession.StartAsync(originalRoom, host: true);
    int heldPid = CurrentProcess().Id;
    var heldService = new FakeGameService { IsConnected = true };
    EasyTierSession.AttachGameService(held, heldService);
    var heldCallback = heldService.Handlers;
    Check(EasyTierSession.GetRecoveryEndpointForService(heldService) is not null
        && EasyTierSession.GetRecoveryEndpointForService(new FakeGameService()) is null,
        "recovery monitor is limited to the exact EasyTier binding");
    Check(!EasyTierSession.TryArmQuickReload(heldService, EasyTierRoom.Create())
        && EasyTierSession.TryArmQuickReload(heldService, originalRoom)
        && !EasyTierSession.CanStartQuickReload(originalRoom, host: true),
        "only the exact connected game service can arm, and cannot be replaced while live");
    Check(EasyTierSession.GetRecoveryEndpointForService(heldService) is null
        && EasyTierSession.GetHudEndpointForService(heldService) is not null,
        "arming Quick SL suspends recovery grace without affecting the native room");
    heldService.Disconnect(NetError.Quit);
    EasyTierSession.TickLifecycle();
    Check(IsAlive(heldPid) && EasyTierSession.GetHudGameService() is null && heldService.Handlers is null
        && EasyTierSession.CanStartQuickReload(originalRoom, host: true)
        && !EasyTierSession.CanStartQuickReload(originalRoom, host: false)
        && !EasyTierSession.CanStartQuickReload(EasyTierRoom.Create(), host: true),
        "quick Quit detaches only the old game, retaining the room and exact role");
    var adopted = await EasyTierSession.StartAsync(originalRoom, host: true, quickReload: true);
    var next = new FakeGameService { IsConnected = true };
    EasyTierSession.AttachGameService(adopted, next);
    heldCallback?.Invoke(new(NetError.Quit));
    EasyTierSession.Stop(held);
    EasyTierSession.CancelQuickReload(heldService, originalRoom);
    Check(!ReferenceEquals(adopted, held) && IsAlive(heldPid) && CurrentProcess().Id == heldPid
        && ReferenceEquals(EasyTierSession.GetHudGameService(), next),
        "same core PID is reused; stale callback, cancellation and lease cannot stop the rebound game");
    Check(EasyTierSession.TryArmQuickReload(next, originalRoom), "new binding may arm another reload");
    next.Disconnect(NetError.Timeout);
    Check(!IsAlive(heldPid), "network failure never retains a room even after arming");
    var cancelHold = await EasyTierSession.StartAsync(originalRoom, host: true);
    int cancelPid = CurrentProcess().Id;
    var cancelService = new FakeGameService { IsConnected = true };
    EasyTierSession.AttachGameService(cancelHold, cancelService);
    EasyTierSession.TryArmQuickReload(cancelService, originalRoom);
    EasyTierSession.CancelQuickReload(cancelService, originalRoom);
    Check(IsAlive(cancelPid) && cancelService.IsConnected, "cancelling a pre-Quit handoff leaves the old native game alone");
    Check(EasyTierSession.GetRecoveryEndpointForService(cancelService) is not null,
        "cancelling a pre-Quit handoff permits the running game grace again");
    EasyTierSession.TryArmQuickReload(cancelService, originalRoom);
    cancelService.Disconnect(NetError.Quit);
    EasyTierSession.CancelQuickReload(cancelService, originalRoom);
    Check(!IsAlive(cancelPid), "cancelling an unclaimed detached reservation reaps its child");

    var expiry = await EasyTierSession.StartAsync(originalRoom, host: true);
    int expiryPid = CurrentProcess().Id;
    var expiryService = new FakeGameService { IsConnected = true };
    EasyTierSession.AttachGameService(expiry, expiryService);
    EasyTierSession.TryArmQuickReload(expiryService, originalRoom);
    expiryService.Disconnect(NetError.Quit);
    var hold = typeof(EasyTierSession).GetField("_quickHold", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
    hold.GetType().GetField("DetachedUntil", BindingFlags.Instance | BindingFlags.NonPublic)!
        .SetValue(hold, Environment.TickCount64 - 1);
    EasyTierSession.TickLifecycle();
    Check(!IsAlive(expiryPid), "expired abandoned handoff reaps the child");
    var third = await EasyTierSession.StartAsync(EasyTierRoom.Create(), host: true);
    var thirdService = new FakeGameService { IsConnected = true };
    EasyTierSession.AttachGameService(third, thirdService);
    int thirdPid = CurrentProcess().Id;
    Check(EasyTierSession.DisconnectAndStop() && thirdService.Disconnects == 1 && !IsAlive(thirdPid),
        "manual menu stop disconnects the service once, then reaps child");
    Check(!EasyTierSession.DisconnectAndStop(), "manual stop with no session does nothing");

    var fourth = await EasyTierSession.StartAsync(EasyTierRoom.Create(), host: true);
    var fourthService = new FakeGameService { IsConnected = true };
    EasyTierSession.AttachGameService(fourth, fourthService);
    Process child = CurrentProcess();
    child.Kill(entireProcessTree: true);
    child.WaitForExit();
    EasyTierSession.TickLifecycle();
    Check(!EasyTierSession.IsRunning && fourthService.Disconnects == 1 && fourthService.Handlers is null,
        "unexpected child exit disconnects native game and clears session");

    var timingOut = await EasyTierSession.StartAsync(EasyTierRoom.Create(), host: true);
    int timingOutPid = CurrentProcess().Id;
    ENetClientConnectionInitializer.Result = new(NetError.Timeout);
    var timeoutResult = await new EasyTierClientInitializer(42, timingOut).Connect(new FakeGameService(), CancellationToken.None);
    ENetClientConnectionInitializer.Result = null;
    Check(timeoutResult?.GetReason() == NetError.Timeout && !IsAlive(timingOutPid),
        "genuine transport timeout still stops and reaps the real EasyTier child");

    using (var progress = EasyTierConnectProgress.Begin(false, EasyTierConnectProgress.Stage.GuestLocal))
    {
        var pending = EasyTierSession.StartAsync(EasyTierRoom.Create(), host: false, progress: progress);
        progress.Cancel();
        bool cancelledByProgress = false;
        try { await pending; }
        catch (OperationCanceledException) { cancelledByProgress = true; }
        Check(cancelledByProgress && !EasyTierSession.IsRunning && EasyTierSession.GetHudEndpoint() is null,
            "progress cancellation aborts a real guest startup and reaps the EasyTier child");
    }

    var cancelled = EasyTierSession.StartAsync(EasyTierRoom.Create(), host: false);
    int cancellingPid = CurrentProcess().Id;
    Check(EasyTierSession.GetHudEndpoint() is { RecoveryGrace: true },
        "the actual guest launch passes on-by-default grace into the live session endpoint");
    var guestArgs = CurrentProcess().StartInfo.ArgumentList;
    Check(guestArgs.Count(a => a == "--multi-thread") == 1 && !guestArgs.Contains("--multi-thread-count")
        && guestArgs.Contains("--port-forward") && guestArgs.Contains("--no-tun")
        && !guestArgs.Any(a => a.Contains("hole-punch") || a.Contains("p2p")),
        "real packaged guest starts multithreaded without altering its no-TUN port forward or NAT/P2P flags");
    Check(EasyTierSession.DisconnectAndStop() && !IsAlive(cancellingPid), "startup can be cancelled from menu");
    var final = await EasyTierSession.StartAsync(EasyTierRoom.Create(), host: true);
    bool cancelledCorrectly = false;
    try { await cancelled; }
    catch (OperationCanceledException) { cancelledCorrectly = true; }
    Check(cancelledCorrectly && EasyTierSession.IsRunning, "cancelled asynchronous startup cannot kill recreated room");
    EasyTierSession.Stop(final);
    Check(!EasyTierSession.IsRunning, "gameloop shutdown leaves no managed process");

    try
    {
        EasyTierPeerCatalog.SaveCurrent(new(["tcp://127.0.0.1:2"], [], RecoveryGrace: false));
        var optedOut = EasyTierSession.StartAsync(EasyTierRoom.Create(), host: false);
        Check(EasyTierSession.GetHudEndpoint() is { RecoveryGrace: false },
            "a saved opt-out reaches the actual guest session endpoint");
        EasyTierSession.DisconnectAndStop();
        try { await optedOut; } catch (OperationCanceledException) { }
    }
    finally { File.Delete(EasyTierPeerCatalog.PreferencesPath()); }

    var recoveryRoom = EasyTierRoom.Create();
    var pendingRecovery = EasyTierSession.StartAsync(recoveryRoom, host: false);
    int recoveryPid = CurrentProcess().Id;
    var recoveryLease = (EasyTierSession.Lease)typeof(EasyTierSession)
        .GetField("_lease", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
    var recoveryService = new FakeGameService { IsConnected = true };
    var recoveryEndpoint = EasyTierSession.GetHudEndpoint()!;
    EasyTierSession.AttachGameService(recoveryLease, recoveryService);
    Check(!EasyTierSession.CancelGuestRecovery(new FakeGameService { IsConnected = true }, recoveryEndpoint)
        && IsAlive(recoveryPid), "cancelling with a stale service cannot close the real guest lease");
    Check(EasyTierSession.TryArmQuickReload(recoveryService, recoveryRoom)
        && !EasyTierSession.CancelGuestRecovery(recoveryService, recoveryEndpoint)
        && IsAlive(recoveryPid), "recovery cancel cannot interrupt an intentional Quick SL hold");
    EasyTierSession.CancelQuickReload(recoveryService, recoveryRoom);
    Check(EasyTierSession.CancelGuestRecovery(recoveryService, recoveryEndpoint)
        && recoveryService.Disconnects == 1 && !IsAlive(recoveryPid),
        "exact guest recovery cancellation uses one native disconnect and reaps only its real child");
    try { await pendingRecovery; } catch (OperationCanceledException) { }

    // Fix #4: diagnostic writer must survive unwritable paths and Flush/Dispose I/O failures without dying or hanging FlushAsync.
    string unwritableDir = Path.Combine(Path.GetDirectoryName(log)!, "unwritable-as-dir");
    Directory.CreateDirectory(unwritableDir);
    EasyTierDiagnostics.Initialize(unwritableDir);
    EasyTierDiagnostics.Note(null, "diag.unwritable_path_probe");
    await EasyTierDiagnostics.FlushAsync();
    if (OperatingSystem.IsLinux() && File.Exists("/dev/full"))
    {
        EasyTierDiagnostics.Initialize("/dev/full");
        EasyTierDiagnostics.Note(null, "diag.flush_dispose_failure_probe");
        await EasyTierDiagnostics.FlushAsync();
    }
    EasyTierDiagnostics.Initialize(log);
    EasyTierDiagnostics.Note(null, "diag.recovered_after_writer_errors");
    await EasyTierDiagnostics.FlushAsync();
    Check(File.ReadAllText(log).Contains("diag.recovered_after_writer_errors"),
        "diagnostic log writer survives unwritable path and flush/dispose errors without stopping future writes");

    // Fix #5: belt-and-suspenders fallback when reflection tests populate _process without _processWatch.
    var procField = typeof(EasyTierSession).GetField("_process", BindingFlags.Static | BindingFlags.NonPublic)!;
    var watchField = typeof(EasyTierSession).GetField("_processWatch", BindingFlags.Static | BindingFlags.NonPublic)!;
    using (var selfProc = Process.GetCurrentProcess())
    {
        try
        {
            procField.SetValue(null, selfProc);
            watchField.SetValue(null, null);
            Check(EasyTierSession.IsRunning, "IsProcessAliveFast falls back to !_process.HasExited when _processWatch is null");
            object watch = Activator.CreateInstance(watchField.FieldType, nonPublic: true)!;
            watchField.SetValue(null, watch);
            Check(EasyTierSession.IsRunning, "IsProcessAliveFast returns true when _processWatch is active");
            watchField.FieldType.GetField("Exited", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!
                .SetValue(watch, true);
            Check(!EasyTierSession.IsRunning, "IsProcessAliveFast observes lock-free _processWatch.Exited flag");
        }
        finally
        {
            watchField.SetValue(null, null);
            procField.SetValue(null, null);
        }
    }
}
finally
{
    EasyTierSession.Stop();
    EasyTierDiagnostics.Initialize(log);
    await EasyTierDiagnostics.FlushAsync();
    Directory.Delete(Path.GetDirectoryName(log)!, recursive: true);
}

sealed class FakeGameService : INetClientGameService
{
    public bool IsConnected { get; set; }
    public int Disconnects { get; private set; }
    public event Action<NetErrorInfo>? Disconnected;
    public Action<NetErrorInfo>? Handlers => Disconnected;
    public void Disconnect(NetError reason, bool now = false)
    {
        ++Disconnects;
        IsConnected = false;
        Disconnected?.Invoke(new(reason, SelfInitiated: true));
    }
}
