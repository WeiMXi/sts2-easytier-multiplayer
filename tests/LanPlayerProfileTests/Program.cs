using Sts2LanConnect.Scripts;

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
    Console.WriteLine("PASS " + message);
}

Check(LanPlayerDisplayName.Prefer(" 自定义 ", "Steam 名字") == "自定义", "an explicit in-game name takes priority");
Check(LanPlayerDisplayName.Prefer("", " Steam 名字 ") == "Steam 名字", "a valid Steam persona replaces the role placeholder");
Check(LanPlayerDisplayName.Prefer(null, "[unknown]") == "", "Steam unavailable leaves the fallback intact");
Check(LanPlayerDisplayName.Prefer(null, "A\u202EB\t") == "AB", "remove control and display-order manipulation characters");
Check(LanPlayerDisplayName.Normalize(new string('a', 23) + "😀") == new string('a', 23), "name cap cannot split a surrogate pair");

Check(LanPlayerDisplayName.Prefer("自定义", "好友备注", "Steam 资料名", "发送方资料名") == "自定义",
    "explicit custom names beat even the receiver’s private Steam alias");
Check(LanPlayerDisplayName.Prefer(null, "好友备注", "Steam 资料名", "发送方资料名") == "好友备注",
    "the local Steam friend alias has priority over persona names");
Check(LanPlayerDisplayName.Prefer(null, "[UNKNOWN]", "Steam 资料名", "发送方资料名") == "Steam 资料名",
    "unavailable alias falls back to a cached Steam persona");
Check(LanPlayerDisplayName.Prefer(null, null, "76561198012345678", "发送方资料名") == "发送方资料名",
    "raw Steam ID in a persona field is never used as a name");
Check(LanPlayerDisplayName.TryReadSteamId("76561198012345678", out ulong steamId) && steamId == 76561198012345678
    && !LanPlayerDisplayName.TryReadSteamId("42", out _), "the Steam ID stays distinct from the LAN game ID");

string automatic = LanPlayerDisplayName.EncodeProfile(null, "发送方资料名");
var auto = LanPlayerDisplayName.DecodeProfile(automatic);
Check(auto.Custom.Length == 0 && auto.Persona == "发送方资料名", "new profile distinguishes automatic Steam persona from an explicit nickname");
Check(LanPlayerDisplayName.Normalize(automatic) == "发送方资料名", "a legacy receiver renders a tagged persona normally");
Check(LanPlayerDisplayName.DecodeProfile(LanPlayerDisplayName.EncodeProfile("自定义", "发送方资料名"))
    == ("自定义", ""), "custom names keep the existing untagged format");
Check(LanPlayerDisplayName.DecodeProfile("旧版名字") == ("旧版名字", ""), "old untagged profile is still understood");

LanPlayerProfileRegistry.Clear();
Check(LanPlayerProfileRegistry.Resolve(1) == "[房主]" && LanPlayerProfileRegistry.GetKnownName(1) is null,
    "unsigned identity uses the role fallback, not a discovered nickname");
LanPlayerProfileRegistry.Set(1, LanPlayerDisplayName.Prefer(null, "队长"));
LanPlayerProfileRegistry.Set(42, "同伴");
Check(LanPlayerProfileRegistry.Resolve(1) == "队长" && LanPlayerProfileRegistry.Resolve(42) == "同伴",
    "registry resolves own and remote nicknames on the original game IDs");
int version = LanPlayerProfileRegistry.Version;
LanPlayerProfileRegistry.Set(42, "同伴");
Check(LanPlayerProfileRegistry.Version == version, "unchanged profile does not invalidate nameplates/chat");
LanPlayerProfileRegistry.Set(43, "同伴");
Check(LanPlayerProfileRegistry.Resolve(43) == "同伴(2)" && LanPlayerProfileRegistry.GetKnownName(43) == "同伴(2)",
    "network list and native nameplate agree for duplicate names");
LanPlayerProfileRegistry.Set(42, "队友");
Check(LanPlayerProfileRegistry.Resolve(43) == "同伴", "a fresh declaration invalidates derived disambiguation");
LanPlayerProfileRegistry.Clear();
Check(LanPlayerProfileRegistry.Resolve(43) == "玩家1", "a new service cannot reuse a prior nickname");
LanPlayerProfileRegistry.Clear();

var host = new FakeService(true);
var joining = new FakeService(false);
var stale = new FakeService(true);
var run = new FakeService(true);
static bool Eligible(FakeService service) => service.Connected;
Check(ReferenceEquals(LanServiceSelection.Choose(null, null, null, host, Eligible), host), "visible LAN lobby can be adopted");
for (int i = 0; i < 200; i++)
{
    var observation = i % 2 == 0 ? stale : null;
    if (!ReferenceEquals(LanServiceSelection.Choose(host, null, null, observation, Eligible), host))
        throw new InvalidOperationException("stale scene displaced connected service");
}
Check(true, "hidden or stale lobby observations do not detach a connected service");
Check(ReferenceEquals(LanServiceSelection.Choose(host, null, run, stale, Eligible), run), "the active run outweighs a stale lobby");
Check(ReferenceEquals(LanServiceSelection.Choose(stale, host, run, stale, Eligible), host), "the EasyTier lease is authoritative");
Check(LanServiceSelection.Choose(stale, joining, run, stale, Eligible) is null, "a pending EasyTier handshake cannot switch to stale service");
host.Connected = false;
Check(LanServiceSelection.Choose(host, null, null, null, Eligible) is null, "a disconnected service can be detached");

var ready = new LanReadyPeerTracker();
ready.Add(10); ready.Add(20);
Check(ready.Finish() && ready.Count == 2, "ready identities trigger initial host name broadcast");
ready.Add(10); ready.Add(30);
Check(ready.Finish() && ready.Count == 2, "same-count seat replacement gets host name immediately");
ready.Add(30);
Check(!ready.Finish() && ready.Count == 1, "departure alone does not request another broadcast");
ready.Add(30);
Check(!ready.Finish(), "unchanged ready IDs do not request another broadcast");
ready.Clear();
ready.Add(30);
Check(ready.Finish() && ready.Count == 1, "new Quick SL binding treats retained IDs as newly ready");

sealed class FakeService(bool connected)
{
    internal bool Connected { get; set; } = connected;
}
