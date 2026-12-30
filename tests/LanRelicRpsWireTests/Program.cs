using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

string data = Path.GetFullPath(args[0]);
AssemblyLoadContext.Default.Resolving += (ctx, n) =>
{
    string file = Path.Combine(data, n.Name + ".dll");
    return File.Exists(file) ? ctx.LoadFromAssemblyPath(file) : null;
};

var game = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(data, "sts2.dll"));
var mod = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(args[1]));
const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static;

void Check(bool pass, string name)
{
    if (!pass) throw new InvalidOperationException("FAIL: " + name);
    Console.WriteLine("PASS " + name);
}

var msgType = mod.GetType("Sts2LanConnect.Scripts.LanRelicRpsMessage", true)!;
var opType = mod.GetType("Sts2LanConnect.Scripts.LanRelicRpsOp", true)!;
var moveType = mod.GetType("Sts2LanConnect.Scripts.LanRelicRpsMove", true)!;
var rulesType = mod.GetType("Sts2LanConnect.Scripts.LanRelicRpsRules", true)!;
var roundRecType = mod.GetType("Sts2LanConnect.Scripts.LanRelicRpsRoundRecord", true)!;
var fightRecType = mod.GetType("Sts2LanConnect.Scripts.LanRelicRpsFightRecord", true)!;
var syncType = mod.GetType("Sts2LanConnect.Scripts.LanRelicRpsSync", true)!;

var writerType = game.GetType("MegaCrit.Sts2.Core.Multiplayer.Serialization.PacketWriter", true)!;
var readerType = game.GetType("MegaCrit.Sts2.Core.Multiplayer.Serialization.PacketReader", true)!;
var gameMoveType = game.GetType("MegaCrit.Sts2.Core.Entities.TreasureRelicPicking.RelicPickingFightMove", true)!;
var gameResultType = game.GetType("MegaCrit.Sts2.Core.Entities.TreasureRelicPicking.RelicPickingResult", true)!;
var gameResultTypeEnum = game.GetType("MegaCrit.Sts2.Core.Entities.TreasureRelicPicking.RelicPickingResultType", true)!;
var playerType = game.GetType("MegaCrit.Sts2.Core.Entities.Players.Player", true)!;
var relicModelType = game.GetType("MegaCrit.Sts2.Core.Models.RelicModel", true)!;

object MoveVal(string name) => Enum.Parse(moveType, name);
Array MakeMoveArray(params string[] names)
{
    Array arr = Array.CreateInstance(moveType, names.Length);
    for (int i = 0; i < names.Length; i++) arr.SetValue(MoveVal(names[i]), i);
    return arr;
}
object MakeRound(params string[] names) => Activator.CreateInstance(roundRecType, [MakeMoveArray(names)])!;
object MakeFight(int relicIdx, ulong[] pids, object[] rounds, ulong winner)
{
    Array rArr = Array.CreateInstance(roundRecType, rounds.Length);
    for (int i = 0; i < rounds.Length; i++) rArr.SetValue(rounds[i], i);
    return Activator.CreateInstance(fightRecType, [relicIdx, pids, rArr, winner])!;
}

(object Packet, int Bytes) RoundTrip(object input, int? truncateBytes = null)
{
    object wr = Activator.CreateInstance(writerType)!;
    object rd = Activator.CreateInstance(readerType)!;
    msgType.GetMethod("Serialize")!.Invoke(input, [wr]);
    int size = (int)writerType.GetProperty("BytePosition")!.GetValue(wr)!;
    var bufferMember = writerType.GetMember("Buffer", flags).Single();
    var buffer = (byte[])(bufferMember is PropertyInfo prop ? prop.GetValue(wr) : ((FieldInfo)bufferMember).GetValue(wr))!;
    readerType.GetMethod("Reset", flags)!.Invoke(rd, [buffer[..(truncateBytes ?? size)]]);
    object output = Activator.CreateInstance(msgType, true)!;
    msgType.GetMethod("Deserialize")!.Invoke(output, [rd]);
    return (output, size);
}

bool IsValid(object packet) => (bool)msgType.GetField("Valid", flags)!.GetValue(packet)!;

// 1. Anti-cheat: ShouldBroadcast must be false so client SubmitMove never echoes to other clients.
{
    object probe = Activator.CreateInstance(msgType)!;
    Check((bool)msgType.GetProperty("ShouldBroadcast")!.GetValue(probe)! == false,
        "LanRelicRpsMessage.ShouldBroadcast is false (secret moves go host-only)");
}

// 2. Round-trip every Op cleanly + verify truncated packets fail closed.
{
    // Policy
    object p = Activator.CreateInstance(msgType)!;
    msgType.GetField("Op")!.SetValue(p, Enum.Parse(opType, "Policy"));
    msgType.GetField("Flags")!.SetValue(p, (byte)1);
    var (dec, sz) = RoundTrip(p);
    Check(IsValid(dec) && (byte)msgType.GetField("Flags")!.GetValue(dec)! == 1, "Policy round-trips cleanly");
    Check(!IsValid(RoundTrip(p, Math.Max(0, sz - 1)).Packet), "truncated Policy rejected");

    // Cancel
    object c = Activator.CreateInstance(msgType)!;
    msgType.GetField("Op")!.SetValue(c, Enum.Parse(opType, "Cancel"));
    msgType.GetField("BattleId")!.SetValue(c, 555UL);
    msgType.GetField("TreasureRound")!.SetValue(c, 1);
    (dec, sz) = RoundTrip(c);
    Check(IsValid(dec) && (ulong)msgType.GetField("BattleId")!.GetValue(dec)! == 555UL &&
          (int)msgType.GetField("TreasureRound")!.GetValue(dec)! == 1, "Cancel round-trips cleanly");
    Check(!IsValid(RoundTrip(c, Math.Max(0, sz - 2)).Packet), "truncated Cancel rejected");

    // SubmitMove
    object s = Activator.CreateInstance(msgType)!;
    msgType.GetField("Op")!.SetValue(s, Enum.Parse(opType, "SubmitMove"));
    msgType.GetField("BattleId")!.SetValue(s, 777UL);
    msgType.GetField("TreasureRound")!.SetValue(s, 0);
    msgType.GetField("ContestIndex")!.SetValue(s, (byte)2);
    msgType.GetField("FightRound")!.SetValue(s, (byte)3);
    msgType.GetField("Move")!.SetValue(s, MoveVal("Scissors"));
    (dec, sz) = RoundTrip(s);
    Check(IsValid(dec) && msgType.GetField("Move")!.GetValue(dec)!.ToString() == "Scissors" &&
          (byte)msgType.GetField("ContestIndex")!.GetValue(dec)! == 2 &&
          (byte)msgType.GetField("FightRound")!.GetValue(dec)! == 3, "SubmitMove round-trips cleanly");
    Check(!IsValid(RoundTrip(s, Math.Max(0, sz - 1)).Packet), "truncated SubmitMove rejected");

    // RoundPrompt
    object pr = Activator.CreateInstance(msgType)!;
    msgType.GetField("Op")!.SetValue(pr, Enum.Parse(opType, "RoundPrompt"));
    msgType.GetField("BattleId")!.SetValue(pr, 888UL);
    msgType.GetField("TreasureRound")!.SetValue(pr, 0);
    msgType.GetField("ContestIndex")!.SetValue(pr, (byte)0);
    msgType.GetField("TotalContests")!.SetValue(pr, (byte)2);
    msgType.GetField("RelicIndex")!.SetValue(pr, (byte)3);
    msgType.GetField("FightRound")!.SetValue(pr, (byte)1);
    msgType.GetField("RemainingMs")!.SetValue(pr, 8_500);
    msgType.GetField("ActiveMask")!.SetValue(pr, (ushort)0b111);
    msgType.GetField("SubmittedMask")!.SetValue(pr, (ushort)0b101);
    msgType.GetField("PlayerIds")!.SetValue(pr, new ulong[] { 10, 20, 30 });
    (dec, sz) = RoundTrip(pr);
    Check(IsValid(dec) && (ushort)msgType.GetField("ActiveMask")!.GetValue(dec)! == 0b111 &&
          (ushort)msgType.GetField("SubmittedMask")!.GetValue(dec)! == 0b101 &&
          ((ulong[])msgType.GetField("PlayerIds")!.GetValue(dec)!).SequenceEqual([10UL, 20UL, 30UL]),
        "RoundPrompt round-trips cleanly");
    Check(!IsValid(RoundTrip(pr, Math.Max(0, sz - 2)).Packet), "truncated RoundPrompt rejected");

    // RoundReveal
    object rv = Activator.CreateInstance(msgType)!;
    msgType.GetField("Op")!.SetValue(rv, Enum.Parse(opType, "RoundReveal"));
    msgType.GetField("Flags")!.SetValue(rv, (byte)2);
    msgType.GetField("BattleId")!.SetValue(rv, 888UL);
    msgType.GetField("TreasureRound")!.SetValue(rv, 0);
    msgType.GetField("ContestIndex")!.SetValue(rv, (byte)0);
    msgType.GetField("TotalContests")!.SetValue(rv, (byte)2);
    msgType.GetField("RelicIndex")!.SetValue(rv, (byte)3);
    msgType.GetField("FightRound")!.SetValue(rv, (byte)1);
    msgType.GetField("RemainingMs")!.SetValue(rv, 700);
    msgType.GetField("WinnerNetId")!.SetValue(rv, 20UL);
    msgType.GetField("PlayerIds")!.SetValue(rv, new ulong[] { 10, 20, 30 });
    msgType.GetField("RevealedMoves")!.SetValue(rv, MakeMoveArray("None", "Paper", "Rock"));
    (dec, sz) = RoundTrip(rv);
    var decMoves = (Array)msgType.GetField("RevealedMoves")!.GetValue(dec)!;
    Check(IsValid(dec) && (ulong)msgType.GetField("WinnerNetId")!.GetValue(dec)! == 20UL &&
          decMoves.GetValue(0)!.ToString() == "None" &&
          decMoves.GetValue(1)!.ToString() == "Paper" &&
          decMoves.GetValue(2)!.ToString() == "Rock",
        "RoundReveal round-trips cleanly");
    Check(!IsValid(RoundTrip(rv, Math.Max(0, sz - 1)).Packet), "truncated RoundReveal rejected");

    // Commit with 2 contests (one 3p multi-round, one 16p single-round)
    ulong[] sixteen = Enumerable.Range(1, 16).Select(i => (ulong)(100 + i)).ToArray();
    string[] sixteenMoves = Enumerable.Range(0, 16).Select(i => i == 0 ? "Paper" : "Rock").ToArray();
    object f1 = MakeFight(0, [10, 20, 30], [
        MakeRound("Rock", "Paper", "Paper"),
        MakeRound("None", "Scissors", "Paper")
    ], 20UL);
    object f2 = MakeFight(4, sixteen, [MakeRound(sixteenMoves)], 101UL);
    Array fArr = Array.CreateInstance(fightRecType, 2);
    fArr.SetValue(f1, 0);
    fArr.SetValue(f2, 1);

    object cm = Activator.CreateInstance(msgType)!;
    msgType.GetField("Op")!.SetValue(cm, Enum.Parse(opType, "Commit"));
    msgType.GetField("BattleId")!.SetValue(cm, 999UL);
    msgType.GetField("TreasureRound")!.SetValue(cm, 1);
    msgType.GetField("Fights")!.SetValue(cm, fArr);
    (dec, sz) = RoundTrip(cm);
    var decFights = (Array)msgType.GetField("Fights")!.GetValue(dec)!;
    Check(IsValid(dec) && decFights.Length == 2 &&
          (ulong)fightRecType.GetProperty("WinnerNetId")!.GetValue(decFights.GetValue(0)!)! == 20UL &&
          (ulong)fightRecType.GetProperty("WinnerNetId")!.GetValue(decFights.GetValue(1)!)! == 101UL &&
          ((ulong[])fightRecType.GetProperty("PlayerIds")!.GetValue(decFights.GetValue(1)!)!).Length == 16,
        $"Commit round-trips multi-contest & 16p fight cleanly ({sz} bytes)");
    Check(!IsValid(RoundTrip(cm, Math.Max(0, sz - 2)).Packet), "truncated Commit rejected");
}

// 3. Reject malformed packets on wire
{
    object badVer = Activator.CreateInstance(msgType)!;
    msgType.GetField("Version")!.SetValue(badVer, (byte)99);
    msgType.GetField("Op")!.SetValue(badVer, Enum.Parse(opType, "Policy"));
    Check(!IsValid(RoundTrip(badVer).Packet), "unsupported version rejected");

    object noneMove = Activator.CreateInstance(msgType)!;
    msgType.GetField("Op")!.SetValue(noneMove, Enum.Parse(opType, "SubmitMove"));
    msgType.GetField("BattleId")!.SetValue(noneMove, 10UL);
    msgType.GetField("Move")!.SetValue(noneMove, MoveVal("None"));
    Check(!IsValid(RoundTrip(noneMove).Packet), "SubmitMove with Move=None rejected");

    object dupPlayers = Activator.CreateInstance(msgType)!;
    msgType.GetField("Op")!.SetValue(dupPlayers, Enum.Parse(opType, "RoundPrompt"));
    msgType.GetField("BattleId")!.SetValue(dupPlayers, 10UL);
    msgType.GetField("TotalContests")!.SetValue(dupPlayers, (byte)1);
    msgType.GetField("PlayerIds")!.SetValue(dupPlayers, new ulong[] { 42, 42 });
    Check(!IsValid(RoundTrip(dupPlayers).Packet), "RoundPrompt with duplicate PlayerIds rejected");

    object emptyCommit = Activator.CreateInstance(msgType)!;
    msgType.GetField("Op")!.SetValue(emptyCommit, Enum.Parse(opType, "Commit"));
    msgType.GetField("BattleId")!.SetValue(emptyCommit, 10UL);
    msgType.GetField("Fights")!.SetValue(emptyCommit, Array.CreateInstance(fightRecType, 0));
    Check(!IsValid(RoundTrip(emptyCommit).Packet), "Commit with zero fights rejected");

    // Boundary checks for RelicIndex (63 allowed, 64 rejected) and SubmitMove out-of-range fields
    object maxRelic = Activator.CreateInstance(msgType)!;
    msgType.GetField("Op")!.SetValue(maxRelic, Enum.Parse(opType, "RoundPrompt"));
    msgType.GetField("BattleId")!.SetValue(maxRelic, 11UL);
    msgType.GetField("TotalContests")!.SetValue(maxRelic, (byte)1);
    msgType.GetField("RelicIndex")!.SetValue(maxRelic, (byte)63);
    msgType.GetField("PlayerIds")!.SetValue(maxRelic, new ulong[] { 1, 2 });
    Check(IsValid(RoundTrip(maxRelic).Packet), "RoundPrompt with RelicIndex=63 accepted");

    object overRelic = Activator.CreateInstance(msgType)!;
    msgType.GetField("Op")!.SetValue(overRelic, Enum.Parse(opType, "RoundPrompt"));
    msgType.GetField("BattleId")!.SetValue(overRelic, 11UL);
    msgType.GetField("TotalContests")!.SetValue(overRelic, (byte)1);
    msgType.GetField("RelicIndex")!.SetValue(overRelic, (byte)64);
    msgType.GetField("PlayerIds")!.SetValue(overRelic, new ulong[] { 1, 2 });
    Check(!IsValid(RoundTrip(overRelic).Packet), "RoundPrompt with RelicIndex=64 rejected");

    object badRound = Activator.CreateInstance(msgType)!;
    msgType.GetField("Op")!.SetValue(badRound, Enum.Parse(opType, "SubmitMove"));
    msgType.GetField("BattleId")!.SetValue(badRound, 12UL);
    msgType.GetField("TreasureRound")!.SetValue(badRound, 17);
    msgType.GetField("Move")!.SetValue(badRound, MoveVal("Rock"));
    Check(!IsValid(RoundTrip(badRound).Packet), "SubmitMove with TreasureRound=17 rejected");

    object badContest = Activator.CreateInstance(msgType)!;
    msgType.GetField("Op")!.SetValue(badContest, Enum.Parse(opType, "SubmitMove"));
    msgType.GetField("BattleId")!.SetValue(badContest, 12UL);
    msgType.GetField("ContestIndex")!.SetValue(badContest, (byte)16);
    msgType.GetField("Move")!.SetValue(badContest, MoveVal("Rock"));
    Check(!IsValid(RoundTrip(badContest).Packet), "SubmitMove with ContestIndex=16 rejected");

    object badFightRound = Activator.CreateInstance(msgType)!;
    msgType.GetField("Op")!.SetValue(badFightRound, Enum.Parse(opType, "SubmitMove"));
    msgType.GetField("BattleId")!.SetValue(badFightRound, 12UL);
    msgType.GetField("FightRound")!.SetValue(badFightRound, (byte)24);
    msgType.GetField("Move")!.SetValue(badFightRound, MoveVal("Rock"));
    Check(!IsValid(RoundTrip(badFightRound).Packet), "SubmitMove with FightRound=24 rejected");
}

// 4. Verify STS2 RelicPickingFightMove parity & BuildGameFightResult integration against real sts2.dll
{
    var gameGetLosing = gameResultType.GetMethod("GetLosingMove", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
    var modGetLosing = rulesType.GetMethod("GetLosingMove", flags)!;
    var toGameInt = rulesType.GetMethod("ToGameMoveInt", flags)!;
    foreach (string a in new[] { "Rock", "Paper", "Scissors" })
    {
        Check((int)Enum.Parse(gameMoveType, a) == (int)toGameInt.Invoke(null, [MoveVal(a)])!,
            $"RelicPickingFightMove.{a} integer matches LanRelicRpsRules.ToGameMoveInt");
        foreach (string b in new[] { "Rock", "Paper", "Scissors" })
        {
            if (a == b) continue;
            string expected = gameGetLosing.Invoke(null, [Enum.Parse(gameMoveType, a), Enum.Parse(gameMoveType, b)])!.ToString()!;
            string actual = modGetLosing.Invoke(null, [MoveVal(a), MoveVal(b)])!.ToString()!;
            Check(expected == actual, $"GetLosingMove({a},{b}) matches sts2.dll ({expected})");
        }
    }

    // Construct real Player & RelicModel shells and run BuildGameFightResult
    object MakePlayer(ulong netId)
    {
        object p = RuntimeHelpers.GetUninitializedObject(playerType);
        playerType.GetField("<NetId>k__BackingField", flags)!.SetValue(p, netId);
        return p;
    }

    var playerListType = typeof(List<>).MakeGenericType(playerType);
    var voters = (IList)Activator.CreateInstance(playerListType)!;
    object p1 = MakePlayer(100UL);
    object p2 = MakePlayer(200UL);
    object p3 = MakePlayer(300UL);
    voters.Add(p1);
    voters.Add(p2);
    voters.Add(p3);

    Type concreteRelicType = game.GetTypes().First(t => !t.IsAbstract && relicModelType.IsAssignableFrom(t));
    object relic = RuntimeHelpers.GetUninitializedObject(concreteRelicType);
    object fightRec = MakeFight(2, [100UL, 200UL, 300UL], [
        MakeRound("Rock", "Paper", "Paper"),
        MakeRound("None", "Paper", "Scissors")
    ], 300UL);

    object result = syncType.GetMethod("BuildGameFightResult", flags)!.Invoke(null, [voters, relic, 2, fightRec])!;
    Check(gameResultType.GetField("type")!.GetValue(result)!.Equals(Enum.Parse(gameResultTypeEnum, "FoughtOver")),
        "BuildGameFightResult produces FoughtOver type");
    Check(ReferenceEquals(gameResultType.GetField("player")!.GetValue(result), p3),
        "BuildGameFightResult assigns exact winning Player instance");
    Check((int)gameResultType.GetField("relicIndex")!.GetValue(result)! == 2,
        "BuildGameFightResult preserves relicIndex");

    object fight = gameResultType.GetField("fight")!.GetValue(result)!;
    var rounds = (IList)fight.GetType().GetField("rounds")!.GetValue(fight)!;
    Check(rounds.Count == 2, "BuildGameFightResult preserves 2 rounds");
    var r2Moves = (IList)rounds[1]!.GetType().GetField("moves")!.GetValue(rounds[1])!;
    Check(r2Moves.Count == 3 && r2Moves[0] is null &&
          r2Moves[1]!.ToString() == "Paper" && r2Moves[2]!.ToString() == "Scissors",
        "BuildGameFightResult maps eliminated slot to null and active slots to RelicPickingFightMove");
}

// 5. Verify all static reflection handles in LanRelicRpsSync resolved cleanly against real sts2.dll!
foreach (string fieldName in new[]
{
    "RunStateField",
    "RngField",
    "CurrentRelicsField",
    "VotesField",
    "PredictedVoteField",
    "RoundsField",
    "CurrentRoundField",
    "VotesChangedField",
    "RelicsAwardedField",
    "LocalPlayerGetter",
    "AwardRelicsMethod",
    "EndRelicVotingMethod",
    "VoteForDummyPlayersMethod",
    "FlushBufferedVotesMethod"
})
{
    object? handle = syncType.GetField(fieldName, flags)!.GetValue(null);
    Check(handle is not null, $"LanRelicRpsSync.{fieldName} resolved against sts2.dll");
}

// 6. Verify LanRelicRpsSync.Install() and Reset() work cleanly & idempotently against real sts2.dll (headless-safe)!
syncType.GetMethod("Install", flags)!.Invoke(null, null);
syncType.GetMethod("Install", flags)!.Invoke(null, null);
Check((bool)syncType.GetField("_installed", flags)!.GetValue(null)!,
    "LanRelicRpsSync.Install() succeeds idempotently against real sts2.dll");
syncType.GetMethod("Reset", flags)!.Invoke(null, null);
Check(!(bool)syncType.GetProperty("IsAwaitingRps", flags)!.GetValue(null)!,
    "LanRelicRpsSync.Reset() runs cleanly headless without touching native Godot state");

// 7. Verify LanClientPolicies exposes RelicRpsFor cache lookup
var policiesType = mod.GetType("Sts2LanConnect.Scripts.LanClientPolicies", true)!;
Check(policiesType.GetMethod("RelicRpsFor", flags) is not null,
    "LanClientPolicies.RelicRpsFor is present for early host policy caching");

// 8. Verify bundled Twemoji COLR font validation and EasyTierOverlayFont hooks
var overlayFontType = mod.GetType("Sts2LanConnect.Scripts.EasyTierOverlayFont", true)!;
string emojiAsset = (string)overlayFontType.GetField("BundledEmojiAssetName", flags)!.GetValue(null)!;
Check(emojiAsset == "twemoji-colr.ttf", "EasyTierOverlayFont targets twemoji-colr.ttf");
var isValidFont = overlayFontType.GetMethod("IsValidOpenTypeFont", flags)!;
bool CallIsValidFont(byte[] b)
{
    var fn = (SpanCheck)Delegate.CreateDelegate(typeof(SpanCheck), isValidFont);
    return fn(b);
}
Check(!CallIsValidFont([]), "IsValidOpenTypeFont rejects empty buffer");
Check(!CallIsValidFont("NOT_A_FONT_HEADER"u8.ToArray()), "IsValidOpenTypeFont rejects bogus header");
Check(CallIsValidFont(new byte[] { 0x00, 0x01, 0x00, 0x00, 0, 1, 0, 0, 0, 0, 0, 0 }), "IsValidOpenTypeFont accepts TrueType header");
Check(CallIsValidFont("OTTO\0\x01\0\0\0\0\0\0"u8.ToArray()), "IsValidOpenTypeFont accepts OpenType CFF header");
string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
string bundledTtf = Path.Combine(repoRoot, "sts2-lan-connect", "assets", "sts2_lan_connect", emojiAsset);
Check(File.Exists(bundledTtf), "twemoji-colr.ttf exists in sts2-lan-connect/assets/sts2_lan_connect/");
byte[] ttfBytes = File.ReadAllBytes(bundledTtf);
Check(CallIsValidFont(ttfBytes) && ttfBytes.Length > 100_000,
    $"twemoji-colr.ttf passes IsValidOpenTypeFont ({ttfBytes.Length} bytes)");

delegate bool SpanCheck(ReadOnlySpan<byte> bytes);
