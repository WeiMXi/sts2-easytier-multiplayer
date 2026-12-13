using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using MegaCrit.Sts2.Core.Runs;

if (args.Length != 2)
    throw new ArgumentException("Pass the absolute game data directory and built sts2_lan_connect.dll.");

string game = Path.GetFullPath(args[0]);
AssemblyLoadContext.Default.Resolving += (context, name) =>
{
    string path = Path.Combine(game, name.Name + ".dll");
    return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
};
var mod = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(args[1]));
Run(mod);

static void Run(Assembly mod)
{
    const BindingFlags InstanceAny = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    const BindingFlags StaticAny = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    var log = mod.GetType("Sts2LanConnect.Scripts.LanCombatLog", throwOnError: true)!;
    var profiles = mod.GetType("Sts2LanConnect.Scripts.LanPlayerProfileRegistry", throwOnError: true)!;

    static T Uninitialized<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    static void SetField(object instance, string name, object? value) =>
        instance.GetType().GetField(name, InstanceAny)!.SetValue(instance, value);
    static void SetProperty(object instance, string name, object? value) =>
        instance.GetType().GetProperty(name, InstanceAny)!.SetValue(instance, value);
    static void Check(bool condition, string label)
    {
        if (!condition)
            throw new InvalidOperationException(label);
    }

    void Tick() => log.GetMethod("Tick", StaticAny)!.Invoke(null, null);
    string[] Snapshot() => (string[])log.GetMethod("GetEntriesSnapshot", StaticAny)!.Invoke(null, null)!;
    void SetName(ulong id, string name) => profiles.GetMethod("Set", StaticAny)!.Invoke(null, [id, name]);
    Creature MakePlayer(ulong id, string name, int hp, int maxHp)
    {
        var player = Uninitialized<Player>();
        SetField(player, "<NetId>k__BackingField", id);
        SetField(player, "<PlayerCombatState>k__BackingField", Uninitialized<PlayerCombatState>());
        var creature = (Creature)Activator.CreateInstance(typeof(Creature), InstanceAny, null, [player, hp, maxHp], null)!;
        SetField(player, "<Creature>k__BackingField", creature);
        SetName(id, name);
        return creature;
    }

    // Wire a minimal run in memory; no transport or native game runtime is started.
    var host = Uninitialized<NetHostGameService>();
    var transport = Uninitialized<ENetHost>();
    SetField(transport, "_isConnected", true);
    SetField(host, "_netHost", transport);
    var run = Uninitialized<RunState>();
    SetProperty(RunManager.Instance, "State", run);
    SetProperty(RunManager.Instance, "NetService", host);
    var combat = new CombatState(null!, run, [], [], [], null);
    var allies = (List<Creature>)typeof(CombatState).GetField("_allies", InstanceAny)!.GetValue(combat)!;
    var first = MakePlayer(1, "房主测试", 25, 40);
    var second = MakePlayer(2, "客机测试", 6, 30);
    allies.AddRange([first, second]);
    var manager = CombatManager.Instance;
    var turnType = typeof(CombatManager).Assembly.GetType("MegaCrit.Sts2.Core.Combat.CombatTurnState", throwOnError: true)!;
    var turn = Activator.CreateInstance(turnType, InstanceAny, null, [combat], null)!;
    SetProperty(turn, "IsInProgress", true);
    SetField(manager, "_turnState", turn);
    Tick();
    Tick();

    var history = manager.History;
    var damage = new DamageResult(second, default);
    var loseHp = typeof(Creature).GetMethod("LoseHpInternal", InstanceAny)!;
    var loss = loseHp.Invoke(second, [19m, false])!;
    SetProperty(damage, "UnblockedDamage", loss.GetType().GetField("hpLost", InstanceAny)!.GetValue(loss));
    SetProperty(damage, "OverkillDamage", loss.GetType().GetField("overkillAmount", InstanceAny)!.GetValue(loss));
    SetProperty(damage, "BlockedDamage", 4);
    history.DamageReceived(combat, second, first, damage, null);
    var blocked = new DamageResult(first, default);
    SetProperty(blocked, "BlockedDamage", 7);
    history.DamageReceived(combat, first, null, blocked, null);
    SetProperty(first, "CurrentHp", 29);
    SetProperty(second, "CurrentHp", 12);
    Tick();

    string[] events = Snapshot();
    Check(events.Length == 5, $"Expected one start, two hits and two HP gains, got {events.Length}.");
    Check(events[1].Contains("房主测试 → 客机测试：失去 6 点生命，格挡 4，生命 0/30"), "Actual damage, remote names or stable hit-time HP incorrect.");
    Check(events[2].Contains("房主测试：失去 0 点生命，格挡 7，生命 25/40") && !events[2].Contains('→'), "Source-free fully blocked hit incorrectly reported.");
    Check(events[3].Contains("房主测试 增加了 4 点生命，生命 29/40"), "First player's HP gain not recorded.");
    Check(events[4].Contains("客机测试 增加了 12 点生命，生命 12/30"), "Second player's HP gain not recorded.");
    Console.WriteLine("PASS: real history callbacks, both players, overkill, full block, source-free effects, and HP snapshot.");

    var loc = Uninitialized<LocManager>();
    var table = (LocTable)Activator.CreateInstance(typeof(LocTable), InstanceAny, null, ["cards", new Dictionary<string, string>
    {
        ["attack.title"] = "打击", ["skill.title"] = "防御", ["power.title"] = "燃烧", ["curse.title"] = "铃铛的诅咒"
    }, null], null)!;
    SetField(loc, "_tables", new Dictionary<string, LocTable> { ["cards"] = table });
    SetField(loc, "<CultureInfo>k__BackingField", System.Globalization.CultureInfo.InvariantCulture);
    typeof(LocManager).GetField("<Instance>k__BackingField", StaticAny)!.SetValue(null, loc);
    typeof(LocManager).GetMethod("LoadLocFormatters", InstanceAny)!.Invoke(loc, null);

    T MakeCard<T>(CardType cardType, string titleKey) where T : CardModel
    {
        var card = Uninitialized<T>();
        typeof(AbstractModel).GetField("<IsMutable>k__BackingField", InstanceAny)!.SetValue(card, true);
        typeof(CardModel).GetField("<Type>k__BackingField", InstanceAny)!.SetValue(card, cardType);
        typeof(CardModel).GetField("_owner", InstanceAny)!.SetValue(card, second.Player);
        typeof(CardModel).GetField("_titleLocString", InstanceAny)!.SetValue(card, new LocString("cards", titleKey + ".title"));
        return card;
    }

    var attackCard = MakeCard<StrikeIronclad>(CardType.Attack, "attack");
    var skillCard = MakeCard<DefendIronclad>(CardType.Skill, "skill");
    var powerCard = MakeCard<Inflame>(CardType.Power, "power");
    var curseCard = MakeCard<CurseOfTheBell>(CardType.Curse, "curse");
    foreach (var card in new CardModel[] { attackCard, skillCard, powerCard })
    {
        var play = Uninitialized<CardPlay>();
        SetProperty(play, "Card", card);
        SetProperty(play, "Player", second.Player);
        SetProperty(play, "Target", first);
        history.CardPlayStarted(combat, play);
        history.CardDrawn(combat, card, true); // Ordinary draws don't flood the combat log.
    }
    history.CardDrawn(combat, curseCard, true);
    events = Snapshot();
    Check(events.Length == 9, "Native card history should add three card plays and one curse draw.");
    Check(events[5].Contains("客机测试 打出[攻击]「打击」 → 房主测试"), "Attack play or localization missing.");
    Check(events[6].Contains("打出[技能]「防御」"), "Skill play missing.");
    Check(events[7].Contains("打出[能力]「燃烧」"), "Power play missing.");
    Check(events[8].Contains("抽到[诅咒]「铃铛的诅咒」"), "Curse draw missing.");
    Console.WriteLine("PASS: localized attack, skill and power plays, plus curse-only draw entries.");

    history.Clear();
    Check(Snapshot().Length == 9, "Native per-combat clear removed or duplicated existing log records.");
    for (int i = 1; i <= 310; i++)
        history.BlockGained(combat, first, i, default, null);
    events = Snapshot();
    Check(events.Length == 300 && events[0].Contains("11 点格挡") && events[^1].Contains("310 点格挡"), "Log retention/order incorrect.");
    Console.WriteLine("PASS: native history clearing and 300-entry FIFO retention.");

    var visible = log.GetMethod("VisibleSnapshot", StaticAny)!;
    var cached = visible.Invoke(null, null);
    Check(ReferenceEquals(cached, visible.Invoke(null, null)), "Repeated reads must reuse the visible snapshot.");
    SetField(transport, "_isConnected", false);
    Tick();
    Check(Snapshot().Length == 0, "Log survived a disconnect.");
    Check(!ReferenceEquals(cached, log.GetField("_snapshot", StaticAny)!.GetValue(null)) &&
        ((IReadOnlyList<string>)visible.Invoke(null, null)!).Count == 0, "Stale UI snapshot retained after disconnect.");
    Console.WriteLine("PASS: disconnect releases cached combat snapshot immediately.");
    history.BlockGained(combat, first, 10, default, null);
    SetProperty(first, "CurrentHp", 35);
    Check(Snapshot().Length == 0, "Subscriptions survived a disconnect.");
    Console.WriteLine("PASS: disconnect clears combat log and removes callbacks.");
}
