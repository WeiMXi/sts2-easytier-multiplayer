using State = Sts2LanConnect.Scripts.EasyTierRunRecoveryState;
using Change = Sts2LanConnect.Scripts.EasyTierRunRecoveryState.Change;
using Sts2LanConnect.Scripts;

Check(new TeamPingOptions(EndTurn:"  ").Clean().EndTurn == "" &&
    new TeamPingOptions(EndTurn:"换\n行").Clean().EndTurn == "", "blank or invalid turn text uses character dialogue");
Check(EndTurnText.TryRead(EndTurnText.Prefix + "  该你啦🎯 ", out var turn) && turn == "该你啦🎯" &&
    !EndTurnText.TryRead("【回合 Ping】 你好", out _) && !EndTurnText.TryRead("【Ping】 你好", out _) &&
    !EndTurnText.TryRead(EndTurnText.Prefix + new string('长',21),out _), "turn ping is distinct from ordinary chat and F7");
var turnLimiter = new TurnPingLimiter();
Check(turnLimiter.Allow(1, 100) && !turnLimiter.Allow(1, 349) && turnLimiter.Allow(2, 349)
    && turnLimiter.Allow(1, 350), "turn ping bursts are limited per sender without extending the deadline");
turnLimiter.Clear();
Check(turnLimiter.Allow(1, 351), "a new session does not inherit the previous turn ping timer");
var legacyPing = System.Text.Json.JsonSerializer.Deserialize<TeamPingOptions>(
    """{"First":"走右边","ShowMarkers":false}""")!.Clean();
Check(legacyPing is { First:"走右边", ShowMarkers:false, EndTurn:"" }, "old F7 settings keep native end turn dialogue");
foreach (var ping in new[] { new TeamPingText("稍等一下"), new TeamPingText("集火🎯",0,100), new TeamPingText("防守",100,100) })
    Check(TeamPingText.TryRead(ping.Encode(), out var parsed) && parsed == ping, "team ping roundtrip");
foreach (string bad in new[] { "普通聊天", "【Ping】 ", "【Ping 101%,0%】 x", "【Ping 0%,0%,1%】 x",
    "【Ping -1%,2%】 x", "【Ping】 x\ny", "【Ping】 " + new string('长',21), "【Ping 】 x" })
    Check(!TeamPingText.TryRead(bad, out _), "plain chat and malformed markers stay plain");
Check(new TeamPingOptions("  ", " 自定义 ").Clean() is { First:"集火这里", Second:"自定义" }, "blank ping resets only its slot");

var guest = new State(10_000);
Check(guest.Sample(10_000, 500) == (Change.None, 0), "lobby heartbeat time doesn't carry silence into a new run");
Check(guest.GamePacketAge(10_000) == -1, "absent game packet stays unknown");
Check(guest.Sample(12_499, 500) == (Change.None, 2499), "short jitter does not show a disconnect warning");
Check(guest.Sample(12_500, 500) == (Change.Waiting, 2500), "missing round-trip heartbeats start waiting");
guest.ObserveGamePacket(12_840);
Check(guest.Sample(12_900, null) == (Change.None, 2900) && guest.GamePacketAge(12_900) == 60 && guest.Waiting,
    "one-way inbound traffic alone does not signal recovery");
Check(guest.Sample(13_000, 13_001).Change == Change.None && guest.Waiting, "future sample ignored");
Check(guest.Sample(13_200, 10_200).Change == Change.None && guest.Waiting, "late stale heartbeat doesn't clear wait");
Check(guest.Sample(14_000, 13_890) == (Change.Recovered, 3690) && !guest.Waiting, "valid new round trip recovers");
Check(guest.Sample(14_050, 13_890).Change == Change.None, "recovery does not repeat");
Check(guest.Sample(16_390, 13_890).Change == Change.Waiting, "renewed outage warns again");

var guest2 = new State(13_000);
Check(guest2.Sample(13_100, 13_075) == (Change.None, 25), "each peer has isolated monotonic state");
Check(State.GuestTimeoutMinMs > State.NativeGuestTimeoutMaxMs &&
    State.GuestTimeoutMinMs > State.NativeHostTimeoutMs && State.GuestTimeoutMaxMs >= State.GuestTimeoutMinMs,
    "the extended timeout outlasts both native deadlines");

var wait = new Sts2LanConnect.Scripts.EasyTierGuestRecoveryWait();
Check(wait.ShouldCheck(10_000) && !wait.ShouldCheck(10_999) && wait.ShouldCheck(11_000),
    "guest reads existing heartbeat at most once per second");
Check(wait.ShouldCheck(17_000) && !wait.ShouldCheck(17_001),
    "an elapsed frame deadline does not cause catch-up checks");
Check(wait.ElapsedSeconds(17_000) is null && !wait.CanCancel(17_000, null),
    "no cancellation outside a recovery wait");
wait.SetWaiting(true, 18_000);
wait.SetWaiting(true, 20_000);
Check(wait.ElapsedSeconds(20_000) == 2 && wait.SecondsUntilCancel(20_000) == 3,
    "ongoing checks do not reset elapsed display or the 5-second cancel gate");
Check(!wait.CanCancel(22_999, 17_000) && wait.SecondsUntilCancel(22_999) == 1,
    "before the full five seconds, leave remains disabled");
Check(wait.CanCancel(23_000, 17_000) && !wait.CanCancel(23_000, 22_900),
    "the five-second gate permits leaving only if no fresh native round trip arrived");
wait.SetWaiting(false, 23_000);
Check(!wait.CanCancel(30_000, null), "recovery closes a previously available cancellation");
wait.SetWaiting(true, 30_000);
Check(!wait.CanCancel(34_999, null) && wait.CanCancel(35_000, null), "another outage gets its own five-second gate");
wait.Clear();
Check(wait.ShouldCheck(35_000) && wait.ElapsedSeconds(35_000) is null,
    "re-binding or Quick SL discards the old polling and cancellation eligibility");

var barrier = new TaskCompletionSource();
var combat = new CombatSyncWait(barrier.Task, 100_000, recoveryGrace: false);
ulong[] seats = [1, 2, 3, 4, 5, 6];
var received = seats[..5].ToHashSet();
combat.Observe(100_000, seats, received.Contains);
Check(!combat.Visible(102_499) && combat.Visible(102_500) && combat.Missing.SequenceEqual([6UL]),
    "six seats including self: delayed peer is visible independently of network activity");
Check(!combat.Observe(129_999, seats.Reverse(), received.Contains) && combat.Target(129_999, 1, true) is null,
    "roster ordering does not restart or shorten the grace period");
Check(combat.Target(130_000, 1, true) == 6 && combat.Target(130_000, 2, false) == 2 &&
    combat.Target(130_000, 6, false) is null && combat.Target(130_000, 99, false) is null,
    "host can only select the absent peer, client only itself, no spectator target");
Check(!combat.Confirm(130_000, 1, true, 6) && !combat.Confirm(136_000, 1, true, 6) &&
    !combat.Confirm(136_001, 1, true, 5) && combat.Confirm(136_002, 1, true, 6),
    "explicit confirmation expires and is bound to the selected seat");
combat.Confirm(137_000, 1, true, 6);
received.Add(6);
combat.Observe(137_001, seats, received.Contains);
Check(!combat.Confirm(137_002, 1, true, 6) && combat.Missing.Length == 0 &&
    combat.Target(180_000, 1, true) is null && !barrier.Task.IsCompleted,
    "late data invalidates a pending disconnect and cannot bypass host RNG");
Check(combat.Target(167_000, 2, false) is null && combat.Target(167_001, 2, false) == 2,
    "real progress restarts the client grace period");
barrier.SetResult();
Check(!combat.Visible(180_000) && combat.Target(180_000, 2, false) is null,
    "completed combat cannot be cancelled by a stale button");
var next = new CombatSyncWait(new TaskCompletionSource().Task, 200_000, recoveryGrace: false);
next.Observe(200_000, seats, id => id < 5);
Check(next.Target(260_000, 1, true) is null, "no ambiguous disconnect when multiple players are pending");
next.Observe(260_000, seats[..5], id => id < 5);
Check(next.Target(260_001, 1, true) is null && next.Target(290_000, 1, true) == 5,
    "departure changes the live roster and grants the remaining peer a fresh grace period");

var protectedBarrier = new TaskCompletionSource();
var guarded = new CombatSyncWait(protectedBarrier.Task, 0, recoveryGrace: true);
guarded.Observe(0, seats, id => id != 6);
Check(guarded.Target(29_999, 2, false) is null && guarded.Target(30_000, 2, false) == 2 &&
    guarded.Target(30_000, 1, true) is null,
    "a guest may leave after 30 seconds while the host still protects the missing peer");
Check(State.GuestTimeoutMaxMs >= 95_000 && guarded.Target(94_999, 1, true) is null &&
    !guarded.Confirm(94_999, 1, true, 6) && !guarded.Confirming(95_000, 6) &&
    guarded.Target(95_000, 1, true) == 6,
    "host removal cannot be armed before the full ENet recovery window");
Check(!guarded.Confirm(95_000, 1, true, 6) && guarded.Confirming(95_001, 6),
    "reaching the extended deadline only permits the first click");
guarded.CancelConfirmation();
Check(!guarded.Confirming(95_002, 6) && !guarded.Confirm(95_003, 1, true, 6) &&
    guarded.Confirm(95_004, 1, true, 6),
    "losing eligibility revokes the first click even when the same seat returns");
guarded.Confirm(95_005, 1, true, 6);
guarded.Observe(95_006, seats[..5].Append(7UL), id => id < 6);
Check(!guarded.Confirming(95_007, 6) && !guarded.Confirm(95_008, 1, true, 6) &&
    guarded.Target(190_005, 1, true) is null && guarded.Target(190_006, 1, true) == 7,
    "a roster change cancels the original confirmation and gives the new target a full recovery window");
guarded.Confirm(190_006, 1, true, 7);
protectedBarrier.SetResult();
Check(!guarded.Confirming(190_007, 7) && !guarded.Confirm(190_007, 1, true, 7),
    "completion between clicks prevents manual removal");
// LanConnectConfig atomic experimental options save, failed-load protection, and write-failure rollback.
{
    var storage = MegaCrit.Sts2.Core.Modding.ModStorage.For("sts2_lan_connect");
    storage.Reset();
    Sts2LanConnect.Scripts.LanConnectConfig.Load();

    Check(!Sts2LanConnect.Scripts.LanConnectConfig.ExperimentalSpectator &&
          !Sts2LanConnect.Scripts.LanConnectConfig.ExperimentalTeammateLoan &&
          !Sts2LanConnect.Scripts.LanConnectConfig.ExperimentalLoanTaxCurse &&
          !Sts2LanConnect.Scripts.LanConnectConfig.ExperimentalHostProxy &&
          !Sts2LanConnect.Scripts.LanConnectConfig.ExperimentalRelicRps,
        "experimental options default to false on fresh config");

    // Atomic save performs exactly 1 write and normalizes taxCurse when loan is false.
    Check(Sts2LanConnect.Scripts.LanConnectConfig.TrySaveExperimentalOptions(true, false, true, true, out string err)
          && err.Length == 0 && storage.WriteCount == 1,
        "TrySaveExperimentalOptions persists all four flags in a single atomic write");
    Check(Sts2LanConnect.Scripts.LanConnectConfig.ExperimentalSpectator &&
          !Sts2LanConnect.Scripts.LanConnectConfig.ExperimentalTeammateLoan &&
          !Sts2LanConnect.Scripts.LanConnectConfig.ExperimentalLoanTaxCurse &&
          Sts2LanConnect.Scripts.LanConnectConfig.ExperimentalHostProxy,
        "TrySaveExperimentalOptions forces taxCurse false when loan is disabled");

    // Idempotent save with unchanged values performs 0 additional writes.
    Check(Sts2LanConnect.Scripts.LanConnectConfig.TrySaveExperimentalOptions(true, false, false, true, out err)
          && err.Length == 0 && storage.WriteCount == 1,
        "TrySaveExperimentalOptions skips redundant write when values are unchanged");

    // Write failure rolls back all 4 in-memory fields and returns an actionable error.
    storage.RejectWrite = true;
    Check(!Sts2LanConnect.Scripts.LanConnectConfig.TrySaveExperimentalOptions(false, true, true, false, out err)
          && !string.IsNullOrWhiteSpace(err),
        "TrySaveExperimentalOptions surfaces write failure with non-empty error");
    Check(Sts2LanConnect.Scripts.LanConnectConfig.ExperimentalSpectator &&
          !Sts2LanConnect.Scripts.LanConnectConfig.ExperimentalTeammateLoan &&
          !Sts2LanConnect.Scripts.LanConnectConfig.ExperimentalLoanTaxCurse &&
          Sts2LanConnect.Scripts.LanConnectConfig.ExperimentalHostProxy,
        "TrySaveExperimentalOptions rolls back _data when WorkshopStorage.Write fails");

    // Individual setter also rolls back on write failure.
    Sts2LanConnect.Scripts.LanConnectConfig.ExperimentalHostProxy = false;
    Check(Sts2LanConnect.Scripts.LanConnectConfig.ExperimentalHostProxy,
        "individual experimental setter rolls back on write failure");

    // Enabling write again succeeds and survives a fresh Load().
    storage.RejectWrite = false;
    Check(Sts2LanConnect.Scripts.LanConnectConfig.TrySaveExperimentalOptions(false, true, true, true, out err)
          && err.Length == 0 && storage.WriteCount == 2,
        "TrySaveExperimentalOptions succeeds once storage recovers");
    Sts2LanConnect.Scripts.LanConnectConfig.Load();
    Check(!Sts2LanConnect.Scripts.LanConnectConfig.ExperimentalSpectator &&
          Sts2LanConnect.Scripts.LanConnectConfig.ExperimentalTeammateLoan &&
          Sts2LanConnect.Scripts.LanConnectConfig.ExperimentalLoanTaxCurse &&
          Sts2LanConnect.Scripts.LanConnectConfig.ExperimentalHostProxy,
        "saved experimental options round-trip across Load()");

    var customPing = new TeamPingOptions("走上面", ShowMarkers:false, EndTurn:"该你啦🎯");
    Check(LanConnectConfig.TrySaveSettings(false, true, true, true, () => {}, out err, customPing, relicRps: true) &&
          LanConnectConfig.ExperimentalRelicRps,
        "ping and relic RPS settings save atomically");
    LanConnectConfig.Load();
    Check(LanConnectConfig.PingOptions == customPing && LanConnectConfig.ExperimentalRelicRps,
        "custom messages, marker preference, and relic RPS option persist");
    var beforeNodes = storage.ReadText("config.json");
    Check(!LanConnectConfig.TrySaveSettings(false,true,true,true, () => throw new IOException(), out err, new TeamPingOptions(), relicRps: false)
        && LanConnectConfig.PingOptions == customPing && LanConnectConfig.ExperimentalRelicRps && storage.ReadText("config.json") == beforeNodes,
        "failed node commit also restores ping and relic RPS settings");
    Check(!Sts2LanConnect.Scripts.LanConnectConfig.TrySaveSettings(true, false, false, false,
            () => throw new IOException(), out err) && err.Length > 0 &&
          storage.ReadText("config.json") == beforeNodes &&
          !Sts2LanConnect.Scripts.LanConnectConfig.ExperimentalSpectator &&
          Sts2LanConnect.Scripts.LanConnectConfig.ExperimentalHostProxy,
        "node save failure restores experimental options in memory and on disk");

    Check(!Sts2LanConnect.Scripts.LanConnectConfig.TrySaveSettings(true, false, false, false,
            () => { storage.RejectWrite = true; throw new IOException(); }, out err)
          && err.Contains("仅在内存中恢复")
          && !Sts2LanConnect.Scripts.LanConnectConfig.ExperimentalSpectator
          && storage.ReadText("config.json") != beforeNodes,
        "failed compensating write reports the disk mismatch and restores in-memory options");
    storage.RejectWrite = false;

    // Failed Load() (_loadFailed == true) blocks TrySaveExperimentalOptions without clobbering disk or mutating _data.
    storage.RawSet("config.json", "{corrupt-json");
    int writesBeforeFailedLoad = storage.WriteCount;
    Sts2LanConnect.Scripts.LanConnectConfig.Load();
    Check(!Sts2LanConnect.Scripts.LanConnectConfig.TrySaveExperimentalOptions(true, false, false, false, out err)
          && !string.IsNullOrWhiteSpace(err)
          && storage.WriteCount == writesBeforeFailedLoad
          && storage.ReadText("config.json") == "{corrupt-json",
        "TrySaveExperimentalOptions rejects when _loadFailed without overwriting config.json");
    Check(!Sts2LanConnect.Scripts.LanConnectConfig.ExperimentalSpectator &&
          Sts2LanConnect.Scripts.LanConnectConfig.ExperimentalTeammateLoan &&
          Sts2LanConnect.Scripts.LanConnectConfig.ExperimentalLoanTaxCurse &&
          Sts2LanConnect.Scripts.LanConnectConfig.ExperimentalHostProxy,
        "TrySaveExperimentalOptions leaves _data untouched when _loadFailed");
    bool nodesSaved = false;
    Check(Sts2LanConnect.Scripts.LanConnectConfig.TrySaveSettings(false, true, true, true,
            () => nodesSaved = true, out err) && nodesSaved && storage.WriteCount == writesBeforeFailedLoad
          && storage.ReadText("config.json") == "{corrupt-json",
        "node-only save leaves an unreadable identity file untouched");
}

static void Check(bool pass, string text)
{
    if (!pass) throw new Exception(text);
    Console.WriteLine("PASS " + text);
}

namespace Godot
{
    public struct Vector2(float x, float y)
    {
        public float X = x;
        public float Y = y;
    }
}

namespace MegaCrit.Sts2.Core.Logging
{
    public static class Log
    {
        public static void Warn(string text) { }
    }
}

namespace MegaCrit.Sts2.Core.Modding
{
    internal sealed class ModStorage
    {
        private static readonly ModStorage Instance = new();
        private readonly Dictionary<string, string> _files = new();
        internal int WriteCount { get; private set; }
        internal bool RejectWrite { get; set; }
        internal static ModStorage For(string id) => Instance;
        internal void Reset() { _files.Clear(); WriteCount = 0; RejectWrite = false; }
        internal void RawSet(string name, string text) => _files[name] = text;
        internal bool Exists(string name) => _files.ContainsKey(name);
        internal string? ReadText(string name) => _files.GetValueOrDefault(name);
        internal bool ModFolderFileExists(string name) => false;
        internal string? ReadModFolderText(string name) => null;
        internal void WriteText(string name, string text)
        {
            if (RejectWrite) throw new IOException("simulated write failure");
            WriteCount++;
            _files[name] = text;
        }
    }
}

namespace Sts2LanConnect.Scripts
{
    internal static class LanPlayerProfileRegistry
    {
        internal static string NormalizeDisplayName(string? name) => (name ?? string.Empty).Trim();
    }

    internal static class LanPlayerProfileSync
    {
        internal static void MarkLocalProfileDirty() { }
    }
}
