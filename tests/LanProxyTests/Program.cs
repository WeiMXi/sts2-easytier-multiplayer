using Sts2LanConnect.Scripts;

void Check(bool ok, string name)
{
    if (!ok) throw new InvalidOperationException("FAIL: " + name);
    Console.WriteLine("PASS " + name);
}

var book = new LanProxyBook();
Check(!book.Policy.Enabled, "proxy policy starts disabled by default");
Check(!book.SetTakeover(200, true), "cannot activate takeover while feature disabled");
Check(!LanProxyBook.CanHostControl(false, true, 100, 200), "CanHostControl rejects when disabled");
Check(!LanProxyBook.CanHostControl(true, false, 100, 200), "CanHostControl rejects non-host");
Check(!LanProxyBook.CanHostControl(true, true, 100, 100), "CanHostControl rejects self target");
Check(!LanProxyBook.CanHostControl(true, true, 100, 0), "CanHostControl rejects zero target");
Check(LanProxyBook.CanHostControl(true, true, 100, 200), "CanHostControl accepts enabled host targeting teammate");

Check(book.SetPolicy(new LanProxyPolicy(true)), "enabling policy updates book");
Check(!book.SetPolicy(new LanProxyPolicy(true)), "idempotent policy set returns false");
Check(book.SetTakeover(200, true) && book.IsTakenOver(200), "takeover activates for teammate");
Check(!book.SetTakeover(200, true), "duplicate takeover is idempotent");
var takenIds = new List<ulong> { 999UL };
Check(book.SetTakeover(300, true), "second teammate takeover");
book.CopyTakeovers(takenIds);
Check(takenIds.Order().SequenceEqual([200UL, 300UL]),
    "multiple teammates can be taken over independently");

// Reclaiming / clearing one teammate leaves the other intact.
Check(book.ClearPlayer(200) && !book.IsTakenOver(200) && book.IsTakenOver(300),
    "clearing one player preserves other taken-over players");

var transitions = new List<bool>();
bool Publish(ulong id, bool active) { transitions.Add(active); return true; }
bool Decline(out string error) { error = "queue unavailable"; return false; }
Check(!book.TryWithTakeover(200, Publish, Decline, out var reason) && reason == "queue unavailable" &&
    !book.IsTakenOver(200) && transitions.SequenceEqual([true, false]), "failed action releases its temporary takeover");
transitions.Clear();
Check(!book.TryWithTakeover(300, Publish, Decline, out _) && book.IsTakenOver(300) && transitions.Count == 0,
    "failed action preserves a prior takeover");
Check(!book.TryWithTakeover(200, (_, _) => false, (out string _) => throw new Exception("unexpected action"), out _) &&
    !book.IsTakenOver(200), "failed takeover broadcast stops submission");
try { book.TryWithTakeover(200, Publish, (out string _) => throw new InvalidOperationException("queue"), out _); }
catch (InvalidOperationException e) when (e.Message == "queue") { }
Check(!book.IsTakenOver(200) && transitions.SequenceEqual([true, false]), "exception also releases temporary takeover");

// Disabling policy clears all active takeovers.
Check(book.SetPolicy(new LanProxyPolicy(false)), "disable policy");
book.CopyTakeovers(takenIds);
Check(!book.IsTakenOver(300) && takenIds.Count == 0,
    "disabling policy clears all takeovers");

// Generation bumps on reset and notices stay bounded.
ulong genBefore = book.Generation;
for (int i = 0; i < LanProxyBook.MaxNotices + 5; i++)
    book.AddNotice($"notice {i}");
Check(book.SnapshotNotices().Count == LanProxyBook.MaxNotices, "notice buffer is bounded to MaxNotices");
book.Reset();
Check(book.Generation == genBefore + 1 && book.SnapshotNotices().Count == 0, "reset bumps generation and clears notices");

// Pending choice validation (min/max/skip/duplicate/bounds).
Check(LanProxyBook.EffectiveMaxSelect(0, 0) == 1 && LanProxyBook.EffectiveMaxSelect(2, 1) == 2 && LanProxyBook.EffectiveMaxSelect(1, 3) == 3,
    "EffectiveMaxSelect enforces lower bound of 1 and >= minSelect");
Check(LanProxyBook.CanSelectAdditionalChoice(0, 1, 2) && LanProxyBook.CanSelectAdditionalChoice(1, 1, 2) && !LanProxyBook.CanSelectAdditionalChoice(2, 1, 2),
    "CanSelectAdditionalChoice enforces effective MaxSelect cap");
Check(LanProxyBook.ValidateChoiceSelection(3, 1, 1, false, [1], out _), "single required choice accepted");
Check(!LanProxyBook.ValidateChoiceSelection(3, 1, 1, false, [], out _), "empty selection rejected when not skippable");
Check(LanProxyBook.ValidateChoiceSelection(3, 1, 1, true, [], out _), "empty selection accepted when skippable");
Check(!LanProxyBook.ValidateChoiceSelection(4, 2, 3, true, [0], out _), "under-min non-empty selection rejected even when skippable");
Check(LanProxyBook.ValidateChoiceSelection(1, 2, 2, false, [0], out _), "selection capped by candidate count when fewer than minSelect");
Check(!LanProxyBook.ValidateChoiceSelection(4, 1, 2, false, [0, 1, 2], out _), "over-max selection rejected");
Check(!LanProxyBook.ValidateChoiceSelection(4, 1, 2, false, [1, 1], out _), "duplicate selection rejected");
Check(!LanProxyBook.ValidateChoiceSelection(4, 1, 2, false, [4], out _), "out-of-range selection rejected");
Check(!LanProxyBook.ValidateChoiceSelection(4, 1, 2, false, [-1], out _), "negative selection rejected");
Check(!LanProxyBook.ValidateChoiceSelection(-1, 1, 1, false, [], out _), "negative candidate count rejected");

// Reclaim rollback prevents local/host split-brain when send fails.
{
    var reclaimBook = new LanProxyBook();
    reclaimBook.SetPolicy(new LanProxyPolicy(true));
    reclaimBook.SetTakeover(200, true);
    bool sendCalled = false;
    Check(!reclaimBook.TryReclaimLocal(999, () => sendCalled = true) && !sendCalled,
        "TryReclaimLocal no-ops for player not under takeover");

    bool threw = false;
    try
    {
        reclaimBook.TryReclaimLocal(200, () => throw new IOException("simulated send error"));
    }
    catch (IOException)
    {
        threw = true;
    }
    Check(threw && reclaimBook.IsTakenOver(200),
        "TryReclaimLocal rolls back local takeover when ReclaimControl send fails");

    bool sentOk = false;
    Check(reclaimBook.TryReclaimLocal(200, () => sentOk = true) && sentOk && !reclaimBook.IsTakenOver(200),
        "TryReclaimLocal clears local takeover when ReclaimControl send succeeds");
}

// Wire validation on LanProxyMessage: negative OptionIndex rejection + skip sentinel rules.
{
    static LanProxyMessage RoundTrip(LanProxyMessage msg, int? truncateBytes = null)
    {
        var writer = new MegaCrit.Sts2.Core.Multiplayer.Serialization.PacketWriter();
        msg.Serialize(writer);
        byte[] bytes = writer.ToArray();
        if (truncateBytes is int len) bytes = bytes[..Math.Min(len, bytes.Length)];
        var reader = new MegaCrit.Sts2.Core.Multiplayer.Serialization.PacketReader(bytes);
        var decoded = new LanProxyMessage();
        decoded.Deserialize(reader);
        return decoded;
    }

    var negEvent = new LanProxyMessage { Op = LanProxyOp.ProxyEventOption, TargetPlayerId = 200, OptionIndex = -1, Flags = LanProxyMessage.FlagPrimary };
    Check(!RoundTrip(negEvent).Valid, "ProxyEventOption rejects negative OptionIndex (-1)");

    var negEventDeep = new LanProxyMessage { Op = LanProxyOp.ProxyEventOption, TargetPlayerId = 200, OptionIndex = -42 };
    Check(!RoundTrip(negEventDeep).Valid, "ProxyEventOption rejects deep negative OptionIndex");

    var validEvent = new LanProxyMessage { Op = LanProxyOp.ProxyEventOption, TargetPlayerId = 200, OptionIndex = 0, Flags = LanProxyMessage.FlagPrimary };
    Check(RoundTrip(validEvent).Valid, "ProxyEventOption accepts OptionIndex 0");

    var maxEvent = new LanProxyMessage { Op = LanProxyOp.ProxyEventOption, TargetPlayerId = 200, OptionIndex = LanProxyBook.MaxOptionIndex };
    Check(RoundTrip(maxEvent).Valid, "ProxyEventOption accepts MaxOptionIndex");

    var overEvent = new LanProxyMessage { Op = LanProxyOp.ProxyEventOption, TargetPlayerId = 200, OptionIndex = LanProxyBook.MaxOptionIndex + 1 };
    Check(!RoundTrip(overEvent).Valid, "ProxyEventOption rejects OptionIndex above MaxOptionIndex");

    var negNonSkipRest = new LanProxyMessage { Op = LanProxyOp.ProxyRestSiteOption, TargetPlayerId = 200, OptionIndex = -1, Flags = 0 };
    Check(!RoundTrip(negNonSkipRest).Valid, "ProxyRestSiteOption without skip flag rejects negative OptionIndex");

    var validSkipRest = new LanProxyMessage { Op = LanProxyOp.ProxyRestSiteOption, TargetPlayerId = 200, OptionIndex = -1, Flags = LanProxyMessage.FlagPrimary };
    Check(RoundTrip(validSkipRest) is { Valid: true, OptionIndex: -1 }, "ProxyRestSiteOption with skip flag accepts -1 sentinel");

    var validSkipRestNonNeg = new LanProxyMessage { Op = LanProxyOp.ProxyRestSiteOption, TargetPlayerId = 200, OptionIndex = 1, Flags = LanProxyMessage.FlagPrimary };
    Check(RoundTrip(validSkipRestNonNeg) is { Valid: true, OptionIndex: 1 }, "ProxyRestSiteOption with skip flag accepts non-negative index");

    var badSkipRest = new LanProxyMessage { Op = LanProxyOp.ProxyRestSiteOption, TargetPlayerId = 200, OptionIndex = -2, Flags = LanProxyMessage.FlagPrimary };
    Check(!RoundTrip(badSkipRest).Valid, "ProxyRestSiteOption with skip flag rejects OptionIndex < -1");

    var negTakeover = new LanProxyMessage { Op = LanProxyOp.SetTakeover, TargetPlayerId = 200, OptionIndex = -1 };
    Check(!RoundTrip(negTakeover).Valid, "non-RestSite op rejects negative OptionIndex");

    var validChoice = new LanProxyMessage
    {
        Op = LanProxyOp.ProxyChoice, TargetPlayerId = 200, ChoiceId = 5, HasChoiceResult = true,
        ChoiceResult = new MegaCrit.Sts2.Core.Entities.Multiplayer.NetPlayerChoiceResult { Payload = 77 }
    };
    Check(RoundTrip(validChoice) is { Valid: true, HasChoiceResult: true, ChoiceId: 5, ChoiceResult.Payload: 77 },
        "ProxyChoice round-trips payload cleanly");
    Check(!RoundTrip(validChoice, truncateBytes: 5).Valid, "truncated LanProxyMessage fails closed");
}

// Chat input history: trim, consecutive dedup, Up/Down bounds, draft preservation, capacity bound.
{
    var hist = new LanChatInputHistory();
    Check(!hist.TryMoveUp("draft", out string text) && text == "draft", "Up on empty history returns false without altering draft");
    Check(!hist.TryMoveDown("draft", out text) && text == "draft", "Down at idle returns false without altering draft");

    hist.Record("   ");
    hist.Record("");
    Check(hist.Count == 0, "blank and whitespace-only messages are not recorded");

    hist.Record("  hello world  ");
    Check(hist.Count == 1 && hist.Entries[0] == "hello world", "Record trims leading and trailing whitespace");

    hist.Record("hello world ");
    Check(hist.Count == 1, "Record deduplicates consecutive identical trimmed entries");

    hist.Record("second");
    hist.Record("hello world");
    Check(hist.Count == 3 && hist.Entries[2] == "hello world", "non-consecutive repeated message is kept");

    Check(hist.TryMoveUp("typing now", out text) && text == "hello world", "first Up captures draft and returns newest entry");
    Check(hist.TryMoveUp(text, out text) && text == "second", "second Up walks backward");
    Check(hist.TryMoveUp(text, out text) && text == "hello world", "third Up reaches oldest entry");
    Check(hist.TryMoveUp(text, out text) && text == "hello world" && hist.CurrentIndex == 0, "Up at oldest entry clamps at index 0");

    Check(hist.TryMoveDown(text, out text) && text == "second", "Down walks forward");
    Check(hist.TryMoveDown(text, out text) && text == "hello world", "Down reaches newest");
    Check(hist.TryMoveDown(text, out text) && text == "typing now" && hist.CurrentIndex == -1, "Down past newest restores saved draft");
    Check(!hist.TryMoveDown(text, out text) && text == "typing now", "subsequent Down at draft returns false");

    // Capacity cap + reset on Record while navigating.
    Check(hist.TryMoveUp("unsent", out _), "Up before capacity flood enters browsing mode");
    for (int i = 0; i < LanChatInputHistory.MaxEntries + 12; i++)
        hist.Record($"msg-{i}");
    Check(hist.Count == LanChatInputHistory.MaxEntries && hist.CurrentIndex == -1 && hist.Entries[0] == "msg-12" && hist.Entries[^1] == $"msg-{LanChatInputHistory.MaxEntries + 11}",
        "history caps at MaxEntries, evicts oldest, and resets browsing index");
}

// Clipboard import classification: empty vs comments vs invalid vs duplicates vs caps vs imported.
{
    static bool ParseTestEndpoint(string raw, out string endpoint, out string key)
    {
        endpoint = raw.Trim();
        if (endpoint.StartsWith("tcp://", StringComparison.OrdinalIgnoreCase) && endpoint.Length > 6)
        {
            key = endpoint.ToLowerInvariant();
            return true;
        }
        key = string.Empty;
        return false;
    }

    string[] builtIns = ["tcp://builtin-1:11010", "tcp://builtin-2:11010"];
    var custom = new List<string>();
    var enabled = new HashSet<string>(StringComparer.Ordinal) { "tcp://builtin-1:11010" };

    var emptyRes = EasyTierClipboardImport.Apply("   \r\n  ", builtIns, custom, enabled, 3, 3, ParseTestEndpoint);
    Check(emptyRes.Kind == ClipboardImportKind.Empty && emptyRes.Seen == 0 &&
          EasyTierClipboardImport.FormatStatus(emptyRes, 3).Contains("剪贴板为空"),
        "blank clipboard classified as Empty");

    var commentRes = EasyTierClipboardImport.Apply("# heading, with comma\n# tcp://ignored:11010; another", builtIns, custom, enabled, 3, 3, ParseTestEndpoint);
    Check(commentRes.Kind == ClipboardImportKind.Empty && commentRes.Seen == 0 &&
          EasyTierClipboardImport.FormatStatus(commentRes, 3).Contains("剪贴板为空"),
        "comment-only clipboard classified as Empty");

    var invalidRes = EasyTierClipboardImport.Apply("http://bad\nnot-a-relay", builtIns, custom, enabled, 3, 3, ParseTestEndpoint);
    Check(invalidRes.Kind == ClipboardImportKind.InvalidOnly && invalidRes.Seen == 2 && invalidRes.Invalid == 2 &&
          EasyTierClipboardImport.FormatStatus(invalidRes, 3).Contains("跳过 2 项"),
        "invalid-only clipboard classified as InvalidOnly");

    var dupRes = EasyTierClipboardImport.Apply("TCP://BUILTIN-1:11010", builtIns, custom, enabled, 3, 3, ParseTestEndpoint);
    Check(dupRes.Kind == ClipboardImportKind.AlreadyCheckedOrFull && dupRes.AlreadyChecked == 1 && dupRes.Added == 0 && dupRes.Checked == 0,
        "already-checked built-in classified as AlreadyCheckedOrFull");

    var importRes = EasyTierClipboardImport.Apply("# relay list\ntcp://builtin-2:11010, tcp://custom-a:11010; bad-item", builtIns, custom, enabled, 2, 3, ParseTestEndpoint);
    Check(importRes.Kind == ClipboardImportKind.Imported && importRes.Added == 1 && importRes.Checked == 2 && importRes.Invalid == 1 &&
          custom.Count == 1 && enabled.Count == 3,
        "mixed import adds new custom, checks built-in + custom, counts invalid");

    // Enabled cap reached (enabled.Count == 3 == maxEnabled), custom still has 1 slot left.
    var capEnabledRes = EasyTierClipboardImport.Apply("tcp://custom-b:11010", builtIns, custom, enabled, 2, 3, ParseTestEndpoint);
    Check(capEnabledRes.Kind == ClipboardImportKind.Imported && capEnabledRes.Added == 1 && capEnabledRes.Checked == 0 && capEnabledRes.EnabledCapSkipped == 1 &&
          custom.Count == 2 && enabled.Count == 3,
        "import respects MaxEnabled cap while still adding custom node");

    // Custom cap reached (custom.Count == 2 == maxCustom).
    var capCustomRes = EasyTierClipboardImport.Apply("tcp://custom-c:11010", builtIns, custom, enabled, 2, 3, ParseTestEndpoint);
    Check(capCustomRes.Kind == ClipboardImportKind.CustomCapReached && capCustomRes.CustomCapSkipped == 1 && custom.Count == 2 &&
          EasyTierClipboardImport.FormatStatus(capCustomRes, 2).Contains("最多 2 个"),
        "import classifies full custom list as CustomCapReached");
}

// Progress overlay bounded fault recovery: 2s cooldown, 4 faults recover on healthy tick, 5th latches disabled.
{
    var guard = new ProgressOverlayFaultGuard();
    Check(guard.CanRun(1_000) && !guard.IsDisabled && guard.ConsecutiveFaults == 0, "fault guard starts healthy");

    long t = 1_000;
    for (int fault = 1; fault <= 4; fault++)
    {
        bool latched = guard.RecordFault(t);
        Check(!latched && !guard.IsDisabled && guard.ConsecutiveFaults == fault, $"fault {fault}/4 does not permanently disable overlay");
        Check(!guard.CanRun(t + ProgressOverlayFaultGuard.CooldownMs - 1), $"fault {fault} enforces 2s cooldown");
        t += ProgressOverlayFaultGuard.CooldownMs;
        Check(guard.CanRun(t), $"fault {fault} retries after 2s cooldown");
    }

    guard.RecordHealthy();
    Check(guard.ConsecutiveFaults == 0 && !guard.IsDisabled && guard.CanRun(t),
        "healthy tick after 4 consecutive faults resets fault counter");

    for (int fault = 1; fault <= 4; fault++)
    {
        Check(!guard.RecordFault(t) && !guard.IsDisabled, $"post-recovery fault {fault}/4 remains recoverable");
        t += ProgressOverlayFaultGuard.CooldownMs;
    }

    Check(guard.RecordFault(t) && guard.IsDisabled && !guard.CanRun(long.MaxValue),
        "5th consecutive fault permanently latches overlay disabled");
}

namespace MegaCrit.Sts2.Core.Logging
{
    public enum LogLevel { Debug, Info, Warn, Error }
}

namespace MegaCrit.Sts2.Core.Multiplayer.Transport
{
    public enum NetTransferMode { Reliable, Unreliable }
}

namespace MegaCrit.Sts2.Core.Multiplayer.Serialization
{
    public interface INetMessage
    {
        bool ShouldBroadcast { get; }
        bool ShouldBuffer { get; }
        MegaCrit.Sts2.Core.Multiplayer.Transport.NetTransferMode Mode { get; }
        MegaCrit.Sts2.Core.Logging.LogLevel LogLevel { get; }
        void Serialize(PacketWriter writer);
        void Deserialize(PacketReader reader);
    }

    public sealed class PacketWriter
    {
        private readonly MemoryStream _ms = new();
        private readonly BinaryWriter _bw;
        public PacketWriter() => _bw = new BinaryWriter(_ms);
        public void WriteByte(byte v) => _bw.Write(v);
        public void WriteInt(int v) => _bw.Write(v);
        public void WriteUInt(uint v) => _bw.Write(v);
        public void WriteULong(ulong v) => _bw.Write(v);
        public byte[] ToArray() { _bw.Flush(); return _ms.ToArray(); }
    }

    public sealed class PacketReader
    {
        private readonly BinaryReader _br;
        public PacketReader(byte[] data) => _br = new BinaryReader(new MemoryStream(data));
        public byte ReadByte() => _br.ReadByte();
        public int ReadInt() => _br.ReadInt32();
        public uint ReadUInt() => _br.ReadUInt32();
        public ulong ReadULong() => _br.ReadUInt64();
    }
}

namespace MegaCrit.Sts2.Core.Entities.Multiplayer
{
    public struct NetPlayerChoiceResult
    {
        public int Payload;
        public void Serialize(MegaCrit.Sts2.Core.Multiplayer.Serialization.PacketWriter writer) => writer.WriteInt(Payload);
        public void Deserialize(MegaCrit.Sts2.Core.Multiplayer.Serialization.PacketReader reader) => Payload = reader.ReadInt();
    }
}
