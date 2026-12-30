using System;
using System.Collections.Generic;
using System.Linq;

namespace Sts2LanConnect.Scripts;

internal enum LanRelicRpsMove : byte
{
    None = 0,
    Rock = 1,
    Paper = 2,
    Scissors = 3
}

internal enum LanRelicRpsPhase : byte
{
    Idle = 0,
    Collecting = 1,
    Revealing = 2,
    Completed = 3
}

internal readonly record struct LanRelicRpsPolicy(bool Enabled);

internal sealed record LanRelicRpsContestSpec(int RelicIndex, ulong[] PlayerIds);

internal sealed record LanRelicRpsRoundRecord(LanRelicRpsMove[] Moves);

internal sealed record LanRelicRpsFightRecord(
    int RelicIndex,
    ulong[] PlayerIds,
    LanRelicRpsRoundRecord[] Rounds,
    ulong WinnerNetId);

internal sealed record LanRelicRpsRoundOutcome(
    bool IsTie,
    LanRelicRpsMove LosingMove,
    ulong[] EliminatedIds,
    ulong[] SurvivorIds,
    ulong? WinnerId);

internal sealed record LanRelicRpsViewSnapshot(
    ulong BattleId,
    int TreasureRound,
    int ContestIndex,
    int TotalContests,
    int RelicIndex,
    int FightRound,
    LanRelicRpsPhase Phase,
    ulong[] PlayerIds,
    bool[] ActiveMask,
    bool[] SubmittedMask,
    LanRelicRpsMove[] RevealedMoves,
    LanRelicRpsMove LocalSelectedMove,
    ulong? WinnerNetId,
    bool IsTie,
    bool WasAutoTiebreak,
    bool WaitingForHost,
    long LocalDeadlineMs,
    int Version);

internal sealed record LanRelicRpsPendingCommit(
    ulong BattleId,
    int TreasureRound,
    LanRelicRpsFightRecord[] Fights);

internal static class LanRelicRpsRules
{
    internal const int MaxPlayers = 16;
    internal const int MaxContests = 16;
    internal const int MaxRelicIndex = 63;
    internal const int MaxRoundsPerFight = 24;
    internal const int MaxConsecutiveTies = 6;
    internal const int MaxRemainingMs = 30_000;

    internal const int SelectionTimeoutMs = 10_000;
    internal const int RevealPauseMs = 1_500;
    internal const int WinnerPauseMs = 700;
    internal const int DisconnectedGraceMs = 1_500;

    internal static bool IsValidPlayableMove(LanRelicRpsMove move) =>
        move is LanRelicRpsMove.Rock or LanRelicRpsMove.Paper or LanRelicRpsMove.Scissors;

    internal static bool IsValidWireMove(LanRelicRpsMove move) =>
        move is LanRelicRpsMove.None or LanRelicRpsMove.Rock or LanRelicRpsMove.Paper or LanRelicRpsMove.Scissors;

    // Matches STS2 RelicPickingFightMove enum layout: Rock = 0, Paper = 1, Scissors = 2.
    internal static int ToGameMoveInt(LanRelicRpsMove move) => move switch
    {
        LanRelicRpsMove.Rock => 0,
        LanRelicRpsMove.Paper => 1,
        LanRelicRpsMove.Scissors => 2,
        _ => throw new ArgumentOutOfRangeException(nameof(move), move, "Expected Rock, Paper, or Scissors.")
    };

    internal static LanRelicRpsMove FromGameMoveInt(int value) => value switch
    {
        0 => LanRelicRpsMove.Rock,
        1 => LanRelicRpsMove.Paper,
        2 => LanRelicRpsMove.Scissors,
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "Expected 0 (Rock), 1 (Paper), or 2 (Scissors).")
    };

    internal static string MoveDisplayName(LanRelicRpsMove move) => move switch
    {
        LanRelicRpsMove.Rock => "石头",
        LanRelicRpsMove.Paper => "布",
        LanRelicRpsMove.Scissors => "剪刀",
        _ => "—"
    };

    internal static string MoveEmoji(LanRelicRpsMove move) => move switch
    {
        LanRelicRpsMove.Rock => "✊",
        LanRelicRpsMove.Paper => "✋",
        LanRelicRpsMove.Scissors => "✌️",
        _ => ""
    };

    // Exact equivalent of MegaCrit.Sts2.Core.Entities.TreasureRelicPicking.RelicPickingResult.GetLosingMove.
    internal static LanRelicRpsMove GetLosingMove(LanRelicRpsMove a, LanRelicRpsMove b)
    {
        if (!IsValidPlayableMove(a) || !IsValidPlayableMove(b) || a == b)
            return LanRelicRpsMove.None;
        int ia = ToGameMoveInt(a);
        int ib = ToGameMoveInt(b);
        return (ia + 1) % 3 == ib ? a : b;
    }

    internal static LanRelicRpsMove GetWinningCounter(LanRelicRpsMove losingMove) => losingMove switch
    {
        LanRelicRpsMove.Rock => LanRelicRpsMove.Paper,
        LanRelicRpsMove.Paper => LanRelicRpsMove.Scissors,
        LanRelicRpsMove.Scissors => LanRelicRpsMove.Rock,
        _ => LanRelicRpsMove.Rock
    };

    internal static LanRelicRpsRoundOutcome EvaluateRound(ulong[] playerIds, LanRelicRpsMove[] moves)
    {
        if (playerIds.Length == 0 || playerIds.Length != moves.Length)
            throw new ArgumentException("Player and move arrays must be non-empty and of equal length.");

        var activeIndices = new List<int>(playerIds.Length);
        LanRelicRpsMove firstMove = LanRelicRpsMove.None;
        LanRelicRpsMove secondMove = LanRelicRpsMove.None;
        int distinctCount = 0;

        for (int i = 0; i < moves.Length; i++)
        {
            LanRelicRpsMove m = moves[i];
            if (m == LanRelicRpsMove.None) continue;
            if (!IsValidPlayableMove(m))
                throw new ArgumentOutOfRangeException(nameof(moves), $"Invalid move byte {(byte)m}.");
            activeIndices.Add(i);

            if (distinctCount == 0)
            {
                firstMove = m;
                distinctCount = 1;
            }
            else if (distinctCount == 1)
            {
                if (m != firstMove)
                {
                    secondMove = m;
                    distinctCount = 2;
                }
            }
            else if (distinctCount == 2)
            {
                if (m != firstMove && m != secondMove)
                    distinctCount = 3;
            }
        }

        if (activeIndices.Count == 0)
            return new LanRelicRpsRoundOutcome(true, LanRelicRpsMove.None, [], [], null);

        if (distinctCount != 2)
        {
            ulong[] allActive = activeIndices.Select(idx => playerIds[idx]).ToArray();
            return new LanRelicRpsRoundOutcome(true, LanRelicRpsMove.None, [], allActive, allActive.Length == 1 ? allActive[0] : null);
        }

        LanRelicRpsMove losing = GetLosingMove(firstMove, secondMove);
        var eliminated = new List<ulong>(activeIndices.Count);
        var survivors = new List<ulong>(activeIndices.Count);
        foreach (int idx in activeIndices)
        {
            if (moves[idx] == losing) eliminated.Add(playerIds[idx]);
            else survivors.Add(playerIds[idx]);
        }

        ulong? winner = survivors.Count == 1 ? survivors[0] : null;
        return new LanRelicRpsRoundOutcome(false, losing, eliminated.ToArray(), survivors.ToArray(), winner);
    }

    internal static bool ValidateFightRecord(LanRelicRpsContestSpec spec, LanRelicRpsFightRecord record, out string error)
    {
        if (record.RelicIndex != spec.RelicIndex)
        {
            error = $"RelicIndex mismatch: expected {spec.RelicIndex}, got {record.RelicIndex}.";
            return false;
        }
        if (spec.PlayerIds.Length < 2 || spec.PlayerIds.Length > MaxPlayers)
        {
            error = "Invalid contest contender count.";
            return false;
        }
        if (record.PlayerIds.Length != spec.PlayerIds.Length)
        {
            error = "Fight player list length mismatch.";
            return false;
        }
        for (int i = 0; i < spec.PlayerIds.Length; i++)
        {
            if (record.PlayerIds[i] != spec.PlayerIds[i])
            {
                error = $"Fight player mismatch at slot {i}.";
                return false;
            }
        }
        if (record.Rounds.Length is < 1 or > MaxRoundsPerFight)
        {
            error = $"Invalid fight round count {record.Rounds.Length}.";
            return false;
        }

        var alive = new HashSet<ulong>(spec.PlayerIds);
        for (int r = 0; r < record.Rounds.Length; r++)
        {
            LanRelicRpsMove[] moves = record.Rounds[r].Moves;
            if (moves.Length != spec.PlayerIds.Length)
            {
                error = $"Round {r} move count mismatch.";
                return false;
            }

            for (int i = 0; i < moves.Length; i++)
            {
                bool isAlive = alive.Contains(spec.PlayerIds[i]);
                LanRelicRpsMove move = moves[i];
                if (isAlive && !IsValidPlayableMove(move))
                {
                    error = $"Alive contender at index {i} missing move in round {r}.";
                    return false;
                }
                if (!isAlive && move != LanRelicRpsMove.None)
                {
                    error = $"Eliminated contender at index {i} threw move in round {r}.";
                    return false;
                }
            }

            LanRelicRpsRoundOutcome outcome = EvaluateRound(spec.PlayerIds, moves);
            alive.Clear();
            foreach (ulong id in outcome.SurvivorIds)
                alive.Add(id);

            bool isLast = r == record.Rounds.Length - 1;
            if (!isLast && alive.Count <= 1)
            {
                error = $"Fight continued past decisive round {r}.";
                return false;
            }
            if (isLast)
            {
                if (alive.Count != 1)
                {
                    error = $"Final round {r} left {alive.Count} survivors instead of 1.";
                    return false;
                }
                ulong survivor = alive.First();
                if (survivor != record.WinnerNetId)
                {
                    error = $"WinnerNetId mismatch: computed {survivor}, declared {record.WinnerNetId}.";
                    return false;
                }
            }
        }

        error = string.Empty;
        return true;
    }

    internal static bool ValidateBatchCommit(
        IReadOnlyList<LanRelicRpsContestSpec> specs,
        IReadOnlyList<LanRelicRpsFightRecord> fights,
        out string error)
    {
        if (specs.Count == 0 || specs.Count != fights.Count)
        {
            error = $"Contest count mismatch: expected {specs.Count}, got {fights.Count}.";
            return false;
        }

        for (int i = 0; i < specs.Count; i++)
        {
            if (!ValidateFightRecord(specs[i], fights[i], out error))
                return false;
        }

        error = string.Empty;
        return true;
    }

    internal static ushort PackMask(IReadOnlyList<bool> bits)
    {
        ushort mask = 0;
        int limit = Math.Min(bits.Count, MaxPlayers);
        for (int i = 0; i < limit; i++)
        {
            if (bits[i]) mask |= (ushort)(1 << i);
        }
        return mask;
    }

    internal static bool[] UnpackMask(ushort mask, int count)
    {
        int clamped = Math.Clamp(count, 0, MaxPlayers);
        var result = new bool[clamped];
        for (int i = 0; i < clamped; i++)
            result[i] = (mask & (1 << i)) != 0;
        return result;
    }
}

internal sealed class LanRelicRpsHostSession
{
    private readonly List<LanRelicRpsRoundRecord> _currentRounds = new();
    private readonly List<LanRelicRpsFightRecord> _completedFights = new();
    private readonly HashSet<ulong> _activeContenders = new();
    private readonly Dictionary<ulong, LanRelicRpsMove> _pendingMoves = new();

    internal ulong BattleId { get; private set; }
    internal int TreasureRound { get; private set; }
    internal LanRelicRpsContestSpec[] Contests { get; private set; } = [];
    internal int CurrentContestIndex { get; private set; }
    internal int CurrentFightRound { get; private set; }
    internal LanRelicRpsPhase Phase { get; private set; } = LanRelicRpsPhase.Idle;
    internal long PhaseStartedAtMs { get; private set; }
    internal long PhaseDeadlineMs { get; private set; }
    internal int ConsecutiveTies { get; private set; }
    internal LanRelicRpsRoundRecord? LastRevealMoves { get; private set; }
    internal LanRelicRpsRoundOutcome? LastRevealOutcome { get; private set; }
    internal bool LastRevealWasAutoTiebreak { get; private set; }

    internal bool IsActive => Phase is LanRelicRpsPhase.Collecting or LanRelicRpsPhase.Revealing;

    internal LanRelicRpsContestSpec CurrentContest => Contests[CurrentContestIndex];

    internal IReadOnlyList<LanRelicRpsFightRecord> CompletedFights => _completedFights;

    internal void Reset()
    {
        BattleId = 0;
        TreasureRound = 0;
        Contests = [];
        CurrentContestIndex = 0;
        CurrentFightRound = 0;
        Phase = LanRelicRpsPhase.Idle;
        PhaseStartedAtMs = 0;
        PhaseDeadlineMs = 0;
        ConsecutiveTies = 0;
        LastRevealMoves = null;
        LastRevealOutcome = null;
        LastRevealWasAutoTiebreak = false;
        _currentRounds.Clear();
        _completedFights.Clear();
        _activeContenders.Clear();
        _pendingMoves.Clear();
    }

    internal bool Start(ulong battleId, int treasureRound, LanRelicRpsContestSpec[] contests, long nowMs)
    {
        Reset();
        if (battleId == 0 || treasureRound < 0 || contests.Length is < 1 or > LanRelicRpsRules.MaxContests)
            return false;

        foreach (var c in contests)
        {
            if (c.RelicIndex is < 0 or > LanRelicRpsRules.MaxRelicIndex ||
                c.PlayerIds.Length is < 2 or > LanRelicRpsRules.MaxPlayers)
                return false;
            var seen = new HashSet<ulong>();
            foreach (ulong id in c.PlayerIds)
            {
                if (id == 0 || !seen.Add(id))
                    return false;
            }
        }

        BattleId = battleId;
        TreasureRound = treasureRound;
        Contests = contests;
        BeginContest(0, nowMs);
        return true;
    }

    internal bool TrySubmitMove(
        ulong battleId,
        int treasureRound,
        int contestIndex,
        int fightRound,
        ulong playerId,
        LanRelicRpsMove move,
        out bool allReady)
    {
        allReady = false;
        if (Phase != LanRelicRpsPhase.Collecting) return false;
        if (battleId != BattleId || treasureRound != TreasureRound ||
            contestIndex != CurrentContestIndex || fightRound != CurrentFightRound)
            return false;
        if (!LanRelicRpsRules.IsValidPlayableMove(move)) return false;
        if (!_activeContenders.Contains(playerId)) return false;
        if (_pendingMoves.ContainsKey(playerId)) return false;

        _pendingMoves[playerId] = move;
        allReady = _pendingMoves.Count >= _activeContenders.Count;
        return true;
    }

    internal bool ShouldResolveCollection(Func<ulong, bool> isPeerConnected, long nowMs)
    {
        if (Phase != LanRelicRpsPhase.Collecting) return false;
        if (_pendingMoves.Count >= _activeContenders.Count) return true;
        if (nowMs >= PhaseDeadlineMs) return true;

        // If every connected contender has already locked in and the only missing contenders
        // are disconnected, resolve after a short grace period instead of stalling the whole party.
        if (nowMs - PhaseStartedAtMs < LanRelicRpsRules.DisconnectedGraceMs)
            return false;

        bool sawDisconnectedMissing = false;
        foreach (ulong id in _activeContenders)
        {
            if (_pendingMoves.ContainsKey(id)) continue;
            if (isPeerConnected(id)) return false;
            sawDisconnectedMissing = true;
        }
        return sawDisconnectedMissing;
    }

    internal LanRelicRpsRoundOutcome ResolveCurrentRound(long nowMs, Func<int, int> nextRandom)
    {
        if (Phase != LanRelicRpsPhase.Collecting)
            throw new InvalidOperationException("Cannot resolve round outside Collecting phase.");

        LanRelicRpsContestSpec spec = CurrentContest;
        var moves = new LanRelicRpsMove[spec.PlayerIds.Length];
        for (int i = 0; i < spec.PlayerIds.Length; i++)
        {
            ulong pid = spec.PlayerIds[i];
            if (!_activeContenders.Contains(pid))
            {
                moves[i] = LanRelicRpsMove.None;
                continue;
            }
            if (_pendingMoves.TryGetValue(pid, out LanRelicRpsMove chosen))
            {
                moves[i] = chosen;
            }
            else
            {
                moves[i] = LanRelicRpsRules.FromGameMoveInt(PositiveMod(nextRandom(3), 3));
            }
        }

        LanRelicRpsRoundOutcome outcome = LanRelicRpsRules.EvaluateRound(spec.PlayerIds, moves);
        bool autoTiebreak = false;

        bool atFinalCap = _currentRounds.Count >= LanRelicRpsRules.MaxRoundsPerFight - 1;
        bool hitTieCap = outcome.IsTie && ConsecutiveTies >= LanRelicRpsRules.MaxConsecutiveTies;
        if ((atFinalCap && outcome.WinnerId == null) || hitTieCap)
        {
            // Force a deterministic non-tie move split so a fight can never loop infinitely or exceed wire cap.
            // On the final cap round, force a single decisive winner; on consecutive-tie cap, eliminate at least one contender.
            autoTiebreak = true;
            var activeSlots = new List<int>(spec.PlayerIds.Length);
            for (int i = 0; i < spec.PlayerIds.Length; i++)
            {
                if (_activeContenders.Contains(spec.PlayerIds[i]))
                    activeSlots.Add(i);
            }

            LanRelicRpsMove losingMove = LanRelicRpsRules.FromGameMoveInt(PositiveMod(nextRandom(3), 3));
            LanRelicRpsMove winningMove = LanRelicRpsRules.GetWinningCounter(losingMove);
            int winnerPick = PositiveMod(nextRandom(activeSlots.Count), activeSlots.Count);

            for (int k = 0; k < activeSlots.Count; k++)
            {
                int slot = activeSlots[k];
                if (atFinalCap)
                {
                    moves[slot] = k == winnerPick ? winningMove : losingMove;
                }
                else
                {
                    // Guarantee at least one winner (winnerPick) and at least one loser.
                    int forcedLoser = (winnerPick + 1) % activeSlots.Count;
                    if (k == winnerPick) moves[slot] = winningMove;
                    else if (k == forcedLoser) moves[slot] = losingMove;
                    else moves[slot] = PositiveMod(nextRandom(2), 2) == 0 ? winningMove : losingMove;
                }
            }

            outcome = LanRelicRpsRules.EvaluateRound(spec.PlayerIds, moves);
        }

        var record = new LanRelicRpsRoundRecord(moves);
        _currentRounds.Add(record);

        _activeContenders.Clear();
        foreach (ulong survivor in outcome.SurvivorIds)
            _activeContenders.Add(survivor);

        ConsecutiveTies = outcome.IsTie ? ConsecutiveTies + 1 : 0;
        LastRevealMoves = record;
        LastRevealOutcome = outcome;
        LastRevealWasAutoTiebreak = autoTiebreak;

        Phase = LanRelicRpsPhase.Revealing;
        PhaseStartedAtMs = nowMs;

        if (outcome.WinnerId is ulong winnerId)
        {
            _completedFights.Add(new LanRelicRpsFightRecord(
                spec.RelicIndex,
                spec.PlayerIds.ToArray(),
                _currentRounds.ToArray(),
                winnerId));
            PhaseDeadlineMs = nowMs + LanRelicRpsRules.WinnerPauseMs;
        }
        else
        {
            PhaseDeadlineMs = nowMs + LanRelicRpsRules.RevealPauseMs;
        }

        return outcome;
    }

    internal bool TryAdvanceAfterReveal(long nowMs, out bool finishedAllContests)
    {
        finishedAllContests = false;
        if (Phase != LanRelicRpsPhase.Revealing || nowMs < PhaseDeadlineMs)
            return false;

        if (_completedFights.Count > CurrentContestIndex)
        {
            int nextContest = CurrentContestIndex + 1;
            if (nextContest >= Contests.Length)
            {
                Phase = LanRelicRpsPhase.Completed;
                finishedAllContests = true;
                return true;
            }
            BeginContest(nextContest, nowMs);
            return true;
        }

        CurrentFightRound++;
        _pendingMoves.Clear();
        LastRevealMoves = null;
        LastRevealOutcome = null;
        LastRevealWasAutoTiebreak = false;
        Phase = LanRelicRpsPhase.Collecting;
        PhaseStartedAtMs = nowMs;
        PhaseDeadlineMs = nowMs + LanRelicRpsRules.SelectionTimeoutMs;
        return true;
    }

    internal ushort BuildActiveMask()
    {
        if (!IsActive || Contests.Length == 0) return 0;
        ulong[] ids = CurrentContest.PlayerIds;
        ushort mask = 0;
        for (int i = 0; i < ids.Length && i < LanRelicRpsRules.MaxPlayers; i++)
        {
            if (_activeContenders.Contains(ids[i])) mask |= (ushort)(1 << i);
        }
        return mask;
    }

    internal ushort BuildSubmittedMask()
    {
        if (!IsActive || Contests.Length == 0) return 0;
        ulong[] ids = CurrentContest.PlayerIds;
        ushort mask = 0;
        for (int i = 0; i < ids.Length && i < LanRelicRpsRules.MaxPlayers; i++)
        {
            if (_pendingMoves.ContainsKey(ids[i])) mask |= (ushort)(1 << i);
        }
        return mask;
    }

    internal LanRelicRpsMove GetSubmittedMove(ulong playerId) =>
        _pendingMoves.TryGetValue(playerId, out var move) ? move : LanRelicRpsMove.None;

    internal int GetRemainingMs(long nowMs) =>
        (int)Math.Clamp(PhaseDeadlineMs - nowMs, 0, LanRelicRpsRules.MaxRemainingMs);

    private void BeginContest(int contestIndex, long nowMs)
    {
        CurrentContestIndex = contestIndex;
        CurrentFightRound = 0;
        ConsecutiveTies = 0;
        _currentRounds.Clear();
        _pendingMoves.Clear();
        _activeContenders.Clear();
        foreach (ulong pid in Contests[contestIndex].PlayerIds)
            _activeContenders.Add(pid);
        LastRevealMoves = null;
        LastRevealOutcome = null;
        LastRevealWasAutoTiebreak = false;
        Phase = LanRelicRpsPhase.Collecting;
        PhaseStartedAtMs = nowMs;
        PhaseDeadlineMs = nowMs + LanRelicRpsRules.SelectionTimeoutMs;
    }

    private static int PositiveMod(int value, int modulo)
    {
        int r = value % modulo;
        return r < 0 ? r + modulo : r;
    }
}

internal sealed class LanRelicRpsBook
{
    private readonly object _sync = new();
    private LanRelicRpsPolicy _policy;
    private LanRelicRpsViewSnapshot? _view;
    private LanRelicRpsPendingCommit? _pendingCommit;
    private int _version;

    internal LanRelicRpsPolicy Policy
    {
        get { lock (_sync) return _policy; }
    }

    internal int Version
    {
        get { lock (_sync) return _version; }
    }

    internal bool SetPolicy(LanRelicRpsPolicy policy)
    {
        lock (_sync)
        {
            if (_policy == policy) return false;
            _policy = policy;
            _version++;
            return true;
        }
    }

    internal void Reset()
    {
        lock (_sync)
        {
            _policy = default;
            _view = null;
            _pendingCommit = null;
            _version++;
        }
    }

    internal void ClearBattle()
    {
        lock (_sync)
        {
            if (_view == null && _pendingCommit == null) return;
            _view = null;
            _pendingCommit = null;
            _version++;
        }
    }

    internal void SetWaitingView(int treasureRound, LanRelicRpsContestSpec firstContest, int totalContests, long nowMs)
    {
        lock (_sync)
        {
            // Do not overwrite an already received authoritative prompt/reveal for the same treasure round.
            if (_view != null && !_view.WaitingForHost && _view.TreasureRound == treasureRound)
                return;

            int count = firstContest.PlayerIds.Length;
            var active = new bool[count];
            Array.Fill(active, true);
            _version++;
            _view = new LanRelicRpsViewSnapshot(
                BattleId: 0,
                TreasureRound: treasureRound,
                ContestIndex: 0,
                TotalContests: totalContests,
                RelicIndex: firstContest.RelicIndex,
                FightRound: 0,
                Phase: LanRelicRpsPhase.Collecting,
                PlayerIds: firstContest.PlayerIds.ToArray(),
                ActiveMask: active,
                SubmittedMask: new bool[count],
                RevealedMoves: new LanRelicRpsMove[count],
                LocalSelectedMove: LanRelicRpsMove.None,
                WinnerNetId: null,
                IsTie: false,
                WasAutoTiebreak: false,
                WaitingForHost: true,
                LocalDeadlineMs: nowMs + LanRelicRpsRules.SelectionTimeoutMs,
                Version: _version);
        }
    }

    internal void ApplyPrompt(
        ulong battleId,
        int treasureRound,
        int contestIndex,
        int totalContests,
        int relicIndex,
        int fightRound,
        ulong[] playerIds,
        ushort activeMask,
        ushort submittedMask,
        int remainingMs,
        ulong localNetId,
        LanRelicRpsMove? knownLocalMove,
        long nowMs)
    {
        lock (_sync)
        {
            if (_view != null && !_view.WaitingForHost && battleId < _view.BattleId)
                return;

            bool sameRound = _view != null &&
                             !_view.WaitingForHost &&
                             _view.BattleId == battleId &&
                             _view.ContestIndex == contestIndex &&
                             _view.FightRound == fightRound &&
                             _view.Phase == LanRelicRpsPhase.Collecting;

            LanRelicRpsMove localMove = knownLocalMove
                ?? (sameRound ? _view!.LocalSelectedMove : LanRelicRpsMove.None);

            // Preserve local locked-in selection only if local player is still active.
            // Also keep submitted[localSlot] = true so an older in-flight RoundPrompt from the host
            // cannot briefly re-enable the local buttons before our SubmitMove is acknowledged.
            bool[] active = LanRelicRpsRules.UnpackMask(activeMask, playerIds.Length);
            bool[] submitted = LanRelicRpsRules.UnpackMask(submittedMask, playerIds.Length);
            int localSlot = Array.IndexOf(playerIds, localNetId);
            if (localSlot < 0 || !active[localSlot])
                localMove = LanRelicRpsMove.None;
            else if (LanRelicRpsRules.IsValidPlayableMove(localMove))
                submitted[localSlot] = true;

            _version++;
            _view = new LanRelicRpsViewSnapshot(
                BattleId: battleId,
                TreasureRound: treasureRound,
                ContestIndex: contestIndex,
                TotalContests: totalContests,
                RelicIndex: relicIndex,
                FightRound: fightRound,
                Phase: LanRelicRpsPhase.Collecting,
                PlayerIds: playerIds.ToArray(),
                ActiveMask: active,
                SubmittedMask: submitted,
                RevealedMoves: new LanRelicRpsMove[playerIds.Length],
                LocalSelectedMove: localMove,
                WinnerNetId: null,
                IsTie: false,
                WasAutoTiebreak: false,
                WaitingForHost: false,
                LocalDeadlineMs: nowMs + Math.Clamp(remainingMs, 0, LanRelicRpsRules.MaxRemainingMs),
                Version: _version);
        }
    }

    internal void MarkLocalSelected(ulong battleId, int contestIndex, int fightRound, ulong localNetId, LanRelicRpsMove move)
    {
        lock (_sync)
        {
            if (_view == null || _view.WaitingForHost || _view.Phase != LanRelicRpsPhase.Collecting) return;
            if (_view.BattleId != battleId || _view.ContestIndex != contestIndex || _view.FightRound != fightRound) return;
            int idx = Array.IndexOf(_view.PlayerIds, localNetId);
            if (idx < 0 || !_view.ActiveMask[idx]) return;

            bool[] nextSubmitted = _view.SubmittedMask.ToArray();
            nextSubmitted[idx] = true;
            _version++;
            _view = _view with
            {
                SubmittedMask = nextSubmitted,
                LocalSelectedMove = move,
                Version = _version
            };
        }
    }

    internal void ApplyReveal(
        ulong battleId,
        int treasureRound,
        int contestIndex,
        int totalContests,
        int relicIndex,
        int fightRound,
        ulong[] playerIds,
        LanRelicRpsMove[] revealedMoves,
        ulong? winnerNetId,
        bool isTie,
        bool wasAutoTiebreak,
        int remainingMs,
        long nowMs)
    {
        lock (_sync)
        {
            if (_view != null && !_view.WaitingForHost && battleId < _view.BattleId)
                return;

            var active = new bool[playerIds.Length];
            var submitted = new bool[playerIds.Length];
            for (int i = 0; i < revealedMoves.Length && i < playerIds.Length; i++)
            {
                bool threw = LanRelicRpsRules.IsValidPlayableMove(revealedMoves[i]);
                active[i] = threw;
                submitted[i] = threw;
            }

            _version++;
            _view = new LanRelicRpsViewSnapshot(
                BattleId: battleId,
                TreasureRound: treasureRound,
                ContestIndex: contestIndex,
                TotalContests: totalContests,
                RelicIndex: relicIndex,
                FightRound: fightRound,
                Phase: LanRelicRpsPhase.Revealing,
                PlayerIds: playerIds.ToArray(),
                ActiveMask: active,
                SubmittedMask: submitted,
                RevealedMoves: revealedMoves.ToArray(),
                LocalSelectedMove: LanRelicRpsMove.None,
                WinnerNetId: winnerNetId,
                IsTie: isTie,
                WasAutoTiebreak: wasAutoTiebreak,
                WaitingForHost: false,
                LocalDeadlineMs: nowMs + Math.Clamp(remainingMs, 0, LanRelicRpsRules.MaxRemainingMs),
                Version: _version);
        }
    }

    internal void QueueCommit(LanRelicRpsPendingCommit commit)
    {
        lock (_sync)
        {
            _pendingCommit = commit;
            _view = null;
            _version++;
        }
    }

    internal bool TryTakePendingCommit(int expectedTreasureRound, out LanRelicRpsPendingCommit? commit)
    {
        lock (_sync)
        {
            if (_pendingCommit is { } found && found.TreasureRound == expectedTreasureRound)
            {
                _pendingCommit = null;
                _version++;
                commit = found;
                return true;
            }
            commit = null;
            return false;
        }
    }

    internal bool HasAuthoritativeBattleForRound(int treasureRound)
    {
        lock (_sync)
        {
            if (_view != null && !_view.WaitingForHost && _view.TreasureRound == treasureRound)
                return true;
            if (_pendingCommit is { } pending && pending.TreasureRound == treasureRound)
                return true;
            return false;
        }
    }

    internal LanRelicRpsViewSnapshot? SnapshotView()
    {
        lock (_sync) return _view;
    }
}
