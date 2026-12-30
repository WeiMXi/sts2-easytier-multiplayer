using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.TreasureRelicPicking;
using MegaCrit.Sts2.Core.Extensions;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2LanConnect.Scripts;

internal static class LanRelicRpsSync
{
    private const string PatchId = "sts2_lan_connect.relic_rps";
    private const long PolicySyncIntervalMs = 2_000;

    // Static literal reflection handles (Mega Crit Workshop Rule 2 compliant).
    private static readonly FieldInfo? RunStateField =
        AccessTools.DeclaredField(typeof(TreasureRoomRelicSynchronizer), "_runState");
    private static readonly FieldInfo? RngField =
        AccessTools.DeclaredField(typeof(TreasureRoomRelicSynchronizer), "_rng");
    private static readonly FieldInfo? CurrentRelicsField =
        AccessTools.DeclaredField(typeof(TreasureRoomRelicSynchronizer), "_currentRelics");
    private static readonly FieldInfo? VotesField =
        AccessTools.DeclaredField(typeof(TreasureRoomRelicSynchronizer), "_votes");
    private static readonly FieldInfo? PredictedVoteField =
        AccessTools.DeclaredField(typeof(TreasureRoomRelicSynchronizer), "_predictedVote");
    private static readonly FieldInfo? RoundsField =
        AccessTools.DeclaredField(typeof(TreasureRoomRelicSynchronizer), "_rounds");
    private static readonly FieldInfo? CurrentRoundField =
        AccessTools.DeclaredField(typeof(TreasureRoomRelicSynchronizer), "_currentRound");
    private static readonly FieldInfo? VotesChangedField =
        AccessTools.DeclaredField(typeof(TreasureRoomRelicSynchronizer), "VotesChanged");
    private static readonly FieldInfo? RelicsAwardedField =
        AccessTools.DeclaredField(typeof(TreasureRoomRelicSynchronizer), "RelicsAwarded");
    private static readonly MethodInfo? LocalPlayerGetter =
        AccessTools.PropertyGetter(typeof(TreasureRoomRelicSynchronizer), "LocalPlayer");
    private static readonly MethodInfo? AwardRelicsMethod =
        AccessTools.DeclaredMethod(typeof(TreasureRoomRelicSynchronizer), "AwardRelics");
    private static readonly MethodInfo? EndRelicVotingMethod =
        AccessTools.DeclaredMethod(typeof(TreasureRoomRelicSynchronizer), "EndRelicVoting");
    private static readonly MethodInfo? VoteForDummyPlayersMethod =
        AccessTools.DeclaredMethod(typeof(TreasureRoomRelicSynchronizer), "VoteForDummyPlayers");
    private static readonly MethodInfo? FlushBufferedVotesMethod =
        AccessTools.DeclaredMethod(typeof(TreasureRoomRelicSynchronizer), "FlushBufferedVotes");

    private static readonly LanRelicRpsBook Book = new();
    private static readonly LanRelicRpsHostSession HostSession = new();
    private static readonly MessageHandlerDelegate<LanRelicRpsMessage> Handler = HandleMessage;
    private static readonly object HostGate = new();
    private static readonly System.Random HostRandom = new();

    private static INetGameService? _service;
    private static RunState? _run;
    private static long _lastPolicyBroadcastMs;
    private static long _battleSeq;
    private static bool _installed;
    private static bool _handlesResolved;

    // Main-thread frozen treasure synchronizer state while manual RPS is awaiting completion.
    private static TreasureRoomRelicSynchronizer? _frozenSync;
    private static int _frozenRound = -1;
    private static LanRelicRpsContestSpec[] _frozenContests = [];
    private static bool _completingFrozen;
    private static int _pendingCancelRound = -1;

    private static long NowMs => System.Environment.TickCount64;

    internal static bool IsFeatureEnabled =>
        _installed && _handlesResolved && _service is { IsConnected: true } && _run != null && Book.Policy.Enabled;

    internal static bool IsAwaitingRps => _frozenSync != null;

    internal static bool IsHost => _service is NetHostGameService { IsConnected: true };

    internal static ulong LocalNetId => _service?.NetId ?? 0;

    internal static int ViewVersion => Book.Version;

    internal static LanRelicRpsViewSnapshot? SnapshotView() => Book.SnapshotView();

    internal static void Install()
    {
        if (_installed) return;
        _handlesResolved =
            RunStateField != null &&
            RngField != null &&
            CurrentRelicsField != null &&
            VotesField != null &&
            PredictedVoteField != null &&
            RoundsField != null &&
            CurrentRoundField != null &&
            VotesChangedField != null &&
            RelicsAwardedField != null &&
            LocalPlayerGetter != null &&
            AwardRelicsMethod != null &&
            EndRelicVotingMethod != null &&
            VoteForDummyPlayersMethod != null &&
            FlushBufferedVotesMethod != null;

        if (!_handlesResolved)
        {
            Log.Warn("SpireLink relic RPS: required TreasureRoomRelicSynchronizer members not resolved; feature disabled.");
            return;
        }

        var onPicked = AccessTools.DeclaredMethod(
            typeof(TreasureRoomRelicSynchronizer),
            nameof(TreasureRoomRelicSynchronizer.OnPicked),
            [typeof(Player), typeof(int?), typeof(int)]);
        var pickLocally = AccessTools.DeclaredMethod(
            typeof(TreasureRoomRelicSynchronizer),
            nameof(TreasureRoomRelicSynchronizer.PickRelicLocally),
            [typeof(int?)]);
        var beginPicking = AccessTools.DeclaredMethod(
            typeof(TreasureRoomRelicSynchronizer),
            nameof(TreasureRoomRelicSynchronizer.BeginRelicPicking));
        var onRoomExited = AccessTools.DeclaredMethod(
            typeof(TreasureRoomRelicSynchronizer),
            nameof(TreasureRoomRelicSynchronizer.OnRoomExited));
        var completeEmpty = AccessTools.DeclaredMethod(
            typeof(TreasureRoomRelicSynchronizer),
            nameof(TreasureRoomRelicSynchronizer.CompleteWithNoRelics));

        if (onPicked == null || pickLocally == null || beginPicking == null || onRoomExited == null || completeEmpty == null)
        {
            Log.Warn("SpireLink relic RPS: patch targets missing; feature disabled.");
            return;
        }

        var harmony = new Harmony(PatchId);
        try
        {
            harmony.Patch(onPicked, prefix: new HarmonyMethod(typeof(LanRelicRpsSync), nameof(BeforeOnPicked)));
            harmony.Patch(pickLocally, prefix: new HarmonyMethod(typeof(LanRelicRpsSync), nameof(BeforePickRelicLocally)));
            harmony.Patch(beginPicking, prefix: new HarmonyMethod(typeof(LanRelicRpsSync), nameof(BeforeBeginRelicPicking)));
            harmony.Patch(onRoomExited, postfix: new HarmonyMethod(typeof(LanRelicRpsSync), nameof(AfterRoomClosed)));
            harmony.Patch(completeEmpty, postfix: new HarmonyMethod(typeof(LanRelicRpsSync), nameof(AfterRoomClosed)));
            _installed = true;
        }
        catch (Exception ex)
        {
            harmony.UnpatchAll(PatchId);
            Log.Warn("SpireLink relic RPS patch install failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    internal static void Reset()
    {
        DetachService();
        _run = null;
        _lastPolicyBroadcastMs = 0;
        ClearActiveBattleState();
        Book.Reset();
    }

    internal static void Tick()
    {
        RunManager? manager = RunManager.Instance;
        RunState? run = manager is { IsInProgress: true, IsCleaningUp: false, HasRunEnded: false }
            ? manager.DebugOnlyGetState()
            : null;
        INetGameService? service = run != null ? manager?.NetService : null;

        if (run == null || service is not { IsConnected: true } || service is not (NetHostGameService or NetClientGameService))
        {
            if (_service != null || _run != null || _frozenSync != null)
                Reset();
            return;
        }

        if (!ReferenceEquals(service, _service) || !ReferenceEquals(run, _run))
        {
            DetachService();
            ClearActiveBattleState();
            _service = service;
            _run = run;
            _lastPolicyBroadcastMs = 0;
            Book.Reset();
            _service.RegisterMessageHandler(Handler);
            if (LanClientPolicies.RelicRpsFor(service) is { } cached)
                Book.SetPolicy(cached);
            if (_service is NetHostGameService)
                BroadcastHostPolicy(force: true);
        }
        else if (_service is NetHostGameService)
        {
            BroadcastHostPolicy(force: false);
            TickHostSession();
        }

        DrainPendingCancelAndCommit();
    }

    internal static bool TrySubmitLocalMove(LanRelicRpsMove move)
    {
        if (SpectatorSession.IsSpectating || LanProxySync.IsLocallyTakenOver)
            return false;
        if (!LanRelicRpsRules.IsValidPlayableMove(move))
            return false;
        if (_service is not { IsConnected: true } service)
            return false;

        LanRelicRpsViewSnapshot? view = Book.SnapshotView();
        if (view == null || view.WaitingForHost || view.Phase != LanRelicRpsPhase.Collecting)
            return false;

        ulong localId = service.NetId;
        int slot = Array.IndexOf(view.PlayerIds, localId);
        if (slot < 0 || !view.ActiveMask[slot] || view.SubmittedMask[slot])
            return false;

        if (service is NetHostGameService)
            return TryHostRecordMove(view.BattleId, view.TreasureRound, view.ContestIndex, view.FightRound, localId, move);

        try
        {
            service.SendMessage(new LanRelicRpsMessage
            {
                Op = LanRelicRpsOp.SubmitMove,
                BattleId = view.BattleId,
                TreasureRound = view.TreasureRound,
                ContestIndex = (byte)view.ContestIndex,
                FightRound = (byte)view.FightRound,
                Move = move
            });
            Book.MarkLocalSelected(view.BattleId, view.ContestIndex, view.FightRound, localId, move);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("SpireLink relic RPS submit send failed: " + ex.GetType().Name);
            return false;
        }
    }

    internal static bool TrySubmitProxyMove(ulong targetPlayerId, LanRelicRpsMove move)
    {
        if (_service is not NetHostGameService { IsConnected: true }) return false;
        if (!LanProxySync.IsHostFeatureEnabled || !LanProxySync.IsPlayerTakenOver(targetPlayerId))
            return false;
        if (!LanRelicRpsRules.IsValidPlayableMove(move))
            return false;

        LanRelicRpsViewSnapshot? view = Book.SnapshotView();
        if (view == null || view.WaitingForHost || view.Phase != LanRelicRpsPhase.Collecting)
            return false;

        return TryHostRecordMove(view.BattleId, view.TreasureRound, view.ContestIndex, view.FightRound, targetPlayerId, move);
    }

    internal static bool TryGetRelicDisplayInfo(int relicIndex, out string title, out Texture2D? icon)
    {
        title = $"遗物 #{relicIndex + 1}";
        icon = null;
        TreasureRoomRelicSynchronizer? sync = _frozenSync ?? RunManager.Instance?.TreasureRoomRelicSynchronizer;
        IReadOnlyList<RelicModel>? relics = sync?.CurrentRelics;
        if (relics == null || relicIndex < 0 || relicIndex >= relics.Count)
            return false;

        RelicModel relic = relics[relicIndex];
        title = FormatLoc(relic.Title, relic.Id?.Entry ?? title);
        try { icon = relic.Icon; } catch (Exception) { icon = null; }
        return true;
    }

    // --- Harmony hooks ---

    private static bool BeforePickRelicLocally(TreasureRoomRelicSynchronizer __instance) =>
        !ReferenceEquals(_frozenSync, __instance);

    private static void BeforeBeginRelicPicking(TreasureRoomRelicSynchronizer __instance)
    {
        if (_service is NetHostGameService || _frozenSync != null)
        {
            ClearActiveBattleState();
            return;
        }

        // On clients, clear any leftover Cancel from a prior treasure room while preserving
        // an early authoritative RoundPrompt/Commit that the host may already have sent for round 0.
        if (ReferenceEquals(RunManager.Instance?.TreasureRoomRelicSynchronizer, __instance) &&
            !Book.HasAuthoritativeBattleForRound(0))
        {
            Volatile.Write(ref _pendingCancelRound, -1);
        }
    }

    private static void AfterRoomClosed(TreasureRoomRelicSynchronizer __instance)
    {
        if (_completingFrozen) return;
        if (ReferenceEquals(_frozenSync, __instance))
        {
            if (_service is NetHostGameService)
                SendCancelFromHost(_frozenRound);
            ClearActiveBattleState();
        }
        else if (ReferenceEquals(RunManager.Instance?.TreasureRoomRelicSynchronizer, __instance))
        {
            ClearActiveBattleState();
        }
    }

    private static bool BeforeOnPicked(TreasureRoomRelicSynchronizer __instance, Player __0, int? __1, int __2)
    {
        if (!_installed || !_handlesResolved || _completingFrozen)
            return true;

        int currentRound = CurrentRoundField?.GetValue(__instance) is int r ? r : 0;

        // While a round is frozen awaiting manual RPS, drop late/duplicate picks for this or older rounds;
        // let future-round votes fall through so vanilla buffers them into _bufferedVotes.
        if (ReferenceEquals(_frozenSync, __instance))
            return __2 > currentRound;

        if (!ShouldIntercept(__instance, currentRound))
            return true;

        if (__2 != currentRound)
            return true;

        if (CurrentRelicsField?.GetValue(__instance) is not List<RelicModel> currentRelics || currentRelics.Count == 0)
            return true;

        if (__1.HasValue && (__1.Value < 0 || __1.Value >= currentRelics.Count))
            return true;

        if (RunStateField?.GetValue(__instance) is not IRunState runState || runState.Players.Count <= 1)
            return true;

        if (VotesField?.GetValue(__instance) is not List<TreasureRoomRelicSynchronizer.PlayerVote> votes)
            return true;

        int slot = runState.GetPlayerSlotIndex(__0);
        if (slot < 0 || slot >= votes.Count)
            return true;

        // Check whether recording this vote completes all votes for the current round.
        for (int i = 0; i < votes.Count; i++)
        {
            if (i == slot) continue;
            if (!votes[i].voteReceived) return true;
        }

        // All votes will now be received; check if any relic has 2+ voters.
        LanRelicRpsContestSpec[] contests = BuildContestsPreview(runState, currentRelics.Count, votes, slot, __1);
        if (contests.Length == 0)
            return true;

        // Take over completion of this round! Record the final vote and clear predicted vote exactly as vanilla does.
        votes[slot].index = __1;
        votes[slot].voteReceived = true;
        InvokeVotesChanged(__instance);

        var predicted = PredictedVoteField?.GetValue(__instance) as TreasureRoomRelicSynchronizer.PlayerVote;
        if (predicted != null)
        {
            PredictedVoteField!.SetValue(__instance, null);
            Player? localPlayer = LocalPlayerGetter?.Invoke(__instance, null) as Player;
            if (localPlayer != null)
            {
                int localSlot = runState.GetPlayerSlotIndex(localPlayer);
                if (localSlot >= 0 && localSlot < votes.Count && votes[localSlot].index != predicted.index)
                    InvokeVotesChanged(__instance);
            }
        }

        _frozenSync = __instance;
        _frozenRound = currentRound;
        _frozenContests = contests;

        if (_service is NetHostGameService)
        {
            StartHostBattle(currentRound, contests);
        }
        else
        {
            Book.SetWaitingView(currentRound, contests[0], contests.Length, NowMs);
            DrainPendingCancelAndCommit();
        }

        return false;
    }

    // --- Host battle lifecycle ---

    private static void StartHostBattle(int treasureRound, LanRelicRpsContestSpec[] contests)
    {
        ulong battleId = NextBattleId();
        long now = NowMs;
        bool started;
        lock (HostGate)
        {
            started = HostSession.Start(battleId, treasureRound, contests, now);
        }

        if (!started)
        {
            Log.Warn("SpireLink relic RPS: failed to initialize host session; falling back to vanilla.");
            SendCancelFromHost(treasureRound);
            FallbackFrozenToVanilla();
            return;
        }

        BroadcastCurrentHostPrompt(now);
    }

    private static bool TryHostRecordMove(
        ulong battleId, int treasureRound, int contestIndex, int fightRound, ulong playerId, LanRelicRpsMove move)
    {
        bool accepted;
        bool allReady;
        long now = NowMs;
        lock (HostGate)
        {
            accepted = HostSession.TrySubmitMove(battleId, treasureRound, contestIndex, fightRound, playerId, move, out allReady);
        }

        if (!accepted) return false;

        if (allReady)
            ResolveHostRound(now);
        else
            BroadcastCurrentHostPrompt(now);

        return true;
    }

    private static void TickHostSession()
    {
        if (_service is not NetHostGameService host) return;
        long now = NowMs;

        bool shouldResolve = false;
        bool shouldAdvance = false;
        bool finishedAll = false;
        LanRelicRpsFightRecord[]? finalFights = null;
        ulong finalBattleId = 0;
        int finalRound = 0;

        lock (HostGate)
        {
            if (!HostSession.IsActive) return;

            if (HostSession.Phase == LanRelicRpsPhase.Collecting)
            {
                shouldResolve = HostSession.ShouldResolveCollection(id => IsPeerConnectedOnHost(host, id), now);
            }
            else if (HostSession.Phase == LanRelicRpsPhase.Revealing)
            {
                shouldAdvance = HostSession.TryAdvanceAfterReveal(now, out finishedAll);
                if (shouldAdvance && finishedAll)
                {
                    finalFights = HostSession.CompletedFights.ToArray();
                    finalBattleId = HostSession.BattleId;
                    finalRound = HostSession.TreasureRound;
                    HostSession.Reset();
                }
            }
        }

        if (shouldResolve)
        {
            ResolveHostRound(now);
        }
        else if (shouldAdvance)
        {
            if (finishedAll && finalFights != null)
                BroadcastAndQueueCommit(finalBattleId, finalRound, finalFights);
            else
                BroadcastCurrentHostPrompt(now);
        }
    }

    private static void ResolveHostRound(long nowMs)
    {
        ulong battleId;
        int treasureRound;
        int contestIndex;
        int totalContests;
        int relicIndex;
        int fightRound;
        ulong[] playerIds;
        LanRelicRpsMove[] revealedMoves;
        ulong? winnerId;
        bool isTie;
        bool autoTiebreak;
        int remainingMs;

        lock (HostGate)
        {
            if (HostSession.Phase != LanRelicRpsPhase.Collecting) return;
            LanRelicRpsRoundOutcome outcome = HostSession.ResolveCurrentRound(nowMs, max => HostRandom.Next(max));
            battleId = HostSession.BattleId;
            treasureRound = HostSession.TreasureRound;
            contestIndex = HostSession.CurrentContestIndex;
            totalContests = HostSession.Contests.Length;
            relicIndex = HostSession.CurrentContest.RelicIndex;
            fightRound = HostSession.CurrentFightRound;
            playerIds = HostSession.CurrentContest.PlayerIds.ToArray();
            revealedMoves = HostSession.LastRevealMoves!.Moves.ToArray();
            winnerId = outcome.WinnerId;
            isTie = outcome.IsTie;
            autoTiebreak = HostSession.LastRevealWasAutoTiebreak;
            remainingMs = HostSession.GetRemainingMs(nowMs);
        }

        Book.ApplyReveal(
            battleId, treasureRound, contestIndex, totalContests, relicIndex, fightRound,
            playerIds, revealedMoves, winnerId, isTie, autoTiebreak, remainingMs, nowMs);

        byte flags = 0;
        if (isTie) flags |= LanRelicRpsMessage.FlagPrimary;
        if (autoTiebreak) flags |= LanRelicRpsMessage.FlagSecondary;

        SendFromHost(new LanRelicRpsMessage
        {
            Op = LanRelicRpsOp.RoundReveal,
            Flags = flags,
            BattleId = battleId,
            TreasureRound = treasureRound,
            ContestIndex = (byte)contestIndex,
            TotalContests = (byte)totalContests,
            RelicIndex = (byte)relicIndex,
            FightRound = (byte)fightRound,
            RemainingMs = remainingMs,
            WinnerNetId = winnerId ?? 0,
            PlayerIds = playerIds,
            RevealedMoves = revealedMoves
        });
    }

    private static void BroadcastCurrentHostPrompt(long nowMs)
    {
        ulong battleId;
        int treasureRound;
        int contestIndex;
        int totalContests;
        int relicIndex;
        int fightRound;
        ulong[] playerIds;
        ushort activeMask;
        ushort submittedMask;
        int remainingMs;
        LanRelicRpsMove localMove;
        ulong localId = LocalNetId;

        lock (HostGate)
        {
            if (HostSession.Phase != LanRelicRpsPhase.Collecting) return;
            battleId = HostSession.BattleId;
            treasureRound = HostSession.TreasureRound;
            contestIndex = HostSession.CurrentContestIndex;
            totalContests = HostSession.Contests.Length;
            relicIndex = HostSession.CurrentContest.RelicIndex;
            fightRound = HostSession.CurrentFightRound;
            playerIds = HostSession.CurrentContest.PlayerIds.ToArray();
            activeMask = HostSession.BuildActiveMask();
            submittedMask = HostSession.BuildSubmittedMask();
            remainingMs = HostSession.GetRemainingMs(nowMs);
            localMove = HostSession.GetSubmittedMove(localId);
        }

        Book.ApplyPrompt(
            battleId, treasureRound, contestIndex, totalContests, relicIndex, fightRound,
            playerIds, activeMask, submittedMask, remainingMs, localId, localMove, nowMs);

        SendFromHost(new LanRelicRpsMessage
        {
            Op = LanRelicRpsOp.RoundPrompt,
            BattleId = battleId,
            TreasureRound = treasureRound,
            ContestIndex = (byte)contestIndex,
            TotalContests = (byte)totalContests,
            RelicIndex = (byte)relicIndex,
            FightRound = (byte)fightRound,
            RemainingMs = remainingMs,
            ActiveMask = activeMask,
            SubmittedMask = submittedMask,
            PlayerIds = playerIds
        });
    }

    private static void BroadcastAndQueueCommit(ulong battleId, int treasureRound, LanRelicRpsFightRecord[] fights)
    {
        SendFromHost(new LanRelicRpsMessage
        {
            Op = LanRelicRpsOp.Commit,
            BattleId = battleId,
            TreasureRound = treasureRound,
            Fights = fights
        });

        Book.QueueCommit(new LanRelicRpsPendingCommit(battleId, treasureRound, fights));
        DrainPendingCancelAndCommit();
    }

    // --- Network message handling ---

    private static void BroadcastHostPolicy(bool force)
    {
        if (_service is not NetHostGameService { IsConnected: true } host) return;
        if (!force && IsAwaitingRps) return;
        bool enabled = LanConnectConfig.ExperimentalRelicRps;
        bool changed = Book.SetPolicy(new LanRelicRpsPolicy(enabled));
        long now = NowMs;
        if (!force && !changed && now - _lastPolicyBroadcastMs < PolicySyncIntervalMs)
            return;

        _lastPolicyBroadcastMs = now;
        try
        {
            host.SendMessage(new LanRelicRpsMessage
            {
                Op = LanRelicRpsOp.Policy,
                Flags = enabled ? LanRelicRpsMessage.FlagPrimary : (byte)0
            });
        }
        catch (Exception ex)
        {
            Log.Warn("SpireLink relic RPS policy broadcast failed: " + ex.GetType().Name);
        }
    }

    private static void HandleMessage(LanRelicRpsMessage msg, ulong senderId)
    {
        if (!msg.Valid || _service == null || _run == null) return;

        switch (msg.Op)
        {
            case LanRelicRpsOp.Policy:
                if (_service is not NetClientGameService policyClient || senderId != policyClient.HostNetId) return;
                Book.SetPolicy(new LanRelicRpsPolicy((msg.Flags & LanRelicRpsMessage.FlagPrimary) != 0));
                break;

            case LanRelicRpsOp.SubmitMove:
                if (_service is not NetHostGameService) return;
                if (SpectatorSession.IsHostSpectator(senderId)) return;
                if (LanProxySync.IsPlayerTakenOver(senderId)) return;
                TryHostRecordMove(msg.BattleId, msg.TreasureRound, msg.ContestIndex, msg.FightRound, senderId, msg.Move);
                break;

            case LanRelicRpsOp.RoundPrompt:
                if (_service is not NetClientGameService promptClient || senderId != promptClient.HostNetId) return;
                Volatile.Write(ref _pendingCancelRound, -1);
                Book.ApplyPrompt(
                    msg.BattleId, msg.TreasureRound, msg.ContestIndex, msg.TotalContests,
                    msg.RelicIndex, msg.FightRound, msg.PlayerIds, msg.ActiveMask, msg.SubmittedMask,
                    msg.RemainingMs, promptClient.NetId, knownLocalMove: null, NowMs);
                break;

            case LanRelicRpsOp.RoundReveal:
                if (_service is not NetClientGameService revealClient || senderId != revealClient.HostNetId) return;
                Volatile.Write(ref _pendingCancelRound, -1);
                bool isTie = (msg.Flags & LanRelicRpsMessage.FlagPrimary) != 0;
                bool wasAuto = (msg.Flags & LanRelicRpsMessage.FlagSecondary) != 0;
                ulong? winner = msg.WinnerNetId != 0 ? msg.WinnerNetId : null;
                Book.ApplyReveal(
                    msg.BattleId, msg.TreasureRound, msg.ContestIndex, msg.TotalContests,
                    msg.RelicIndex, msg.FightRound, msg.PlayerIds, msg.RevealedMoves,
                    winner, isTie, wasAuto, msg.RemainingMs, NowMs);
                break;

            case LanRelicRpsOp.Commit:
                if (_service is not NetClientGameService commitClient || senderId != commitClient.HostNetId) return;
                Volatile.Write(ref _pendingCancelRound, -1);
                Book.QueueCommit(new LanRelicRpsPendingCommit(msg.BattleId, msg.TreasureRound, msg.Fights));
                break;

            case LanRelicRpsOp.Cancel:
                if (_service is not NetClientGameService cancelClient || senderId != cancelClient.HostNetId) return;
                Volatile.Write(ref _pendingCancelRound, msg.TreasureRound);
                Book.ClearBattle();
                break;
        }
    }

    // --- Main-thread commit application (exact vanilla AwardRelics + OnPicked continuation) ---

    private static void DrainPendingCancelAndCommit()
    {
        TreasureRoomRelicSynchronizer? sync = _frozenSync;
        if (sync == null || _completingFrozen) return;

        int cancelRound = Volatile.Read(ref _pendingCancelRound);
        if (cancelRound == _frozenRound)
        {
            Volatile.Write(ref _pendingCancelRound, -1);
            FallbackFrozenToVanilla();
            return;
        }

        if (!Book.TryTakePendingCommit(_frozenRound, out LanRelicRpsPendingCommit? commit) || commit == null)
            return;

        if (!LanRelicRpsRules.ValidateBatchCommit(_frozenContests, commit.Fights, out string error))
        {
            Log.Warn("SpireLink relic RPS: commit validation failed (" + error + "); falling back to vanilla.");
            FallbackFrozenToVanilla();
            return;
        }

        CompleteFrozenRoundWithFights(sync, commit.Fights);
    }

    private static void CompleteFrozenRoundWithFights(TreasureRoomRelicSynchronizer sync, LanRelicRpsFightRecord[] fights)
    {
        bool shouldFlushNextRound = false;
        _completingFrozen = true;
        try
        {
            if (RunStateField?.GetValue(sync) is not IRunState runState ||
                RngField?.GetValue(sync) is not Rng rng ||
                CurrentRelicsField?.GetValue(sync) is not List<RelicModel> currentRelics ||
                VotesField?.GetValue(sync) is not List<TreasureRoomRelicSynchronizer.PlayerVote> votes)
            {
                ClearFrozenFieldsOnly();
                LanRelicRpsOverlay.Clear();
                return;
            }

            int currentRound = CurrentRoundField?.GetValue(sync) is int cr ? cr : 0;
            int totalRounds = RoundsField?.GetValue(sync) is int tr ? tr : 1;

            var votesByRelic = new List<Player>[currentRelics.Count];
            for (int i = 0; i < currentRelics.Count; i++)
                votesByRelic[i] = new List<Player>();

            for (int i = 0; i < votes.Count && i < runState.Players.Count; i++)
            {
                if (votes[i].index is int picked && picked >= 0 && picked < currentRelics.Count)
                    votesByRelic[picked].Add(runState.Players[i]);
            }

            var fightByRelic = new Dictionary<int, LanRelicRpsFightRecord>(fights.Length);
            foreach (var f in fights)
                fightByRelic[f.RelicIndex] = f;

            var results = new List<RelicPickingResult>(currentRelics.Count);
            var unvotedIndices = new List<int>();

            for (int relicIdx = 0; relicIdx < currentRelics.Count; relicIdx++)
            {
                RelicModel relic = currentRelics[relicIdx];
                List<Player> voters = votesByRelic[relicIdx];
                if (voters.Count == 0)
                {
                    unvotedIndices.Add(relicIdx);
                }
                else if (voters.Count == 1)
                {
                    results.Add(new RelicPickingResult
                    {
                        type = RelicPickingResultType.OnlyOnePlayerVoted,
                        relic = relic,
                        relicIndex = relicIdx,
                        player = voters[0]
                    });
                }
                else
                {
                    if (!fightByRelic.TryGetValue(relicIdx, out LanRelicRpsFightRecord? manualFight))
                    {
                        Log.Warn($"SpireLink relic RPS: missing fight for relic {relicIdx}; falling back to vanilla RNG.");
                        var possibleMoves = Enum.GetValues<RelicPickingFightMove>();
                        results.Add(RelicPickingResult.GenerateRelicFight(
                            voters, relic, relicIdx, () => rng.NextItem(possibleMoves)));
                    }
                    else
                    {
                        results.Add(BuildGameFightResult(voters, relic, relicIdx, manualFight));
                    }
                }
            }

            // Consolation prizes & skipped relics: exact vanilla ordering and RNG usage.
            var losers = new List<Player>();
            foreach (Player p in runState.Players)
            {
                bool alreadyWon = results.Exists(r => r.player == p);
                int slot = runState.GetPlayerSlotIndex(p);
                bool skipped = slot >= 0 && slot < votes.Count && votes[slot].voteReceived && !votes[slot].index.HasValue;
                if (!alreadyWon && !skipped)
                    losers.Add(p);
            }

            unvotedIndices.StableShuffle(rng);
            for (int i = 0; i < unvotedIndices.Count; i++)
            {
                int idx = unvotedIndices[i];
                RelicModel relic = currentRelics[idx];
                if (i < losers.Count)
                {
                    results.Add(new RelicPickingResult
                    {
                        type = RelicPickingResultType.ConsolationPrize,
                        player = losers[i],
                        relicIndex = idx,
                        relic = relic
                    });
                }
                else if (currentRound >= totalRounds - 1)
                {
                    results.Add(new RelicPickingResult
                    {
                        type = RelicPickingResultType.Skipped,
                        player = null,
                        relicIndex = idx,
                        relic = relic
                    });
                }
            }

            foreach (RelicPickingResult result in results)
                currentRelics.Remove(result.relic);

            bool isFinished = currentRound >= totalRounds - 1;
            ClearFrozenFieldsOnly();
            Book.ClearBattle();
            LanRelicRpsOverlay.Clear();

            var awardedHandler = RelicsAwardedField?.GetValue(sync) as Action<List<RelicPickingResult>, bool>;
            awardedHandler?.Invoke(results, isFinished);

            shouldFlushNextRound = AdvanceRoundAfterAward(sync, votes, currentRound, totalRounds);
        }
        finally
        {
            _completingFrozen = false;
        }

        // Flush next-round buffered votes after clearing _completingFrozen so a contested round 1
        // is still intercepted by BeforeOnPicked instead of silently falling back to vanilla.
        if (shouldFlushNextRound)
        {
            VoteForDummyPlayersMethod?.Invoke(sync, null);
            FlushBufferedVotesMethod?.Invoke(sync, null);
        }
    }

    private static void FallbackFrozenToVanilla()
    {
        TreasureRoomRelicSynchronizer? sync = _frozenSync;
        if (sync == null) return;

        bool shouldFlushNextRound = false;
        _completingFrozen = true;
        try
        {
            int currentRound = CurrentRoundField?.GetValue(sync) is int cr ? cr : 0;
            int totalRounds = RoundsField?.GetValue(sync) is int tr ? tr : 1;
            var votes = VotesField?.GetValue(sync) as List<TreasureRoomRelicSynchronizer.PlayerVote>;

            ClearFrozenFieldsOnly();
            Book.ClearBattle();
            LanRelicRpsOverlay.Clear();
            lock (HostGate) HostSession.Reset();

            AwardRelicsMethod?.Invoke(sync, null);
            if (votes != null)
                shouldFlushNextRound = AdvanceRoundAfterAward(sync, votes, currentRound, totalRounds);
        }
        finally
        {
            _completingFrozen = false;
        }

        if (shouldFlushNextRound)
        {
            VoteForDummyPlayersMethod?.Invoke(sync, null);
            FlushBufferedVotesMethod?.Invoke(sync, null);
        }
    }

    private static bool AdvanceRoundAfterAward(
        TreasureRoomRelicSynchronizer sync,
        List<TreasureRoomRelicSynchronizer.PlayerVote> votes,
        int previousRound,
        int totalRounds)
    {
        int nextRound = previousRound + 1;
        CurrentRoundField?.SetValue(sync, nextRound);
        if (nextRound >= totalRounds)
        {
            EndRelicVotingMethod?.Invoke(sync, null);
            return false;
        }

        foreach (var vote in votes)
            vote.voteReceived = false;

        return true;
    }

    internal static RelicPickingResult BuildGameFightResult(
        List<Player> voters,
        RelicModel relic,
        int relicIndex,
        LanRelicRpsFightRecord record)
    {
        var fight = new RelicPickingFight();
        fight.playersInvolved.AddRange(voters);

        foreach (LanRelicRpsRoundRecord round in record.Rounds)
        {
            var gameRound = new RelicPickingFightRound();
            for (int i = 0; i < round.Moves.Length; i++)
            {
                LanRelicRpsMove m = round.Moves[i];
                gameRound.moves.Add(m == LanRelicRpsMove.None
                    ? null
                    : (RelicPickingFightMove)LanRelicRpsRules.ToGameMoveInt(m));
            }
            fight.rounds.Add(gameRound);
        }

        Player winner = voters.First(p => p.NetId == record.WinnerNetId);
        return new RelicPickingResult
        {
            type = RelicPickingResultType.FoughtOver,
            relic = relic,
            relicIndex = relicIndex,
            player = winner,
            fight = fight
        };
    }

    // --- Helpers ---

    private static bool ShouldIntercept(TreasureRoomRelicSynchronizer sync, int currentRound)
    {
        if (!_installed || !_handlesResolved || _service is not { IsConnected: true } || _run == null)
            return false;
        if (!Book.Policy.Enabled && !Book.HasAuthoritativeBattleForRound(currentRound))
            return false;
        RunManager? manager = RunManager.Instance;
        if (manager == null || manager.IsSingleplayerOrFakeMultiplayer) return false;
        return ReferenceEquals(manager.TreasureRoomRelicSynchronizer, sync);
    }

    private static LanRelicRpsContestSpec[] BuildContestsPreview(
        IRunState runState,
        int relicCount,
        List<TreasureRoomRelicSynchronizer.PlayerVote> votes,
        int incomingSlot,
        int? incomingIndex)
    {
        var byRelic = new Dictionary<int, List<ulong>>(relicCount);
        for (int i = 0; i < votes.Count && i < runState.Players.Count; i++)
        {
            int? pick = i == incomingSlot ? incomingIndex : votes[i].index;
            if (pick is not int idx || idx < 0 || idx >= relicCount) continue;
            if (!byRelic.TryGetValue(idx, out var list))
            {
                list = new List<ulong>(2);
                byRelic[idx] = list;
            }
            list.Add(runState.Players[i].NetId);
        }

        var contests = new List<LanRelicRpsContestSpec>();
        for (int relicIdx = 0; relicIdx < relicCount; relicIdx++)
        {
            if (byRelic.TryGetValue(relicIdx, out var voters) && voters.Count > 1)
                contests.Add(new LanRelicRpsContestSpec(relicIdx, voters.ToArray()));
        }
        return contests.ToArray();
    }

    private static void InvokeVotesChanged(TreasureRoomRelicSynchronizer sync)
    {
        if (VotesChangedField?.GetValue(sync) is Action handler)
            handler.Invoke();
    }

    private static bool IsPeerConnectedOnHost(NetHostGameService host, ulong playerId)
    {
        if (playerId == host.NetId) return true;
        var peers = host.ConnectedPeers;
        for (int i = 0; i < peers.Count; i++)
        {
            if (peers[i].peerId == playerId && peers[i].readyForBroadcasting)
                return true;
        }
        return false;
    }

    private static void SendFromHost(LanRelicRpsMessage msg)
    {
        if (_service is not NetHostGameService { IsConnected: true } host) return;
        try { host.SendMessage(msg); }
        catch (Exception ex) { Log.Warn("SpireLink relic RPS host send failed: " + ex.GetType().Name); }
    }

    private static void SendCancelFromHost(int treasureRound)
    {
        ulong battleId;
        lock (HostGate) battleId = HostSession.BattleId;
        SendFromHost(new LanRelicRpsMessage
        {
            Op = LanRelicRpsOp.Cancel,
            BattleId = battleId,
            TreasureRound = Math.Max(0, treasureRound)
        });
    }

    private static void ClearFrozenFieldsOnly()
    {
        _frozenSync = null;
        _frozenRound = -1;
        _frozenContests = [];
    }

    private static void ClearActiveBattleState()
    {
        ClearFrozenFieldsOnly();
        Volatile.Write(ref _pendingCancelRound, -1);
        lock (HostGate) HostSession.Reset();
        Book.ClearBattle();
        LanRelicRpsOverlay.Clear();
    }

    private static void DetachService()
    {
        if (_service != null)
        {
            try { _service.UnregisterMessageHandler(Handler); } catch (Exception) { }
            _service = null;
        }
    }

    private static ulong NextBattleId()
    {
        long seq = Interlocked.Increment(ref _battleSeq) & 0xFFFF;
        ulong ts = (ulong)NowMs;
        ulong id = (ts << 16) ^ (ulong)seq;
        return id == 0 ? 1UL : id;
    }

    private static string FormatLoc(LocString? loc, string fallback)
    {
        if (loc == null) return fallback;
        try
        {
            string text = loc.GetFormattedText();
            return string.IsNullOrWhiteSpace(text) ? fallback : text;
        }
        catch (Exception)
        {
            return fallback;
        }
    }
}
