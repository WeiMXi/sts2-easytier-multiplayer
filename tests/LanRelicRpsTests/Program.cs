using Sts2LanConnect.Scripts;

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException("FAIL: " + message);
}

// 1. Move mapping & GetLosingMove rules (exact parity with STS2 RelicPickingFightMove)
{
    Assert(LanRelicRpsRules.ToGameMoveInt(LanRelicRpsMove.Rock) == 0, "Rock -> 0");
    Assert(LanRelicRpsRules.ToGameMoveInt(LanRelicRpsMove.Paper) == 1, "Paper -> 1");
    Assert(LanRelicRpsRules.ToGameMoveInt(LanRelicRpsMove.Scissors) == 2, "Scissors -> 2");
    Assert(LanRelicRpsRules.FromGameMoveInt(0) == LanRelicRpsMove.Rock, "0 -> Rock");
    Assert(LanRelicRpsRules.FromGameMoveInt(1) == LanRelicRpsMove.Paper, "1 -> Paper");
    Assert(LanRelicRpsRules.FromGameMoveInt(2) == LanRelicRpsMove.Scissors, "2 -> Scissors");
    Assert(LanRelicRpsRules.MoveEmoji(LanRelicRpsMove.Rock) == "✊", "Rock emoji");
    Assert(LanRelicRpsRules.MoveEmoji(LanRelicRpsMove.Paper) == "✋", "Paper emoji");
    Assert(LanRelicRpsRules.MoveEmoji(LanRelicRpsMove.Scissors) == "✌️", "Scissors emoji");
    Assert(LanRelicRpsRules.MoveEmoji(LanRelicRpsMove.None) == "", "None emoji empty");

    Assert(LanRelicRpsRules.GetLosingMove(LanRelicRpsMove.Rock, LanRelicRpsMove.Paper) == LanRelicRpsMove.Rock, "Paper beats Rock");
    Assert(LanRelicRpsRules.GetLosingMove(LanRelicRpsMove.Paper, LanRelicRpsMove.Rock) == LanRelicRpsMove.Rock, "Paper beats Rock (sym)");
    Assert(LanRelicRpsRules.GetLosingMove(LanRelicRpsMove.Paper, LanRelicRpsMove.Scissors) == LanRelicRpsMove.Paper, "Scissors beats Paper");
    Assert(LanRelicRpsRules.GetLosingMove(LanRelicRpsMove.Scissors, LanRelicRpsMove.Paper) == LanRelicRpsMove.Paper, "Scissors beats Paper (sym)");
    Assert(LanRelicRpsRules.GetLosingMove(LanRelicRpsMove.Scissors, LanRelicRpsMove.Rock) == LanRelicRpsMove.Scissors, "Rock beats Scissors");
    Assert(LanRelicRpsRules.GetLosingMove(LanRelicRpsMove.Rock, LanRelicRpsMove.Scissors) == LanRelicRpsMove.Scissors, "Rock beats Scissors (sym)");
    Assert(LanRelicRpsRules.GetLosingMove(LanRelicRpsMove.Rock, LanRelicRpsMove.Rock) == LanRelicRpsMove.None, "Same move -> None");
}

// 2. EvaluateRound: 2p, 3p all-3-tie, 3p partial elimination, eliminated None slots
{
    ulong[] two = [10, 20];
    var r1 = LanRelicRpsRules.EvaluateRound(two, [LanRelicRpsMove.Rock, LanRelicRpsMove.Scissors]);
    Assert(!r1.IsTie && r1.LosingMove == LanRelicRpsMove.Scissors && r1.WinnerId == 10 &&
           r1.EliminatedIds.SequenceEqual([20UL]) && r1.SurvivorIds.SequenceEqual([10UL]),
        "2p Rock beats Scissors");

    var rTie = LanRelicRpsRules.EvaluateRound(two, [LanRelicRpsMove.Paper, LanRelicRpsMove.Paper]);
    Assert(rTie.IsTie && rTie.WinnerId == null && rTie.EliminatedIds.Length == 0 && rTie.SurvivorIds.SequenceEqual([10UL, 20UL]),
        "2p Paper vs Paper ties");

    ulong[] three = [1, 2, 3];
    var threeTie = LanRelicRpsRules.EvaluateRound(three, [LanRelicRpsMove.Rock, LanRelicRpsMove.Paper, LanRelicRpsMove.Scissors]);
    Assert(threeTie.IsTie && threeTie.WinnerId == null && threeTie.SurvivorIds.SequenceEqual([1UL, 2UL, 3UL]),
        "3p Rock+Paper+Scissors ties");

    var threeOneOut = LanRelicRpsRules.EvaluateRound(three, [LanRelicRpsMove.Rock, LanRelicRpsMove.Paper, LanRelicRpsMove.Paper]);
    Assert(!threeOneOut.IsTie && threeOneOut.WinnerId == null &&
           threeOneOut.EliminatedIds.SequenceEqual([1UL]) && threeOneOut.SurvivorIds.SequenceEqual([2UL, 3UL]),
        "3p 2 Paper eliminate 1 Rock -> 2 survivors");

    var threeFinal = LanRelicRpsRules.EvaluateRound(three, [LanRelicRpsMove.None, LanRelicRpsMove.Paper, LanRelicRpsMove.Scissors]);
    Assert(!threeFinal.IsTie && threeFinal.WinnerId == 3 &&
           threeFinal.EliminatedIds.SequenceEqual([2UL]) && threeFinal.SurvivorIds.SequenceEqual([3UL]),
        "3p round 2 ignores eliminated slot 0 and crowns player 3");
}

// 3. Bitmask packing/unpacking across all 16 seats (including seat 15)
{
    var bits = new bool[16];
    bits[0] = true;
    bits[7] = true;
    bits[15] = true;
    ushort packed = LanRelicRpsRules.PackMask(bits);
    bool[] unpacked = LanRelicRpsRules.UnpackMask(packed, 16);
    Assert(unpacked.SequenceEqual(bits), "16-player bitmask pack/unpack round-trips cleanly");
}

// 4. Host session: multi-contest flow, anti-cheat rejections, ties, eliminations, and commit validation
{
    var host = new LanRelicRpsHostSession();
    var contests = new[]
    {
        new LanRelicRpsContestSpec(0, [100, 200, 300]),
        new LanRelicRpsContestSpec(2, [400, 500])
    };
    Assert(host.Start(battleId: 42, treasureRound: 0, contests, nowMs: 1_000), "host session starts");
    Assert(host.Phase == LanRelicRpsPhase.Collecting && host.CurrentContestIndex == 0 && host.CurrentFightRound == 0,
        "initial phase is Collecting contest 0 round 0");

    // Reject bogus submissions
    Assert(!host.TrySubmitMove(99, 0, 0, 0, 100, LanRelicRpsMove.Rock, out _), "wrong battleId rejected");
    Assert(!host.TrySubmitMove(42, 1, 0, 0, 100, LanRelicRpsMove.Rock, out _), "wrong treasureRound rejected");
    Assert(!host.TrySubmitMove(42, 0, 1, 0, 100, LanRelicRpsMove.Rock, out _), "wrong contestIndex rejected");
    Assert(!host.TrySubmitMove(42, 0, 0, 1, 100, LanRelicRpsMove.Rock, out _), "wrong fightRound rejected");
    Assert(!host.TrySubmitMove(42, 0, 0, 0, 999, LanRelicRpsMove.Rock, out _), "non-contender rejected");
    Assert(!host.TrySubmitMove(42, 0, 0, 0, 100, LanRelicRpsMove.None, out _), "None move rejected");

    // Round 0 of contest 0: 3-way tie
    Assert(host.TrySubmitMove(42, 0, 0, 0, 100, LanRelicRpsMove.Rock, out bool ready) && !ready, "100 submits Rock");
    Assert(!host.TrySubmitMove(42, 0, 0, 0, 100, LanRelicRpsMove.Paper, out _), "duplicate submit from 100 rejected");
    Assert(host.TrySubmitMove(42, 0, 0, 0, 200, LanRelicRpsMove.Paper, out ready) && !ready, "200 submits Paper");
    Assert(host.TrySubmitMove(42, 0, 0, 0, 300, LanRelicRpsMove.Scissors, out ready) && ready, "300 submits Scissors -> all ready");
    Assert(host.BuildSubmittedMask() == 0b111, "all 3 submitted bits set");

    var o0 = host.ResolveCurrentRound(nowMs: 2_000, _ => 0);
    Assert(o0.IsTie && host.Phase == LanRelicRpsPhase.Revealing && host.ConsecutiveTies == 1, "round 0 resolves as 3-way tie");
    Assert(!host.TryAdvanceAfterReveal(2_500, out _), "reveal pause enforced");
    Assert(host.TryAdvanceAfterReveal(2_000 + LanRelicRpsRules.RevealPauseMs, out bool done) && !done, "advances to fight round 1");
    Assert(host.CurrentFightRound == 1 && host.Phase == LanRelicRpsPhase.Collecting, "now collecting contest 0 round 1");

    // Round 1 of contest 0: 100 eliminated (Rock), 200 & 300 survive (Paper)
    Assert(host.TrySubmitMove(42, 0, 0, 1, 100, LanRelicRpsMove.Rock, out _), "100 submits Rock");
    Assert(host.TrySubmitMove(42, 0, 0, 1, 200, LanRelicRpsMove.Paper, out _), "200 submits Paper");
    Assert(host.TrySubmitMove(42, 0, 0, 1, 300, LanRelicRpsMove.Paper, out ready) && ready, "300 submits Paper -> ready");
    var o1 = host.ResolveCurrentRound(nowMs: 4_000, _ => 0);
    Assert(!o1.IsTie && o1.WinnerId == null && o1.EliminatedIds.SequenceEqual([100UL]) && host.ConsecutiveTies == 0,
        "100 eliminated, 200 & 300 survive");
    Assert(host.TryAdvanceAfterReveal(4_000 + LanRelicRpsRules.RevealPauseMs, out done) && !done, "advances to round 2");
    Assert(host.BuildActiveMask() == 0b110, "active mask reflects 200 & 300 only");
    Assert(!host.TrySubmitMove(42, 0, 0, 2, 100, LanRelicRpsMove.Scissors, out _), "eliminated 100 cannot submit in round 2");

    // Round 2 of contest 0: 300 wins (Scissors beats Paper)
    Assert(host.TrySubmitMove(42, 0, 0, 2, 200, LanRelicRpsMove.Paper, out _), "200 submits Paper");
    Assert(host.TrySubmitMove(42, 0, 0, 2, 300, LanRelicRpsMove.Scissors, out ready) && ready, "300 submits Scissors");
    var o2 = host.ResolveCurrentRound(nowMs: 6_000, _ => 0);
    Assert(o2.WinnerId == 300 && host.CompletedFights.Count == 1, "300 wins contest 0");

    // Advances to contest 1 after winner pause
    Assert(!host.TryAdvanceAfterReveal(6_200, out _), "winner pause enforced");
    Assert(host.TryAdvanceAfterReveal(6_000 + LanRelicRpsRules.WinnerPauseMs, out done) && !done, "moves to contest 1");
    Assert(host.CurrentContestIndex == 1 && host.CurrentFightRound == 0 && host.CurrentContest.RelicIndex == 2,
        "now on contest 1 (relic 2)");

    // Contest 1: 400 submits Paper, 500 times out -> random returns 0 (Rock) -> 400 wins
    long c1Start = 6_000 + LanRelicRpsRules.WinnerPauseMs;
    Assert(host.TrySubmitMove(42, 0, 1, 0, 400, LanRelicRpsMove.Paper, out ready) && !ready, "400 submits Paper");
    Assert(!host.ShouldResolveCollection(_ => true, c1Start + LanRelicRpsRules.SelectionTimeoutMs - 1),
        "does not timeout early while all peers connected");
    Assert(host.ShouldResolveCollection(_ => true, c1Start + LanRelicRpsRules.SelectionTimeoutMs),
        "resolves at exact timeout deadline");
    var c1Out = host.ResolveCurrentRound(c1Start + LanRelicRpsRules.SelectionTimeoutMs, _ => 0);
    Assert(c1Out.WinnerId == 400 && host.CompletedFights.Count == 2, "400 wins contest 1 against auto-filled Rock");
    Assert(host.TryAdvanceAfterReveal(c1Start + LanRelicRpsRules.SelectionTimeoutMs + LanRelicRpsRules.WinnerPauseMs, out done) && done,
        "all contests finished");
    Assert(host.Phase == LanRelicRpsPhase.Completed, "host session enters Completed phase");

    // Full batch validates cleanly
    Assert(LanRelicRpsRules.ValidateBatchCommit(contests, host.CompletedFights, out string err) && err.Length == 0,
        "completed multi-contest batch validates cleanly");
}

// 5. Disconnected peer fast-resolve after DisconnectedGraceMs
{
    var host = new LanRelicRpsHostSession();
    Assert(host.Start(10, 0, [new LanRelicRpsContestSpec(0, [1, 2])], nowMs: 1_000), "start 2p disconnect test");
    Assert(host.TrySubmitMove(10, 0, 0, 0, 1, LanRelicRpsMove.Rock, out _), "connected player 1 submits");
    Assert(!host.ShouldResolveCollection(id => id == 1, 1_000 + LanRelicRpsRules.DisconnectedGraceMs - 1),
        "respects DisconnectedGraceMs before auto-filling disconnected peer");
    Assert(host.ShouldResolveCollection(id => id == 1, 1_000 + LanRelicRpsRules.DisconnectedGraceMs),
        "auto-resolves once grace expires and only disconnected peer is missing");
    Assert(!host.ShouldResolveCollection(id => id == 2, 1_000 + LanRelicRpsRules.DisconnectedGraceMs),
        "does not fast-resolve when a connected peer has not submitted");
}

// 6. Consecutive tie cap & final round cap guarantee bounded termination even for 16 players
{
    var host = new LanRelicRpsHostSession();
    ulong[] sixteen = Enumerable.Range(1, 16).Select(i => (ulong)i).ToArray();
    var spec = new LanRelicRpsContestSpec(5, sixteen);
    Assert(host.Start(77, 1, [spec], nowMs: 1_000), "start 16p tie-cap test");

    int seq = 0;
    long t = 1_000;
    int consecutiveTies = 0;
    int maxConsecutiveTies = 0;
    int autoTiebreaks = 0;
    while (host.Phase != LanRelicRpsPhase.Completed)
    {
        if (host.Phase == LanRelicRpsPhase.Collecting)
        {
            // Every active player deliberately submits Rock to force consecutive ties!
            for (int i = 0; i < sixteen.Length; i++)
                host.TrySubmitMove(77, 1, 0, host.CurrentFightRound, sixteen[i], LanRelicRpsMove.Rock, out _);
            var outcome = host.ResolveCurrentRound(t, max => (seq++) % max);
            if (outcome.IsTie)
            {
                consecutiveTies++;
                if (consecutiveTies > maxConsecutiveTies) maxConsecutiveTies = consecutiveTies;
            }
            else
            {
                consecutiveTies = 0;
            }
            if (host.LastRevealWasAutoTiebreak) autoTiebreaks++;
            t += 2_000;
        }
        else
        {
            host.TryAdvanceAfterReveal(t, out _);
            t += 2_000;
        }
    }

    Assert(maxConsecutiveTies == LanRelicRpsRules.MaxConsecutiveTies,
        $"max consecutive ties capped at {LanRelicRpsRules.MaxConsecutiveTies} (got {maxConsecutiveTies})");
    Assert(autoTiebreaks >= 1, "auto-tiebreak fired to break prolonged tie streak");
    Assert(host.CompletedFights.Count == 1, "16p fight completed");
    Assert(host.CompletedFights[0].Rounds.Length <= LanRelicRpsRules.MaxRoundsPerFight, "16p fight bounded by MaxRoundsPerFight");
    Assert(LanRelicRpsRules.ValidateFightRecord(spec, host.CompletedFights[0], out string err),
        "16p tie-capped fight validates cleanly: " + err);
}

// 6b. Exact MaxRoundsPerFight final cap forces a single winner even with 3+ survivors on the final round
{
    var host = new LanRelicRpsHostSession();
    ulong[] sixteen = Enumerable.Range(1, 16).Select(i => (ulong)i).ToArray();
    var spec = new LanRelicRpsContestSpec(63, sixteen);
    Assert(host.Start(88, 0, [spec], nowMs: 1_000), "start final-cap test with RelicIndex=63");

    long t = 1_000;
    int eliminatedCount = 0;
    while (host.Phase != LanRelicRpsPhase.Completed)
    {
        if (host.Phase == LanRelicRpsPhase.Collecting)
        {
            // Eliminate exactly 1 player every 2nd round (alternating tie and 1-player elimination),
            // so by round MaxRoundsPerFight - 1 (23), multiple survivors remain and final cap MUST fire!
            if (host.CurrentFightRound % 2 == 0)
            {
                foreach (ulong id in sixteen)
                    host.TrySubmitMove(88, 0, 0, host.CurrentFightRound, id, LanRelicRpsMove.Rock, out _);
            }
            else
            {
                bool pickedVictim = false;
                foreach (ulong id in sixteen)
                {
                    LanRelicRpsMove m = !pickedVictim && id > (ulong)eliminatedCount
                        ? LanRelicRpsMove.Rock
                        : LanRelicRpsMove.Paper;
                    if (host.TrySubmitMove(88, 0, 0, host.CurrentFightRound, id, m, out _) && m == LanRelicRpsMove.Rock)
                        pickedVictim = true;
                }
                eliminatedCount++;
            }
            host.ResolveCurrentRound(t, max => 1 % max);
            t += 2_000;
        }
        else
        {
            host.TryAdvanceAfterReveal(t, out _);
            t += 2_000;
        }
    }

    Assert(host.CompletedFights.Count == 1, "final-cap fight completed");
    Assert(host.CompletedFights[0].Rounds.Length == LanRelicRpsRules.MaxRoundsPerFight,
        $"final-cap fight hit exact MaxRoundsPerFight ({host.CompletedFights[0].Rounds.Length})");
    Assert(host.LastRevealWasAutoTiebreak, "final-cap round flagged as auto-tiebreak");
    Assert(LanRelicRpsRules.ValidateFightRecord(spec, host.CompletedFights[0], out string err),
        "final-cap fight validates cleanly: " + err);
}

// 7. ValidateFightRecord rejects tampered/malformed fight records
{
    var spec = new LanRelicRpsContestSpec(1, [10, 20, 30]);
    var valid = new LanRelicRpsFightRecord(1, [10, 20, 30], [
        new LanRelicRpsRoundRecord([LanRelicRpsMove.Rock, LanRelicRpsMove.Paper, LanRelicRpsMove.Paper]),
        new LanRelicRpsRoundRecord([LanRelicRpsMove.None, LanRelicRpsMove.Scissors, LanRelicRpsMove.Paper])
    ], WinnerNetId: 20);
    Assert(LanRelicRpsRules.ValidateFightRecord(spec, valid, out _), "baseline valid fight passes");

    Assert(!LanRelicRpsRules.ValidateFightRecord(spec, valid with { WinnerNetId = 30 }, out _), "wrong winner rejected");
    Assert(!LanRelicRpsRules.ValidateFightRecord(spec, valid with { RelicIndex = 2 }, out _), "wrong relicIndex rejected");
    Assert(!LanRelicRpsRules.ValidateFightRecord(spec, valid with { PlayerIds = [10, 30, 20] }, out _), "reordered players rejected");
    Assert(!LanRelicRpsRules.ValidateFightRecord(spec, valid with { Rounds = [] }, out _), "empty rounds rejected");

    // Eliminated player throws in round 2
    var zombieMove = valid with
    {
        Rounds = [
            valid.Rounds[0],
            new LanRelicRpsRoundRecord([LanRelicRpsMove.Rock, LanRelicRpsMove.Scissors, LanRelicRpsMove.Paper])
        ]
    };
    Assert(!LanRelicRpsRules.ValidateFightRecord(spec, zombieMove, out _), "eliminated player throwing move rejected");

    // Fight continues after already having 1 winner
    var extraRound = valid with
    {
        Rounds = [
            valid.Rounds[0],
            valid.Rounds[1],
            new LanRelicRpsRoundRecord([LanRelicRpsMove.None, LanRelicRpsMove.Rock, LanRelicRpsMove.None])
        ]
    };
    Assert(!LanRelicRpsRules.ValidateFightRecord(spec, extraRound, out _), "extra round after winner rejected");
}

// 8. LanRelicRpsBook: early prompt not overwritten by waiting view, local move preserved, commit consumed once
{
    var book = new LanRelicRpsBook();
    Assert(!book.Policy.Enabled, "policy defaults disabled");
    Assert(book.SetPolicy(new LanRelicRpsPolicy(true)), "policy enabled");
    Assert(!book.SetPolicy(new LanRelicRpsPolicy(true)), "unchanged policy returns false");

    // Waiting view is NOT authoritative
    book.SetWaitingView(0, new LanRelicRpsContestSpec(1, [10, 20]), 1, nowMs: 900);
    Assert(!book.HasAuthoritativeBattleForRound(0), "WaitingView is not authoritative");

    // Client receives authoritative prompt BEFORE local OnPicked freezes (Race #2!)
    book.ApplyPrompt(battleId: 50, treasureRound: 0, contestIndex: 0, totalContests: 1, relicIndex: 1,
        fightRound: 0, playerIds: [10, 20], activeMask: 0b11, submittedMask: 0b01, remainingMs: 9_000,
        localNetId: 20, knownLocalMove: null, nowMs: 1_000);
    Assert(book.HasAuthoritativeBattleForRound(0) && !book.HasAuthoritativeBattleForRound(1),
        "authoritative prompt sets HasAuthoritativeBattleForRound for matching round only");
    // Now local OnPicked tries to set WaitingView -> must NOT overwrite authoritative prompt!
    book.SetWaitingView(0, new LanRelicRpsContestSpec(1, [10, 20]), 1, nowMs: 1_050);
    var snap = book.SnapshotView()!;
    Assert(!snap.WaitingForHost && snap.BattleId == 50 && snap.SubmittedMask[0] && !snap.SubmittedMask[1],
        "SetWaitingView preserves already-arrived authoritative prompt");

    // Local selection locked and preserved even if an older in-flight RoundPrompt arrives without local bit set!
    book.MarkLocalSelected(50, 0, 0, 20, LanRelicRpsMove.Scissors);
    book.ApplyPrompt(50, 0, 0, 1, 1, 0, [10, 20], 0b11, 0b01, 8_500, 20, null, 1_500);
    snap = book.SnapshotView()!;
    Assert(snap.LocalSelectedMove == LanRelicRpsMove.Scissors && snap.SubmittedMask[1],
        "in-flight older RoundPrompt cannot clear local SubmittedMask bit or LocalSelectedMove");

    book.ApplyPrompt(50, 0, 0, 1, 1, 0, [10, 20], 0b11, 0b11, 8_000, 20, null, 2_000);
    snap = book.SnapshotView()!;
    Assert(snap.LocalSelectedMove == LanRelicRpsMove.Scissors && snap.SubmittedMask[1],
        "LocalSelectedMove preserved on same-round prompt refresh");

    // Stale lower BattleId ignored
    book.ApplyPrompt(10, 0, 0, 1, 1, 0, [10, 20], 0b11, 0b00, 9_000, 20, null, 2_100);
    Assert(book.SnapshotView()!.BattleId == 50, "stale lower battleId ignored");

    // Commit clears view, stays authoritative until consumed, and matches only expected treasure round once
    var commit = new LanRelicRpsPendingCommit(50, 0, [
        new LanRelicRpsFightRecord(1, [10, 20], [new LanRelicRpsRoundRecord([LanRelicRpsMove.Paper, LanRelicRpsMove.Scissors])], 20)
    ]);
    book.QueueCommit(commit);
    Assert(book.SnapshotView() == null, "QueueCommit clears active view");
    Assert(book.HasAuthoritativeBattleForRound(0) && !book.HasAuthoritativeBattleForRound(1),
        "queued commit marks matching round authoritative even when policy packet was delayed");
    Assert(!book.TryTakePendingCommit(1, out _), "wrong treasureRound does not consume commit");
    Assert(book.TryTakePendingCommit(0, out var taken) && taken == commit, "matching treasureRound consumes commit");
    Assert(!book.HasAuthoritativeBattleForRound(0), "consumed commit clears authoritative marker");
    Assert(!book.TryTakePendingCommit(0, out _), "commit consumed at most once");
}

Console.WriteLine("PASS LanRelicRpsTests (RPS rules, 2-16p evaluation, host session, timeouts, disconnect grace, tie caps, validation & book races)");
