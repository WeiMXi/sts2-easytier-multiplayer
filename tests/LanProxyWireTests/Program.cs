using System.Reflection;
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

var msgType = mod.GetType("Sts2LanConnect.Scripts.LanProxyMessage", true)!;
var opType = mod.GetType("Sts2LanConnect.Scripts.LanProxyOp", true)!;
var syncType = mod.GetType("Sts2LanConnect.Scripts.LanProxySync", true)!;
var writerType = game.GetType("MegaCrit.Sts2.Core.Multiplayer.Serialization.PacketWriter", true)!;
var readerType = game.GetType("MegaCrit.Sts2.Core.Multiplayer.Serialization.PacketReader", true)!;
var netChoiceType = game.GetType("MegaCrit.Sts2.Core.Entities.Multiplayer.NetPlayerChoiceResult", true)!;
var choiceTypeEnum = game.GetType("MegaCrit.Sts2.Core.Entities.Models.PlayerChoiceType", true)!;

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

// 1. Verify ShouldBroadcast is false (clients cannot relay host proxy actions to other peers).
var probeMsg = Activator.CreateInstance(msgType)!;
Check((bool)msgType.GetProperty("ShouldBroadcast")!.GetValue(probeMsg)! == false,
    "LanProxyMessage.ShouldBroadcast is false for host-only authority");

// 2. Round-trip all standard ops.
foreach (string opName in new[] { "Policy", "SetTakeover", "ReclaimControl", "ProxyEventOption", "ProxyRestSiteOption" })
{
    object m = Activator.CreateInstance(msgType)!;
    msgType.GetField("Op")!.SetValue(m, Enum.Parse(opType, opName));
    msgType.GetField("TargetPlayerId")!.SetValue(m, opName == "Policy" ? 0UL : 202UL);
    msgType.GetField("OptionIndex")!.SetValue(m, opName == "ProxyRestSiteOption" ? 1 : 2);
    msgType.GetField("PageIndex")!.SetValue(m, 3U);
    msgType.GetField("Flags")!.SetValue(m, (byte)1);
    var (decoded, size) = RoundTrip(m);
    Check(IsValid(decoded), $"wire round-trip valid for Op={opName}");
    Check(msgType.GetField("Op")!.GetValue(decoded)!.ToString() == opName, $"Op preserved ({opName})");
    Check((int)msgType.GetField("OptionIndex")!.GetValue(decoded)! == (int)msgType.GetField("OptionIndex")!.GetValue(m)!, $"OptionIndex preserved ({opName})");
    Check((uint)msgType.GetField("PageIndex")!.GetValue(decoded)! == 3U, $"PageIndex preserved ({opName})");
    // Truncated packet must fail closed.
    var (trunc, _) = RoundTrip(m, Math.Max(0, size - 2));
    Check(!IsValid(trunc), $"truncated packet rejected for Op={opName}");
}

// 3. Round-trip ProxyChoice with NetPlayerChoiceResult.
{
    object choice = Activator.CreateInstance(netChoiceType)!;
    netChoiceType.GetField("type")!.SetValue(choice, Enum.Parse(choiceTypeEnum, "Index"));
    netChoiceType.GetField("indexes")!.SetValue(choice, new List<int> { 0, 2 });
    object m = Activator.CreateInstance(msgType)!;
    msgType.GetField("Op")!.SetValue(m, Enum.Parse(opType, "ProxyChoice"));
    msgType.GetField("TargetPlayerId")!.SetValue(m, 303UL);
    msgType.GetField("ChoiceId")!.SetValue(m, 7U);
    msgType.GetField("HasChoiceResult")!.SetValue(m, true);
    msgType.GetField("ChoiceResult")!.SetValue(m, choice);
    var (decoded, size) = RoundTrip(m);
    Check(IsValid(decoded) && (bool)msgType.GetField("HasChoiceResult")!.GetValue(decoded)! &&
          (uint)msgType.GetField("ChoiceId")!.GetValue(decoded)! == 7U,
        "ProxyChoice round-trips NetPlayerChoiceResult cleanly");
    var (trunc, _) = RoundTrip(m, Math.Max(0, size - 2));
    Check(!IsValid(trunc), "truncated ProxyChoice rejected");

    // Also round-trip empty Index list (skipped FromChooseACardScreen / FromSimpleGrid).
    object skipChoice = Activator.CreateInstance(netChoiceType)!;
    netChoiceType.GetField("type")!.SetValue(skipChoice, Enum.Parse(choiceTypeEnum, "Index"));
    netChoiceType.GetField("indexes")!.SetValue(skipChoice, new List<int>());
    object mSkip = Activator.CreateInstance(msgType)!;
    msgType.GetField("Op")!.SetValue(mSkip, Enum.Parse(opType, "ProxyChoice"));
    msgType.GetField("TargetPlayerId")!.SetValue(mSkip, 303UL);
    msgType.GetField("ChoiceId")!.SetValue(mSkip, 8U);
    msgType.GetField("HasChoiceResult")!.SetValue(mSkip, true);
    msgType.GetField("ChoiceResult")!.SetValue(mSkip, skipChoice);
    Check(IsValid(RoundTrip(mSkip).Packet), "ProxyChoice round-trips empty Index skip choice cleanly");
}

// 4. Reject invalid version, zero target on non-policy op, out-of-range OptionIndex, ProxyChoice without payload.
{
    object badVer = Activator.CreateInstance(msgType)!;
    msgType.GetField("Version")!.SetValue(badVer, (byte)99);
    msgType.GetField("Op")!.SetValue(badVer, Enum.Parse(opType, "Policy"));
    Check(!IsValid(RoundTrip(badVer).Packet), "unsupported proxy protocol version rejected");

    object zeroTarget = Activator.CreateInstance(msgType)!;
    msgType.GetField("Op")!.SetValue(zeroTarget, Enum.Parse(opType, "SetTakeover"));
    msgType.GetField("TargetPlayerId")!.SetValue(zeroTarget, 0UL);
    Check(!IsValid(RoundTrip(zeroTarget).Packet), "SetTakeover with zero TargetPlayerId rejected");

    object overIndex = Activator.CreateInstance(msgType)!;
    msgType.GetField("Op")!.SetValue(overIndex, Enum.Parse(opType, "ProxyEventOption"));
    msgType.GetField("TargetPlayerId")!.SetValue(overIndex, 200UL);
    msgType.GetField("OptionIndex")!.SetValue(overIndex, 999);
    Check(!IsValid(RoundTrip(overIndex).Packet), "over-cap OptionIndex rejected");

    object missingChoice = Activator.CreateInstance(msgType)!;
    msgType.GetField("Op")!.SetValue(missingChoice, Enum.Parse(opType, "ProxyChoice"));
    msgType.GetField("TargetPlayerId")!.SetValue(missingChoice, 200UL);
    msgType.GetField("HasChoiceResult")!.SetValue(missingChoice, false);
    Check(!IsValid(RoundTrip(missingChoice).Packet), "ProxyChoice without NetPlayerChoiceResult rejected");
}

// 5. Verify all static reflection handles in LanProxySync resolved cleanly against real sts2.dll!
foreach (string fieldName in new[]
{
    "EnqueueActionMethod",
    "OnReceivePlayerChoiceMethod",
    "ChooseOptionForEventMethod",
    "PlayerVotedForSharedOptionMethod",
    "EventPageIndexField",
    "RestChooseOptionMethod",
    "RestSkippedMethod",
    "TreasureRoundField",
    "HandSelectionTcsField"
})
{
    object? handle = syncType.GetField(fieldName, flags)!.GetValue(null);
    Check(handle is not null, $"LanProxySync.{fieldName} resolved against sts2.dll");
}
