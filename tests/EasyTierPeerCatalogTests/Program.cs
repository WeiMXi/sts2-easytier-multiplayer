using Sts2LanConnect.Scripts;

string root = Directory.CreateTempSubdirectory("sts2-easytier-catalog-").FullName;
string saved = Path.Combine(root, "user", "easytier-nodes.json");
string legacy = Path.Combine(root, "peers.txt");
const string retiredDefault = "udp://et.basd1.de:11010";
const string https = "https://et-public.lctn.top/";
const string rateLimitedWss = "wss://et.chinokou.cn";
string[] stock013To016 = ["tcp://easytier.weiai.org.cn:11010", "tcp://183.230.36.171:11010", "tcp://et1.fuis.top:11010", "wss://et.南梁.com"];
string[] stock017 = [.. stock013To016, https];
string[] stock018To029 = [.. stock013To016.Take(3), rateLimitedWss];
string[] wanted = stock013To016.Take(3).ToArray();
string[] stock012 = [wanted[0], wanted[1], retiredDefault, stock013To016[3]];
try
{
    Check(EasyTierPeerCatalog.Public.Count == 16 && EasyTierPeerCatalog.Public.All(p => EasyTierPeerCatalog.TryEndpoint(p.Endpoint, out _)),
        "all 16 bundled addresses are distinct supported public inputs");
    Check(EasyTierPeerCatalog.Public.DistinctBy(p => EasyTierPeerCatalog.Key(p.Endpoint)).Count() == 16,
        "no duplicated bundled endpoints");
    Check(EasyTierPeerCatalog.Load(saved, legacy).Enabled.SequenceEqual(wanted), "fresh install enables the three non-rate-limited TCP nodes");
    Check(EasyTierPeerCatalog.Defaults.SequenceEqual(wanted), "exactly the three non-rate-limited TCP bootstrap nodes are default");
    File.WriteAllText(legacy, "# shipped no-peer file\n");
    Check(EasyTierPeerCatalog.Load(saved, legacy).Enabled.SequenceEqual(wanted), "an old v0.1.28 comment-only bootstrap restores defaults on upgrade");
    File.WriteAllLines(legacy, ["# old file", "tcp://public.easytier.cn:11010", "tcp://225284.xyz:11010",
        "tcp://easytier.weiai.org.cn:11010", "tcp://et.sumnight.top:11010"]);
    Check(EasyTierPeerCatalog.Load(saved, legacy).Enabled.SequenceEqual(wanted), "old unedited stock file upgrades to the three defaults");
    File.WriteAllLines(legacy, stock012);
    Check(EasyTierPeerCatalog.Load(saved, legacy).Enabled.SequenceEqual(wanted),
        "older stock bootstrap migrates to the three defaults");
    Check(EasyTierPeerCatalog.Public.Any(p => p.Endpoint == retiredDefault && !p.Default),
        "Zaozhuang remains available but not enabled by default");
    File.WriteAllLines(legacy, stock013To016.Reverse());
    Check(EasyTierPeerCatalog.Load(saved, legacy).Enabled.SequenceEqual(wanted),
        "reordered old stock upgrades without restoring the overseas default");
    File.WriteAllLines(legacy, stock017.Reverse());
    Check(EasyTierPeerCatalog.Load(saved, legacy).Enabled.SequenceEqual(wanted), "stock 0.1.17 drops removed defaults");
    File.WriteAllLines(legacy, stock018To029.Reverse());
    Check(EasyTierPeerCatalog.Load(saved, legacy).Enabled.SequenceEqual(wanted), "stock 0.1.18–0.1.29 drops rate-limited EdgeOne WSS default");
    Check(EasyTierPeerCatalog.Public.Where(p => !p.Default).Select(p => p.Endpoint).Intersect([stock013To016[3], https, rateLimitedWss]).Count() == 3,
        "legacy and rate-limited WSS endpoints remain available as opt-in choices");
    EasyTierPeerCatalog.Save(saved, new(stock017, []));
    Check(EasyTierPeerCatalog.Load(saved, legacy).Enabled.SequenceEqual(stock017), "explicit 0.1.17 saved selections are not overwritten");
    EasyTierPeerCatalog.Save(saved, new(stock018To029, []));
    Check(EasyTierPeerCatalog.Load(saved, legacy).Enabled.SequenceEqual(stock018To029), "explicit 0.1.18–0.1.29 saved selections are not overwritten");
    File.Delete(saved);
    File.WriteAllLines(legacy, wanted);
    Check(EasyTierPeerCatalog.Load(saved, legacy).Enabled.SequenceEqual(wanted),
        "explicitly bundled bootstrap matches the baked-in defaults");
    Check(EasyTierPeerCatalog.Public.Count(p => p.Default) == 3 && EasyTierPeerCatalog.Public.Any(p => p.Endpoint == rateLimitedWss && !p.Default),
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
    EasyTierPeerCatalog.Save(saved, new([wanted[0], "wss://" + new Uri(rateLimitedWss).IdnHost.ToUpperInvariant() + ":443"], [custom, "ws://localhost:1234/easytier"]));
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
