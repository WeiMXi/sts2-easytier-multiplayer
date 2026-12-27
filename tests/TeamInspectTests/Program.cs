using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Potions;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using MegaCrit.Sts2.Core.Runs;

if (args.Length != 2)
    throw new ArgumentException("Provide game data directory and sts2_lan_connect.dll");
AssemblyLoadContext.Default.Resolving += (context, name) =>
{
    string path = Path.Combine(Path.GetFullPath(args[0]), name.Name + ".dll");
    return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
};
Run(AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(args[1])));

static void Run(Assembly mod)
{
    const BindingFlags Any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    static T Blank<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    static void Field(object target, string name, object? value, Type? type = null) =>
        (type ?? target.GetType()).GetField(name, Any)!.SetValue(target, value);
    static void Set(object target, string name, object value) => target.GetType().GetProperty(name, Any)!.SetValue(target, value);
    static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
        Console.WriteLine("PASS " + message);
    }
    static Player MakePlayer(ulong id)
    {
        var player = Blank<Player>();
        Field(player, "<NetId>k__BackingField", id);
        Field(player, "<Creature>k__BackingField", Activator.CreateInstance(typeof(Creature), Any, null, [player, 30, 30], null));
        Field(player, "_potionSlots", new List<PotionModel?>());
        return player;
    }
    var inspect = mod.GetType("Sts2LanConnect.Scripts.TeamInspect", true)!;
    ulong[] Roster() => ((IEnumerable)inspect.GetMethod("Roster", Any)!.Invoke(null, null)!)
        .Cast<object>().Select(p => (ulong)p.GetType().GetProperty("Id")!.GetValue(p)!).ToArray();
    string Read(ulong id)
    {
        object view = inspect.GetMethod("Read", Any)!.Invoke(null, [id])!;
        return string.Join("\n", view.GetType().GetProperties().Select(p => (string?)p.GetValue(view)));
    }

    // Supply the real native simulation types without starting Steam, Godot or ENet.
    var game = RunManager.Instance;
    var host = Blank<NetHostGameService>();
    var transport = Blank<ENetHost>();
    Field(transport, "_isConnected", true);
    Field(host, "_netHost", transport);
    var run = Blank<RunState>();
    var players = Enumerable.Range(1, 6).Select(i => MakePlayer((ulong)i)).ToList();
    Field(run, "_players", players);
    var lobby = Blank<RunLobby>();
    Field(lobby, "<Players>k__BackingField", players.Select(p => new RunLobbyPlayer { id = p.NetId }).ToList());
    Set(game, "NetService", host);
    Set(game, "State", run);
    Set(game, "RunLobby", lobby);
    Check(Roster().SequenceEqual([2UL, 3UL, 4UL, 5UL, 6UL]), "six-player host sees only the five teammates");

    var loc = Blank<LocManager>();
    LocTable Table(string key, string entry, string title) => (LocTable)Activator.CreateInstance(typeof(LocTable), Any,
        null, [key, new Dictionary<string, string> { [entry + ".title"] = title }, null], null)!;
    Field(loc, "_tables", new Dictionary<string, LocTable>
    {
        ["cards"] = Table("cards", "card", "打击"),
        ["potions"] = Table("potions", "FIRE_POTION", "火焰药水")
    });
    Set(loc, "Language", "zhs");
    Set(loc, "CultureInfo", System.Globalization.CultureInfo.InvariantCulture);
    typeof(LocManager).GetField("<Instance>k__BackingField", Any)!.SetValue(null, loc);
    typeof(LocManager).GetMethod("LoadLocFormatters", Any)!.Invoke(loc, null);
    var potion = Blank<FirePotion>();
    Field(potion, "<Id>k__BackingField", new ModelId("POTION", "FIRE_POTION"), typeof(AbstractModel));
    var slots = new List<PotionModel?> { null, potion, null };
    var ally = players[1];
    Field(ally, "_potionSlots", slots);
    string map = Read(ally.NetId);
    Check(map.Contains("药水  1/3") && map.Contains("1 · 空") && map.Contains("2 · 火焰药水") &&
        map.Contains("战斗中可查看手牌"), "localized potion and original slot positions outside combat");

    var combat = new CombatState(null!, run, [], [], [], null);
    var proxy = mod.GetType("Sts2LanConnect.Scripts.LanProxySync", true)!;
    var resolveCard = proxy.GetMethod("TryResolveCardTarget", Any)!;
    object?[] selfArgs = [TargetType.Self, ally, combat, ally.Creature, null, null];
    var defend = Blank<DefendSilent>();
    Field(defend, "<TargetType>k__BackingField", TargetType.Self, typeof(CardModel));
    Check((bool)resolveCard.Invoke(null, selfArgs)! && selfArgs[4] == null &&
          defend.IsValidTarget((Creature?)selfArgs[4]) && !defend.IsValidTarget(ally.Creature),
        "proxy Defend uses the implicit target accepted by native CardModel");
    var turnType = typeof(CombatManager).Assembly.GetType("MegaCrit.Sts2.Core.Combat.CombatTurnState", true)!;
    var turn = Activator.CreateInstance(turnType, Any, null, [combat], null)!;
    Set(turn, "IsInProgress", true);
    Field(CombatManager.Instance, "_turnState", turn);
    var state = Blank<PlayerCombatState>();
    var hand = new CardPile(PileType.Hand);
    Field(state, "<Hand>k__BackingField", hand);
    Field(state, "_energy", 3);
    Field(ally, "<PlayerCombatState>k__BackingField", state);
    var cards = new List<CardModel>();
    Field(hand, "_cards", cards);
    Check(Read(2).Contains("手牌为空"), "empty hand is distinct from no combat");
    foreach (bool x in new[] { false, true })
    {
        var card = Blank<StrikeIronclad>();
        Field(card, "<IsMutable>k__BackingField", true, typeof(AbstractModel));
        Field(card, "_owner", ally, typeof(CardModel));
        Field(card, "_titleLocString", new LocString("cards", "card.title"), typeof(CardModel));
        Field(card, "_energyCost", new CardEnergyCost(card, 1, x), typeof(CardModel));
        cards.Add(card);
    }
    string view = Read(2);
    Check(view.Contains("手牌  2") && view.Contains("能量  3") && view.Contains("[1] 打击") && view.Contains("[X] 打击"),
        "duplicate cards with separate costs and current energy");
    Check(view == Read(2) && cards.Count == 2 && slots[1] == potion, "repeated reads leave inventory untouched");
    cards.RemoveAt(0);
    slots[1] = null;
    Check(!Read(2).Contains("[1]") && Read(2).Contains("药水  0/3"), "played cards and used potions disappear");
    lobby.Players.RemoveAll(p => p.id == 2);
    Check(Read(2).Contains("离线") && !Read(2).Contains("打击"), "offline seats cannot show stale hands");
    lobby.Players.Add(new RunLobbyPlayer { id = 2 });
    Check(Read(2).Contains("[X] 打击"), "rejoined seat restores the current hand");

    var client = Blank<NetClientGameService>();
    var connection = Blank<ENetClient>();
    Field(connection, "_netId", 2UL);
    Field(client, "<NetClient>k__BackingField", connection);
    Field(client, "<IsConnected>k__BackingField", true);
    Set(game, "NetService", client);
    var book = proxy.GetField("Book", Any)!.GetValue(null)!;
    var policy = mod.GetType("Sts2LanConnect.Scripts.LanProxyPolicy", true)!;
    book.GetType().GetMethod("SetPolicy", Any)!.Invoke(book, [Activator.CreateInstance(policy, [true])]);
    book.GetType().GetMethod("SetTakeover", Any)!.Invoke(book, [2UL, true]);
    proxy.GetField("_service", Any)!.SetValue(null, client);
    bool Pass(GameAction action) => (bool)proxy.GetMethod("BeforeRequestEnqueue", Any)!.Invoke(null, [action])!;
    Check(Pass(Blank<ReadyToBeginEnemyTurnAction>()) && !Pass(Blank<PlayCardAction>()) &&
          !Pass(Blank<EndPlayerTurnAction>()), "takeover allows native enemy-turn acknowledgement only, not duplicate inputs");
    book.GetType().GetMethod("SetTakeover", Any)!.Invoke(book, [2UL, false]);
    Check(Pass(Blank<PlayCardAction>()), "reclaim restores local card input");
    Set(loc, "Language", "eng");
    Check(Roster().SequenceEqual([1UL, 3UL, 4UL, 5UL, 6UL]) && !Read(2).Contains("打击") && Read(1).Contains("Potions"),
        "client sees host, English labels, and cannot select itself");
    Field(client, "<IsConnected>k__BackingField", false);
    Check(Roster().Length == 0 && !Read(1).Contains("Potions"), "disconnect removes all inspectable content");
}
