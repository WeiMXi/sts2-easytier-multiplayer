using System.Reflection;
using System.Runtime.Loader;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Unlocks;

string game = Path.GetFullPath(args[0]);
AssemblyLoadContext.Default.Resolving += (ctx, name) =>
{
    var path = Path.Combine(game, name.Name + ".dll");
    return File.Exists(path) ? ctx.LoadFromAssemblyPath(path) : null;
};
var mod = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(args[1]));
var lobby = mod.GetType("Sts2LanConnect.Scripts.LanExpandedLobby", throwOnError: true)!;
Run(lobby);

static void Run(Type lobby)
{
    const BindingFlags staticAny = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    typeof(ModelDb).GetMethod("Init", staticAny, new[] { typeof(Type[]) })!.Invoke(null, new object[] { new[] { typeof(Ironclad), typeof(StrikeIronclad) } });
    // Seed a minimal model lookup; the normal boot logs through native Godot.
    var cache = typeof(ModelIdSerializationCache);
    var ironclad = ModelDb.Character<Ironclad>();
    var id = ModelDb.GetId<Ironclad>();
    void Seed(string map, string reverse, string bits, params string[] values)
    {
        var forward = (Dictionary<string, int>)cache.GetField(map, staticAny)!.GetValue(null)!;
        var entries = (List<string>)cache.GetField(reverse, staticAny)!.GetValue(null)!;
        foreach (string value in values.Distinct())
        {
            forward.Add(value, entries.Count);
            entries.Add(value);
        }
        cache.GetProperty(bits, staticAny)!.SetValue(null, 3);
    }
    var strikeId = ModelDb.GetId<StrikeIronclad>();
    Seed("_categoryNameToNetIdMap", "_netIdToCategoryNameMap", "CategoryIdBitSize", id.Category, strikeId.Category);
    Seed("_entryNameToNetIdMap", "_netIdToEntryNameMap", "EntryIdBitSize", id.Entry, strikeId.Entry);
    cache.GetField("_initialized", staticAny)!.SetValue(null, true);
    typeof(ModelDb).GetMethod("InitIds", staticAny)!.Invoke(null, null);
    List<StartRunLobbyPlayer> Players(int n) => Enumerable.Range(0, n).Select(i => new StartRunLobbyPlayer
    {
        id = (ulong)(101 + i), slotId = i, character = ironclad,
        unlockState = new SerializableUnlockState { UnlockedEpochs = [], EncountersSeen = [] },
        isReady = i % 2 == 0
    }).ToList();

    void Check(int n)
    {
        var players = Players(n);
        var response = new ClientLobbyJoinResponseMessage
        {
            playersInLobby = players, seed = "expanded-lobby-response", ascension = 2, modifiers = []
        };
        var begin = new LobbyBeginRunMessage
        {
            playersInLobby = players, seed = "expanded-lobby-begin", act1 = "OVERGROWTH", modifiers = []
        };
        Test(response, players, x => x.playersInLobby!, x => x.seed!, response.seed);
        Test(begin, players, x => x.playersInLobby!, x => x.seed!, begin.seed);
        Console.WriteLine($"PASS: join and begin-run packets for {n} players.");
    }

    void Test<T>(T msg, List<StartRunLobbyPlayer> expected, Func<T, List<StartRunLobbyPlayer>> getPlayers,
        Func<T, string?> getSeed, string? expectedSeed) where T : INetMessage
    {
        var writer = CreateWriter();
        msg.Serialize(writer);
        var reader = new PacketReader();
        reader.Reset(writer.Buffer.AsSpan(0, writer.BytePosition).ToArray());
        var restored = Activator.CreateInstance<T>();
        restored.Deserialize(reader);
        if (getSeed(restored) != expectedSeed || reader.BitPosition != writer.BitPosition)
            throw new InvalidOperationException($"Failed to deserialize {typeof(T).Name}.");
        var players = getPlayers(restored);
        if (!expected.Select(p => (p.id, p.slotId, p.isReady)).SequenceEqual(players.Select(p => (p.id, p.slotId, p.isReady))))
            throw new InvalidOperationException($"Player count or slot mismatch in {typeof(T).Name}.");
    }

    lobby.GetMethod("Apply", staticAny)!.Invoke(null, null);
    foreach (int n in new[] { 2, 4, 5, 8, 9, 15, 16 }) Check(n);
    foreach (uint? target in new uint?[] { null, 0, 63, 64, 511, uint.MaxValue })
    {
        var card = new NetPlayCardAction { card = NetCombatCard.ForTesting(321),
            modelId = strikeId, targetId = target };
        var received = RoundTrip(card);
        if (received.targetId != target || received.modelId != strikeId || received.card.CombatCardIndex != 321)
            throw new InvalidOperationException($"Card action target or adjacent fields changed: {target}.");
        var potion = new NetUsePotionAction { potionIndex = 14, enqueuedInCombat = true,
            targetId = target, targetPlayerId = ulong.MaxValue - 7 };
        var receivedPotion = RoundTrip(potion);
        if (receivedPotion.targetId != target || receivedPotion.potionIndex != 14 || !receivedPotion.enqueuedInCombat
            || receivedPotion.targetPlayerId != ulong.MaxValue - 7)
            throw new InvalidOperationException($"Potion action target or adjacent fields changed: {target}.");
    }
    Console.WriteLine("PASS: card/potion actions preserve optional native combat targets at and above the old 63 limit.");

    foreach (int? index in new int?[] { 0, 15, null })
    {
        var pick = RoundTrip(new NetPickRelicAction { relicIndex = index, roundIndex = 15 });
        if (pick.relicIndex != index || pick.roundIndex != 15)
            throw new InvalidOperationException("Treasure holder 16 / skip packet or round is wrong.");
    }
    Console.WriteLine("PASS: native 16th treasure holder selection and skip remain distinct.");

    // Exercise the actual manifest version formatter and mismatch logic with no Steam login.
    var formatter = typeof(ModManager).GetNestedType("<>c", BindingFlags.NonPublic)!
        .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
        .Single(m => m.Name.StartsWith("<GetGameplayRelevantModNameList>", StringComparison.Ordinal)
            && m.ReturnType == typeof(string) && m.GetParameters() is [{ ParameterType: var t }] && t == typeof(Mod));
    var mod = (Mod)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Mod));
    typeof(Mod).GetField("manifest")!.SetValue(mod, new ModManifest
        { id = "sts2_lan_connect", version = "0.1.32", affectsGameplay = true });
    var modNameClosure = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(formatter.DeclaringType!);
    string oldName = (string)formatter.Invoke(modNameClosure, [mod])!;
    ((ModManifest)typeof(Mod).GetField("manifest")!.GetValue(mod)!).version = "0.1.33";
    string newName = (string)formatter.Invoke(modNameClosure, [mod])!;
    var versionCheck = new ConnectionFailureExtraInfo
    {
        localInfo = new PeerVersionInfo { gameplayAffectingMods = [newName] },
        remoteInfo = new PeerVersionInfo { gameplayAffectingMods = [oldName] }
    };
    if (oldName != "sts2_lan_connect-0.1.32" || newName != "sts2_lan_connect-0.1.33"
        || !versionCheck.GetMissingModsOnLocal(false).SequenceEqual([oldName])
        || !versionCheck.GetMissingModsOnRemote(false).SequenceEqual([newName]))
        throw new InvalidOperationException("Installed game's native handshake did not distinguish the two manifest versions.");
    Console.WriteLine("PASS: native gameplay-mod formatter/check rejects mixed manifest versions before lobby admission.");

    static PacketWriter CreateWriter()
    {
        var writer = new PacketWriter();
        // The game logs through Godot when the packet buffer grows. Test without engine loading.
        typeof(PacketWriter).GetProperty("Buffer", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(writer, new byte[64 * 1024]);
        return writer;
    }

    static T RoundTrip<T>(T packet) where T : IPacketSerializable, new()
    {
        var writer = CreateWriter();
        packet.Serialize(writer);
        var reader = new PacketReader();
        reader.Reset(writer.Buffer.AsSpan(0, writer.BytePosition).ToArray());
        T decoded = new();
        decoded.Deserialize(reader);
        if (reader.BitPosition != writer.BitPosition)
            throw new InvalidOperationException($"Native {typeof(T).Name} did not consume the exact packet.");
        return decoded;
    }
}
