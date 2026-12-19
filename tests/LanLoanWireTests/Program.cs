using System.Collections;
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
const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;

void Check(bool pass, string name)
{
    if (!pass) throw new InvalidOperationException("FAIL: " + name);
    Console.WriteLine("PASS " + name);
}

// 1. LanLoanMessage wire serialization & validation tests
var msgType = mod.GetType("Sts2LanConnect.Scripts.LanLoanMessage", true)!;
var opType = mod.GetType("Sts2LanConnect.Scripts.LanLoanOp", true)!;
var writerType = game.GetType("MegaCrit.Sts2.Core.Multiplayer.Serialization.PacketWriter", true)!;
var readerType = game.GetType("MegaCrit.Sts2.Core.Multiplayer.Serialization.PacketReader", true)!;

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

foreach (string opName in new[] { "Policy", "Request", "Respond", "Commit", "Reject" })
{
    object pkt = Activator.CreateInstance(msgType, true)!;
    msgType.GetField("Op", flags)!.SetValue(pkt, Enum.Parse(opType, opName));
    msgType.GetField("RequestId", flags)!.SetValue(pkt, 123456789UL);
    msgType.GetField("BorrowerNetId", flags)!.SetValue(pkt, 200UL);
    msgType.GetField("LenderNetId", flags)!.SetValue(pkt, 100UL);
    msgType.GetField("Amount", flags)!.SetValue(pkt, 350);
    msgType.GetField("TaxTotal", flags)!.SetValue(pkt, 20);
    msgType.GetField("Flags", flags)!.SetValue(pkt, (byte)3);
    msgType.GetField("Reason", flags)!.SetValue(pkt, "测试原因");

    var (decoded, _) = RoundTrip(pkt);
    Check(IsValid(decoded), $"wire round-trip valid for Op={opName}");
    Check(msgType.GetField("Op", flags)!.GetValue(decoded)!.ToString() == opName, $"Op preserved ({opName})");
    Check((ulong)msgType.GetField("RequestId", flags)!.GetValue(decoded)! == 123456789UL, $"RequestId preserved ({opName})");
    Check((int)msgType.GetField("Amount", flags)!.GetValue(decoded)! == 350, $"Amount preserved ({opName})");
    Check((int)msgType.GetField("TaxTotal", flags)!.GetValue(decoded)! == 20, $"TaxTotal preserved ({opName})");
    Check((string)msgType.GetField("Reason", flags)!.GetValue(decoded)! == "测试原因", $"Reason preserved ({opName})");
}

// Malformed / boundary packets
{
    object badVersion = Activator.CreateInstance(msgType, true)!;
    msgType.GetField("Version", flags)!.SetValue(badVersion, (byte)99);
    msgType.GetField("Op", flags)!.SetValue(badVersion, Enum.Parse(opType, "Commit"));
    Check(!IsValid(RoundTrip(badVersion).Packet), "unsupported protocol version rejected");

    object badAmount = Activator.CreateInstance(msgType, true)!;
    msgType.GetField("Op", flags)!.SetValue(badAmount, Enum.Parse(opType, "Request"));
    msgType.GetField("Amount", flags)!.SetValue(badAmount, 100_000);
    Check(!IsValid(RoundTrip(badAmount).Packet), "over-cap amount rejected on wire");

    object badTax = Activator.CreateInstance(msgType, true)!;
    msgType.GetField("Op", flags)!.SetValue(badTax, Enum.Parse(opType, "Commit"));
    msgType.GetField("Amount", flags)!.SetValue(badTax, 100);
    msgType.GetField("TaxTotal", flags)!.SetValue(badTax, 5001);
    Check(!IsValid(RoundTrip(badTax).Packet), "over-cap TaxTotal rejected on wire");

    object negTax = Activator.CreateInstance(msgType, true)!;
    msgType.GetField("Op", flags)!.SetValue(negTax, Enum.Parse(opType, "Commit"));
    msgType.GetField("Amount", flags)!.SetValue(negTax, 100);
    msgType.GetField("TaxTotal", flags)!.SetValue(negTax, -10);
    Check(!IsValid(RoundTrip(negTax).Packet), "negative TaxTotal rejected on wire");

    object longReason = Activator.CreateInstance(msgType, true)!;
    msgType.GetField("Op", flags)!.SetValue(longReason, Enum.Parse(opType, "Reject"));
    msgType.GetField("Reason", flags)!.SetValue(longReason, new string('A', 300));
    var (decodedLong, _) = RoundTrip(longReason);
    Check(IsValid(decodedLong) && ((string)msgType.GetField("Reason", flags)!.GetValue(decodedLong)!).Length == 128,
        "oversized reason capped to 128 chars");

    object validPkt = Activator.CreateInstance(msgType, true)!;
    msgType.GetField("Op", flags)!.SetValue(validPkt, Enum.Parse(opType, "Commit"));
    Check(!IsValid(RoundTrip(validPkt, truncateBytes: 4).Packet), "truncated packet rejected");
}

// 2. LanTaxCurseCard startup-order safety, ModelDb registration, keywords, cloning & serialization round-trip
var modelDb = game.GetType("MegaCrit.Sts2.Core.Models.ModelDb", true)!;
var cardModelType = game.GetType("MegaCrit.Sts2.Core.Models.CardModel", true)!;
var savedPropAttrType = game.GetType("MegaCrit.Sts2.Core.Saves.Runs.SavedPropertyAttribute", true)!;
var taxCardType = mod.GetType("Sts2LanConnect.Scripts.LanTaxCurseCard", true)!;
var staticFlags = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static;

// 2a. Simulate real STS2 startup order: Entry.Init calls LanTaxCurseCard.Install() during
// ExecuteVeryEarly BEFORE OneTimeInitialization.ExecuteEssential calls ModelDb.Init.
// Early Install/EnsureRegistered must NOT pre-inject into ModelDb or ModelDb.Init will throw DuplicateModelException.
taxCardType.GetMethod("Install", staticFlags)!.Invoke(null, null);
bool registeredEarly = (bool)taxCardType.GetMethod("EnsureRegistered", staticFlags)!.Invoke(null, null)!;
Check(!registeredEarly, "EnsureRegistered returns false before ModelDb.Init");
bool containsBeforeInit = (bool)modelDb.GetMethod("Contains", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, [taxCardType])!;
Check(!containsBeforeInit, "LanTaxCurseCard is not pre-injected before ModelDb.Init");

modelDb.GetMethod("Init", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, [new[] { taxCardType }]);
bool contains = (bool)modelDb.GetMethod("Contains", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, [taxCardType])!;
Check(contains, "ModelDb.Init registers LanTaxCurseCard without DuplicateModelException");
bool registeredAfterInit = (bool)taxCardType.GetMethod("EnsureRegistered", staticFlags)!.Invoke(null, null)!;
Check(registeredAfterInit, "EnsureRegistered returns true after ModelDb.Init");

object canonical = modelDb.GetMethod("Card", BindingFlags.Public | BindingFlags.Static)!.MakeGenericMethod(taxCardType).Invoke(null, null)!;
object card = cardModelType.GetMethod("ToMutable")!.Invoke(canonical, null)!;
var keywords = ((IEnumerable)taxCardType.GetProperty("CanonicalKeywords")!.GetValue(card)!).Cast<object>().Select(k => k.ToString()).ToHashSet();
Check(keywords.Contains("Unplayable") && keywords.Contains("Eternal"), "LanTaxCurseCard has Unplayable + Eternal keywords");
Check(!(bool)taxCardType.GetProperty("IsRemovable")!.GetValue(card)!, "LanTaxCurseCard is not removable at shops/events");
Check((bool)taxCardType.GetProperty("HasTurnEndInHandEffect")!.GetValue(card)!, "LanTaxCurseCard has turn-end-in-hand effect");
Check(!(bool)taxCardType.GetProperty("CanBeGeneratedInCombat")!.GetValue(card)!, "LanTaxCurseCard cannot be generated in combat");
Check(!(bool)taxCardType.GetProperty("CanBeGeneratedByModifiers")!.GetValue(card)!, "LanTaxCurseCard cannot be generated by modifiers");

var remProp = taxCardType.GetProperty("RemainingTax")!;
remProp.SetValue(card, -5);
Check((int)remProp.GetValue(card)! == 0, "RemainingTax clamps negative values to 0");

remProp.SetValue(card, 30);
object cloned = cardModelType.GetMethod("MutableClone", flags)!.Invoke(card, null)!;
Check((int)remProp.GetValue(cloned)! == 30, "MutableClone preserves RemainingTax");

object? savedAttr = remProp.GetCustomAttribute(savedPropAttrType);
Check(savedAttr != null && savedAttr.GetType().GetProperty("defaultBehaviour")?.GetValue(savedAttr)?.ToString() != "Never",
    "RemainingTax is annotated with SavedPropertyAttribute for save/load & Quick SL persistence");

// 2b. Verify fallback injection when ModelDb is already initialized with base cards (Debt) but lacks LanTaxCurseCard
modelDb.GetMethod("ResetForTest", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null);
var debtCardType = game.GetType("MegaCrit.Sts2.Core.Models.Cards.Debt", true)!;
modelDb.GetMethod("Init", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, [new[] { debtCardType }]);
Check(!(bool)modelDb.GetMethod("Contains", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, [taxCardType])!,
    "after ResetForTest + base Init, LanTaxCurseCard is absent");
bool fallbackRegistered = (bool)taxCardType.GetMethod("EnsureRegistered", staticFlags)!.Invoke(null, null)!;
Check(fallbackRegistered && (bool)modelDb.GetMethod("Contains", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, [taxCardType])!,
    "EnsureRegistered fallback injects LanTaxCurseCard once ModelDb is initialized");
