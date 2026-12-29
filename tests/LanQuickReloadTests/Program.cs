using System.Diagnostics;
using MegaCrit.Sts2.Core.Multiplayer.Game.PeerInput;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Flavor;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using System.Reflection;
using System.Runtime.Loader;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves.Runs;
using MegaCrit.Sts2.Core.Unlocks;

var gameDir = Path.GetFullPath(args[0]);
AssemblyLoadContext.Default.Resolving += (ctx, n) =>
{
    var p = Path.Combine(gameDir, n.Name + ".dll");
    return File.Exists(p) ? ctx.LoadFromAssemblyPath(p) : null;
};
var modAssembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(args[1]));
if (args.Length == 4 && args[2] == "--read-rooms") VerifyColdProcess(modAssembly, args[3]);
else Run(modAssembly, args);


static void Run(Assembly mod, string[] paths)
{
    const BindingFlags s = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    var reload = mod.GetType("Sts2LanConnect.Scripts.LanQuickReload", throwOnError: true)!;
    var method = reload.GetMethod("IsCurrentCheckpoint", s)!;
    Check(reload.GetField("CloseToMenu", s)!.GetValue(null) is MethodInfo { ReturnType: var type } && type == typeof(Task),
        "native pause-to-menu entry present");
    Check(reload.GetField("StartTime", s)!.GetValue(null) is FieldInfo { FieldType: var time } && time == typeof(long),
        "native run start-time field present");

    var tierSession = mod.GetType("Sts2LanConnect.Scripts.EasyTierSession", throwOnError: true)!;
    var shouldDrain = tierSession.GetMethod("ShouldDrainGuestLobbyQuit", s)!;
    bool Drain(bool host = false, bool stopping = false, NetError reason = NetError.Quit,
        bool selfInitiated = true, bool runInProgress = false) =>
        (bool)shouldDrain.Invoke(null, [host, stopping, reason, selfInitiated, runInProgress])!;
    Check(Drain() && !Drain(host: true) && !Drain(stopping: true)
        && !Drain(reason: NetError.Timeout) && !Drain(selfInitiated: false) && !Drain(runInProgress: true),
        "forwarding drain is restricted to a guest's own preparation-lobby Quit");

    var rejoin = mod.GetType("Sts2LanConnect.Scripts.LanQuickReloadRejoin", throwOnError: true)!;
    var prompt = rejoin.GetMethod("CanPromptForQuit", s)!;
    bool Prompts(NetError reason, long now, long expiry) => (bool)prompt.Invoke(null, [reason, now, expiry])!;
    Check(Prompts(NetError.Quit, 10, 11) && !Prompts(NetError.Quit, 11, 11)
        && !Prompts(NetError.Timeout, 10, 11) && !Prompts(NetError.InternalError, 10, 11),
        "quick rejoin accepts a fresh host Quit notice only, not expiry or generic failure");

    const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    // Exercise the actual rendezvous transcript without opening a network
    // service, running discovery, or logging any key or address material.
    var pairType=mod.GetType("ManagedProof.ManagedDirectRendezvous",true)!;
    foreach (int versionMask in new[]{0,1,2,3,7,11,15})
    {
        object guestPair=System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(pairType);
        object hostPair=System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(pairType);
        void Put(object pair,string name,object value)=>pairType.GetField(name,fields)!.SetValue(pair,value);
        byte[] Call(object pair,string methodName,params object[] callArgs)=>
            (byte[])pairType.GetMethod(methodName,fields)!.Invoke(pair,callArgs)!;
        var clientPub=Call(guestPair,"NewPub");
        var serverPub=Call(hostPair,"NewPub");
        var gNonce=new byte[16];var hNonce=new byte[16];
        if((versionMask&1)!=0)"SLX1"u8.CopyTo(gNonce);
        if((versionMask&2)!=0)"SLX1"u8.CopyTo(hNonce);
        if((versionMask&4)!=0)"TM2"u8.CopyTo(gNonce.AsSpan(4));
        if((versionMask&8)!=0)"TM2"u8.CopyTo(hNonce.AsSpan(4));
        hNonce[15]=1;
        foreach(var pair in new[]{guestPair,hostPair})
        {
            bool isHost=ReferenceEquals(pair,hostPair);
            Put(pair,"host",isHost);
            Put(pair,"local",isHost?1UL:2UL);
            Put(pair,"other",isHost?2UL:1UL);
            Put(pair,"g",gNonce); Put(pair,"h",hNonce);
            Check(!(bool)pairType.GetProperty("Extended",fields)!.GetValue(pair)!,
                "joint probing stays off by default even with capable peers");
            pairType.GetProperty("ExperimentalDirect",fields)!.SetValue(pair,true);
            Put(pair,"gPub",clientPub); Put(pair,"hPub",serverPub);
            Check((bool)pairType.GetProperty("Modern",fields)!.GetValue(pair)! == (versionMask==15),
                "both peers must support TCP mapping "+versionMask);
            if((versionMask&3)==3)
            {
                var own=new byte[64];own[0]=1;own[2]=(byte)(isHost?130:140);
                var peer=new byte[64];peer[0]=1;peer[2]=(byte)(isHost?140:130);
                if(versionMask==15) { own[32]=2; peer[32]=2; }
                Put(pair,"localOffer",own);Put(pair,"peerOffer",peer);
            }
            pairType.GetMethod("Derive",fields)!.Invoke(pair,[isHost?clientPub:serverPub]);
        }
        Check(Call(hostPair,"Proof",true).SequenceEqual(Call(guestPair,"Proof",true)) &&
              Call(hostPair,"Proof",false).SequenceEqual(Call(guestPair,"Proof",false)),
              "direct negotiation roles agree with capability mask "+versionMask);
    }
    var control=mod.GetType("ManagedProof.ManagedDirectControl",true)!;
    foreach(byte signal in new byte[]{1,2,3,4,5,6,7})
    {
        var sent=(INetMessage)Activator.CreateInstance(control,true)!;
        byte[] payload=new byte[64];
        payload[0]=1;payload[2]=200;
        control.GetField("Public",fields)!.SetValue(sent,payload);
        control.GetField("Kind",fields)!.SetValue(sent,signal);
        var packet=new PacketWriter();
        sent.Serialize(packet);
        var input=new PacketReader();
        input.Reset(packet.Buffer.AsSpan(0,packet.BytePosition).ToArray());
        var copy=(INetMessage)Activator.CreateInstance(control,true)!;
        copy.Deserialize(input);
        Check(packet.BitPosition==167*8 && input.BitPosition==packet.BitPosition &&
            copy.Mode==NetTransferMode.Reliable && !copy.ShouldBroadcast &&
            (byte)control.GetField("Kind",fields)!.GetValue(copy)! == signal &&
            ((byte[])control.GetField("Public",fields)!.GetValue(copy)!).SequenceEqual(payload),
            "direct control fixed layout and point-to-point delivery "+signal);
    }
    var notice = mod.GetType("Sts2LanConnect.Scripts.LanQuickReloadNotice", throwOnError: true)!;
    var kindType = mod.GetType("Sts2LanConnect.Scripts.LanQuickReloadNoticeKind", throwOnError: true)!;
    var tag = notice.GetField("Kind", fields)!;
    var recipient = notice.GetField("Recipient", fields)!;
    var token = notice.GetField("Token", fields)!;
    var accepts = notice.GetMethod("Accepts", fields)!;
    foreach (object kind in Enum.GetValues(kindType))
    {
        var message = (INetMessage)Activator.CreateInstance(notice, nonPublic: true)!;
        tag.SetValue(message, kind);
        recipient.SetValue(message, 73UL);
        token.SetValue(message, 42UL);
        var writer = new PacketWriter();
        message.Serialize(writer);
        var reader = new PacketReader();
        reader.Reset(writer.Buffer.AsSpan(0, writer.BytePosition).ToArray());
        var roundTrip = (INetMessage)Activator.CreateInstance(notice, nonPublic: true)!;
        roundTrip.Deserialize(reader);
        bool Accepted(ulong local) => (bool)accepts.Invoke(roundTrip, [kind, local])!;
        Check(writer.BitPosition == 17 * 8 && reader.BitPosition == writer.BitPosition
            && roundTrip.Mode == NetTransferMode.Reliable && !roundTrip.ShouldBroadcast && !roundTrip.ShouldBuffer
            && Equals(tag.GetValue(roundTrip), kind) && Equals(token.GetValue(roundTrip), 42UL)
            && Accepted(73) && !Accepted(74), $"{kind}: native wire carries only recipient, nonce, kind and rejects another recipient");
        token.SetValue(roundTrip, 0UL);
        Check(!Accepted(73), $"{kind}: rejects a zero nonce");
    }

    var join = mod.GetType("Sts2LanConnect.Scripts.JoinFriendScreenPatches", throwOnError: true)!;
    var roomType = mod.GetType("Sts2LanConnect.Scripts.EasyTierRoom", throwOnError: true)!;
    var remembered = mod.GetType("Sts2LanConnect.Scripts.EasyTierRememberedRooms", true)!;
    var stateProperty = remembered.GetProperty("Current", s)!;
    var empty = stateProperty.GetValue(null);
    var syntheticRoom = roomType.GetMethod("Create", s)!.Invoke(null, null);
    var remember = join.GetMethod("RememberJoinedRoom", s)!;
    remember.Invoke(null, [syntheticRoom]);
    Check(ReferenceEquals(join.GetProperty("LastJoinedRoom", s)!.GetValue(null), syntheticRoom)
        && join.GetMethod("JoinQuickReloadAsync", s) is not null,
        "quick reload and the manual last-room fallback use the same known room");

    var progress = mod.GetType("Sts2LanConnect.Scripts.LanQuickReloadProgress", true)!;
    var stageType = progress.GetNestedType("Stage", BindingFlags.NonPublic)!;
    var nextStage = progress.GetMethod("NextGuestRouteStage", s)!;
    string Next(string stage, bool local, bool handshake) =>
        nextStage.Invoke(null, [Enum.Parse(stageType, stage), local, handshake])!.ToString()!;
    Check(Next("GuestOpen", false, false) == "GuestOpen"
        && Next("GuestOpen", true, false) == "GuestFind"
        && Next("GuestFind", true, true) == "GuestHandshake"
        && Next("GuestHandshake", true, false) == "GuestHandshake"
        && Next("GuestReady", true, true) == "GuestReady"
        && Next("GuestWait", true, true) == "GuestWait",
        "passive Quick SL stages advance from EasyTier startup to lookup to native handshake without regressing");

    void Apply(string methodName, object room) => progress.GetMethod(methodName, s)!.Invoke(null, [room]);
    bool IsReconnect(object room) => (bool)progress.GetMethod("IsGuestReconnecting", s)!.Invoke(null, [room])!;
    var otherRoom = roomType.GetMethod("Create", s)!.Invoke(null, null)!;
    Apply("BeginGuest", syntheticRoom!);
    bool waitingOnly = !IsReconnect(syntheticRoom!);
    Apply("BeginGuestAttempt", syntheticRoom!);
    bool exactActiveAttempt = IsReconnect(syntheticRoom!) && !IsReconnect(otherRoom);
    Apply("NoteGuestReady", syntheticRoom!);
    Check(waitingOnly && exactActiveAttempt && !IsReconnect(syntheticRoom!),
        "Quick SL route timing applies only to the current room while an actual guest attempt is active");

    var resume = mod.GetType("Sts2LanConnect.Scripts.EasyTierResumeLobby", true)!;
    var markerMethod = resume.GetMethod("Marker", s)!;
    var marker = (string)markerMethod.Invoke(null, [syntheticRoom])!;
    var unrelatedRoom = roomType.GetMethod("Create", s)!.Invoke(null, null);
    var unrelatedMarker = (string)markerMethod.Invoke(null, [unrelatedRoom])!;
    var encode = (string)roomType.GetMethod("Encode", fields)!.Invoke(syntheticRoom, null)!;
    var find = join.GetMethod("FindRememberedRoom", s)!;
    stateProperty.SetValue(null, empty);
    Check(marker.Length == 32 && marker != unrelatedMarker && !encode.Contains(marker)
        && find.Invoke(null, [marker]) is null,
        "presence marker is not a room code and cannot identify an unknown guest room");
    remember.Invoke(null, [syntheticRoom]);
    Check(ReferenceEquals(find.Invoke(null, [marker]), syntheticRoom)
        && find.Invoke(null, [unrelatedMarker]) is null && find.Invoke(null, [encode]) is null,
        "only a known EasyTier room is discoverable through resumed Steam presence");
    const ulong member = 76561198012345002, anotherMember = 76561198012345003;
    var memberMarker = resume.GetMethod("MemberMarker", s)!;
    string BMarker = (string)memberMarker.Invoke(null, [syntheticRoom, member])!;
    string otherMember = (string)memberMarker.Invoke(null, [syntheticRoom, anotherMember])!;
    string wrongRoom = (string)memberMarker.Invoke(null, [unrelatedRoom, member])!;
    var findViaMember = join.GetMethod("FindRememberedRoomViaMember", s)!;
    Check(BMarker.Length == 32 && BMarker != marker && BMarker != otherMember && BMarker != wrongRoom
        && !encode.Contains(BMarker),
        "member resume tag is opaque and bound to the exact room and Steam identity");
    Check(ReferenceEquals(findViaMember.Invoke(null, [member, BMarker]), syntheticRoom),
        "original guest finds its remembered room from B without A's Steam friendship");
    Check(findViaMember.Invoke(null, [anotherMember, BMarker]) is null
        && findViaMember.Invoke(null, [member, marker]) is null
        && findViaMember.Invoke(null, [member, encode]) is null
        && findViaMember.Invoke(null, [member, wrongRoom]) is null,
        "wrong member, direct tag, unknown room and raw room code do not match B's item");

    stateProperty.SetValue(null, empty);
    var unlock = mod.GetType("Sts2LanConnect.Scripts.LanConnectHostFlow", true)!.GetMethod("DreadUnlocked", s)!;
    var dread = typeof(GameMode).Assembly.GetType("MegaCrit.Sts2.Core.Nodes.Screens.Dread.NDreadScreen", true)!;
    Check(unlock.ReturnType == typeof(bool) && dread.GetMethod("InitializeMultiplayerAsHost") is not null
        && dread.GetMethod("InitializeMultiplayerAsClient") is not null && dread.GetProperty("Lobby") is not null,
        "native Dread has separate host/client initialization and a multiplayer lobby");
    foreach (string name in new[] { "StandardLobby", "CustomLobby", "DailyLobby" })
        Check(resume.GetField(name, s)!.GetValue(null) is FieldInfo { FieldType.Name: "LoadRunLobby" },
            $"native {name} slot exposes load-lobby readiness");
    var full = resume.GetMethod("HasFullRoster", s)!;
    bool Full(ulong[] expected, ulong[] actual) => (bool)full.Invoke(null, [expected, actual])!;
    Check(Full([1, 2, 3], [3, 1, 2]) && !Full([1, 2, 3], [1, 2])
        && !Full([1, 2, 3], [1, 2, 2]) && !Full([1, 2, 3], [1, 2, 4]),
        "auto-ready host requires exactly the saved roster");

    var loadMenu = mod.GetType("Sts2LanConnect.Scripts.MultiplayerSubmenuPatches", true)!;
    var guide = loadMenu.GetMethod("IsLanRosterForSteamLoad", s)!;
    var remoteSlot = loadMenu.GetMethod("CanUseRemoteSlot", s)!;
    const ulong steamLocal = 76561198000000101UL;
    ulong[] sixLan = [1, ulong.MaxValue - 11, ulong.MaxValue - 22, 8391164, 8011567, 9051001];
    bool Guides(ulong[] ids, ulong local) => (bool)guide.Invoke(null, [ids, local])!;
    bool RemoteEnabled(bool active, bool save, bool host) => (bool)remoteSlot.Invoke(null, [active, save, host])!;
    Check(Guides(sixLan, steamLocal) && !Guides([steamLocal, steamLocal+1, steamLocal+2], steamLocal)
        && !Guides([1, steamLocal], steamLocal) && !Guides([1, 1, 2], steamLocal)
        && !Guides(sixLan, 0), "only a distinct LAN roster, including six players, gets the correct resume instruction");
    Check(RemoteEnabled(false, true, false) && RemoteEnabled(true, false, false)
        && !RemoteEnabled(false, false, false), "saved remote run remains clickable when native buttons are disabled");
    Check(loadMenu.GetField("RunSaveManagerField", s)!.GetValue(null) is FieldInfo
        && typeof(GameMode).Assembly.GetType("MegaCrit.Sts2.Core.Nodes.Screens.MainMenu.NMultiplayerSubmenu", true)!
            .GetMethod("StartLoad", BindingFlags.Instance | BindingFlags.NonPublic) is not null,
        "native load guard has the actual v0.114.0 load target and save-manager field");

    typeof(ModelDb).GetMethod("Init", s, new[] { typeof(Type[]) })!.Invoke(null, new object[] { new[] { typeof(Ironclad), typeof(Fool) } });
    var id = ModelDb.GetId<Ironclad>();
    var fool = ModelDb.GetId<Fool>();
    var cache = typeof(ModelIdSerializationCache);
    Seed("_categoryNameToNetIdMap", "_netIdToCategoryNameMap", "CategoryIdBitSize", id.Category);
    Seed("_entryNameToNetIdMap", "_netIdToEntryNameMap", "EntryIdBitSize", id.Entry);
    ((Dictionary<string, int>)cache.GetField("_entryNameToNetIdMap", s)!.GetValue(null)!).Add(fool.Entry, 2);
    ((List<string>)cache.GetField("_netIdToEntryNameMap", s)!.GetValue(null)!).Add(fool.Entry);
    cache.GetField("_initialized", s)!.SetValue(null, true);
    typeof(ModelDb).GetMethod("InitIds", s)!.Invoke(null, null);

    var sixteen = Enumerable.Range(1, 16).Select(x => x == 1 ? 1UL : ulong.MaxValue - (ulong)x).ToArray();
    Check(Full(sixteen, sixteen.Reverse().ToArray()) && !Full(sixteen, sixteen[..^1])
        && !Full(sixteen, sixteen[..^1].Append(sixteen[0]).ToArray())
        && !Full(sixteen, sixteen[..^1].Append(666UL).ToArray()),
        "16 players: Quick SL only starts with every original player, no duplicate or replacement");
    foreach (int n in new[] { 2, 6, 9, 16 })
    {
        ulong[] ids = sixteen[..n]; // exercise 64-bit peer IDs, not just tiny test integers
        var save = new SerializableRun
        {
            StartTime = 117, SerializableRng = new() { Seed = "ABC123", Rngs = [] },
            SerializableOdds = new(), SerializableSharedRelicGrabBag = new() { RelicIdLists = [] },
            ExtraFields = new(), EventsSeen = [],
            Players = ids.Select(peer => new SerializablePlayer
            {
                NetId = peer, CharacterId = peer == 1 ? fool : id, CurrentHp = 21, MaxHp = 40,
                Rng = new() { Rngs = [] }, Odds = new(), RelicGrabBag = new() { RelicIdLists = [] },
                ExtraFields = new(), UnlockState = new SerializableUnlockState { UnlockedEpochs = [], EncountersSeen = [] }
            }).ToList()
        };
        var guestCheck = reload.GetMethod("MatchesGuestCheckpoint", s)!;
        bool GuestMatch(string seed, ulong[] peers) => (bool)guestCheck.Invoke(null, [save, seed, peers])!;
        Check(GuestMatch("ABC123", ids) && !GuestMatch("ABC124", ids) &&
            !GuestMatch("ABC123", ids.Reverse().ToArray()) && !GuestMatch("ABC123", ids[..^1]),
            $"{n} players: guest uses host checkpoint independent of local clock but rejects changed seed or seats");
        bool Match(long start, string seed, IEnumerable<ulong> peers) =>
            (bool)method.Invoke(null, new object[] { save, start, seed, peers })!;
        Check(Match(117, "ABC123", ids.Reverse()) &&
            !Match(116, "ABC123", ids) && !Match(117, "ABC124", ids) &&
            !Match(117, "ABC123", ids.Skip(1)) && !Match(117, "ABC123", ids.Skip(1).Append(999UL)),
            $"{n} players: accepts current save only; rejects wrong run/seed/roster");

        var rememberHost = resume.GetMethod("RememberHostedRoom", s)!;
        var forCheckpoint = resume.GetMethod("ForCheckpoint", s)!;
        rememberHost.Invoke(null, [syntheticRoom, save, 0]);
        Check(ReferenceEquals(forCheckpoint.Invoke(null, [save, 0]), syntheticRoom),
            $"{n} players: normal continue reuses the room of the same checkpoint");
        var selectRoom = resume.GetMethod("SelectReusableRoom", s)!;
        object? Select(object? quick, object? remembered, bool renew) =>
            selectRoom.Invoke(null, [quick, remembered, renew]);
        Check(ReferenceEquals(Select(null, syntheticRoom, false), syntheticRoom)
            && Select(null, syntheticRoom, true) is null
            && ReferenceEquals(Select(syntheticRoom, null, true), syntheticRoom),
            $"{n} players: explicit room renewal only skips remembered network; Quick SL keeps its active network");
        Check(save.Players.Select(p => p.NetId).SequenceEqual(ids) && save.StartTime == 117,
            $"{n} players: room selection leaves old save roster and checkpoint unchanged");
        save.SerializableRng.Seed = "OTHER";
        Check(forCheckpoint.Invoke(null, [save, 0]) is null,
            $"{n} players: different saves never reuse an older room");
        save.SerializableRng.Seed = "ABC123";
        Check(forCheckpoint.Invoke(null, [save, 1]) is null,
            $"{n} players: changing save profile cannot reuse an older room");

        var message = new ClientLoadJoinResponseMessage
        {
            serializableRun = save,
            playersAlreadyConnected = ids.Select(peer => new LoadRunLobbyPlayer
            { id = peer, isModded = true, isReady = peer == 1 }).ToList()
        };
        var writer = new PacketWriter();
        // Avoid Godot-native logging from PacketWriter growth in this CLI-only fixture.
        typeof(PacketWriter).GetProperty("Buffer", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(writer, new byte[64 * 1024]);
        message.Serialize(writer);
        var reader = new PacketReader();
        reader.Reset(writer.Buffer.AsSpan(0, writer.BytePosition).ToArray());
        var received = new ClientLoadJoinResponseMessage();
        received.Deserialize(reader);
        Check(reader.BitPosition == writer.BitPosition && received.serializableRun?.StartTime == 117 &&
            received.serializableRun.SerializableRng.Seed == "ABC123" &&
            received.serializableRun.Players[0].CharacterId == fool &&
            received.serializableRun.Players.Select(p => (p.NetId, p.CurrentHp)).SequenceEqual(ids.Select(i => (i, 21))) &&
            received.playersAlreadyConnected!.Select(p => (p.id, p.isReady)).SequenceEqual(ids.Select(i => (i, i == 1))),
            $"{n} players: native resume packet preserves full checkpoint roster, readiness and HP ({writer.BytePosition} bytes)");
        if (n == 16)
        {
            var rejoinPacket = new ClientRejoinResponseMessage { serializableRun = save };
            var rejoinWriter = new PacketWriter();
            typeof(PacketWriter).GetProperty("Buffer", fields)!.SetValue(rejoinWriter, new byte[64 * 1024]);
            rejoinPacket.Serialize(rejoinWriter);
            var rejoinReader = new PacketReader();
            rejoinReader.Reset(rejoinWriter.Buffer.AsSpan(0, rejoinWriter.BytePosition).ToArray());
            var decoded = new ClientRejoinResponseMessage();
            decoded.Deserialize(rejoinReader);
            Check(rejoinReader.BitPosition == rejoinWriter.BitPosition
                && decoded.serializableRun!.Players.Select(p => p.NetId).SequenceEqual(ids),
                "16 players: native rejoin response preserves full checkpoint roster");
        }
    }

    Check(mod.GetType("Sts2LanConnect.Scripts.RoomCodeEnvelope") is null, "workshop has no vault");

    // Verify InPlaceNativeReload cursor/reaction teardown & null-cursor guard hooks resolve against sts2.dll
    var inPlace = mod.GetType("Sts2LanConnect.Scripts.InPlaceNativeReload", throwOnError: true)!;
    Check(inPlace.GetField("CursorSyncField", s)!.GetValue(null) is FieldInfo, "InPlaceNativeReload resolves NRemoteMouseCursorContainer._synchronizer");
    Check(inPlace.GetField("CursorGetMethod", s)!.GetValue(null) is MethodInfo, "InPlaceNativeReload resolves NRemoteMouseCursorContainer.GetCursor");
    Check(inPlace.GetField("CursorDeinitMethod", s)!.GetValue(null) is MethodInfo, "InPlaceNativeReload resolves NRemoteMouseCursorContainer.Deinitialize");
    Check(inPlace.GetField("ReactionDeinitMethod", s)!.GetValue(null) is MethodInfo, "InPlaceNativeReload resolves NReactionContainer.DeinitializeNetworking");
    var diagnosticHooks=mod.GetType("Sts2LanConnect.Scripts.EasyTierNativeDiagnostics",true)!;
    diagnosticHooks.GetMethod("InstallHeartbeatObservers",s)!.Invoke(null,null);
    var diagnosticsType=mod.GetType("Sts2LanConnect.Scripts.EasyTierDiagnostics",true)!;
    Check((int)diagnosticsType.GetField("HeartbeatHooks",s)!.GetValue(null)! == 3,
        "native heartbeat generation, receipt and loss observations installed");
    var turnPing = mod.GetType("Sts2LanConnect.Scripts.EndTurnPing",true)!;
    Check((bool)turnPing.GetMethod("Install",s)!.Invoke(null,null)!, "native turn ping send and dialogue hooks installed");
    {
        var channel = mod.GetType("Sts2LanConnect.Scripts.LanChatSync",true)!.GetField("_registeredService",s)!;
        var settings = mod.GetType("Sts2LanConnect.Scripts.LanConnectConfig",true)!.GetField("_data",s)!.GetValue(null)!;
        var options = settings.GetType().GetProperty("TeamPing")!;
        var old = options.GetValue(settings);
        var connection = DispatchProxy.Create<MegaCrit.Sts2.Core.Multiplayer.Game.INetGameService, PingRecorder>();
        var recorder = (PingRecorder)(object)connection;
        var sendPing = turnPing.GetMethod("Send",s)!;
        channel.SetValue(null,connection);
        try
        {
            sendPing.Invoke(null,[connection,default(EndTurnPingMessage)]);
            Check(recorder.Messages is [EndTurnPingMessage], "empty turn phrase sends one vanilla ping");
            options.SetValue(settings, Activator.CreateInstance(options.PropertyType,"a","b","c","d",false,"  该你啦🎯  "));
            sendPing.Invoke(null,[connection,default(EndTurnPingMessage)]);
            Check(recorder.Messages.Count == 2 && recorder.Messages[1].GetType().Name == "LanChatMessage",
                "custom ping replaces the vanilla packet exactly once even with markers hidden");
            var packet = new PacketWriter();
            var wire = recorder.Messages[1];
            wire.GetType().GetMethod("Serialize")!.Invoke(wire,[packet]);
            var input = new PacketReader();
            input.Reset(packet.Buffer.AsSpan(0,packet.BytePosition).ToArray());
            Check(input.ReadString() == "\u0001【回合 Ping】 该你啦🎯", "custom ping wire preserves only the chosen text");
        }
        finally { channel.SetValue(null,null); options.SetValue(settings,old); }
    }
    var guards=mod.GetType("Sts2LanConnect.Scripts.NetworkViewGuards",true)!;
    Check((int)guards.GetMethod("Install",s)!.Invoke(null,null)! == 2, "intent and drawing guards resolves and installs");
    var orphan=guards.GetMethod("Orphan",s)!;
    var mode=orphan.GetParameters()[1].ParameterType;
    object none=Enum.Parse(mode,"None"), pen=Enum.Parse(mode,"Drawing"), erase=Enum.Parse(mode,"Erasing");
    bool IsOrphan(bool active,object current,object? message,object? line) =>
        (bool)orphan.Invoke(null,[active,current,message,line])!;
    Check(IsOrphan(false,none,null,null) && IsOrphan(false,pen,none,null),
        "orphaned drawing continuations have no usable mode");
    Check(!IsOrphan(true,none,null,null) && !IsOrphan(false,pen,null,null) &&
        !IsOrphan(false,none,pen,null) && !IsOrphan(false,none,null,erase),
        "active lines, valid message modes and erase overrides survive");
    var mixed = new MapDrawingMessage();
    mixed.TryAddEvent(new NetMapDrawingEvent { type = MapDrawingEventType.ContinueLine });
    mixed.TryAddEvent(new NetMapDrawingEvent { type = MapDrawingEventType.BeginLine, overrideDrawingMode = DrawingMode.Erasing });
    mixed.TryAddEvent(new NetMapDrawingEvent { type = MapDrawingEventType.ContinueLine });
    mixed.TryAddEvent(new NetMapDrawingEvent { type = MapDrawingEventType.EndLine });
    mixed.TryAddEvent(new NetMapDrawingEvent { type = MapDrawingEventType.ContinueLine });
    var filter = guards.GetMethod("Filter",s)!;
    var valid = (MapDrawingMessage)filter.Invoke(null,[mixed,false,none])!;
    Check(mixed.Events.Count==5 && valid.Events.Count==3 && valid.Events[0].overrideDrawingMode==DrawingMode.Erasing
        && valid.Events[2].type==MapDrawingEventType.EndLine, "invalid continuations do not erase a valid stroke in the same packet");
    Check(ReferenceEquals(filter.Invoke(null,[mixed,true,pen]),mixed), "valid drawings need no replacement");
    Check(!(bool)guards.GetMethod("AllowIntent",s)!.Invoke(null,[null,null])!, "missing player skips a retired intent frame");
    var cursorGuard = inPlace.GetMethod("GuardRemoteCursorInputStateChanged", s)!;
    Check(!(bool)cursorGuard.Invoke(null, [null, 1UL])!, "GuardRemoteCursorInputStateChanged rejects null cursor container");

    // Verify SteamBackupSession shutdown guard hooks SteamInitializer.Uninitialize cleanly
    var steamBackup = mod.GetType("Sts2LanConnect.Scripts.SteamBackupSession", throwOnError: true)!;
    steamBackup.GetMethod("InstallShutdownGuard", s)!.Invoke(null, null);
    Check((bool)steamBackup.GetField("shutdownGuardInstalled", s)!.GetValue(null)!, "SteamBackupSession installs SteamInitializer.Uninitialize prefix");
    steamBackup.GetMethod("Shutdown", s)!.Invoke(null, null);
    Check((bool)steamBackup.GetField("shuttingDown", s)!.GetValue(null)!, "SteamBackupSession.Shutdown marks session shuttingDown safely");

    var startChild = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
    if (string.Equals(Path.GetFileNameWithoutExtension(startChild.FileName), "dotnet", StringComparison.OrdinalIgnoreCase))
        startChild.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
    foreach (string a in new[] { paths[0], paths[1], "--read-rooms", "workshop" })
        startChild.ArgumentList.Add(a);
    using var child = Process.Start(startChild)!;
    Check(child.WaitForExit(15000) && child.ExitCode == 0, "fresh process has no remembered rooms");

    void Seed(string map, string reverse, string bits, string value)
    {
        ((Dictionary<string, int>)cache.GetField(map, s)!.GetValue(null)!).Add(value, 1);
        ((List<string>)cache.GetField(reverse, s)!.GetValue(null)!).Add(value);
        cache.GetProperty(bits, s)!.SetValue(null, 2);
    }
    static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }
}

static void VerifyColdProcess(Assembly mod, string edition)
{
    const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    var state = mod.GetType("Sts2LanConnect.Scripts.EasyTierRememberedRooms",true)!.GetProperty("Current",flags)!.GetValue(null)!;
    if (state.GetType().GetProperty("Host")!.GetValue(state) != null ||
        ((Array)state.GetType().GetProperty("Guests")!.GetValue(state)!).Length != 0)
        throw new InvalidOperationException("Unexpected room after restart");
}

public class PingRecorder : DispatchProxy
{
    public List<object> Messages { get; } = new();
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method?.Name == "SendMessage") Messages.Add(args![0]!);
        return null;
    }
}
