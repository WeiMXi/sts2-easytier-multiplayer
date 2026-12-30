using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Models;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2LanConnect.Scripts;

internal readonly record struct LanProxyPeerInfo(
    ulong NetId,
    string DisplayName,
    int Hp,
    int MaxHp,
    int Block,
    int Energy,
    int MaxEnergy,
    bool IsAlive,
    bool IsTakenOver,
    bool HasEndedTurn,
    bool HasPendingChoice);

internal readonly record struct LanProxyCardInfo(
    int HandIndex,
    string Title,
    string CostText,
    bool Playable,
    TargetType TargetType);

internal readonly record struct LanProxyPotionInfo(
    int SlotIndex,
    string Title,
    bool UsableNow,
    TargetType TargetType);

internal readonly record struct LanProxyTargetInfo(
    int Index,
    string Label,
    Creature Creature,
    bool IsEnemy);

internal readonly record struct LanProxyOptionInfo(
    int Index,
    string Title,
    bool Enabled);

internal sealed record LanProxyPendingChoiceInfo(
    ulong PlayerNetId,
    uint ChoiceId,
    string Prompt,
    PlayerChoiceType ChoiceType,
    bool SingleIndex,
    int MinSelect,
    int MaxSelect,
    bool CanSkip,
    IReadOnlyList<CardModel> Candidates);

internal static class LanProxySync
{
    private const string PatchId = "sts2_lan_connect.host_proxy";
    private const long PolicySyncIntervalMs = 2_000;
    private const long StagedChoiceTtlMs = 5_000;

    private static readonly MethodInfo? EnqueueActionMethod =
        AccessTools.DeclaredMethod(typeof(ActionQueueSynchronizer), "EnqueueAction", [typeof(GameAction), typeof(ulong)]);
    private static readonly MethodInfo? OnReceivePlayerChoiceMethod =
        AccessTools.DeclaredMethod(typeof(PlayerChoiceSynchronizer), "OnReceivePlayerChoice",
            [typeof(Player), typeof(uint), typeof(NetPlayerChoiceResult)]);
    private static readonly MethodInfo? ChooseOptionForEventMethod =
        AccessTools.DeclaredMethod(typeof(EventSynchronizer), "ChooseOptionForEvent", [typeof(Player), typeof(int)]);
    private static readonly MethodInfo? PlayerVotedForSharedOptionMethod =
        AccessTools.DeclaredMethod(typeof(EventSynchronizer), "PlayerVotedForSharedOptionIndex", [typeof(Player), typeof(uint), typeof(uint)]);
    private static readonly FieldInfo? EventPageIndexField =
        AccessTools.DeclaredField(typeof(EventSynchronizer), "_pageIndex");
    private static readonly MethodInfo? RestChooseOptionMethod =
        AccessTools.DeclaredMethod(typeof(RestSiteSynchronizer), "ChooseOption", [typeof(Player), typeof(int)]);
    private static readonly MethodInfo? RestSkippedMethod =
        AccessTools.DeclaredMethod(typeof(RestSiteSynchronizer), "HandleRestSiteSkippedMessage", [typeof(RestSiteSkippedMessage), typeof(ulong)]);
    private static readonly FieldInfo? TreasureRoundField =
        AccessTools.DeclaredField(typeof(TreasureRoomRelicSynchronizer), "_currentRound");
    private static readonly FieldInfo? HandSelectionTcsField =
        AccessTools.DeclaredField(typeof(NPlayerHand), "_selectionCompletionSource");

    private static readonly LanProxyBook Book = new();
    private static readonly MessageHandlerDelegate<LanProxyMessage> Handler = HandleMessage;

    private sealed record StagedChoice(
        string Prompt,
        PlayerChoiceType ChoiceType,
        bool SingleIndex,
        int MinSelect,
        int MaxSelect,
        bool CanSkip,
        CardModel[] Candidates,
        long CreatedAtMs);

    private static readonly Dictionary<ulong, StagedChoice> StagedChoices = new();
    private static readonly Dictionary<ulong, LanProxyPendingChoiceInfo> PendingChoices = new();
    private static readonly object ChoiceGate = new();

    private static INetGameService? _service;
    private static RunState? _run;
    private static long _lastPolicyBroadcastMs;
    private static bool _installed;
    private static int _uiVersion;

    internal static int Version => Book.Version + Volatile.Read(ref _uiVersion);
    internal static bool IsFeatureEnabled => Book.Policy.Enabled && !SpectatorSession.IsBusy;
    internal static bool IsHostFeatureEnabled =>
        IsFeatureEnabled && _service is NetHostGameService { IsConnected: true } && _run != null;
    internal static bool IsLocallyTakenOver =>
        IsFeatureEnabled && _service is NetClientGameService { IsConnected: true } client && Book.IsTakenOver(client.NetId);
    internal static int PendingChoiceCount
    {
        get
        {
            if (!IsHostFeatureEnabled) return 0;
            lock (ChoiceGate) return PendingChoices.Count;
        }
    }
    internal static bool IsPlayerTakenOver(ulong playerId) => Book.IsTakenOver(playerId);
    internal static IReadOnlyList<string> SnapshotNotices() => Book.SnapshotNotices();

    private static long NowMs => Environment.TickCount64;

    internal static void Install()
    {
        if (_installed) return;
        var shouldSelectLocal = AccessTools.DeclaredMethod(typeof(CardSelectCmd), "ShouldSelectLocalCard", [typeof(Player)]);
        var enqueue = AccessTools.DeclaredMethod(typeof(ActionQueueSynchronizer), nameof(ActionQueueSynchronizer.RequestEnqueue), [typeof(GameAction)]);
        var mapVote = AccessTools.DeclaredMethod(typeof(MapSelectionSynchronizer), nameof(MapSelectionSynchronizer.OnLocalPlayerVotedFor), [typeof(MapCoord)]);
        var localChoice = AccessTools.DeclaredMethod(typeof(PlayerChoiceSynchronizer), nameof(PlayerChoiceSynchronizer.SyncLocalChoice),
            [typeof(Player), typeof(uint), typeof(PlayerChoiceResult)]);
        var waitRemote = AccessTools.DeclaredMethod(typeof(PlayerChoiceSynchronizer), nameof(PlayerChoiceSynchronizer.WaitForRemoteChoice),
            [typeof(Player), typeof(uint)]);

        var fromHand = AccessTools.DeclaredMethod(typeof(CardSelectCmd), nameof(CardSelectCmd.FromHand),
            [typeof(PlayerChoiceContext), typeof(Player), typeof(CardSelectorPrefs), typeof(Func<CardModel, bool>), typeof(AbstractModel)]);
        var fromHandDiscard = AccessTools.DeclaredMethod(typeof(CardSelectCmd), nameof(CardSelectCmd.FromHandForDiscard),
            [typeof(PlayerChoiceContext), typeof(Player), typeof(CardSelectorPrefs), typeof(Func<CardModel, bool>), typeof(AbstractModel)]);
        var fromHandUpgrade = AccessTools.DeclaredMethod(typeof(CardSelectCmd), nameof(CardSelectCmd.FromHandForUpgrade),
            [typeof(PlayerChoiceContext), typeof(Player), typeof(AbstractModel)]);
        var fromCombatPile = AccessTools.DeclaredMethod(typeof(CardSelectCmd), nameof(CardSelectCmd.FromCombatPile),
            [typeof(PlayerChoiceContext), typeof(CardPile), typeof(Player), typeof(CardSelectorPrefs)]);
        var fromCombatPileFiltered = AccessTools.DeclaredMethod(typeof(CardSelectCmd), nameof(CardSelectCmd.FromCombatPile),
            [typeof(PlayerChoiceContext), typeof(CardPile), typeof(Player), typeof(CardSelectorPrefs), typeof(Func<CardModel, bool>)]);
        var fromSimpleGrid = AccessTools.DeclaredMethod(typeof(CardSelectCmd), nameof(CardSelectCmd.FromSimpleGrid),
            [typeof(PlayerChoiceContext), typeof(IReadOnlyList<CardModel>), typeof(Player), typeof(CardSelectorPrefs)]);
        var fromSimpleGridRewards = AccessTools.DeclaredMethod(typeof(CardSelectCmd), nameof(CardSelectCmd.FromSimpleGridForRewards),
            [typeof(PlayerChoiceContext), typeof(List<CardModel>), typeof(Player), typeof(CardSelectorPrefs)]);
        var fromChooseScreen = AccessTools.DeclaredMethod(typeof(CardSelectCmd), nameof(CardSelectCmd.FromChooseACardScreen),
            [typeof(PlayerChoiceContext), typeof(IReadOnlyList<CardModel>), typeof(Player), typeof(bool)]);
        var fromDeckUpgrade = AccessTools.DeclaredMethod(typeof(CardSelectCmd), nameof(CardSelectCmd.FromDeckForUpgrade),
            [typeof(Player), typeof(CardSelectorPrefs)]);
        var fromDeckRemoval = AccessTools.DeclaredMethod(typeof(CardSelectCmd), nameof(CardSelectCmd.FromDeckForRemoval),
            [typeof(Player), typeof(CardSelectorPrefs), typeof(Func<CardModel, bool>)]);

        var harmony = new Harmony(PatchId);
        try
        {
            if (shouldSelectLocal != null)
                harmony.Patch(shouldSelectLocal, postfix: new HarmonyMethod(typeof(LanProxySync), nameof(ForceRemoteChoiceWhenTakenOver)));
            if (enqueue != null)
                harmony.Patch(enqueue, prefix: new HarmonyMethod(typeof(LanProxySync), nameof(BeforeRequestEnqueue)));
            if (mapVote != null)
                harmony.Patch(mapVote, prefix: new HarmonyMethod(typeof(LanProxySync), nameof(BlockLocalActionWhenTakenOver)));
            if (localChoice != null)
                harmony.Patch(localChoice, prefix: new HarmonyMethod(typeof(LanProxySync), nameof(BlockLocalActionWhenTakenOver)));
            if (waitRemote != null)
                harmony.Patch(waitRemote, postfix: new HarmonyMethod(typeof(LanProxySync), nameof(OnWaitForRemoteChoice)));

            if (fromHand != null)
                harmony.Patch(fromHand, prefix: new HarmonyMethod(typeof(LanProxySync), nameof(StageFromHand)));
            if (fromHandDiscard != null)
                harmony.Patch(fromHandDiscard, prefix: new HarmonyMethod(typeof(LanProxySync), nameof(StageFromHand)));
            if (fromHandUpgrade != null)
                harmony.Patch(fromHandUpgrade, prefix: new HarmonyMethod(typeof(LanProxySync), nameof(StageFromHandUpgrade)));
            if (fromCombatPile != null)
                harmony.Patch(fromCombatPile, prefix: new HarmonyMethod(typeof(LanProxySync), nameof(StageFromCombatPileUnfiltered)));
            if (fromCombatPileFiltered != null)
                harmony.Patch(fromCombatPileFiltered, prefix: new HarmonyMethod(typeof(LanProxySync), nameof(StageFromCombatPile)));
            if (fromSimpleGrid != null)
                harmony.Patch(fromSimpleGrid, prefix: new HarmonyMethod(typeof(LanProxySync), nameof(StageFromSimpleGrid)));
            if (fromSimpleGridRewards != null)
                harmony.Patch(fromSimpleGridRewards, prefix: new HarmonyMethod(typeof(LanProxySync), nameof(StageFromSimpleGridRewards)));
            if (fromChooseScreen != null)
                harmony.Patch(fromChooseScreen, prefix: new HarmonyMethod(typeof(LanProxySync), nameof(StageFromChooseScreen)));
            if (fromDeckUpgrade != null)
                harmony.Patch(fromDeckUpgrade, prefix: new HarmonyMethod(typeof(LanProxySync), nameof(StageFromDeckUpgrade)));
            if (fromDeckRemoval != null)
                harmony.Patch(fromDeckRemoval, prefix: new HarmonyMethod(typeof(LanProxySync), nameof(StageFromDeckRemoval)));

            _installed = true;
        }
        catch (Exception ex)
        {
            harmony.UnpatchAll(PatchId);
            Log.Warn("SpireLink host proxy hooks unavailable: " + ex.GetType().Name);
        }
    }

    internal static void Reset()
    {
        DetachService();
        _run = null;
        _lastPolicyBroadcastMs = 0;
        Book.Reset();
        lock (ChoiceGate)
        {
            StagedChoices.Clear();
            PendingChoices.Clear();
        }
    }

    internal static void Tick()
    {
        if (SpectatorSession.IsBusy)
        {
            if (_service != null || _run != null) Reset();
            return;
        }

        RunManager? manager = RunManager.Instance;
        RunState? run = manager is { IsInProgress: true, HasRunEnded: false } ? manager.DebugOnlyGetState() : null;
        INetGameService? service = run != null ? manager?.NetService : null;
        if (service is not { IsConnected: true } || service is not (NetHostGameService or NetClientGameService))
        {
            if (_service != null || _run != null) Reset();
            return;
        }

        if (!ReferenceEquals(service, _service) || !ReferenceEquals(run, _run))
        {
            DetachService();
            _service = service;
            _run = run;
            _lastPolicyBroadcastMs = 0;
            Book.Reset();
            lock (ChoiceGate)
            {
                StagedChoices.Clear();
                PendingChoices.Clear();
            }
            _service.RegisterMessageHandler(Handler);
            if (LanClientPolicies.ProxyFor(service) is { } policy) Book.SetPolicy(policy);
            if (_service is NetHostGameService)
                BroadcastHostPolicy(force: true);
        }
        else if (_service is NetHostGameService)
        {
            BroadcastHostPolicy(force: false);
            PruneDisconnectedTakeovers();
        }
    }

    private static void DetachService()
    {
        if (_service != null)
        {
            try { _service.UnregisterMessageHandler(Handler); } catch (Exception) { }
            _service = null;
        }
    }

    private static readonly List<ulong> TakenIds = new(16);

    private static void PruneDisconnectedTakeovers()
    {
        if (_service is not NetHostGameService host) return;
        Book.CopyTakeovers(TakenIds);
        if (TakenIds.Count == 0) return;
        var peers = host.ConnectedPeers;
        foreach (ulong id in TakenIds)
        {
            bool live = false;
            for (int i = 0; i < peers.Count; i++)
                if (peers[i].peerId == id && peers[i].readyForBroadcasting) { live = true; break; }
            if (!live && Book.ClearPlayer(id))
            {
                BroadcastTakeover(id, false);
                Book.AddNotice($"{ResolveName(id)} 已断开连接，自动解除代管。");
            }
        }
    }

    // --- Harmony hooks ---

    private static void ForceRemoteChoiceWhenTakenOver(Player __0, ref bool __result)
    {
        if (__result && IsLocallyTakenOver && _service is NetClientGameService client && __0.NetId == client.NetId)
            __result = false;
    }

    // This acknowledgement is generated by CombatManager on every peer, even
    // when the host supplied that player's EndPlayerTurnAction.
    private static bool BeforeRequestEnqueue(GameAction __0) =>
        __0 is ReadyToBeginEnemyTurnAction || !IsLocallyTakenOver;

    private static bool BlockLocalActionWhenTakenOver() => !IsLocallyTakenOver;

    private static void StageForRemote(Player? player, string prompt, PlayerChoiceType type, bool singleIndex,
        int minSelect, int maxSelect, bool canSkip, IEnumerable<CardModel> candidates)
    {
        if (player == null || _service is not NetHostGameService host || player.NetId == host.NetId)
            return;
        var list = candidates.Where(c => c != null).ToArray();
        lock (ChoiceGate)
        {
            StagedChoices[player.NetId] = new StagedChoice(
                prompt, type, singleIndex, Math.Max(0, minSelect), Math.Max(1, maxSelect), canSkip, list, NowMs);
        }
    }

    private static void StageFromHand(Player __1, CardSelectorPrefs __2, Func<CardModel, bool>? __3)
    {
        var hand = __1?.PlayerCombatState?.Hand?.Cards;
        if (hand == null) return;
        IEnumerable<CardModel> filtered = __3 == null ? hand : hand.Where(__3);
        StageForRemote(__1, FormatLoc(__2.Prompt, "选择手牌"), PlayerChoiceType.CombatCard, false,
            __2.MinSelect, __2.MaxSelect, __2.Cancelable || __2.MinSelect == 0, filtered);
    }

    private static void StageFromHandUpgrade(Player __1)
    {
        var hand = __1?.PlayerCombatState?.Hand?.Cards;
        if (hand == null) return;
        StageForRemote(__1, "选择要升级的手牌", PlayerChoiceType.CombatCard, false,
            1, 1, false, hand.Where(c => c.IsUpgradable));
    }

    private static void StageFromCombatPileUnfiltered(CardPile __1, Player __2, CardSelectorPrefs __3)
    {
        var cards = __1?.Cards;
        if (cards == null) return;
        StageForRemote(__2, FormatLoc(__3.Prompt, "选择战斗牌堆中的牌"), PlayerChoiceType.CombatCard, false,
            __3.MinSelect, __3.MaxSelect, __3.Cancelable || __3.MinSelect == 0, cards);
    }

    private static void StageFromCombatPile(CardPile __1, Player __2, CardSelectorPrefs __3, Func<CardModel, bool>? __4)
    {
        var cards = __1?.Cards;
        if (cards == null) return;
        IEnumerable<CardModel> filtered = __4 == null ? cards : cards.Where(__4);
        StageForRemote(__2, FormatLoc(__3.Prompt, "选择战斗牌堆中的牌"), PlayerChoiceType.CombatCard, false,
            __3.MinSelect, __3.MaxSelect, __3.Cancelable || __3.MinSelect == 0, filtered);
    }

    private static void StageFromSimpleGrid(IReadOnlyList<CardModel>? __1, Player __2, CardSelectorPrefs __3)
    {
        if (__1 == null) return;
        StageForRemote(__2, FormatLoc(__3.Prompt, "选择卡牌"), PlayerChoiceType.Index, false,
            __3.MinSelect, __3.MaxSelect, __3.Cancelable || __3.MinSelect == 0, __1);
    }

    private static void StageFromSimpleGridRewards(List<CardModel>? __1, Player __2, CardSelectorPrefs __3)
    {
        if (__1 == null) return;
        StageForRemote(__2, FormatLoc(__3.Prompt, "选择奖励卡牌"), PlayerChoiceType.Index, false,
            __3.MinSelect, __3.MaxSelect, __3.Cancelable || __3.MinSelect == 0, __1);
    }

    private static void StageFromChooseScreen(IReadOnlyList<CardModel>? __1, Player __2, bool __3)
    {
        if (__1 == null) return;
        StageForRemote(__2, "选择一张卡牌", PlayerChoiceType.Index, true, 1, 1, __3, __1);
    }

    private static void StageFromDeckUpgrade(Player __0, CardSelectorPrefs __1)
    {
        var cards = __0?.Deck?.Cards;
        if (cards == null) return;
        StageForRemote(__0, FormatLoc(__1.Prompt, "选择要升级的牌"), PlayerChoiceType.DeckCard, false,
            __1.MinSelect, __1.MaxSelect, __1.Cancelable || __1.MinSelect == 0, cards.Where(c => c.IsUpgradable));
    }

    private static void StageFromDeckRemoval(Player __0, CardSelectorPrefs __1, Func<CardModel, bool>? __2)
    {
        var cards = __0?.Deck?.Cards;
        if (cards == null) return;
        IEnumerable<CardModel> filtered = __2 == null ? cards.Where(c => c.IsRemovable) : cards.Where(__2);
        StageForRemote(__0, FormatLoc(__1.Prompt, "选择要移除的牌"), PlayerChoiceType.DeckCard, false,
            __1.MinSelect, __1.MaxSelect, __1.Cancelable || __1.MinSelect == 0, filtered);
    }

    private static void OnWaitForRemoteChoice(Player __0, uint __1, Task<PlayerChoiceResult>? __result)
    {
        if (__0 == null || __result == null || _service is not NetHostGameService host || __0.NetId == host.NetId)
            return;

        LanProxyPendingChoiceInfo info;
        lock (ChoiceGate)
        {
            if (StagedChoices.TryGetValue(__0.NetId, out var staged) && NowMs - staged.CreatedAtMs <= StagedChoiceTtlMs)
            {
                StagedChoices.Remove(__0.NetId);
                info = new LanProxyPendingChoiceInfo(__0.NetId, __1, staged.Prompt, staged.ChoiceType, staged.SingleIndex,
                    staged.MinSelect, staged.MaxSelect, staged.CanSkip, staged.Candidates);
            }
            else
            {
                // Fallback if triggered by an unhooked source: expose hand in combat or deck out of combat.
                bool inCombat = CombatManager.Instance is { IsInProgress: true };
                IReadOnlyList<CardModel> fallback = inCombat
                    ? (__0.PlayerCombatState?.Hand?.Cards ?? Array.Empty<CardModel>())
                    : (__0.Deck?.Cards ?? Array.Empty<CardModel>());
                info = new LanProxyPendingChoiceInfo(__0.NetId, __1, "挂起的选牌操作",
                    inCombat ? PlayerChoiceType.CombatCard : PlayerChoiceType.DeckCard, false,
                    1, 1, true, fallback.ToArray());
            }
            PendingChoices[__0.NetId] = info;
            Interlocked.Increment(ref _uiVersion);
        }

        ulong pid = __0.NetId;
        uint cid = __1;
        _ = __result.ContinueWith(_ =>
        {
            lock (ChoiceGate)
            {
                if (PendingChoices.TryGetValue(pid, out var existing) && existing.ChoiceId == cid)
                {
                    PendingChoices.Remove(pid);
                    Interlocked.Increment(ref _uiVersion);
                }
            }
        }, TaskContinuationOptions.ExecuteSynchronously);
    }

    // --- Queries for Host UI ---

    internal static IReadOnlyList<LanProxyPeerInfo> GetTeammates()
    {
        if (_service is not NetHostGameService { IsConnected: true } host || _run == null)
            return Array.Empty<LanProxyPeerInfo>();

        bool inCombat = CombatManager.Instance is { IsInProgress: true };
        var list = new List<LanProxyPeerInfo>(_run.Players.Count);
        foreach (var player in _run.Players)
        {
            if (player.NetId == host.NetId) continue;
            var pcs = player.PlayerCombatState;
            bool endedTurn = inCombat && CombatManager.Instance.IsPlayerReadyToEndTurn(player);
            bool hasPending;
            lock (ChoiceGate) hasPending = PendingChoices.ContainsKey(player.NetId);
            list.Add(new LanProxyPeerInfo(
                player.NetId,
                ResolveName(player.NetId),
                player.Creature.CurrentHp,
                player.Creature.MaxHp,
                player.Creature.Block,
                pcs?.Energy ?? 0,
                pcs?.MaxEnergy ?? player.MaxEnergy,
                player.Creature.IsAlive,
                Book.IsTakenOver(player.NetId),
                endedTurn,
                hasPending));
        }
        return list;
    }

    internal static bool IsInCombatPlayerTurn(ulong targetId, out CombatState? combatState)
    {
        combatState = null;
        if (CombatManager.Instance is not { IsInProgress: true } cm || cm.IsOverOrEnding)
            return false;
        var player = FindPlayer(targetId);
        if (player?.PlayerCombatState == null) return false;
        var cs = player.Creature.CombatState as CombatState;
        if (cs == null || cs.CurrentSide != CombatSide.Player) return false;
        combatState = cs;
        return true;
    }

    internal static IReadOnlyList<LanProxyCardInfo> GetHandCards(ulong targetId)
    {
        var player = FindPlayer(targetId);
        var cards = player?.PlayerCombatState?.Hand?.Cards;
        if (cards == null || cards.Count == 0) return Array.Empty<LanProxyCardInfo>();
        var list = new List<LanProxyCardInfo>(cards.Count);
        for (int i = 0; i < cards.Count; i++)
        {
            var card = cards[i];
            string cost = card.EnergyCost.CostsX ? "X" : card.EnergyCost.GetResolved().ToString();
            bool playable = false;
            try { playable = card.CanPlay(); } catch (Exception) { }
            list.Add(new LanProxyCardInfo(i, card.Title ?? card.Id.Entry, cost, playable, card.TargetType));
        }
        return list;
    }

    internal static IReadOnlyList<LanProxyPotionInfo> GetPotions(ulong targetId)
    {
        var player = FindPlayer(targetId);
        var slots = player?.PotionSlots;
        if (slots == null) return Array.Empty<LanProxyPotionInfo>();
        bool inCombat = CombatManager.Instance is { IsInProgress: true };
        var list = new List<LanProxyPotionInfo>(slots.Count);
        for (int i = 0; i < slots.Count; i++)
        {
            var potion = slots[i];
            if (potion == null) continue;
            bool usable = potion.Usage switch
            {
                PotionUsage.CombatOnly => inCombat,
                PotionUsage.AnyTime => true,
                _ => false
            };
            if (usable)
            {
                try { usable = potion.PassesCustomUsabilityCheck && !potion.IsQueued; } catch (Exception) { usable = false; }
            }
            list.Add(new LanProxyPotionInfo(i, FormatLoc(potion.Title, potion.Id.Entry), usable, potion.TargetType));
        }
        return list;
    }

    internal static IReadOnlyList<LanProxyTargetInfo> GetCombatTargets(ulong targetId)
    {
        if (!IsInCombatPlayerTurn(targetId, out var cs) || cs == null)
            return Array.Empty<LanProxyTargetInfo>();
        var list = new List<LanProxyTargetInfo>();
        int idx = 0;
        foreach (var enemy in cs.HittableEnemies)
            list.Add(new LanProxyTargetInfo(idx++, $"敌 · {enemy.Name} ({enemy.CurrentHp}/{enemy.MaxHp} 格挡{enemy.Block})", enemy, true));
        foreach (var ally in cs.PlayerCreatures)
            if (ally.IsAlive)
                list.Add(new LanProxyTargetInfo(idx++, $"友 · {ResolveName(ally.Player?.NetId ?? 0)} ({ally.CurrentHp}/{ally.MaxHp})", ally, false));
        return list;
    }

    internal static LanProxyPendingChoiceInfo? GetPendingChoice(ulong targetId)
    {
        lock (ChoiceGate)
            return PendingChoices.TryGetValue(targetId, out var info) ? info : null;
    }

    internal static bool CanFollowHostMapVote(ulong targetId, out string label)
    {
        label = string.Empty;
        if (_service is not NetHostGameService host || _run == null) return false;
        var hostPlayer = FindPlayer(host.NetId);
        var targetPlayer = FindPlayer(targetId);
        var sync = RunManager.Instance?.MapSelectionSynchronizer;
        if (hostPlayer == null || targetPlayer == null || sync == null) return false;
        var hostVote = sync.GetVote(hostPlayer);
        if (hostVote is not { } vote) return false;
        var targetVote = sync.GetVote(targetPlayer);
        if (targetVote.HasValue && targetVote.Value.coord.Equals(vote.coord)) return false;
        label = $"跟投房主路线 ({vote.coord.col},{vote.coord.row})";
        return true;
    }

    internal static bool CanVoteNextAct(ulong targetId)
    {
        if (_service is not NetHostGameService || _run == null || FindPlayer(targetId) == null) return false;
        if (CombatManager.Instance is { IsInProgress: true }) return false;
        return _run.CurrentRoom is { RoomType: RoomType.Boss, IsVictoryRoom: false } &&
               _run.CurrentActIndex + 1 < _run.Acts.Count;
    }

    internal static IReadOnlyList<LanProxyOptionInfo> GetTreasureRelicOptions(ulong targetId)
    {
        var sync = RunManager.Instance?.TreasureRoomRelicSynchronizer;
        var player = FindPlayer(targetId);
        if (sync?.CurrentRelics is not { Count: > 0 } relics || player == null)
            return Array.Empty<LanProxyOptionInfo>();
        var list = new List<LanProxyOptionInfo>(relics.Count);
        for (int i = 0; i < relics.Count; i++)
            list.Add(new LanProxyOptionInfo(i, FormatLoc(relics[i].Title, relics[i].Id.Entry), true));
        return list;
    }

    internal static IReadOnlyList<LanProxyOptionInfo> GetRestSiteOptions(ulong targetId)
    {
        if (_run?.CurrentRoom?.RoomType != RoomType.RestSite) return Array.Empty<LanProxyOptionInfo>();
        var sync = RunManager.Instance?.RestSiteSynchronizer;
        if (sync == null || sync.GetChosenOptionIndex(targetId).HasValue)
            return Array.Empty<LanProxyOptionInfo>();
        var options = sync.GetOptionsForPlayer(targetId);
        if (options == null || options.Count == 0) return Array.Empty<LanProxyOptionInfo>();
        var list = new List<LanProxyOptionInfo>(options.Count);
        for (int i = 0; i < options.Count; i++)
            list.Add(new LanProxyOptionInfo(i, FormatLoc(options[i].Title, options[i].OptionId), options[i].IsEnabled));
        return list;
    }

    internal static IReadOnlyList<LanProxyOptionInfo> GetEventOptions(ulong targetId, out bool isShared)
    {
        isShared = false;
        if (_run?.CurrentRoom?.RoomType != RoomType.Event) return Array.Empty<LanProxyOptionInfo>();
        var sync = RunManager.Instance?.EventSynchronizer;
        var player = FindPlayer(targetId);
        if (sync == null || player == null) return Array.Empty<LanProxyOptionInfo>();
        isShared = sync.IsShared;
        var ev = sync.GetEventForPlayer(player);
        if (ev == null || ev.IsFinished || ev.CurrentOptions == null || ev.CurrentOptions.Count == 0)
            return Array.Empty<LanProxyOptionInfo>();
        var list = new List<LanProxyOptionInfo>(ev.CurrentOptions.Count);
        for (int i = 0; i < ev.CurrentOptions.Count; i++)
        {
            var opt = ev.CurrentOptions[i];
            list.Add(new LanProxyOptionInfo(i, FormatLoc(opt.Title, opt.TextKey), !opt.IsLocked));
        }
        return list;
    }

    // --- Host Control Operations ---

    internal static bool TrySetTakeover(ulong targetId, bool active, out string error)
    {
        if (!ValidateHostAction(targetId, out error)) return false;
        if (!Book.SetTakeover(targetId, active))
        {
            error = string.Empty;
            return true;
        }
        if (!BroadcastTakeover(targetId, active))
        {
            Book.SetTakeover(targetId, !active);
            error = "无法同步代管状态，请检查连接。";
            return false;
        }
        string name = ResolveName(targetId);
        Book.AddNotice(active ? $"已开始代管 {name}。" : $"已结束代管 {name}。");
        return true;
    }

    internal static void ReclaimLocalControl()
    {
        if (_service is not NetClientGameService { IsConnected: true } client) return;
        try
        {
            Book.TryReclaimLocal(client.NetId, () => client.SendMessage(new LanProxyMessage
            {
                Op = LanProxyOp.ReclaimControl,
                TargetPlayerId = client.NetId
            }));
        }
        catch (Exception ex)
        {
            Log.Warn("SpireLink proxy reclaim send failed: " + ex.GetType().Name);
            LanConnectPopupUtil.ShowInfo("未能通知房主收回控制权，请检查网络后重试。");
        }
    }

    internal static bool TryProxyEndTurn(ulong targetId, out string error)
    {
        if (!ValidateHostAction(targetId, out error)) return false;
        if (!IsInCombatPlayerTurn(targetId, out var cs) || cs == null)
        {
            error = "当前不在战斗的玩家回合。";
            return false;
        }
        var player = FindPlayer(targetId)!;
        if (!player.Creature.IsAlive)
        {
            error = "该队友已阵亡。";
            return false;
        }
        if (CombatManager.Instance.IsPlayerReadyToEndTurn(player))
        {
            error = "该队友已经结束了回合。";
            return false;
        }
        if (GetPendingChoice(targetId) != null)
        {
            error = "该队友有挂起的选牌操作，请先在下方代完成选牌。";
            return false;
        }
        if (!TryEnqueueHostAction(new EndPlayerTurnAction(player, cs.RoundNumber), player.NetId, out error))
            return false;
        Book.AddNotice($"已代 {ResolveName(targetId)} 结束回合。");
        return true;
    }

    internal static bool TryProxyUndoEndTurn(ulong targetId, out string error)
    {
        if (!ValidateHostAction(targetId, out error)) return false;
        if (!IsInCombatPlayerTurn(targetId, out var cs) || cs == null)
        {
            error = "当前不在战斗的玩家回合。";
            return false;
        }
        var player = FindPlayer(targetId)!;
        if (!CombatManager.Instance.IsPlayerReadyToEndTurn(player))
        {
            error = "该队友尚未结束回合。";
            return false;
        }
        if (!TryEnqueueHostAction(new UndoEndPlayerTurnAction(player, cs.RoundNumber), player.NetId, out error))
            return false;
        Book.AddNotice($"已代 {ResolveName(targetId)} 取消结束回合。");
        return true;
    }

    internal static bool TryProxyPlayCard(ulong targetId, int handIndex, Creature? preferredTarget, out string error)
    {
        if (!ValidateHostAction(targetId, out error)) return false;
        if (!IsInCombatPlayerTurn(targetId, out var cs) || cs == null)
        {
            error = "当前不在战斗的玩家回合。";
            return false;
        }
        var player = FindPlayer(targetId)!;
        if (CombatManager.Instance.IsPlayerReadyToEndTurn(player))
        {
            error = "该队友已结束回合，请先取消结束回合。";
            return false;
        }
        var hand = player.PlayerCombatState?.Hand?.Cards;
        if (hand == null || handIndex < 0 || handIndex >= hand.Count)
        {
            error = "手牌已变化，请刷新后再试。";
            return false;
        }
        var card = hand[handIndex];
        if (!TryResolveCardTarget(card.TargetType, player, cs, preferredTarget, out var target, out error))
            return false;
        if (!card.CanPlayTargeting(target))
        {
            error = $"当前无法打出「{card.Title}」（能量不足或受限）。";
            return false;
        }

        // Auto-enable takeover when actively playing cards so any triggered PlayerChoice routes to host cleanly.
        if (!Book.TryWithTakeover(targetId, BroadcastTakeover,
            (out string reason) => TryEnqueueHostAction(new PlayCardAction(card, target), player.NetId, out reason), out error))
            return false;
        string targetSuffix = target != null ? $" → {target.Name}" : "";
        Book.AddNotice($"已提交 {ResolveName(targetId)} 的出牌请求 「{card.Title}」{targetSuffix}。");
        return true;
    }

    internal static bool TryProxyUsePotion(ulong targetId, int slotIndex, Creature? preferredTarget, out string error)
    {
        if (!ValidateHostAction(targetId, out error)) return false;
        var player = FindPlayer(targetId)!;
        var potion = player.GetPotionAtSlotIndex(slotIndex);
        if (potion == null)
        {
            error = "该栏位没有药水。";
            return false;
        }
        bool inCombat = CombatManager.Instance is { IsInProgress: true };
        var cs = player.Creature.CombatState as CombatState;
        if (potion.Usage == PotionUsage.CombatOnly && (!inCombat || cs == null))
        {
            error = "该药水仅可在战斗中使用。";
            return false;
        }
        if (!TryResolveTarget(potion.TargetType, player, cs, preferredTarget, out var target, out error))
            return false;

        if (!Book.TryWithTakeover(targetId, BroadcastTakeover,
            (out string reason) => TryEnqueueHostAction(new UsePotionAction(potion, target, inCombat), player.NetId, out reason), out error))
            return false;
        Book.AddNotice($"已代 {ResolveName(targetId)} 使用药水「{FormatLoc(potion.Title, potion.Id.Entry)}」。");
        return true;
    }

    internal static bool TryProxyDiscardPotion(ulong targetId, int slotIndex, out string error)
    {
        if (!ValidateHostAction(targetId, out error)) return false;
        var player = FindPlayer(targetId)!;
        var potion = player.GetPotionAtSlotIndex(slotIndex);
        if (potion == null)
        {
            error = "该栏位没有药水。";
            return false;
        }
        bool inCombat = CombatManager.Instance is { IsInProgress: true };
        if (!TryEnqueueHostAction(new DiscardPotionGameAction(player, (uint)slotIndex, inCombat), player.NetId, out error))
            return false;
        Book.AddNotice($"已代 {ResolveName(targetId)} 丢弃药水「{FormatLoc(potion.Title, potion.Id.Entry)}」。");
        return true;
    }

    internal static bool TryProxyMapVoteFollowHost(ulong targetId, out string error)
    {
        if (!ValidateHostAction(targetId, out error)) return false;
        var host = (NetHostGameService)_service!;
        var hostPlayer = FindPlayer(host.NetId);
        var target = FindPlayer(targetId);
        var sync = RunManager.Instance?.MapSelectionSynchronizer;
        if (hostPlayer == null || target == null || sync == null || _run == null)
        {
            error = "当前无法同步地图投票。";
            return false;
        }
        var vote = sync.GetVote(hostPlayer);
        if (vote is not { } mapVote)
        {
            error = "房主尚未在地图上选择节点。";
            return false;
        }
        if (!TryEnqueueHostAction(new VoteForMapCoordAction(target, _run.MapLocation, mapVote), target.NetId, out error))
            return false;
        Book.AddNotice($"已代 {ResolveName(targetId)} 投票前往 ({mapVote.coord.col},{mapVote.coord.row})。");
        return true;
    }

    internal static bool TryProxyNextActVote(ulong targetId, out string error)
    {
        if (!ValidateHostAction(targetId, out error)) return false;
        var target = FindPlayer(targetId);
        if (target == null || _run == null)
        {
            error = "找不到目标队友。";
            return false;
        }
        if (!TryEnqueueHostAction(new VoteToMoveToNextActAction(target, _run.CurrentActIndex), target.NetId, out error))
            return false;
        Book.AddNotice($"已代 {ResolveName(targetId)} 投票进入下一幕。");
        return true;
    }

    internal static bool TryProxyPickRelic(ulong targetId, int? relicIndex, out string error)
    {
        if (!ValidateHostAction(targetId, out error)) return false;
        if (LanRelicRpsSync.IsAwaitingRps)
        {
            error = "当前正在猜拳争夺遗物，暂无法重新选遗物。";
            return false;
        }
        var target = FindPlayer(targetId);
        var sync = RunManager.Instance?.TreasureRoomRelicSynchronizer;
        if (target == null || sync == null || sync.CurrentRelics is not { Count: > 0 } relics)
        {
            error = "当前没有可选择的宝箱遗物。";
            return false;
        }
        if (relicIndex is int idx && (idx < 0 || idx >= relics.Count))
        {
            error = "遗物索引无效。";
            return false;
        }
        int round = TreasureRoundField?.GetValue(sync) is int r ? r : 0;
        if (!TryEnqueueHostAction(new PickRelicAction(target, relicIndex, round), target.NetId, out error))
            return false;
        string desc = relicIndex is int chosen ? $"选择遗物「{FormatLoc(relics[chosen].Title, relics[chosen].Id.Entry)}」" : "跳过遗物";
        Book.AddNotice($"已代 {ResolveName(targetId)} {desc}。");
        return true;
    }

    // --- Phase 2 Host Operations (via LanProxyMessage) ---

    internal static bool TryProxyResolveChoice(ulong targetId, IReadOnlyList<int> selectedIndices, out string error)
    {
        if (!ValidateHostAction(targetId, out error)) return false;
        var pending = GetPendingChoice(targetId);
        var player = FindPlayer(targetId);
        if (pending == null || player == null)
        {
            error = "该队友当前没有挂起的选牌操作。";
            return false;
        }
        if (!LanProxyBook.ValidateChoiceSelection(pending.Candidates.Count, pending.MinSelect, pending.MaxSelect,
                pending.CanSkip, selectedIndices, out error))
            return false;

        var chosenCards = selectedIndices.Select(i => pending.Candidates[i]).ToList();
        PlayerChoiceResult choiceResult;
        try
        {
            choiceResult = pending.ChoiceType switch
            {
                PlayerChoiceType.Index when pending.SingleIndex =>
                    PlayerChoiceResult.FromIndex(selectedIndices.Count > 0 ? selectedIndices[0] : (int?)null),
                PlayerChoiceType.Index =>
                    PlayerChoiceResult.FromIndexes(selectedIndices.ToList()),
                PlayerChoiceType.CombatCard => PlayerChoiceResult.FromMutableCombatCards(chosenCards),
                PlayerChoiceType.DeckCard => PlayerChoiceResult.FromMutableDeckCards(chosenCards),
                PlayerChoiceType.CanonicalCard => PlayerChoiceResult.FromCanonicalCards(chosenCards),
                _ => PlayerChoiceResult.FromMutableCombatCards(chosenCards)
            };
        }
        catch (Exception ex)
        {
            error = "构建选牌结果失败：" + ex.GetType().Name;
            return false;
        }

        NetPlayerChoiceResult netResult = choiceResult.ToNetData();
        var msg = new LanProxyMessage
        {
            Op = LanProxyOp.ProxyChoice,
            TargetPlayerId = targetId,
            ChoiceId = pending.ChoiceId,
            HasChoiceResult = true,
            ChoiceResult = netResult
        };
        if (!BroadcastFromHost(msg, out error)) return false;
        ApplyProxyChoiceLocal(player, pending.ChoiceId, netResult);
        string summary = chosenCards.Count == 0 ? "跳过选牌" : "选择 " + string.Join("、", chosenCards.Select(c => c.Title));
        Book.AddNotice($"已代 {ResolveName(targetId)} 完成选牌：{summary}。");
        return true;
    }

    internal static bool TryProxyRestSiteOption(ulong targetId, int? optionIndex, out string error)
    {
        if (!ValidateHostAction(targetId, out error)) return false;
        var player = FindPlayer(targetId);
        var sync = RunManager.Instance?.RestSiteSynchronizer;
        if (player == null || sync == null || _run?.CurrentRoom?.RoomType != RoomType.RestSite)
        {
            error = "当前不在篝火房间。";
            return false;
        }
        string label;
        if (optionIndex is int idx)
        {
            var options = sync.GetOptionsForPlayer(targetId);
            if (options == null || idx < 0 || idx >= options.Count || !options[idx].IsEnabled)
            {
                error = "该篝火选项当前不可用。";
                return false;
            }
            label = FormatLoc(options[idx].Title, options[idx].OptionId);
        }
        else
        {
            label = "跳过篝火";
        }

        // Auto-enable takeover before sending so any follow-up card selection (e.g. Smith) routes to host cleanly.
        var msg = new LanProxyMessage
        {
            Op = LanProxyOp.ProxyRestSiteOption,
            TargetPlayerId = targetId,
            OptionIndex = optionIndex ?? -1,
            Flags = optionIndex.HasValue ? (byte)0 : LanProxyMessage.FlagPrimary
        };
        if (!Book.TryWithTakeover(targetId, BroadcastTakeover,
            (out string reason) => BroadcastFromHost(msg, out reason), out error)) return false;
        ApplyProxyRestSiteLocal(player, optionIndex);
        Book.AddNotice($"已代 {ResolveName(targetId)} 执行篝火：{label}。");
        return true;
    }

    internal static bool TryProxyEventOption(ulong targetId, int optionIndex, out string error)
    {
        if (!ValidateHostAction(targetId, out error)) return false;
        var player = FindPlayer(targetId);
        var sync = RunManager.Instance?.EventSynchronizer;
        if (player == null || sync == null || _run?.CurrentRoom?.RoomType != RoomType.Event)
        {
            error = "当前不在事件房间。";
            return false;
        }
        var ev = sync.GetEventForPlayer(player);
        if (ev == null || ev.IsFinished || optionIndex < 0 || optionIndex >= ev.CurrentOptions.Count || ev.CurrentOptions[optionIndex].IsLocked)
        {
            error = "该事件选项当前不可选。";
            return false;
        }
        uint pageIndex = EventPageIndexField?.GetValue(sync) is uint p ? p : 0;
        // Auto-enable takeover before sending so any event-triggered card selection routes to host cleanly.
        var msg = new LanProxyMessage
        {
            Op = LanProxyOp.ProxyEventOption,
            TargetPlayerId = targetId,
            OptionIndex = optionIndex,
            PageIndex = pageIndex,
            Flags = sync.IsShared ? LanProxyMessage.FlagPrimary : (byte)0
        };
        if (!Book.TryWithTakeover(targetId, BroadcastTakeover,
            (out string reason) => BroadcastFromHost(msg, out reason), out error)) return false;
        // Applying an option can synchronously replace the current page.
        string title = FormatLoc(ev.CurrentOptions[optionIndex].Title, ev.CurrentOptions[optionIndex].TextKey);
        ApplyProxyEventLocal(player, optionIndex, pageIndex, sync.IsShared);
        Book.AddNotice($"已代 {ResolveName(targetId)} 选择事件「{title}」。");
        return true;
    }

    // --- Network handling & local application ---

    private static void BroadcastHostPolicy(bool force)
    {
        if (_service is not NetHostGameService { IsConnected: true } host) return;
        bool enabled = LanConnectConfig.ExperimentalHostProxy;
        bool changed = Book.SetPolicy(new LanProxyPolicy(enabled));
        long now = NowMs;
        if (!force && !changed && now - _lastPolicyBroadcastMs < PolicySyncIntervalMs)
            return;
        _lastPolicyBroadcastMs = now;
        try
        {
            host.SendMessage(new LanProxyMessage
            {
                Op = LanProxyOp.Policy,
                Flags = enabled ? LanProxyMessage.FlagPrimary : (byte)0
            });
        }
        catch (Exception ex)
        {
            Log.Warn("SpireLink proxy policy broadcast failed: " + ex.GetType().Name);
        }
    }

    private static bool BroadcastTakeover(ulong targetId, bool active) =>
        BroadcastFromHost(new LanProxyMessage
        {
            Op = LanProxyOp.SetTakeover,
            TargetPlayerId = targetId,
            Flags = active ? LanProxyMessage.FlagPrimary : (byte)0
        }, out _);

    private static bool BroadcastFromHost(LanProxyMessage msg, out string error)
    {
        error = string.Empty;
        if (_service is not NetHostGameService { IsConnected: true } host)
        {
            error = "房主连接已断开。";
            return false;
        }
        try
        {
            host.SendMessage(msg);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("SpireLink proxy message send failed: " + ex.GetType().Name);
            error = "同步代操消息失败。";
            return false;
        }
    }

    private static void HandleMessage(LanProxyMessage msg, ulong senderId)
    {
        if (!msg.Valid || _service == null || _run == null) return;

        switch (msg.Op)
        {
            case LanProxyOp.Policy:
                if (_service is not NetClientGameService policyClient || senderId != policyClient.HostNetId) return;
                Book.SetPolicy(new LanProxyPolicy((msg.Flags & LanProxyMessage.FlagPrimary) != 0));
                break;

            case LanProxyOp.SetTakeover:
                if (_service is not NetClientGameService takeoverClient || senderId != takeoverClient.HostNetId) return;
                if (!Book.Policy.Enabled) return;
                Book.SetTakeover(msg.TargetPlayerId, (msg.Flags & LanProxyMessage.FlagPrimary) != 0);
                break;

            case LanProxyOp.ReclaimControl:
                if (_service is not NetHostGameService) return;
                if (msg.TargetPlayerId != senderId) return;
                if (Book.ClearPlayer(senderId))
                {
                    BroadcastTakeover(senderId, false);
                    Book.AddNotice($"{ResolveName(senderId)} 已主动收回控制权。");
                }
                break;

            case LanProxyOp.ProxyChoice:
                if (_service is not NetClientGameService choiceClient || senderId != choiceClient.HostNetId) return;
                if (!Book.Policy.Enabled || !msg.HasChoiceResult) return;
                if (FindPlayer(msg.TargetPlayerId) is { } choicePlayer)
                    ApplyProxyChoiceLocal(choicePlayer, msg.ChoiceId, msg.ChoiceResult);
                break;

            case LanProxyOp.ProxyEventOption:
                if (_service is not NetClientGameService evClient || senderId != evClient.HostNetId) return;
                if (!Book.Policy.Enabled) return;
                if (FindPlayer(msg.TargetPlayerId) is { } evPlayer)
                    ApplyProxyEventLocal(evPlayer, msg.OptionIndex, msg.PageIndex, (msg.Flags & LanProxyMessage.FlagPrimary) != 0);
                break;

            case LanProxyOp.ProxyRestSiteOption:
                if (_service is not NetClientGameService restClient || senderId != restClient.HostNetId) return;
                if (!Book.Policy.Enabled) return;
                if (FindPlayer(msg.TargetPlayerId) is { } restPlayer)
                    ApplyProxyRestSiteLocal(restPlayer, (msg.Flags & LanProxyMessage.FlagPrimary) != 0 ? null : msg.OptionIndex);
                break;
        }
    }

    private static void ApplyProxyChoiceLocal(Player player, uint choiceId, NetPlayerChoiceResult netResult)
    {
        var sync = RunManager.Instance?.PlayerChoiceSynchronizer;
        if (sync == null) return;
        try
        {
            // If this client is the target player and already had a pre-takeover local hand selection open,
            // complete it directly with the host's chosen cards so the local UI unblocks cleanly.
            if (_service is NetClientGameService client && client.NetId == player.NetId &&
                NPlayerHand.Instance is { IsInCardSelection: true } hand &&
                HandSelectionTcsField?.GetValue(hand) is TaskCompletionSource<IEnumerable<CardModel>> tcs &&
                !tcs.Task.IsCompleted && _run != null)
            {
                var resolved = PlayerChoiceResult.FromNetData(player, _run, netResult);
                IEnumerable<CardModel> cards = netResult.type switch
                {
                    PlayerChoiceType.CombatCard => resolved.AsCombatCards().ToList(),
                    PlayerChoiceType.DeckCard => resolved.AsDeckCards().ToList(),
                    PlayerChoiceType.CanonicalCard => resolved.AsCanonicalCards().ToList(),
                    _ => Array.Empty<CardModel>()
                };
                tcs.TrySetResult(cards);
                return;
            }
            if (OnReceivePlayerChoiceMethod != null)
                OnReceivePlayerChoiceMethod.Invoke(sync, [player, choiceId, netResult]);
            else
                sync.ReceiveReplayChoice(player, choiceId, netResult);
        }
        catch (Exception ex)
        {
            Log.Warn("SpireLink proxy choice apply failed: " + ex.GetType().Name);
        }
    }

    private static void ApplyProxyRestSiteLocal(Player player, int? optionIndex)
    {
        var sync = RunManager.Instance?.RestSiteSynchronizer;
        if (sync == null || _run == null) return;
        try
        {
            if (optionIndex is int idx)
            {
                if (idx < 0) return;
                if (RestChooseOptionMethod?.Invoke(sync, [player, idx]) is Task restTask)
                    ObserveTask(restTask, "rest site option");
            }
            else
            {
                RestSkippedMethod?.Invoke(sync, [new RestSiteSkippedMessage { Location = _run.RunLocation }, player.NetId]);
            }
        }
        catch (Exception ex)
        {
            Log.Warn("SpireLink proxy rest site apply failed: " + ex.GetType().Name);
        }
    }

    private static void ObserveTask(Task task, string label)
    {
        if (task.IsCompletedSuccessfully) return;
        _ = task.ContinueWith(t =>
        {
            if (t.Exception is { } ex)
                Log.Warn($"SpireLink proxy {label} async fault: {ex.InnerException?.GetType().Name ?? ex.GetType().Name}");
        }, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
    }

    private static void ApplyProxyEventLocal(Player player, int optionIndex, uint pageIndex, bool isShared)
    {
        if (optionIndex < 0) return;
        var sync = RunManager.Instance?.EventSynchronizer;
        if (sync == null) return;
        try
        {
            if (isShared)
                PlayerVotedForSharedOptionMethod?.Invoke(sync, [player, (uint)optionIndex, pageIndex]);
            else
                ChooseOptionForEventMethod?.Invoke(sync, [player, optionIndex]);
        }
        catch (Exception ex)
        {
            Log.Warn("SpireLink proxy event apply failed: " + ex.GetType().Name);
        }
    }

    // --- Helpers ---

    private static bool ValidateHostAction(ulong targetId, out string error)
    {
        error = string.Empty;
        if (_service is not NetHostGameService { IsConnected: true } host || _run == null)
        {
            error = "只有房主在联机对局中可使用代操功能。";
            return false;
        }
        if (!LanProxyBook.CanHostControl(Book.Policy.Enabled, true, host.NetId, targetId))
        {
            error = "房主代操未开启或目标队友无效。";
            return false;
        }
        if (FindPlayer(targetId) == null)
        {
            error = "当前对局中找不到该队友。";
            return false;
        }
        return true;
    }

    private static bool TryEnqueueHostAction(GameAction action, ulong ownerId, out string error)
    {
        error = string.Empty;
        var sync = RunManager.Instance?.ActionQueueSynchronizer;
        if (sync == null || EnqueueActionMethod == null)
        {
            error = "当前无法访问原版动作同步队列。";
            return false;
        }
        try
        {
            EnqueueActionMethod.Invoke(sync, [action, ownerId]);
            if(action is PlayCardAction play)
            {
                // A diagnostic failure must not roll back an already queued action.
                try { EasyTierDiagnostics.Trace($"game.combat.proxy_submitted sequence={play.NetCombatCard.CombatCardIndex} targeted={play.TargetId.HasValue}"); }
                catch(Exception) { }
            }
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("SpireLink proxy enqueue failed: " + ex.GetType().Name);
            error = "提交代操动作失败。";
            return false;
        }
    }

    // CardModel.IsValidTarget expects null for implicit targets (including
    // Self). Potions have their own targeting rules and keep the actual actor.
    private static bool TryResolveCardTarget(TargetType type, Player actor, CombatState combat,
        Creature? preferred, out Creature? target, out string error)
    {
        target = null;
        error = string.Empty;
        return type is not (TargetType.AnyEnemy or TargetType.AnyAlly) ||
            TryResolveTarget(type, actor, combat, preferred, out target, out error);
    }

    private static bool TryResolveTarget(TargetType targetType, Player actor, CombatState? cs,
        Creature? preferred, out Creature? resolved, out string error)
    {
        error = string.Empty;
        resolved = null;
        switch (targetType)
        {
            case TargetType.None:
            case TargetType.AllEnemies:
            case TargetType.RandomEnemy:
            case TargetType.AllAllies:
            case TargetType.TargetedNoCreature:
                return true;
            case TargetType.Self:
                resolved = actor.Creature;
                return true;
            case TargetType.Osty:
                resolved = actor.Osty;
                if (resolved == null) { error = "该角色当前没有存活的 Osty 目标。"; return false; }
                return true;
            case TargetType.AnyEnemy:
                if (cs == null || cs.HittableEnemies.Count == 0) { error = "没有可指定的敌方目标。"; return false; }
                resolved = preferred != null && preferred.IsEnemy && preferred.IsHittable && cs.HittableEnemies.Contains(preferred)
                    ? preferred
                    : cs.HittableEnemies[0];
                return true;
            case TargetType.AnyAlly:
                if (cs == null) { error = "没有可指定的友方目标。"; return false; }
                var allies = cs.PlayerCreatures.Where(c => c.IsAlive && c.Player?.NetId != actor.NetId).ToList();
                if (allies.Count == 0) { error = "没有其他存活队友可指定。"; return false; }
                resolved = preferred != null && allies.Contains(preferred) ? preferred : allies[0];
                return true;
            case TargetType.AnyPlayer:
                if (cs == null)
                {
                    resolved = actor.Creature;
                    return true;
                }
                var players = cs.PlayerCreatures.Where(c => c.IsAlive).ToList();
                if (players.Count == 0) { error = "没有存活的玩家目标。"; return false; }
                resolved = preferred != null && players.Contains(preferred) ? preferred : actor.Creature;
                return true;
            default:
                return true;
        }
    }

    private static Player? FindPlayer(ulong netId) =>
        _run?.Players.FirstOrDefault(p => p.NetId == netId);

    private static string ResolveName(ulong netId)
    {
        if (netId == 0) return "未知玩家";
        string? known = LanPlayerProfileRegistry.GetKnownName(netId);
        return string.IsNullOrWhiteSpace(known) ? $"玩家 {netId}" : known;
    }

    private static string FormatLoc(LocString? loc, string fallback)
    {
        if (loc == null) return fallback;
        try
        {
            string formatted = loc.GetFormattedText();
            if (!string.IsNullOrWhiteSpace(formatted)) return formatted;
        }
        catch (Exception) { }
        try
        {
            string raw = loc.GetRawText();
            if (!string.IsNullOrWhiteSpace(raw)) return raw;
        }
        catch (Exception) { }
        return fallback;
    }
}
