using Sts2LanConnect.Scripts;

string root = Directory.CreateTempSubdirectory("sts2-easytier-catalog-").FullName;
string saved = Path.Combine(root, "user", "easytier-nodes.json");
string legacy = Path.Combine(root, "peers.txt");
const string retiredDefault = "udp://et.basd1.de:11010";
const string https = "https://et-public.lctn.top/";
string[] stock013To016 = ["tcp://easytier.weiai.org.cn:11010", "tcp://183.230.36.171:11010", "tcp://et1.fuis.top:11010", "wss://et.南梁.com"];
string[] stock017 = [.. stock013To016, https];
const string edgeOne = "wss://et.chinokou.cn";
const string replacement = "tcp://225284.xyz:11010";
string[] stock018To036 = [.. stock013To016.Take(3), edgeOne];
const string newWss = "wss://eo.w0m.top";
const string beijing = "tcp://1.14.63.143:11010";
string[] stock037To046 = [.. stock013To016.Take(3), replacement];
string[] wanted = [.. stock013To016.Take(3), newWss, beijing];
string[] stock012 = [wanted[0], wanted[1], retiredDefault, stock013To016[3]];
try
{
    Check(!EasyTierPeerCatalog.TryEndpoint("ws://example.org:8080", out _) &&
        EasyTierPeerCatalog.TryEndpoint("ws://127.0.0.1:8080", out _) &&
        EasyTierPeerCatalog.TryEndpoint("wss://example.org", out _), "WS is local only, WSS supports remote peers");
    Check(EasyTierPeerCatalog.Public.Count == 18 && EasyTierPeerCatalog.Public.All(p => EasyTierPeerCatalog.TryEndpoint(p.Endpoint, out _)),
        "all 18 bundled addresses are distinct supported public inputs");
    Check(EasyTierPeerCatalog.Public.DistinctBy(p => EasyTierPeerCatalog.Key(p.Endpoint)).Count() == 18,
        "no duplicated bundled endpoints");
    Check(EasyTierPeerCatalog.Load(saved, legacy).Enabled.SequenceEqual(wanted), "fresh install enables the three retained TCP nodes, a 443 WSS relay, and a Beijing TCP relay");
    Check(EasyTierPeerCatalog.Load(saved, legacy).RecoveryGrace, "fresh settings enable the in-run guest recovery window by default");
    Check(EasyTierPeerCatalog.Defaults.SequenceEqual(wanted), "exactly five approved bootstrap nodes are default");
    File.WriteAllText(legacy, "# shipped no-peer file\n");
    Check(EasyTierPeerCatalog.Load(saved, legacy).Enabled.SequenceEqual(wanted), "an old v0.1.28 comment-only bootstrap uses current defaults on upgrade");
    File.WriteAllLines(legacy, ["# old file", "tcp://public.easytier.cn:11010", "tcp://225284.xyz:11010",
        "tcp://easytier.weiai.org.cn:11010", "tcp://et.sumnight.top:11010"]);
    Check(EasyTierPeerCatalog.Load(saved, legacy).Enabled.SequenceEqual(wanted), "old unedited stock file upgrades to the current defaults");
    File.WriteAllLines(legacy, stock012);
    Check(EasyTierPeerCatalog.Load(saved, legacy).Enabled.SequenceEqual(wanted),
        "older stock bootstrap migrates to the current defaults");
    Check(EasyTierPeerCatalog.Public.Any(p => p.Endpoint == retiredDefault && !p.Default),
        "Zaozhuang remains available but not enabled by default");
    File.WriteAllLines(legacy, stock013To016.Reverse());
    Check(EasyTierPeerCatalog.Load(saved, legacy).Enabled.SequenceEqual(wanted),
        "reordered old stock upgrades without restoring the overseas default");
    File.WriteAllLines(legacy, stock017.Reverse());
    Check(EasyTierPeerCatalog.Load(saved, legacy).Enabled.SequenceEqual(wanted), "stock 0.1.17 drops removed defaults");
    Check(EasyTierPeerCatalog.Public.Where(p => !p.Default).Select(p => p.Endpoint).Intersect([stock013To016[3], https]).Count() == 2, "both legacy endpoints remain available as opt-in choices");
    EasyTierPeerCatalog.Save(saved, new(stock017, []));
    Check(EasyTierPeerCatalog.Load(saved, legacy).Enabled.SequenceEqual(stock017), "explicit 0.1.17 saved selections are not overwritten");
    File.Delete(saved);
    File.WriteAllLines(legacy, stock018To036.Reverse());
    Check(EasyTierPeerCatalog.Load(saved, legacy).Enabled.SequenceEqual(wanted),
        "an unmodified prior EdgeOne stock list migrates to the current defaults");
    Check(EasyTierPeerCatalog.Public.Any(p => p.Endpoint == edgeOne && !p.Default)
        && EasyTierPeerCatalog.Public.Any(p => p.Endpoint == replacement && !p.Default),
        "prior EdgeOne and Shanghai Telecom nodes remain selectable, neither is default");
    File.WriteAllLines(legacy, stock037To046.Reverse());
    Check(EasyTierPeerCatalog.Load(saved, legacy).Enabled.SequenceEqual(wanted),
        "v0.1.44 stock migrates to the new WSS and Beijing defaults");
    EasyTierPeerCatalog.Save(saved, new(stock037To046, []));
    Check(EasyTierPeerCatalog.Load(saved, legacy).Enabled.SequenceEqual(stock037To046),
        "explicitly saved v0.1.44 settings keep the user's selected Shanghai relay");
    File.Delete(saved);
    EasyTierPeerCatalog.Save(saved, new(stock018To036, [], RecoveryGrace: true));
    var explicitlySavedStock = EasyTierPeerCatalog.Load(saved, legacy);
    Check(explicitlySavedStock.Enabled.SequenceEqual(stock018To036) && explicitlySavedStock.RecoveryGrace,
        "explicitly saved prior stock list and options are preserved unchanged");
    File.Delete(saved);
    File.WriteAllLines(legacy, [.. stock018To036, "tcp://127.0.0.1:29001"]);
    Check(EasyTierPeerCatalog.Load(saved, legacy).Enabled.SequenceEqual([.. stock018To036, "tcp://127.0.0.1:29001"]),
        "hand-edited prior list containing EdgeOne does not migrate");
    File.WriteAllLines(legacy, wanted);
    Check(EasyTierPeerCatalog.Load(saved, legacy).Enabled.SequenceEqual(wanted),
        "explicitly bundled bootstrap matches the baked-in defaults");
    Check(EasyTierPeerCatalog.Public.Count(p => p.Default) == 5 && EasyTierPeerCatalog.Public.Any(p => p.Endpoint == https && !p.Default),
        "other community candidates remain available without being selected");
    EasyTierPeerCatalog.Save(saved, new(stock013To016, []));
    Check(EasyTierPeerCatalog.Load(saved, legacy).Enabled.SequenceEqual(stock013To016),
        "a saved four-node choice stays unchanged even when it matches previous defaults");
    EasyTierPeerCatalog.Save(saved, new(stock012, []));
    Check(EasyTierPeerCatalog.Load(saved, legacy).Enabled.SequenceEqual(stock012),
        "explicitly saved choices override the new defaults");
    File.Delete(saved);
    string custom = "tcp://127.0.0.1:29001";
    string rawLegacy = "# admin note\n" + custom + "\n";
    File.WriteAllText(legacy, rawLegacy);
    EasyTierPeerSelection previous = EasyTierPeerCatalog.Load(saved, legacy);
    Check(previous.Enabled.SequenceEqual([custom]) && previous.Custom.SequenceEqual([custom]), "existing custom file preserved and imported into settings");
    EasyTierPeerCatalog.Save(saved, new([wanted[0], "wss://" + new Uri(edgeOne).IdnHost.ToUpperInvariant() + ":443"], [custom, "ws://localhost:1234/easytier"]));
    var chosen = EasyTierPeerCatalog.Load(saved, legacy);
    Check(chosen.Enabled.Length == 2 && chosen.Custom.Contains(custom)
        && chosen.Custom.Contains("ws://localhost:1234/easytier") && File.ReadAllText(legacy) == rawLegacy,
        "saved choices persist, unchecked custom rows remain, legacy file is unchanged");
    Check(EasyTierPeerCatalog.Key(stock013To016[3]) == EasyTierPeerCatalog.Key("wss://" + new Uri(stock013To016[3]).IdnHost + ":443/"),
        "Unicode, punycode, and default port deduplicate");
    Check(EasyTierPeerCatalog.TryEndpoint("tcp://[::1]:11010", out _) && EasyTierPeerCatalog.TryEndpoint("txt://example.invalid", out _)
        && EasyTierPeerCatalog.TryEndpoint("https://example.invalid/discovery", out _)
        && EasyTierPeerCatalog.TryEndpoint("wss://example.invalid/tunnel", out _), "IPv6 and supported discovery/connect URLs accepted");
    foreach (var unsafeInput in new[] { "tcp://example.invalid", "tcp://*:11010", "tcp://user:pass@example.invalid:11010",
        "--no-encryption", "file:///etc/passwd", "wss://a.invalid/path?token=x", "wss://a.invalid/path#frag", "tcp://a.invalid:11010/log",
        "udp://test.invalid:99999", "txt://192.0.2.1", "https://a.invalid\\evil", "https://a.invalid/\na" })
        Check(!EasyTierPeerCatalog.TryEndpoint(unsafeInput, out _), "rejects " + unsafeInput.Replace("\n", "\\n"));
    EasyTierPeerCatalog.Save(saved, new([], [custom]));
    Check(EasyTierPeerCatalog.Load(saved, legacy) is { Enabled.Length: 0, Custom.Length: 1 },
        "an explicit opt-out persists without forgetting custom nodes");
    Throws(() => EasyTierPeerCatalog.Save(saved, new(Enumerable.Range(1, 17).Select(p => $"tcp://localhost:{10000 + p}").ToArray(), [])),
        "limits active choices to 16");
    // Old JSON has no optional routing setting; migration must not affect enabled nodes.
    File.WriteAllText(saved, """{"Enabled":["tcp://127.0.0.1:29001"],"Custom":["tcp://127.0.0.1:29001"]}""");
    Check(EasyTierPeerCatalog.Load(saved, legacy) is { LatencyFirst: false, RecoveryGrace: true, Enabled.Length: 1, Custom.Length: 1 },
        "legacy JSON with no recovery preference enables it without altering nodes or route policy");
    EasyTierPeerCatalog.Save(saved, new([custom], [custom], LatencyFirst: true));
    Check(EasyTierPeerCatalog.Load(saved, legacy) is { LatencyFirst: true, Enabled.Length: 1, Custom.Length: 1 },
        "opt-in latency-first routing survives normalization and reload without changing node choices");
    EasyTierPeerCatalog.Save(saved, new([custom], [custom]));
    Check(!EasyTierPeerCatalog.Load(saved, legacy).LatencyFirst, "latency-first can be switched off again");
    EasyTierPeerCatalog.Save(saved, new([custom], [custom], RecoveryGrace: true));
    Check(EasyTierPeerCatalog.Load(saved, legacy) is { RecoveryGrace: true, LatencyFirst: false, Enabled.Length: 1, Custom.Length: 1 },
        "explicitly enabled grace round-trips independently of route preference and node choices");
    EasyTierPeerCatalog.Save(saved, new([custom], [custom], LatencyFirst: true, RecoveryGrace: false));
    Check(EasyTierPeerCatalog.Load(saved, legacy) is { RecoveryGrace: false, LatencyFirst: true, Enabled.Length: 1, Custom.Length: 1 },
        "a saved recovery opt-out remains off with custom nodes and latency-first enabled");
    File.WriteAllText(saved, """{"Enabled":[],"Custom":["tcp://127.0.0.1:29001"],"RecoveryGrace":false}""");
    Check(EasyTierPeerCatalog.Load(saved, legacy) is { RecoveryGrace: false, Enabled.Length: 0, Custom.Length: 1 },
        "upgrading preserves both an explicit opt-out and a manually emptied node selection");
    File.WriteAllText(saved, """{"Enabled":["ws://example.org","tcp://localhost:11010"],"Custom":["ws://example.org"],"StoreRoomCodes":true}""");
    Check(EasyTierPeerCatalog.Load(saved, legacy) is { Enabled.Length: 1, StoreRoomCodes: true }
        && File.ReadAllText(saved).Contains("ws://example.org"), "legacy remote WS does not invalidate remaining preferences");
    File.WriteAllText(saved, """{"Enabled":[],"Custom":[],"LatencyFirst":true,"DirectEnabled":false}""");
    Check(EasyTierPeerCatalog.Load(saved, legacy) is { EffectiveMode: ManagedProof.RoutingMode.LowLatency, DirectEnabled: false },
        "legacy low latency and P2P opt-out survive migration");
    foreach (var mode in Enum.GetValues<ManagedProof.RoutingMode>())
    {
        EasyTierPeerCatalog.Save(saved, new([custom], [custom], Mode: mode, DirectEnabled: false));
        var loaded = EasyTierPeerCatalog.Load(saved, legacy);
        Check(loaded.EffectiveMode == mode && !loaded.DirectEnabled, $"round trip {mode} without enabling direct");
    }
    File.WriteAllText(saved, "{bad");
    try { EasyTierPeerCatalog.Load(saved, legacy); throw new Exception("corrupt settings unexpectedly ignored"); }
    catch (System.Text.Json.JsonException) { Console.WriteLine("PASS reports malformed saved settings instead of silently connecting elsewhere"); }
}
finally { Directory.Delete(root, true); }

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
