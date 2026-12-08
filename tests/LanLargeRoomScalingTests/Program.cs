using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Encounters;
using MegaCrit.Sts2.Core.Models.Monsters.Mocks;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Models.Powers.Mocks;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.ValueProps;

if (args.Length != 1)
    throw new ArgumentException("Pass the absolute game data directory.");

string game = Path.GetFullPath(args[0]);
AssemblyLoadContext.Default.Resolving += (context, name) =>
{
    string path = Path.Combine(game, name.Name + ".dll");
    return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
};
Run();

static void Run()
{
    const BindingFlags InstanceAny = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    const BindingFlags StaticAny = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;

    static T Uninitialized<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    static void Set<T>(T instance, string field, object? value) where T : class =>
        typeof(T).GetField(field, InstanceAny)!.SetValue(instance, value);
    static void Exact(decimal expected, decimal actual, string context)
    {
        if (expected != actual)
            throw new InvalidOperationException($"{context}: expected {expected}, got {actual}.");
    }

    var hpFormula = typeof(Creature).GetMethod("ScaleHpForMultiplayer", StaticAny)!;
    Creature CreatePlayer(Player player)
    {
        var creature = (Creature)Activator.CreateInstance(typeof(Creature), InstanceAny, null, [player, 50, 50], null)!;
        Set(player, "<Creature>k__BackingField", creature);
        return creature;
    }

    foreach (int count in new[] { 1, 2, 3, 4, 5, 8, 9, 12, 16 })
    {
        foreach (var (act, finalBoss, stageFactor) in new[]
        {
            (0, false, 1.1m), (1, false, 1.2m), (2, false, 1.2m), (2, true, 1.3m)
        })
        {
            // Use the installed game's own run-state and combat-state classes;
            // only the player stubs and base enemy HP are injected.
            var roster = Enumerable.Range(1, count).Select(i =>
            {
                var player = Uninitialized<Player>();
                Set(player, "<NetId>k__BackingField", (ulong)i);
                return player;
            }).ToList();
            var run = Uninitialized<RunState>();
            Set(run, "_players", roster);
            Set(run, "_visitedMapCoords", new List<MapCoord>());
            Set(run, "_currentActIndex", act);
            Set(run, "<Rng>k__BackingField", new RunRngSet("sts2-large-scaling"));
            EncounterModel? encounter = finalBoss ? Uninitialized<WaterfallGiantBoss>() : null;
            if (encounter is not null) Set<AbstractModel>(encounter, "<IsMutable>k__BackingField", true);
            var combat = new CombatState(encounter, run, [], [], [], null);
            var allies = (List<Creature>)typeof(CombatState).GetField("_allies", InstanceAny)!.GetValue(combat)!;
            allies.AddRange(roster.Select(CreatePlayer));
            Exact(count, combat.Players.Count, "combat roster");
            Exact(count, run.Players.Count, "authoritative run roster");

            var monster = Uninitialized<MockAttackMonster>();
            Set<AbstractModel>(monster, "<IsMutable>k__BackingField", true);
            Exact(monster.MaxInitialHp, monster.MinInitialHp, "fixed-base-HP fixture");
            int baseHp = monster.MinInitialHp;
            decimal hpExpected = count == 1 ? baseHp : baseHp * count * stageFactor;
            Exact(hpExpected, (decimal)hpFormula.Invoke(null, [(decimal)baseHp, encounter, count, act])!,
                $"native HP formula {count}/{act}/{finalBoss}");
            var enemy = combat.CreateCreature(monster, CombatSide.Enemy, null);
            Exact(decimal.Truncate(hpExpected), enemy.MaxHp, "native enemy HP directly from creature spawn");
            Exact(enemy.MaxHp, enemy.CurrentHp, "native current HP after scaling");

            var scaling = Uninitialized<MultiplayerScalingModel>();
            Set<RunModel>(scaling, "_runState", run);
            Set<RunModel>(scaling, "_combatState", combat);
            Exact(count <= 2 ? count : count * stageFactor,
                scaling.ModifyBlockMultiplicative(enemy, 10m, ValueProp.Move, null, null), "native enemy block multiplier");
            Exact(1m, scaling.ModifyBlockMultiplicative(enemy, 10m, ValueProp.Move | ValueProp.Unpowered, null, null),
                "unpowered block unchanged");
            Exact(1m, scaling.ModifyBlockMultiplicative(allies[0], 10m, ValueProp.Move, null, null),
                "player block unchanged");

            // The game's own mock inherits the default scaling method; use it
            // without a delegate to exercise the actual native PowerModel path.
            var defaultScaledPower = Uninitialized<MockScaleInMultiplayerPower>();
            Exact(10m * count * stageFactor,
                defaultScaledPower.GetScaledAmountForMultiplayer(combat, enemy, 10m, enemy, null),
                "native default power scales by actual roster");
            Exact(3m * (2 * count - 1),
                Uninitialized<PlatingPower>().GetScaledAmountForMultiplayer(combat, enemy, 3m, enemy, null),
                "native Plating override keeps its own rule");
        }
        Console.WriteLine($"PASS: native HP, enemy block, ordinary powers and Plating use the {count}-player run roster through all acts.");
    }
}
