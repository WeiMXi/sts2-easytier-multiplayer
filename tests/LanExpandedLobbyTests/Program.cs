using System.Reflection;
using System.Runtime.Loader;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Models;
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
    typeof(ModelDb).GetMethod("Init", staticAny, new[] { typeof(Type[]) })!.Invoke(null, new object[] { new[] { typeof(Ironclad) } });
    // Seed a minimal model lookup; the normal boot logs through native Godot.
    var cache = typeof(ModelIdSerializationCache);
    var ironclad = ModelDb.Character<Ironclad>();
    var id = ModelDb.GetId<Ironclad>();
    void Seed(string map, string reverse, string bits, string value)
    {
        ((Dictionary<string, int>)cache.GetField(map, staticAny)!.GetValue(null)!).Add(value, 1);
        var entries = (List<string>)cache.GetField(reverse, staticAny)!.GetValue(null)!;
        entries.Add(value);
        cache.GetProperty(bits, staticAny)!.SetValue(null, 2);
    }
    Seed("_categoryNameToNetIdMap", "_netIdToCategoryNameMap", "CategoryIdBitSize", id.Category);
    Seed("_entryNameToNetIdMap", "_netIdToEntryNameMap", "EntryIdBitSize", id.Entry);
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
            playersInLobby = players, seed = "nine-lobby-response", ascension = 2, modifiers = []
        };
        var begin = new LobbyBeginRunMessage
        {
            playersInLobby = players, seed = "nine-lobby-begin", act1 = "OVERGROWTH", modifiers = []
        };
        Test(response, players, x => x.playersInLobby!, x => x.seed!, response.seed);
        Test(begin, players, x => x.playersInLobby!, x => x.seed!, begin.seed);
        Console.WriteLine($"PASS: join and begin-run packets for {n} players.");
    }

    void Test<T>(T msg, List<StartRunLobbyPlayer> expected, Func<T, List<StartRunLobbyPlayer>> getPlayers,
        Func<T, string?> getSeed, string? expectedSeed) where T : INetMessage
    {
        var writer = new PacketWriter();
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
    foreach (int n in new[] { 2, 4, 5, 8, 9 }) Check(n);
}
