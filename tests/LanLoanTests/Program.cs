using Sts2LanConnect.Scripts;

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException("FAIL: " + message);
}

// 1. Tax calculation: 5% rounded UP to multiple of 10 ("向10上取整，只多不少")
Assert(LanLoanBook.CalculateTaxTotal(0) == 0, "0 gold -> 0 tax");
Assert(LanLoanBook.CalculateTaxTotal(-50) == 0, "negative gold -> 0 tax");
Assert(LanLoanBook.CalculateTaxTotal(1) == 10, "1 gold (5%=0.05) -> 10");
Assert(LanLoanBook.CalculateTaxTotal(100) == 10, "100 gold (5%=5) -> 10");
Assert(LanLoanBook.CalculateTaxTotal(199) == 10, "199 gold (5%=9.95) -> 10");
Assert(LanLoanBook.CalculateTaxTotal(200) == 10, "200 gold (5%=10) -> 10");
Assert(LanLoanBook.CalculateTaxTotal(201) == 20, "201 gold (5%=10.05) -> 20");
Assert(LanLoanBook.CalculateTaxTotal(350) == 20, "350 gold (5%=17.5) -> 20");
Assert(LanLoanBook.CalculateTaxTotal(400) == 20, "400 gold (5%=20) -> 20");
Assert(LanLoanBook.CalculateTaxTotal(401) == 30, "401 gold (5%=20.05) -> 30");
Assert(LanLoanBook.CalculateTaxTotal(1000) == 50, "1000 gold (5%=50) -> 50");
Assert(LanLoanBook.CalculateTaxTotal(LanLoanBook.MaxLoanAmount) == 5000, "MaxLoanAmount 99999 -> 5000");

// 2. Turn-end tax deduction & removal semantics (including multi-turn paydown and 0-gold turns)
{
    var d1 = LanLoanBook.CalculateTurnTaxDeduction(remainingTax: 20, currentGold: 50);
    Assert(d1.Paid == 10 && d1.NextRemaining == 10 && !d1.ShouldRemove, "20 remaining with 50g -> pay 10, 10 left, keep");

    var d2 = LanLoanBook.CalculateTurnTaxDeduction(remainingTax: 10, currentGold: 50);
    Assert(d2.Paid == 10 && d2.NextRemaining == 0 && d2.ShouldRemove, "10 remaining with 50g -> pay 10, 0 left, remove");

    var d3 = LanLoanBook.CalculateTurnTaxDeduction(remainingTax: 10, currentGold: 6);
    Assert(d3.Paid == 6 && d3.NextRemaining == 4 && !d3.ShouldRemove, "10 remaining with 6g -> pay 6, 4 left, keep");

    var d4 = LanLoanBook.CalculateTurnTaxDeduction(remainingTax: 4, currentGold: 50);
    Assert(d4.Paid == 4 && d4.NextRemaining == 0 && d4.ShouldRemove, "4 remaining with 50g -> pay 4, 0 left, remove");

    var d5 = LanLoanBook.CalculateTurnTaxDeduction(remainingTax: 10, currentGold: 0);
    Assert(d5.Paid == 0 && d5.NextRemaining == 10 && !d5.ShouldRemove, "0 gold -> pay 0, 10 left, keep");

    var d6 = LanLoanBook.CalculateTurnTaxDeduction(remainingTax: 0, currentGold: 0);
    Assert(d6.Paid == 0 && d6.NextRemaining == 0 && d6.ShouldRemove, "0 remaining -> remove immediately");

    var d7 = LanLoanBook.CalculateTurnTaxDeduction(remainingTax: 10, currentGold: -5);
    Assert(d7.Paid == 0 && d7.NextRemaining == 10 && !d7.ShouldRemove, "negative gold clamped -> pay 0");
}

// 3. Request input validation (policy, combat, self, zero IDs, amount, balance)
{
    var disabled = new LanLoanPolicy(Enabled: false, TaxCurseEnabled: false);
    var enabled = new LanLoanPolicy(Enabled: true, TaxCurseEnabled: true);

    Assert(!LanLoanBook.ValidateRequestInputs(disabled, false, 2, 1, 50, 100, out _), "disabled policy rejected");
    Assert(!LanLoanBook.ValidateRequestInputs(enabled, true, 2, 1, 50, 100, out _), "combat rejected");
    Assert(!LanLoanBook.ValidateRequestInputs(enabled, false, 2, 2, 50, 100, out _), "self loan rejected");
    Assert(!LanLoanBook.ValidateRequestInputs(enabled, false, 0, 1, 50, 100, out _), "zero borrower rejected");
    Assert(!LanLoanBook.ValidateRequestInputs(enabled, false, 2, 0, 50, 100, out _), "zero lender rejected");
    Assert(!LanLoanBook.ValidateRequestInputs(enabled, false, 2, 1, 0, 100, out _), "zero amount rejected");
    Assert(!LanLoanBook.ValidateRequestInputs(enabled, false, 2, 1, -10, 100, out _), "negative amount rejected");
    Assert(!LanLoanBook.ValidateRequestInputs(enabled, false, 2, 1, 100_000, 200_000, out _), "above max amount rejected");
    Assert(!LanLoanBook.ValidateRequestInputs(enabled, false, 2, 1, 150, 100, out _), "insufficient lender gold rejected");
    Assert(LanLoanBook.ValidateRequestInputs(enabled, false, 2, 1, 100, 100, out _), "exact lender gold accepted");
}

// 4. Book state machine: pending, expiry boundary, max pending cap, idempotent commit, reset
{
    var book = new LanLoanBook();
    var req1 = new LanLoanRequest(101, BorrowerNetId: 2, LenderNetId: 1, Amount: 200, CreatedAtMs: 1_000);
    Assert(!book.TryAddRequest(req1, 1_000, out _), "cannot add request while disabled");

    Assert(book.SetPolicy(new LanLoanPolicy(true, true)), "enable policy");
    Assert(!book.SetPolicy(new LanLoanPolicy(true, true)), "unchanged policy returns false");
    Assert(book.TryAddRequest(req1, 1_000, out _), "add request succeeds");
    Assert(!book.TryAddRequest(req1, 1_000, out _), "duplicate pending request rejected");
    Assert(book.CountIncomingFor(1, 2_000) == 1, "incoming count is 1");

    // Take and commit idempotently
    Assert(book.TryTakePending(101, 2_000, out var taken) && taken == req1, "take pending returns req1");
    Assert(book.TryMarkCommitted(101), "first commit succeeds");
    Assert(!book.TryMarkCommitted(101), "second commit is deduplicated");
    Assert(!book.TryMarkCommitted(0), "zero requestId commit rejected");
    Assert(!book.TryAddRequest(req1, 2_000, out _), "already committed request cannot be re-added");

    // Exact expiry boundary
    var req2 = new LanLoanRequest(102, BorrowerNetId: 3, LenderNetId: 1, Amount: 50, CreatedAtMs: 10_000);
    Assert(book.TryAddRequest(req2, 10_000, out _), "add req2");
    Assert(book.CountIncomingFor(1, 10_000 + LanLoanBook.RequestTimeoutMs) == 1, "exact timeout boundary still valid");
    Assert(book.CountIncomingFor(1, 10_000 + LanLoanBook.RequestTimeoutMs + 1) == 0, "past timeout pruned");

    // Max pending requests cap
    for (ulong i = 0; i < LanLoanBook.MaxPendingRequests; i++)
    {
        var r = new LanLoanRequest(200 + i, BorrowerNetId: 2, LenderNetId: 1, Amount: 10, CreatedAtMs: 200_000 + (long)i);
        Assert(book.TryAddRequest(r, 200_000 + (long)i, out _), $"add pending #{i}");
    }
    var overflow = new LanLoanRequest(999, BorrowerNetId: 2, LenderNetId: 1, Amount: 10, CreatedAtMs: 200_100);
    Assert(!book.TryAddRequest(overflow, 200_100, out _), "pending cap enforced");

    // Disabling policy clears pending
    Assert(book.SetPolicy(new LanLoanPolicy(false, false)), "disable policy");
    Assert(book.GetPendingSnapshot(200_100).Count == 0, "pending cleared when policy disabled");

    // Reset clears committed history too
    book.Reset();
    Assert(book.SetPolicy(new LanLoanPolicy(true, false)), "re-enable policy after reset");
    Assert(book.TryAddRequest(req1, 300_000, out _), "req1 allowed again after full reset");

    // 5. Reserved lender gold prevents concurrent over-commit before deferred execution
    Assert(book.GetAvailableLenderGold(1, 100) == 100, "no reservation -> full gold available");
    book.ReserveLenderGold(1, 80);
    Assert(book.GetAvailableLenderGold(1, 100) == 20, "after reserving 80 of 100 -> 20 available");
    Assert(!LanLoanBook.ValidateRequestInputs(new LanLoanPolicy(true, false), false, 3, 1, 50, book.GetAvailableLenderGold(1, 100), out _),
        "second concurrent 50g loan rejected against remaining 20g");
    Assert(LanLoanBook.ValidateRequestInputs(new LanLoanPolicy(true, false), false, 3, 1, 20, book.GetAvailableLenderGold(1, 100), out _),
        "second concurrent 20g loan accepted against remaining 20g");
    book.ReserveLenderGold(1, 50);
    Assert(book.GetAvailableLenderGold(1, 100) == 0, "over-reserved clamped to 0");
    book.ReleaseReservedLenderGold(1, 80);
    Assert(book.GetAvailableLenderGold(1, 100) == 50, "partial release restores 50 available");
    book.ReleaseReservedLenderGold(1, 100);
    Assert(book.GetAvailableLenderGold(1, 100) == 100, "over-release removes reservation cleanly");
    book.ReserveLenderGold(1, 40);
    book.Reset();
    Assert(book.GetAvailableLenderGold(1, 100) == 100, "Reset clears reserved lender gold");
}

Console.WriteLine("PASS LanLoanTests (tax rounding, turn-end deduction, validation, book state machine, cap, expiry & reservation)");
