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
Check(book.SetTakeover(300, true) && book.SnapshotTakenOver().SequenceEqual([200UL, 300UL]),
    "multiple teammates can be taken over independently");

// Reclaiming / clearing one teammate leaves the other intact.
Check(book.ClearPlayer(200) && !book.IsTakenOver(200) && book.IsTakenOver(300),
    "clearing one player preserves other taken-over players");

// Disabling policy clears all active takeovers.
Check(book.SetPolicy(new LanProxyPolicy(false)) && !book.IsTakenOver(300) && book.SnapshotTakenOver().Length == 0,
    "disabling policy clears all takeovers");

// Generation bumps on reset and notices stay bounded.
ulong genBefore = book.Generation;
for (int i = 0; i < LanProxyBook.MaxNotices + 5; i++)
    book.AddNotice($"notice {i}");
Check(book.SnapshotNotices().Count == LanProxyBook.MaxNotices, "notice buffer is bounded to MaxNotices");
book.Reset();
Check(book.Generation == genBefore + 1 && book.SnapshotNotices().Count == 0, "reset bumps generation and clears notices");

// Pending choice validation (min/max/skip/duplicate/bounds).
Check(LanProxyBook.ValidateChoiceSelection(3, 1, 1, false, [1], out _), "single required choice accepted");
Check(!LanProxyBook.ValidateChoiceSelection(3, 1, 1, false, [], out _), "empty selection rejected when not skippable");
Check(LanProxyBook.ValidateChoiceSelection(3, 1, 1, true, [], out _), "empty selection accepted when skippable");
Check(LanProxyBook.ValidateChoiceSelection(1, 2, 2, false, [0], out _), "selection capped by candidate count when fewer than minSelect");
Check(!LanProxyBook.ValidateChoiceSelection(4, 1, 2, false, [0, 1, 2], out _), "over-max selection rejected");
Check(!LanProxyBook.ValidateChoiceSelection(4, 1, 2, false, [1, 1], out _), "duplicate selection rejected");
Check(!LanProxyBook.ValidateChoiceSelection(4, 1, 2, false, [4], out _), "out-of-range selection rejected");
Check(!LanProxyBook.ValidateChoiceSelection(4, 1, 2, false, [-1], out _), "negative selection rejected");
