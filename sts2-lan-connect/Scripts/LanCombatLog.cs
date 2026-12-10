using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Combat.History;
using MegaCrit.Sts2.Core.Combat.History.Entries;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2LanConnect.Scripts;

/// <summary>Read-only view of the combat actions already executed by the local game simulation.</summary>
internal static class LanCombatLog
{
    private const int MaxEntries = 300;
    private static readonly Queue<string> Entries = new(MaxEntries);
    private static readonly Dictionary<Creature, Action<int, int>> HpListeners = new();
    private static readonly HashSet<Creature> CurrentCreatures = new();
    private static readonly List<Creature> StaleCreatures = new();
    private static INetGameService? _service;
    private static RunState? _run;
    private static CombatManager? _manager;
    private static CombatState? _combat;
    private static CombatHistory? _history;
    private static CombatHistoryEntry? _lastSeen;
    private static bool _reportedError;

    public static int Version { get; private set; }

    public static string[] GetEntriesSnapshot() => Entries.ToArray();

    public static void Tick()
    {
        RunManager runManager = RunManager.Instance;
        if (_service == null && (!runManager.IsInProgress || runManager.IsCleaningUp))
        {
            return;
        }

        INetGameService? service = runManager.NetService;
        RunState? run = runManager.IsInProgress && !runManager.IsCleaningUp
            ? runManager.DebugOnlyGetState()
            : null;
        if (run == null || service is not (NetHostGameService or NetClientGameService) || !service.IsConnected)
        {
            if (_service != null || _run != null || _history != null || _manager != null || HpListeners.Count > 0 || Entries.Count > 0)
            {
                Reset();
            }
            return;
        }

        if (!ReferenceEquals(service, _service) || !ReferenceEquals(run, _run))
        {
            Reset();
            _service = service;
            _run = run;
            _manager = CombatManager.Instance;
            _history = _manager.History;
            _lastSeen = _history.Entries.LastOrDefault();
            _history.Changed += OnHistoryChanged;
            _manager.CombatSetUp += ObserveCombat;
            _manager.CombatEnded += OnCombatEnded;
            _manager.CreaturesChanged += ObserveCreatures;
            _manager.PlayerEndedTurn += OnPlayerEndedTurn;
            _manager.PlayerUnendedTurn += OnPlayerUnendedTurn;
            if (_manager.DebugOnlyGetState() is { } state)
                ObserveCombat(state);
        }
    }

    public static void Reset()
    {
        if (_history != null)
            _history.Changed -= OnHistoryChanged;
        if (_manager != null)
        {
            _manager.CombatSetUp -= ObserveCombat;
            _manager.CombatEnded -= OnCombatEnded;
            _manager.CreaturesChanged -= ObserveCreatures;
            _manager.PlayerEndedTurn -= OnPlayerEndedTurn;
            _manager.PlayerUnendedTurn -= OnPlayerUnendedTurn;
        }

        DetachCreatures();
        _manager = null;
        _history = null;
        _lastSeen = null;
        _service = null;
        _run = null;
        _reportedError = false;
        if (Entries.Count > 0)
        {
            Entries.Clear();
            Version++;
        }
    }

    private static void ObserveCombat(CombatState combat)
    {
        if (!IsCurrentRun(combat) || ReferenceEquals(_combat, combat))
            return;

        DetachCreatures();
        _combat = combat;
        EasyTierDiagnostics.CombatPhase("start", combat.RoundNumber);
        Add("战斗开始。");
        ObserveCreatures(combat);
    }

    private static void ObserveCreatures(CombatState combat)
    {
        if (!ReferenceEquals(combat, _combat))
            return;

        // Keep subscriptions to the creatures still present, including newly summoned ones.
        IReadOnlyList<Creature> creatures = combat.Creatures;
        CurrentCreatures.Clear();
        for (int i = 0; i < creatures.Count; i++)
            CurrentCreatures.Add(creatures[i]);

        if (HpListeners.Count > 0)
        {
            StaleCreatures.Clear();
            foreach (Creature creature in HpListeners.Keys)
            {
                if (!CurrentCreatures.Contains(creature))
                    StaleCreatures.Add(creature);
            }
            for (int i = 0; i < StaleCreatures.Count; i++)
            {
                Creature creature = StaleCreatures[i];
                creature.CurrentHpChanged -= HpListeners[creature];
                creature.Died -= OnCreatureDied;
                HpListeners.Remove(creature);
            }
            StaleCreatures.Clear();
        }
        CurrentCreatures.Clear();

        for (int i = 0; i < creatures.Count; i++)
        {
            Creature creature = creatures[i];
            if (HpListeners.ContainsKey(creature))
                continue;

            void OnHpChanged(int before, int after)
            {
                // Damage has a richer native event below. HP gains use the actual clamped delta;
                // the generic HP event doesn't provide a source or distinguish healing from other increases.
                if (after > before && _manager?.IsInProgress == true && IsCurrentRun(combat))
                    Capture(combat.RoundNumber, () => $"{Name(creature)} 增加了 {after - before} 点生命，生命 {after}/{creature.MaxHp}。");
            }

            HpListeners.Add(creature, OnHpChanged);
            creature.CurrentHpChanged += OnHpChanged;
            creature.Died += OnCreatureDied;
        }
    }

    private static void OnCreatureDied(Creature creature)
    {
        if (_combat is { } combat && IsCurrentRun(combat))
            Capture(combat.RoundNumber, () => $"{Name(creature)} 倒下了（生命 {creature.CurrentHp}/{creature.MaxHp}）。");
    }

    private static void OnCombatEnded(MegaCrit.Sts2.Core.Rooms.CombatRoom _)
    {
        if (_combat is { } combat && IsCurrentRun(combat))
        {
            EasyTierDiagnostics.CombatPhase("end", -1);
            Add("战斗结束。");
        }
        DetachCreatures();
    }

    private static void DetachCreatures()
    {
        foreach ((Creature creature, Action<int, int> listener) in HpListeners)
        {
            creature.CurrentHpChanged -= listener;
            creature.Died -= OnCreatureDied;
        }

        HpListeners.Clear();
        _combat = null;
    }

    private static void OnPlayerEndedTurn(Player player, bool _)
    {
        if (_combat is { } combat && IsCurrentRun(combat))
            Capture(combat.RoundNumber, () => $"{Name(player.Creature)} 结束回合。");
    }

    private static void OnPlayerUnendedTurn(Player player)
    {
        if (_combat is { } combat && IsCurrentRun(combat))
            Capture(combat.RoundNumber, () => $"{Name(player.Creature)} 取消结束回合。");
    }

    private static void OnHistoryChanged()
    {
        // v0.114.0: Add appends a single entry and invokes Changed synchronously; Clear
        // also invokes Changed. Snapshot the numbers now instead of reading HP when a tab opens.
        if (_history == null)
            return;

        CombatHistoryEntry? entry = _history.Entries is IReadOnlyList<CombatHistoryEntry> list
            ? (list.Count == 0 ? null : list[^1])
            : _history.Entries.LastOrDefault();
        if (ReferenceEquals(entry, _lastSeen))
            return;

        _lastSeen = entry;
        if (entry != null && _combat is { } combat && IsCurrentRun(combat))
        {
            EasyTierDiagnostics.CombatPhase("round", combat.RoundNumber);
            Capture(combat.RoundNumber, () => Describe(entry));
        }
    }

    private static bool IsCurrentRun(CombatState combat) =>
        _service?.IsConnected == true
        && !RunManager.Instance.IsCleaningUp
        && ReferenceEquals(combat.RunState, _run);

    private static void Capture(int round, Func<string?> getDescription)
    {
        // An unavailable localization/model should not interrupt the game's action.
        try
        {
            if (getDescription() is { Length: > 0 } text)
                Add($"第 {round} 回合 · {text}");
        }
        catch (Exception ex)
        {
            if (!_reportedError)
            {
                _reportedError = true;
                Log.Warn($"sts2_lan_connect combat log skipped an entry: {ex.Message}");
            }
        }
    }

    private static string? Describe(CombatHistoryEntry entry) => entry switch
    {
        CardPlayStartedEntry play => $"{Name(play.Actor)} 打出{CardLabel(play.CardPlay.Card)}{Target(play.CardPlay.Target)}。",
        CardDrawnEntry draw when draw.Card.Type == CardType.Curse => $"{Name(draw.Actor)} 抽到{CardLabel(draw.Card)}。",
        DamageReceivedEntry damage => DescribeDamage(damage),
        BlockGainedEntry block => $"{Name(block.Receiver)} 获得 {block.Amount} 点格挡。",
        PotionUsedEntry potion => $"{Name(potion.Actor)} 使用「{potion.Potion.Title.GetFormattedText()}」{Target(potion.Target)}。",
        PowerReceivedEntry power => $"{Name(power.Actor)} 的「{power.Power.Title.GetFormattedText()}」{power.Amount:+0.##;-0.##;0}{Source(power.Applier)}。",
        CardExhaustedEntry card => $"{Name(card.Actor)} 消耗了{CardLabel(card.Card)}。",
        SummonedEntry summon => $"{Name(summon.Actor)} 召唤（{summon.Amount}）。",
        _ => null
    };

    private static string CardLabel(CardModel card)
    {
        string type = card.Type switch
        {
            CardType.Attack => "[攻击]",
            CardType.Skill => "[技能]",
            CardType.Power => "[能力]",
            CardType.Curse => "[诅咒]",
            CardType.Status => "[状态]",
            CardType.Quest => "[任务]",
            _ => string.Empty
        };
        return $"{type}「{card.Title}」";
    }

    private static string DescribeDamage(DamageReceivedEntry damage)
    {
        Creature receiver = damage.Receiver;
        string? dealer = damage.Dealer is { } creature ? Name(creature) : null;
        string? card = damage.CardSource?.Title;
        return FormatDamage(dealer, Name(receiver), card, damage.Result.UnblockedDamage, damage.Result.BlockedDamage,
            receiver.CurrentHp, receiver.MaxHp);
    }

    // UnblockedDamage already excludes overkill in v0.114.0. The source is optional:
    // not every game effect has a dealer, and a card owner is not necessarily the dealer.
    private static string FormatDamage(string? dealer, string target, string? card, int hpLost, int blocked, int hp, int maxHp)
    {
        string credit = dealer is { Length: > 0 } ? $"{dealer} → {target}" : target;
        string via = card is { Length: > 0 } ? $"（{card}）" : string.Empty;
        return $"{credit}{via}：失去 {hpLost} 点生命，格挡 {blocked}，生命 {hp}/{maxHp}。";
    }

    private static string Target(Creature? creature) => creature == null ? string.Empty : $" → {Name(creature)}";
    private static string Source(Creature? creature) => creature == null ? string.Empty : $"（来自 {Name(creature)}）";

    private static string Name(Creature creature)
    {
        if (creature.Player is { } player)
            return LanPlayerProfileRegistry.Resolve(player.NetId);

        string name = creature.Name;
        if (creature.PetOwner is { } owner)
            return $"{LanPlayerProfileRegistry.Resolve(owner.NetId)}的{name}";

        return name;
    }

    private static void Add(string text)
    {
        if (Entries.Count == MaxEntries)
            Entries.Dequeue();
        Entries.Enqueue(text);
        Version++;
    }
}
