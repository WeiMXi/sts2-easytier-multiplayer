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
    && EasyTierSession.ParseHostRoute("""[{"ipv4":"10.0.0.1/24","path_len":2}]""") == EasyTierSession.RouteProbe.Found
    && EasyTierSession.ParseHostRoute("""[{"hostname":"PublicServer_厦门电信中转站","ipv4":"","path_len":1},{"ipv4":"10.0.0.1/24","path_len":2}]""") == EasyTierSession.RouteProbe.Found,
    "route CLI outage, absent host, and present host (including UTF-8 CJK hostnames) are distinct");
using (var probeUdp = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp))
{
    probeUdp.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
    ushort boundPort = (ushort)((System.Net.IPEndPoint)probeUdp.LocalEndPoint!).Port;
    Check(EasyTierSession.UdpListenerExists(boundPort), "read-only UDP listener check detects active loopback port");
    probeUdp.Dispose();
    Check(!EasyTierSession.UdpListenerExists(boundPort), "read-only UDP listener check clears after socket closes");
}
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

string log = Path.Combine(Path.GetTempPath(), "sts2-diag-" + Guid.NewGuid(), EasyTierDiagnostics.FileName);
EasyTierDiagnostics.Initialize(log);
const string sensitive = "SYNTHETIC-PRIVATE-DATA";
Check(EasyTierDiagnostics.ClassifyCore("get_redirected_url: https://example.invalid/" + sensitive)
    == "core.https.discovery", "HTTPS discovery logged as a category, not a URL");
Check(EasyTierDiagnostics.ClassifyCore("get txt record: " + sensitive) == "core.txt.answer", "TXT phase classified");
Check(EasyTierDiagnostics.ClassifyCore("srv_lookup response: " + sensitive) == "core.srv.answer", "SRV phase classified");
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
    await EasyTierDiagnostics.FlushAsync();
    string recorded = File.ReadAllText(log);
    Check(recorded.Contains("easy.ready") && recorded.Contains("core.txt.answer") &&
        recorded.Contains("game.enet.host_ack_attempt") && recorded.Contains("game.version.begin"),
        "real process and simulated game phases reach separate diagnostic file");
    Check(!recorded.Contains(originalRoom.Name) && !recorded.Contains(originalRoom.Secret) && !recorded.Contains(sensitive),
        "room name, secret and raw input omitted");
    int firstPid = CurrentProcess().Id;
    var firstService = new FakeGameService { IsConnected = true };
    EasyTierSession.AttachGameService(first, firstService);
    Check(EasyTierSession.GetHudEndpointForService(firstService) is not null, "service attached to live child");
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
    Check(!EasyTierSession.TryArmQuickReload(heldService, EasyTierRoom.Create())
        && EasyTierSession.TryArmQuickReload(heldService, originalRoom)
        && !EasyTierSession.CanStartQuickReload(originalRoom, host: true),
        "only the exact connected game service can arm, and cannot be replaced while live");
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

    var cancelled = EasyTierSession.StartAsync(EasyTierRoom.Create(), host: false);
    int cancellingPid = CurrentProcess().Id;
    Check(EasyTierSession.DisconnectAndStop() && !IsAlive(cancellingPid), "startup can be cancelled from menu");
    var final = await EasyTierSession.StartAsync(EasyTierRoom.Create(), host: true);
    bool cancelledCorrectly = false;
    try { await cancelled; }
    catch (OperationCanceledException) { cancelledCorrectly = true; }
    Check(cancelledCorrectly && EasyTierSession.IsRunning, "cancelled asynchronous startup cannot kill recreated room");
    EasyTierSession.Stop(final);
    Check(!EasyTierSession.IsRunning, "gameloop shutdown leaves no managed process");
}
finally
{
    EasyTierSession.Stop();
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
