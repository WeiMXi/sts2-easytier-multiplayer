using Sts2LanConnect.Scripts;

string[] stock013To016 = ["tcp://easytier.weiai.org.cn:11010", "tcp://183.230.36.171:11010", "tcp://et1.fuis.top:11010", "wss://et.南梁.com"];
const string edgeOne = "wss://et.chinokou.cn";
const string newWss = "wss://eo.w0m.top";
const string beijing = "tcp://1.14.63.143:11010";
string[] wanted = [.. stock013To016.Take(3), newWss, beijing];
{
    Check(!EasyTierPeerCatalog.TryEndpoint("ws://example.org:8080", out _) &&
        EasyTierPeerCatalog.TryEndpoint("ws://127.0.0.1:8080", out _) &&
        EasyTierPeerCatalog.TryEndpoint("wss://example.org", out _), "WS is local only, WSS supports remote peers");
    Check(EasyTierPeerCatalog.Public.Count == 18 && EasyTierPeerCatalog.Public.All(p => EasyTierPeerCatalog.TryEndpoint(p.Endpoint, out _)),
        "all 18 bundled addresses are distinct supported public inputs");
    Check(EasyTierPeerCatalog.Public.DistinctBy(p => EasyTierPeerCatalog.Key(p.Endpoint)).Count() == 18,
        "no duplicated bundled endpoints");
    var fresh=EasyTierPeerCatalog.LoadCurrent();
    Check(fresh.AutoManage && fresh.Enabled.Length==15 &&
        fresh.Enabled.SequenceEqual(EasyTierPeerCatalog.Public.Where(p=>!p.Label.Contains("不提供中转")).Select(p=>p.Endpoint)),
        "fresh auto pool includes all eligible sources and excludes the three non-relays");
    Check(EasyTierPeerCatalog.LoadCurrent().RecoveryGrace, "fresh settings enable the in-run guest recovery window by default");
    Check(EasyTierPeerCatalog.Bootstrap.SetEquals(wanted.Select(EasyTierPeerCatalog.Key)),
        "legacy bootstrap group retained for mixed rooms");
    var nonRelay=EasyTierPeerCatalog.Public.First(p=>!p.RelayEligible).Endpoint;
    var optedOut=fresh with {Enabled=[..fresh.Enabled.Skip(1),nonRelay]};
    EasyTierPeerCatalog.SaveCurrent(optedOut);
    var roundTrip=EasyTierPeerCatalog.LoadCurrent();
    Check(roundTrip.AutoManage && roundTrip.Enabled.SequenceEqual(fresh.Enabled.Skip(1)),
        "auto save preserves manual exclusions and rejects ineligible sources");
    EasyTierPeerCatalog.SaveCurrent(fresh with {Enabled=[]});
    Check(EasyTierPeerCatalog.LoadCurrent() is {AutoManage:true,Enabled.Length:0},"empty auto pool stays empty");
    var allow=EasyTierPeerCatalog.DiscoveryFilter(roundTrip.Enabled,["tcp://LOCALHOST:9999"]);
    Check(!allow(new Uri(fresh.Enabled[0])) && !allow(new Uri("tcp://localhost:9999/")) &&
        !allow(new Uri(nonRelay)) && allow(new Uri("tcp://example.invalid:1234")),"filter respects disabled aliases and allows new discovery results");
    var filtered=await ManagedProof.RelayDiscovery.ResolveFiltered([fresh.Enabled[0],fresh.Enabled[1]],default,allow);
    Check(filtered.Length==1 && filtered[0].Uri==new Uri(fresh.Enabled[1]),"disabled direct root never enters a filtered pool");
    string custom = "tcp://127.0.0.1:29001";
    EasyTierPeerCatalog.SaveCurrent(new([wanted[0], "wss://" + new Uri(edgeOne).IdnHost.ToUpperInvariant() + ":443"], [custom, "ws://localhost:1234/easytier"]));
    var chosen = EasyTierPeerCatalog.LoadCurrent();
    Check(!chosen.AutoManage && chosen.Enabled.Length == 2 && chosen.Custom.Contains(custom)
        && chosen.Custom.Contains("ws://localhost:1234/easytier"),
        "saved choices persist, unchecked custom rows remain");
    Check(EasyTierPeerCatalog.Key(stock013To016[3]) == EasyTierPeerCatalog.Key("wss://" + new Uri(stock013To016[3]).IdnHost + ":443/"),
        "Unicode, punycode, and default port deduplicate");
    Check(EasyTierPeerCatalog.TryEndpoint("tcp://[::1]:11010", out _) && EasyTierPeerCatalog.TryEndpoint("txt://example.invalid", out _)
        && EasyTierPeerCatalog.TryEndpoint("https://example.invalid/discovery", out _)
        && EasyTierPeerCatalog.TryEndpoint("wss://example.invalid/tunnel", out _), "IPv6 and supported discovery/connect URLs accepted");
    foreach (var unsafeInput in new[] { "tcp://example.invalid", "tcp://*:11010", "tcp://user:pass@example.invalid:11010",
        "--no-encryption", "file:///etc/passwd", "wss://a.invalid/path?token=x", "wss://a.invalid/path#frag", "tcp://a.invalid:11010/log",
        "udp://test.invalid:99999", "txt://192.0.2.1", "https://a.invalid\\evil", "https://a.invalid/\na" })
        Check(!EasyTierPeerCatalog.TryEndpoint(unsafeInput, out _), "rejects " + unsafeInput.Replace("\n", "\\n"));
    EasyTierPeerCatalog.SaveCurrent(new([], [custom]));
    Check(EasyTierPeerCatalog.LoadCurrent() is { Enabled.Length: 0, Custom.Length: 1 },
        "an explicit opt-out persists without forgetting custom nodes");
    Throws(() => EasyTierPeerCatalog.SaveCurrent(new(Enumerable.Range(1, 17).Select(p => $"tcp://localhost:{10000 + p}").ToArray(), [])),
        "limits active choices to 16");
    // Old JSON has no optional routing setting; migration must not affect enabled nodes.
    WorkshopStorage.Data.WriteText("workshop-nodes.json", """{"Enabled":["tcp://127.0.0.1:29001"],"Custom":["tcp://127.0.0.1:29001"]}""");
    Check(EasyTierPeerCatalog.LoadCurrent() is { AutoManage:false, LatencyFirst: false, RecoveryGrace: true, Enabled.Length: 1, Custom.Length: 1 },
        "legacy JSON with no recovery preference enables it without altering nodes or route policy");
    EasyTierPeerCatalog.SaveCurrent(new([custom], [custom], LatencyFirst: true));
    Check(EasyTierPeerCatalog.LoadCurrent() is { LatencyFirst: true, Enabled.Length: 1, Custom.Length: 1 },
        "opt-in latency-first routing survives normalization and reload without changing node choices");
    EasyTierPeerCatalog.SaveCurrent(new([custom], [custom]));
    Check(!EasyTierPeerCatalog.LoadCurrent().LatencyFirst, "latency-first can be switched off again");
    EasyTierPeerCatalog.SaveCurrent(new([custom], [custom], RecoveryGrace: true));
    Check(EasyTierPeerCatalog.LoadCurrent() is { RecoveryGrace: true, LatencyFirst: false, Enabled.Length: 1, Custom.Length: 1 },
        "explicitly enabled grace round-trips independently of route preference and node choices");
    EasyTierPeerCatalog.SaveCurrent(new([custom], [custom], LatencyFirst: true, RecoveryGrace: false));
    Check(EasyTierPeerCatalog.LoadCurrent() is { RecoveryGrace: false, LatencyFirst: true, Enabled.Length: 1, Custom.Length: 1 },
        "a saved recovery opt-out remains off with custom nodes and latency-first enabled");
    WorkshopStorage.Data.WriteText("workshop-nodes.json", """{"Enabled":[],"Custom":["tcp://127.0.0.1:29001"],"RecoveryGrace":false}""");
    Check(EasyTierPeerCatalog.LoadCurrent() is { RecoveryGrace: false, Enabled.Length: 0, Custom.Length: 1 },
        "upgrading preserves both an explicit opt-out and a manually emptied node selection");
    WorkshopStorage.Data.WriteText("workshop-nodes.json", """{"Enabled":[],"Custom":[],"LatencyFirst":true,"DirectEnabled":false}""");
    Check(EasyTierPeerCatalog.LoadCurrent() is { EffectiveMode: ManagedProof.RoutingMode.LowLatency, DirectEnabled: false },
        "legacy low latency and P2P opt-out survive migration");
    foreach (var mode in Enum.GetValues<ManagedProof.RoutingMode>())
    {
        EasyTierPeerCatalog.SaveCurrent(new([custom], [custom], Mode: mode, DirectEnabled: false));
        var loaded = EasyTierPeerCatalog.LoadCurrent();
        Check(loaded.EffectiveMode == mode && !loaded.DirectEnabled, $"round trip {mode} without enabling direct");
    }
    WorkshopStorage.Data.WriteText("workshop-nodes.json", "{bad");
    try { EasyTierPeerCatalog.LoadCurrent(); throw new Exception("corrupt settings unexpectedly ignored"); }
    catch (System.Text.Json.JsonException) { Console.WriteLine("PASS reports malformed saved settings instead of silently connecting elsewhere"); }
}

static void Check(bool ok, string text)
{
    if (!ok) throw new Exception(text);
    Console.WriteLine("PASS " + text);
}
static void Throws(Action test, string text)
{
    try { test(); throw new Exception(text); }
    catch (InvalidOperationException) { Console.WriteLine("PASS " + text); }
}

var legacyDirect = System.Text.Json.JsonSerializer.Deserialize<EasyTierPeerSelection>(
    """{"Enabled":[],"Custom":[],"DirectEnabled":true}""")!;
Check(!legacyDirect.ExperimentalDirect, "existing P2P preferences do not opt into joint probing");
var experimentalJson = System.Text.Json.JsonSerializer.Serialize(
    EasyTierPeerCatalog.Validate(legacyDirect with { ExperimentalDirect = true }));
Check(System.Text.Json.JsonSerializer.Deserialize<EasyTierPeerSelection>(experimentalJson)!.ExperimentalDirect,
    "explicit joint probing opt-in survives validation and reload");
Check(new EasyTierPeerSelection([],[]).EffectivePackets == ManagedProof.PacketPolicy.Single &&
    new EasyTierPeerSelection([],[],RedundantGamePackets:true).EffectivePackets == ManagedProof.PacketPolicy.DualPath,
    "legacy packet defaults are preserved");
foreach (var policy26 in Enum.GetValues<ManagedProof.PacketPolicy>())
{
    var selection26 = new EasyTierPeerSelection([],[],Packets:policy26);
    string json26=System.Text.Json.JsonSerializer.Serialize(selection26);
    Check(System.Text.Json.JsonSerializer.Deserialize<EasyTierPeerSelection>(json26)?.EffectivePackets==(policy26 == ManagedProof.PacketPolicy.Extreme ? ManagedProof.PacketPolicy.Smart : policy26),
        $"settings round trip or legacy migration for {policy26}");
}
