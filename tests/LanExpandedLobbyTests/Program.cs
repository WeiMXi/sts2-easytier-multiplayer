using System.Reflection;
using System.Runtime.Loader;
using Godot;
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
var layout = mod.GetType("Sts2LanConnect.Scripts.LanLargeRoomLayout", throwOnError: true)!;
Run(lobby, layout);

static void Run(Type lobby, Type layout)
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

    VerifyLargeRoomLayouts(layout);

    static void VerifyLargeRoomLayouts(Type layoutType)
    {
        const BindingFlags staticAll = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
        var restGuideType = layoutType.GetNestedType("RestGuide", BindingFlags.NonPublic | BindingFlags.Public)!;
        var restSeatType = layoutType.GetNestedType("RestSeat", BindingFlags.NonPublic | BindingFlags.Public)!;
        var merchantSeatType = layoutType.GetNestedType("MerchantSeat", BindingFlags.NonPublic | BindingFlags.Public)!;

        var restSeatsMethod = layoutType.GetMethod("RestSeats", staticAll)!;
        var restDrawOrderMethod = layoutType.GetMethod("RestDrawOrder", staticAll)!;
        var merchantSeatsMethod = layoutType.GetMethod("MerchantSeats", staticAll)!;

        // Exact vanilla rest_site_room.tscn Character_1..4 coordinates inside BgContainer
        // (BgContainer sits at (26, 74) at 1920x1080).
        var fl = new Vector2(624.775f, 641.775f);
        var fr = new Vector2(1238.78f, 648.775f);
        var bl = new Vector2(749.775f, 584.775f);
        var br = new Vector2(1091.78f, 582.775f);
        var guide = Activator.CreateInstance(restGuideType, [fl, fr, bl, br, 0.5f])!;
        var bgOffset = new Vector2(26f, 74f);

        var posPropR = restSeatType.GetProperty("Position")!;
        var scalePropR = restSeatType.GetProperty("Scale")!;
        var backPropR = restSeatType.GetProperty("IsBackRow")!;
        var leftPropR = restSeatType.GetProperty("IsLeft")!;

        if (((Array)restSeatsMethod.Invoke(null, [4, guide])!).Length != 0)
            throw new InvalidOperationException("RestSeats should leave <= 4 players untouched.");

        for (int n = 5; n <= 16; n++)
        {
            var seats = (Array)restSeatsMethod.Invoke(null, [n, guide])!;
            if (seats.Length != n)
                throw new InvalidOperationException($"RestSeats({n}) returned {seats.Length} seats.");

            float expectedScale = (float)scalePropR.GetValue(seats.GetValue(0))!;
            if (expectedScale < 0.35f || expectedScale > 0.501f)
                throw new InvalidOperationException($"RestSeats({n}) unexpected scale {expectedScale}.");
            if (n <= 8 && MathF.Abs(expectedScale - 0.5f) > 1e-4f)
                throw new InvalidOperationException($"RestSeats({n}) should preserve vanilla 0.5 scale, got {expectedScale}.");

            var positions = new Vector2[n];
            for (int i = 0; i < n; i++)
            {
                object seat = seats.GetValue(i)!;
                var pos = (Vector2)posPropR.GetValue(seat)!;
                float scale = (float)scalePropR.GetValue(seat)!;
                bool isBack = (bool)backPropR.GetValue(seat)!;
                bool isLeft = (bool)leftPropR.GetValue(seat)!;
                positions[i] = pos;

                if (MathF.Abs(scale - expectedScale) > 1e-5f)
                    throw new InvalidOperationException($"RestSeats({n})[{i}] scale {scale} != uniform {expectedScale}.");
                bool expectedLeft = (i % 2) == 0;
                if (isLeft != expectedLeft)
                    throw new InvalidOperationException($"RestSeats({n})[{i}] side mismatch (FlipX parity broken).");
                if (expectedLeft && pos.X >= 926f || !expectedLeft && pos.X <= 926f)
                    throw new InvalidOperationException($"RestSeats({n})[{i}] crossed campfire center: X={pos.X}.");
                if (i < 2 && isBack || (i == 2 || i == 3) && !isBack)
                    throw new InvalidOperationException($"RestSeats({n})[{i}] broke vanilla front/back role (Osty convention).");

                if (n <= 8 && i < 4)
                {
                    Vector2 vanilla = i switch { 0 => fl, 1 => fr, 2 => bl, _ => br };
                    if (pos.DistanceTo(vanilla) > 1e-3f)
                        throw new InvalidOperationException($"RestSeats({n})[{i}] moved vanilla seat from {vanilla} to {pos}.");
                }

                Vector2 screen = pos + bgOffset;
                if (screen.X < 200f || screen.X > 1720f || screen.Y < 600f || screen.Y > 820f)
                    throw new InvalidOperationException($"RestSeats({n})[{i}] out of safe screen bounds: {screen}.");
                float approxHeadTop = screen.Y - 0.76f * scale * 360f;
                if (approxHeadTop < 450f)
                    throw new InvalidOperationException($"RestSeats({n})[{i}] head top {approxHeadTop} overlaps ChoicesContainer.");
            }

            for (int a = 0; a < n; a++)
                for (int b = a + 1; b < n; b++)
                    if (positions[a].DistanceTo(positions[b]) < 90f)
                        throw new InvalidOperationException($"RestSeats({n}) seats {a} and {b} too close: {positions[a]} vs {positions[b]}.");

            var order = (int[])restDrawOrderMethod.Invoke(null, [seats])!;
            if (order.Length != n || order.Distinct().Count() != n)
                throw new InvalidOperationException($"RestDrawOrder({n}) is not a valid permutation.");
            for (int k = 1; k < n; k++)
                if (positions[order[k]].Y < positions[order[k - 1]].Y - 1e-4f)
                    throw new InvalidOperationException($"RestDrawOrder({n}) is not Y-sorted at {k}.");
        }
        Console.WriteLine("PASS: rest site 5-16 layouts keep uniform scale, campfire parity, Osty rows, bounds, and Y-sorted Z-order.");

        var posPropM = merchantSeatType.GetProperty("Position")!;
        var scalePropM = merchantSeatType.GetProperty("Scale")!;
        var rowPropM = merchantSeatType.GetProperty("Row")!;
        var brightPropM = merchantSeatType.GetProperty("Brightness")!;
        var ccOffset = new Vector2(564f, 766f);

        if (((Array)merchantSeatsMethod.Invoke(null, [4])!).Length != 0)
            throw new InvalidOperationException("MerchantSeats should leave <= 4 players untouched.");

        for (int n = 5; n <= 16; n++)
        {
            var seats = (Array)merchantSeatsMethod.Invoke(null, [n])!;
            if (seats.Length != n)
                throw new InvalidOperationException($"MerchantSeats({n}) returned {seats.Length} seats.");

            float expectedScale = (float)scalePropM.GetValue(seats.GetValue(0))!;
            if (expectedScale < 0.65f || expectedScale > 0.95f)
                throw new InvalidOperationException($"MerchantSeats({n}) unexpected scale {expectedScale}.");

            var positions = new Vector2[n];
            int prevRow = 0;
            float prevY = float.PositiveInfinity;
            float prevXInRow = float.PositiveInfinity;
            for (int i = 0; i < n; i++)
            {
                object seat = seats.GetValue(i)!;
                var pos = (Vector2)posPropM.GetValue(seat)!;
                float scale = (float)scalePropM.GetValue(seat)!;
                int row = (int)rowPropM.GetValue(seat)!;
                float brightness = (float)brightPropM.GetValue(seat)!;
                positions[i] = pos;

                if (MathF.Abs(scale - expectedScale) > 1e-5f)
                    throw new InvalidOperationException($"MerchantSeats({n})[{i}] scale {scale} != uniform {expectedScale}.");
                if (row == 0 && MathF.Abs(brightness - 1f) > 1e-4f)
                    throw new InvalidOperationException($"MerchantSeats({n})[{i}] front row brightness {brightness} != 1.");
                if (row > 0 && (brightness >= 1f || brightness < 0.45f))
                    throw new InvalidOperationException($"MerchantSeats({n})[{i}] back row brightness {brightness} out of range.");

                if (row > prevRow)
                {
                    if (pos.Y >= prevY)
                        throw new InvalidOperationException($"MerchantSeats({n}) row {row} Y={pos.Y} not behind row {prevRow} Y={prevY}.");
                    prevRow = row;
                    prevXInRow = float.PositiveInfinity;
                }
                if (pos.X >= prevXInRow)
                    throw new InvalidOperationException($"MerchantSeats({n})[{i}] X={pos.X} not strictly left of previous in row {prevXInRow}.");
                prevXInRow = pos.X;
                prevY = pos.Y;

                Vector2 screen = pos + ccOffset;
                if (screen.X < 150f || screen.X > 860f || screen.Y < 680f || screen.Y > 830f)
                    throw new InvalidOperationException($"MerchantSeats({n})[{i}] out of tent floor bounds: {screen}.");
            }

            for (int a = 0; a < n; a++)
                for (int b = a + 1; b < n; b++)
                    if (positions[a].DistanceTo(positions[b]) < 45f)
                        throw new InvalidOperationException($"MerchantSeats({n}) seats {a} and {b} too close.");
        }
        Console.WriteLine("PASS: merchant room 5-16 layouts stay grounded in CharacterContainer with uniform scale, clear rug margin, and row depth.");
    }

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
