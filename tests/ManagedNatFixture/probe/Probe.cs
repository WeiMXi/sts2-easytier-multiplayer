using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Reaction;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;
using MegaCrit.Sts2.Core.Unlocks;
using System.Reflection;
using System.Runtime.Loader;

public partial class Probe : Node, IStartRunLobbyListener, ILoadRunLobbyListener
{
    const BindingFlags F = BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Instance;
    ulong GuestId=>ulong.MaxValue-11-(ulong)GuestIndex;
    int Capacity => int.TryParse(Env("FIX_PLAYERS"),out var n) ? n : 6;
    readonly long _fixtureStart=System.Environment.TickCount64;
    int GuestIndex=>int.TryParse(Env("FIX_INDEX"),out var i)?i:0;
    NetHostGameService? _host;
    NetClientGameService? _client;
    bool _joining;
    Type _session=null!;
    string _sync=null!;
    object _room=null!;
    static string Env(string k)=>System.Environment.GetEnvironmentVariable(k)!;
    private static void Check(bool ok,string what)
    { if(!ok)throw new InvalidOperationException(what); GD.Print("PASS ",what); }
    object? Static(string m, params object?[] args)=>_session.GetMethods(F).Single(x=>x.Name==m&&x.GetParameters().Length==args.Length).Invoke(null,args);
    object? Get(object x,string name)=>x.GetType().GetProperty(name,F)!.GetValue(x);
    void Signal(string n)=>File.WriteAllText(Path.Combine(_sync,n),"ok");
    bool Seen(string n)=>File.Exists(Path.Combine(_sync,n));
    async Task Wait(Func<bool> ok,string name,int ms=12000)
    {
        long end=System.Environment.TickCount64+ms;
        while(!ok()) {
            if(System.Environment.TickCount64>=end)throw new TimeoutException(name);
            await ToSignal(GetTree(),SceneTree.SignalName.ProcessFrame);
        }
    }
    async Task<object> Lease(bool host,bool quick=false)
    {
        var task=(Task)Static("StartAsync",_room,host,quick,null)!;
        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task)!;
    }
    NetHostGameService Start(object lease)
    {
        var h=new NetHostGameService(PeerVersionInfo.LocalDefault());
        var error=h.StartENetHost(33771,Capacity);
        Check(error is null && h.IsConnected,"native game ENet host bound");
        Static("AttachGameService",lease,h);
        _host=h; return h;
    }
    SerializableRun Checkpoint()=>new()
    {
        StartTime=117, SerializableRng=new(){Seed="ABC123",Rngs=[]},
        SerializableOdds=new(), SerializableSharedRelicGrabBag=new(){RelicIdLists=[]},
        ExtraFields=new(), EventsSeen=[], PlatformType=PlatformType.None,
        Players=new ulong[]{1,GuestId}.Select(peer=>new SerializablePlayer{
            NetId=peer,CharacterId=ModelDb.GetId<Ironclad>(),CurrentHp=21,MaxHp=40,
            Rng=new(){Rngs=[]},Odds=new(),RelicGrabBag=new(){RelicIdLists=[]},
            ExtraFields=new(),UnlockState=new SerializableUnlockState{UnlockedEpochs=[],EncountersSeen=[]}
        }).ToList()
    };
    Type Chat => _session.Assembly.GetType("Sts2LanConnect.Scripts.LanChatSync",true)!;
    void BindChat(INetGameService service) => Chat.GetMethod("ObserveService",F)!.Invoke(null,[service]);
    bool HasChat(string text,ulong id) =>
        ((System.Collections.IEnumerable)Chat.GetMethod("GetEntriesSnapshot",F)!.Invoke(null,null)!)
          .Cast<object>().Any(x=>(string)Get(x,"Text")! == text && (ulong)Get(x,"SenderNetId")! == id);
    void SendChat(string text) => Check((bool)Chat.GetMethod("TrySendLocalMessage",F)!
        .Invoke(null,new object?[]{text,null})!,"native reliable chat accepted locally");
    object CurrentTransport()=>_session.GetField("_process",F)!.GetValue(null)!;
    async Task CheckRecovered(INetGameService service,string sent,string expected,ulong sender)
    {
        var original=CurrentTransport(); var peer=Get(original,"Peer")!;
        uint id=(uint)Get(peer,"Id")!, ip=(uint)Get(peer,"VirtualIp")!;
        BindChat(service);
        if (service is NetClientGameService && Env("FIX_FAULT") == "silent")
        {
            var recovery = _session.Assembly.GetType("Sts2LanConnect.Scripts.EasyTierRunRecovery")!;
            await Wait(() => (bool)recovery.GetProperty("ActiveGuestGrace", F)!.GetValue(null)!,
                "guest lobby recovery armed", 3000);
            Check(true, "connected guest lobby uses recovery grace before silent outage ends");
        }
        await Wait(()=>Seen("link-restored"),"fault injection service restored",20000);
        await Wait(()=>(long)Get(peer,"Reconnects")!>0,"original endpoint reconnected",16000);
        Check(service.IsConnected&&ReferenceEquals(CurrentTransport(),original)&&
              (uint)Get(peer,"Id")! ==id && (uint)Get(peer,"VirtualIp")! ==ip,
              "retained native ENet service, peer identifier and IPv4 through link outage");
        // A relay handshake can finish before the other peer is routable.
        // Verify the probe exchange on each end before the single chat send.
        var bond=Get(original,"Bond")!;
        await Wait(()=>(int)Get(bond,"ReadyPaths")! > 0,"bidirectional path after relay reconnect",5000);
        Signal(sent+"-ready");
        await Wait(()=>Seen(expected+"-ready"),"both peers confirmed restored routes");
        SendChat(sent);
        await Wait(()=>HasChat(expected,sender),"reliable game payload from opposite peer after reconnect",12000);
        Check(service.IsConnected,"native service still connected after bidirectional reliable delivery");
        Signal(sent+"-delivered");
        await Wait(()=>Seen(expected+"-delivered"),"other direction also delivered");
    }

    private static Func<bool>? intentBlocked;
    private static int blockedLoads, lateActions;
    private static Func<bool>? hostReceived;
    private static void FinishLateAction(ref bool __result)
    {
        if(lateActions<3 && hostReceived?.Invoke()==true)
        {
            __result=true;
            lateActions++;
        }
    }
    private static bool SkipPresentationTask(MethodBase __originalMethod,ref Task __result)
    {
        if(__originalMethod.Name=="LoadRun" && intentBlocked?.Invoke()==true)blockedLoads++;
        __result=Task.CompletedTask;
        return false;
    }
    private static bool SkipPresentation()=>false;
    private void FakeInPlacePresentation()
    {
        var harmony=new Harmony("local.inplace.fixture.presentation_only");
        var task=new HarmonyMethod(typeof(Probe).GetMethod(nameof(SkipPresentationTask),F));
        var sync=new HarmonyMethod(typeof(Probe).GetMethod(nameof(SkipPresentation),F));
        harmony.Patch(_session.Assembly.GetType("Sts2LanConnect.Scripts.LanConnectPopupUtil")!.GetMethods(F).Single(m=>m.Name=="ShowInfo"),prefix:sync);
        foreach(string method in new[]{"FadeOut","FadeIn"})
            harmony.Patch(typeof(NTransition).GetMethod(method,F),prefix:task);
        harmony.Patch(typeof(NGame).GetMethod("LoadRun",F),prefix:task);
        harmony.Patch(typeof(NGame).GetMethod("ReturnToMainMenu",F),prefix:task);
        harmony.Patch(typeof(NRemoteMouseCursorContainer).GetMethod("Initialize",F),prefix:sync);
        harmony.Patch(typeof(NReactionContainer).GetMethod("InitializeNetworking",F),prefix:sync);
        var game=new NGame();
        typeof(NGame).GetProperty("Transition",F)!.SetValue(game,new NTransition());
        typeof(NGame).GetProperty("RootSceneContainer",F)!.SetValue(game,new NSceneContainer());
        typeof(NGame).GetProperty("RemoteCursorContainer",F)!.SetValue(game,new NRemoteMouseCursorContainer());
        typeof(NGame).GetProperty("ReactionContainer",F)!.SetValue(game,new NReactionContainer());
        typeof(NGame).GetProperty("Instance",F)!.SetValue(null,game);
    }
    private async Task CheckEndTurnPing(RunManager manager, Player peer, string role, string opposite)
    {
        var combat = MegaCrit.Sts2.Core.Combat.CombatManager.Instance;
        var field = combat.GetType().GetField("_turnState", F)!;
        var oldState = field.GetValue(combat);
        var turn = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(field.FieldType);
        field.FieldType.GetField("<IsInProgress>k__BackingField", F)!.SetValue(turn, true);
        var config = _session.Assembly.GetType("Sts2LanConnect.Scripts.LanConnectConfig")!;
        var data = config.GetField("_data", F)!.GetValue(null)!;
        var options = data.GetType().GetProperty("TeamPing")!;
        var oldOptions = options.GetValue(data);
        var format = _session.Assembly.GetType("Sts2LanConnect.Scripts.EndTurnPing")!.GetMethod("Text", F)!;
        string Dialogue() => (string)format.Invoke(null, ["native", peer])!;
        var lines = new List<string>();
        void OnPing(ulong id) { if (id == peer.NetId) lines.Add(Dialogue()); }
        var sync = manager.FlavorSynchronizer!;
        sync.EndTurnPingReceived += OnPing;
        try
        {
            field.SetValue(combat, turn);
            options.SetValue(data, Activator.CreateInstance(options.PropertyType, "a","b","c","d",false,role+"[快]🎯"));
            Signal("turn-ready-"+role);
            await Wait(()=>Seen("turn-ready-"+opposite),"both ready for native turn ping");
            sync.SendEndTurnPing();
            sync.SendEndTurnPing();
            await Wait(()=>lines.Count > 0, "native event for custom ping");
            await Task.Delay(180);
            Check(lines.SequenceEqual(new[]{opposite+"[lb]快]🎯"}) && Dialogue()=="native",
                "turn ping preserves sender, escaping, cooldown and native fallback without duplicate");
        }
        finally
        {
            sync.EndTurnPingReceived -= OnPing;
            options.SetValue(data, oldOptions);
            field.SetValue(combat, oldState);
        }
    }

    private async Task CheckInPlaceOverSimulatedSteam(INetGameService service,bool isHost,ulong other)
    {
        FakeInPlacePresentation();
        SaveManager.Instance.InitProfileId(1);
        SaveManager.Instance.InitProgressData();
        var manager=RunManager.Instance;
        var unlock=new UnlockState([],[],0,0);
        var players=new [] { Player.CreateForNewRun(ModelDb.Character<Ironclad>(),unlock,1UL),
            Player.CreateForNewRun(ModelDb.Character<Silent>(),unlock,GuestId) };
        var initial=RunState.CreateForTest(players,seed:"STAYCONNECTED");
        manager.SetUpTest(initial,service,true,false);
        typeof(RunManager).GetMethod("GenerateRooms",F)!.Invoke(manager,null);
        typeof(RunManager).GetField("_startTime",F)!.SetValue(manager,1777000000L);
        // Native setup and serialization; fake only the visuals. No real save
        // or Steam account is used. RunManager still runs native cleanup.
        var save=manager.ToSave(null);
        string role=isHost?"host":"guest", opposite=isHost?"guest":"host";
        var coordinator=_session.Assembly.GetType("Sts2LanConnect.Scripts.InPlaceReloadSession",true)!;
        intentBlocked=()=> (bool)coordinator.GetMethod("SkipIntentUpdate",F)!.Invoke(null,null)!;
        Check(!intentBlocked(),"intent updates enabled before reload");
        if(isHost)
        {
            // Reproduce a play still executing as the last receipt arrives.
            hostReceived=()=>coordinator.GetField("active",F)!.GetValue(null) is { } work &&
                !(bool)work.GetType().GetField("Committed",F)!.GetValue(work)! && ((HashSet<ulong>)work.GetType().GetField("Ack",F)!.GetValue(work)!).Count==1;
            new Harmony("local.inplace.fixture.late_play").Patch(
                AccessTools.PropertyGetter(manager.ActionExecutor.GetType(),"IsRunning"),
                postfix:new HarmonyMethod(typeof(Probe).GetMethod(nameof(FinishLateAction),F)));
        }
        await CheckEndTurnPing(manager, players.Single(p => p.NetId == other), role, opposite);
        Signal("inplace-ready-"+role);
        await Wait(()=>Seen("inplace-ready-"+opposite),"both synthetic runs prepared");
        for(int i=0;i<2;i++)
        {
            var previous=manager.DebugOnlyGetState()!;
            var previousLobby=manager.RunLobby;
            Signal($"inplace-{i}-ready-"+role);
            await Wait(()=>Seen($"inplace-{i}-ready-"+opposite),"both peers ready for next quick reload");
            if(isHost)
            {
                var t=(Task)coordinator.GetMethod("Start",F)!.Invoke(null,[service,save])!;
                await t;
                Check(lateActions==3,"host waited for late play after receiving guest acknowledgement");
                Check(!ReferenceEquals(previous,manager.DebugOnlyGetState()),"host native run state replaced");
            }
            else
            {
                await Wait(()=>manager.DebugOnlyGetState() is { } run && !ReferenceEquals(previous,run) &&
                    coordinator.GetField("active",F)!.GetValue(null)==null,"guest finished authoritative native state reload",20_000);
            }
            Check(blockedLoads==i+1 && !intentBlocked(),"intent handler paused only during native replacement");
            Check(GetTree().Root.FindChild("SpireLinkQuickSlInputBarrier",true,false) is not CanvasLayer barrier ||
                barrier.IsQueuedForDeletion(),"input barrier released after reload");
            var next=manager.DebugOnlyGetState()!;
            Check(manager.RunLobby is not null && !ReferenceEquals(previousLobby,manager.RunLobby),"native multiplayer setup rebuilt RunLobby on the retained service");
            Check(ReferenceEquals(manager.NetService,service) && service.IsConnected &&
                next.Players.Select(p=>(p.NetId,p.Creature.CurrentHp)).SequenceEqual(save.Players.Select(p=>(p.NetId,p.CurrentHp)))
                && next.Rng.StringSeed==save.SerializableRng.Seed,
                "repeated Quick SL kept native ENet identity, full roster, HP and seed");
            Signal($"inplace-{i}-after-"+role);
            await Wait(()=>Seen($"inplace-{i}-after-"+opposite),"both peers passed reload barrier");
            SendChat($"inplace-{i}-chat-"+role);
            await Wait(()=>HasChat($"inplace-{i}-chat-"+opposite,other),"native reliable traffic after in-place reload");
            Check(true,"native traffic delivered after reload "+(i+1));
        }
    }

    async Task CheckSteamBackup(INetGameService service,bool isHost,ulong other)
    {
        string role=isHost?"host":"guest", opposite=isHost?"guest":"host";
        object original=CurrentTransport(), bond=Get(original,"Bond")!;
        Type pipeT=_session.Assembly.GetType("ManagedProof.SteamBackupPipe",true)!;
        Guid own=Guid.NewGuid();
        ulong remoteSteam=isHost?76561198000000207UL:76561198000000108UL;
        using var wire=new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback,0));
        int ownPort=((System.Net.IPEndPoint)wire.Client.LocalEndPoint!).Port;
        File.WriteAllText(Path.Combine(_sync,"steam-socket-"+role),own.ToString()+" "+ownPort);
        await Wait(()=>Seen("steam-socket-"+opposite),"other simulated Steam endpoint");
        string[] fields=File.ReadAllText(Path.Combine(_sync,"steam-socket-"+opposite)).Split(' ');
        Guid remote=Guid.Parse(fields[0]);
        var peerAddress=new System.Net.IPEndPoint(System.Net.IPAddress.Loopback,int.Parse(fields[1]));
        object Call(object target,string method,params object?[] args)=>
            target.GetType().GetMethod(method,F)!.Invoke(target,args)!;
        object pipe=Activator.CreateInstance(pipeT,F,null,[remoteSteam,own,remote],null)!;
        uint address=isHost?0x0a000040u:0x0a000001u;
        var lane=Call(bond,"AddSteamBackup",address,pipe);
        Check(lane is not null,"backup attached to unchanged native ENet adapter");
        bool Ready()=> (bool)Call(pipe,"Ready",System.Environment.TickCount64);
        bool Send(byte[] pkt)=>wire.Send(pkt,pkt.Length,peerAddress)==pkt.Length;
        using var quit=new CancellationTokenSource();
        async Task Pump()
        {
            while(!quit.IsCancellationRequested)
            {
                long now=System.Environment.TickCount64;
                if(Call(pipe,"Probe",now) is byte[] probe)Send(probe);
                while(wire.Available>0)
                {
                    System.Net.IPEndPoint? origin=null;
                    byte[] msg=wire.Receive(ref origin);
                    if(!Equals(origin,peerAddress)) continue;
                    var decoded=((byte[]? Reply,byte[]? Frame))Call(pipe,"Receive",remoteSteam,msg,now);
                    if(decoded.Reply is not null)Send(decoded.Reply);
                    if(decoded.Frame is not null) Call(bond,"ReceiveSteamBackup",lane,decoded.Frame);
                }
                Call(pipe,"Pump",now,32,(Func<byte[],bool>)Send);
                await Task.Delay(8);
            }
        }
        var pump=Pump();
        try
        {
            BindChat(service);
            await Wait(Ready,"fake Steam bidirectional challenge succeeds");
            Signal("steam-ready-"+role);
            await Wait(()=>Seen("steam-ready-"+opposite),"both backup paths ready");
            SendChat("steam-precut-"+role);
            await Wait(()=>HasChat("steam-precut-"+opposite,other),"native chat while relay and backup both carry same packets");
            await Wait(()=>(long)Get(bond,"DuplicatesBeforeEnet")!>0,"backup and EasyTier deduplicate before ENet");
            Signal("steam-precut-"+role);
            await Wait(()=>Seen("steam-relays-off"),"all EasyTier relays stopped");
            await Wait(()=>(int)Get(bond,"ReadyPaths")! ==0,"all EasyTier paths unavailable");
            SendChat("steam-backup-only-"+role);
            await Wait(()=>HasChat("steam-backup-only-"+opposite,other),"native chat received solely through simulated Steam");
            Check(Ready() && service.IsConnected && ReferenceEquals(original,CurrentTransport()),
                "all original ENet session state preserved with Steam-only delivery");
            if (Env("FIX_STEAM_CONTINUITY") == "1")
            {
                // Stay disconnected from every EasyTier relay longer than the
                // smart pacing outage threshold. Steam backup keeps the game
                // alive independently and is not counted as a smart route.
                await Task.Delay(2_500);
                string strategy = (string)Call(bond,"PacketStrategy",address);
                Check((int)Get(bond,"ReadyPaths")! == 0 && Ready() && service.IsConnected,
                    "all relays still stopped after outage threshold; Steam and native ENet remain connected");
                Check(strategy.Contains("智能加速") && strategy.Contains("等待恢复"),
                    "Steam-only backup does not count as a smart route and lets smart speed flag EasyTier outage: " + strategy);
            }
            if(Env("FIX_INPLACE")=="1")await CheckInPlaceOverSimulatedSteam(service,isHost,other);
            Signal("steam-done-"+role);
            await Wait(()=>Seen("steam-done-"+opposite),"both directions survived relay failure");
        }
        finally
        {
            quit.Cancel();
            await pump;
            Call(bond,"RemoveSteamBackup",lane);
        }
    }

    async Task CheckManagedDirect(INetGameService service,bool isHost,ulong other)
    {
        string role=isHost?"host":"guest", opposite=isHost?"guest":"host";
        object hud=Static("GetHudEndpoint")!;
        var token=(string)Get(hud,"Token")!;
        File.WriteAllText(Path.Combine(_sync,"auto-token-"+role),token);
        await Wait(()=>Seen("auto-token-"+opposite),"other token");
        var remoteToken=File.ReadAllText(Path.Combine(_sync,"auto-token-"+opposite));
        var roster=_session.Assembly.GetType("Sts2LanConnect.Scripts.EasyTierHudRoster",true)!;
        Check((bool)roster.GetMethod("Observe",F)!.Invoke(null,[hud,remoteToken,"fixture peer","",other,null])!,"current room token bound to admitted peer");
        var transport=CurrentTransport();var bond=Get(transport,"Bond")!;
        uint remote=isHost?0x0a000040u:0x0a000001u;
        bool Ready() => (bool)bond.GetType().GetMethod("IsDirectReady",F)!.Invoke(bond,[remote])!;
        BindChat(service);
        if(Env("FIX_MAPPING")=="offline" || Env("FIX_CONSENT")=="guest")
        {
            await Task.Delay(3500);
            Check(!Ready(),"direct not activated when discovery or bilateral preference unavailable");
            Signal("auto-relay-ready-"+role);
            await Wait(()=>Seen("auto-relay-ready-"+opposite),"other relay ready");
            SendChat("auto-relay-"+role);
            await Wait(()=>HasChat("auto-relay-"+opposite,other),"relay path preserved");
            return;
        }
        await Wait(Ready,"default integrated direct path",15000);
        bool Selected() => (bool)bond.GetType().GetMethod("DirectSelected",F)!.Invoke(bond,[remote])!;
        if (Env("FIX_MAPPING") == "slow-direct")
        {
            long Iterations() => (long)bond.GetType().GetMethod("DirectIterations", F)!.Invoke(bond, [remote])!;
            // Wait through initial estimates and a full hold interval before measuring idle work.
            await Task.Delay(2000);
            await Wait(() => Ready() && !Selected(), "verified direct is idle before sampling");
            long before = Iterations();
            await Task.Delay(3000);
            long iterations = Iterations() - before;
            Check(iterations is >= 6 and <= 30, $"standby direct send loop ran {iterations} times over 3s");
            Check(Ready() && !Selected(), "slow but verified P2P stays on standby");
            var view = ((Delegate)Get(hud,"ManagedSnapshot")!).DynamicInvoke()!;
            var rows = ((System.Collections.IEnumerable)Get(view,"Peers")!).Cast<object>();
            Check(rows.Any(x => (bool)Get(x,"ManagedFirstHop")! && (uint)Get(x,"NextHop")! != 0 &&
                ((string?)Get(x,"ManagedDetail"))?.Contains("直连（备用）") == true),
                "F9 shows the selected relay and standby direct path");
            Signal("standby-" + role);
            await Wait(() => Seen("standby-" + opposite), "both sides on relay");
            SendChat("standby-" + role);
            await Wait(() => HasChat("standby-" + opposite, other), "relay chat with live P2P standby");
            return;
        }
        await Wait(Selected, "direct is selected for outgoing traffic");
        Check(true,"integrated direct path is selected");
        Signal("auto-pair-up-"+role);
        await Wait(()=>Seen("auto-pair-up-"+opposite),"other direct ready");
        SendChat("auto-direct-"+role);
        await Wait(()=>HasChat("auto-direct-"+opposite,other),"live game chat over direct");
        var stats=(string?)bond.GetType().GetMethod("DirectStatus",F)!.Invoke(bond,[remote]);
        Check(stats is not null && !stats.Contains("收 0 包") && !stats.Contains("发 0 包"),
            "live game chat and nonzero direct counters on selected direct route");

        if (Env("FIX_DUP") == "1" && Env("FIX_ONE_NODE") == "1")
        {
            await Wait(() => (long)Get(bond,"DuplicatesBeforeEnet")! > 0, "direct and relay deduplication");
            Check((long)Get(bond,"RedundantPackets")! > 0, "one relay plus direct can send two copies");
        }
        var snapshot=((Delegate)Get(hud,"ManagedSnapshot")!).DynamicInvoke()!;
        var peers=((System.Collections.IEnumerable)Get(snapshot,"Peers")!).Cast<object>().ToArray();
        bool ipv6=Env("FIX_MAPPING")=="ipv6";
        var label=ipv6?"P2P UDP/IPv6":"P2P UDP";
        var direct=peers.Single(x=>(string?)Get(x,"Tunnel")==label);
        Check(((string?)Get(direct,"ManagedDetail"))?.Contains("通告 ")==true,"F9 reports observed relay route announcement time");
        string expectedHint=Env("FIX_MAPPING") switch
        {
            "alternate"=>"对称 NAT（随机端口）",
            "stun-failover"=>"仅一个地址发现点有结果",
            "ipv6"=>"IPv6 可探测",
            _=>"锥形 NAT（映射一致）"
        };
        Check((int)Get(direct,"Hops")! ==1 && Get(direct,"LinkMs") is double && ((string)Get(direct,"Nat")!).Contains(expectedHint),
            "F9 shows confirmed P2P hop, measured RTT and conservative mapping status");
        if(Env("FIX_ONE_NODE")=="1")
            Check((bool)Get(_room,"BondSingle")!,"single node new room code decoded on both peers");
        Signal("auto-"+role+"-ready");
        await Wait(()=>Seen("auto-cut"),"fixture turned direct path off");
        await Wait(()=>!Ready(),"direct downgraded to relay",4500);
        SendChat("auto-fallback-"+role);
        await Wait(()=>HasChat("auto-fallback-"+opposite,other),"live chat continued after fallback");
        Check(ReferenceEquals(CurrentTransport(),transport),"relay fallback retained active game transport");
        snapshot=((Delegate)Get(hud,"ManagedSnapshot")!).DynamicInvoke()!;
        peers=((System.Collections.IEnumerable)Get(snapshot,"Peers")!).Cast<object>().ToArray();
        Check(!peers.Any(x=>(string?)Get(x,"Tunnel")==label) &&
            peers.Any(x=>(bool)Get(x,"ManagedFirstHop")! && (uint)Get(x,"NextHop")! !=0),
            "F9 switches to verified first relay hop without inventing public tail");
        if (Env("FIX_RETRY") == "1")
        {
            await Wait(() => Seen("auto-restored"), "restore mapping after lane has terminated", 15000);
            await Wait(Selected, "P2P renegotiated on a fresh socket", 40000);
            Signal("retry-ready-" + role);
            await Wait(() => Seen("retry-ready-" + opposite), "remote renegotiated");
            SendChat("retry-chat-" + role);
            await Wait(() => HasChat("retry-chat-" + opposite, other), "reliable chat after renegotiation");
            Check(ReferenceEquals(CurrentTransport(), transport) && service.IsConnected && Ready(),
                "direct recovered after long outage on same running game service");
        }
    }

    async Task CheckDirect(INetGameService service,bool isHost,ulong other)
    {
        string own=isHost?"host":"guest", them=isHost?"guest":"host";
        var transport=CurrentTransport();
        var bond=Get(transport,"Bond")!;
        var peer=Get(transport,"Peer")!;
        uint id=(uint)Get(peer,"Id")!, ip=(uint)Get(peer,"VirtualIp")!;
        uint remote=isHost?0x0a000040U:0x0a000001U;
        int local=int.Parse(Env(isHost?"FIX_DIRECT_HOST":"FIX_DIRECT_GUEST"));
        int offered=int.Parse(Env(isHost?"FIX_DIRECT_GUEST_FACE":"FIX_DIRECT_HOST_FACE"));
        int stunPort=int.Parse(Env("FIX_STUN_PORT"));
        string consent=Env("FIX_CONSENT")??"both";
        bool enable=consent=="both" || consent==own;
        var type=_session.Assembly.GetType("ManagedProof.DirectRendezvousLab",true)!;
        using var negotiation=(IDisposable)Activator.CreateInstance(type,F,null,
            [service,bond,other,remote,local,stunPort,enable],null)!;
        void Tick()=>type.GetMethod("Tick",F)!.Invoke(negotiation,null);
        bool Ready()=>(bool)Get(bond,"LabDirectReady")!;
        long Tx()=>(long)Get(bond,"LabDirectTx")!;
        long Rx()=>(long)Get(bond,"LabDirectRx")!;
        long Fallback()=>(long)Get(bond,"LabRelayFallback")!;
        void Same(string label)=>Check(service.IsConnected&&ReferenceEquals(CurrentTransport(),transport)
           && (uint)Get(Get(transport,"Peer")!,"Id")! ==id && (uint)Get(Get(transport,"Peer")!,"VirtualIp")! ==ip,label);
        if (isHost && enable)
        {
            var frameType=_session.Assembly.GetType("ManagedProof.DirectControlLab",true)!;
            var frame=Activator.CreateInstance(frameType,F,null,[],null)!;
            frameType.GetField("Kind",F)!.SetValue(frame,(byte)1);
            frameType.GetField("Guest",F)!.SetValue(frame,System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
            type.GetMethod("Handle",F)!.Invoke(negotiation,[frame,other-100UL]);
            Check((int)Get(negotiation,"Sent")! ==0 && (int)Get(negotiation,"Rejected")! ==1,
                "a different sender cannot solicit consent or a candidate");
        }
        BindChat(service);
        Signal(own+"-rendezvous-handler");
        await Wait(()=>Seen(them+"-rendezvous-handler"),"both handlers armed");
        type.GetMethod("Begin",F)!.Invoke(negotiation,null);
        if(consent!="both")
        {
            await Task.Delay(1400);
            Check(!(bool)Get(negotiation,"Negotiated")! && (int)Get(negotiation,"CandidatesSent")! ==0
                && !Ready() && Tx()==0 && Rx()==0,"one-sided opt-in sends no candidate and opens no direct route");
            SendChat(own+"-relay-only");
            await Wait(()=>HasChat(them+"-relay-only",other),"relay chat without direct opt-in");
            Check(true,"relay continues when either party declines direct");
            Signal(own+"-decline-confirmed");
            await Wait(()=>Seen(them+"-decline-confirmed"),"both confirmed relay-only");
            return;
        }
        if(Env("FIX_MAPPING")=="offline")
        {
            if(!isHost)
                await Wait(()=>{Tick();return (bool)Get(negotiation,"MappingFailed")!;},"bounded discovery timeout",6000);
            else await Wait(()=>Seen("guest-mapping-failed"),"guest discovery times out");
            Check((int)Get(negotiation,"CandidatesSent")! ==0 && !Ready(),"mapping timeout advertises nothing and keeps relay");
            Signal(own+"-mapping-failed");
            await Wait(()=>Seen(them+"-mapping-failed"),"both failed safely");
            SendChat(own+"-relay-after-timeout");
            await Wait(()=>HasChat(them+"-relay-after-timeout",other),"relay game chat after discovery timeout");
            Signal(own+"-mapping-timeout-chat");
            await Wait(()=>Seen(them+"-mapping-timeout-chat"),"both received relay payload");
            return;
        }
        await Wait(()=>{Tick();return (bool)Get(negotiation,"Negotiated")!;},"room-scoped bilateral key confirmation");
        Check((int)Get(negotiation,"CandidatesSent")! ==1,"only a confirmed live peer receives one loopback candidate");
        if(Env("FIX_MAPPING")=="mismatch")
        {
            await Task.Delay(1500);
            Check(!Ready() && Tx()==0 && Rx()==0,"destination-dependent mapping mismatch never promotes direct");
            SendChat(own+"-relay-after-mismatch");
            await Wait(()=>HasChat(them+"-relay-after-mismatch",other),"relay chat after mapping mismatch");
            Signal(own+"-mismatch-chat");
            await Wait(()=>Seen(them+"-mismatch-chat"),"both received relay directly after failed mapping");
            return;
        }
        Check((int)Get(negotiation,"MappedPort")! ==offered && offered!=local,
            "owned discovery supplies the mapped port rather than the bound socket port");
        if(Env("FIX_MAPPING")=="invalid-first")
            Check((int)Get(negotiation,"MappingRejected")! >=2,"wrong transaction and unexpected source rejected before valid result");
        await Wait(Ready,"authenticated direct lane using original bound discovery socket");
        Signal(own+"-direct-ready");
        await Wait(()=>Seen(them+"-direct-ready"),"both direct lanes established");
        long tx=Tx(),rx=Rx();
        SendChat(own+"-direct-verified");
        await Wait(()=>HasChat(them+"-direct-verified",other) && Tx()>tx && Rx()>rx,
            "explicit reliable game chat carried via the real authenticated UDP direct lane");
        Check(true,"native chat and direct Tx/Rx observed in both directions");
        Signal(own+"-direct-msg");
        await Wait(()=>Seen("direct-cut"),"direct fault injected");
        var timer=System.Diagnostics.Stopwatch.StartNew();
        await Wait(()=>!Ready(),"direct expired and should now use a public-relay channel",6000);
        GD.Print("PASS direct lane moved to relay after ",timer.ElapsedMilliseconds," ms observed");
        Same("native ENet and virtual IPv4 retained when direct fails");
        Signal(own+"-direct-fallback");
        await Wait(()=>Seen(them+"-direct-fallback"),"both ends demoted to relay");
        long fall=Fallback();
        SendChat(own+"-fallback-verified");
        await Wait(()=>HasChat(them+"-fallback-verified",other) && Fallback()>fall,
            "reliable native chat via the unchanged EasyTier relay");
        Check(true,"native chat and fallback Tx observed after direct cut");
        Signal(own+"-direct-fallback-msg");
        await Wait(()=>Seen("direct-restored")&&Ready(),"direct path readiness restored");
        Signal(own+"-direct-restored");
        await Wait(()=>Seen(them+"-direct-restored"),"remote direct path restored");
        tx=Tx();rx=Rx();
        SendChat(own+"-direct-recovered");
        await Wait(()=>HasChat(them+"-direct-recovered",other)&&Tx()>tx&&Rx()>rx,"recovered direct native chat");
        Same("same ENet session after returning to direct");
        Signal(own+"-direct-done");
        await Wait(()=>Seen(them+"-direct-done"),"both confirmed direct restoration");
        if(isHost)type.GetMethod("Revoke",F)!.Invoke(negotiation,null);
        await Wait(()=>!Ready() && !(bool)Get(negotiation,"Negotiated")!,"either party can withdraw direct consent");
        Signal(own+"-revoked");
        await Wait(()=>Seen(them+"-revoked"),"both stopped the direct lane");
        SendChat(own+"-revoked-relay");
        await Wait(()=>HasChat(them+"-revoked-relay",other),"native chat on relay after consent withdrawal");
        Same("withdrawing opt-in returns to relay without restarting ENet");
        Signal(own+"-revoke-chat");
        await Wait(()=>Seen(them+"-revoke-chat"),"both confirmed relay after revocation");
    }

    async Task CheckBond(INetGameService service,bool isHost,ulong other)
    {
        var transport=CurrentTransport();
        object bond=Get(transport,"Bond")!;
        var peer=Get(transport,"Peer")!;
        uint ident=(uint)Get(peer,"Id")!, ip=(uint)Get(peer,"VirtualIp")!;
        string myself=isHost?"host":"guest", theirs=isHost?"guest":"host";
        int lane=Env("FIX_BOND")=="backup-only"?1:0;
        string mode = Env("FIX_BOND")!;
        if(mode=="auto")
        {
            var hud=Static("GetHudEndpoint")!;
            Check((int)Get(hud,"EnabledSourceCount")! == 8 && (int)Get(hud,"RoomRelayCount")! == 6 &&
                (int)Get(bond,"InitialLinks")! == 6 && ((Array)Get(bond,"Links")!).Length == 8,
                "automatic pool advertises six relays and keeps two local standby slots");
            await Wait(()=>(int)Get(bond,"ReadyPaths")! == 6,"six automatic relays verified");
            if(!isHost)
            {
                var plan=bond.GetType().GetField("ownerPlan",F)!.GetValue(bond)!;
                var read=plan.GetType().GetMethod("Read",F)!;
                await Wait(()=>read.Invoke(plan,[System.Environment.TickCount64,18000]) is {} current &&
                    (ulong)Get(current,"Rescue")! != 0 && (ulong)Get(current,"Second")! != 0,
                    "live E3 recovery pair",20000);
                Signal("auto-plan");
            }
            else await Wait(()=>Seen("auto-plan"),"guest received host recovery pair",22000);
            Check(true,"two standby relays negotiated through real relay connections");
            return;
        }
        bool one=lane!=0 || mode=="primary-only" || mode=="last-only";
        if(mode=="last-only") lane=11;
        int expected=one?1:mode=="all"?12:mode=="four"?4:2;
        // The fixture starts backup relays only after admission. Allow one
        // 15-second retry interval after three refused startup connections.
        int budget=mode is "both" or "all" or "four" ? 25000 : 12000;
        await Wait(()=>(int)Get(bond,"ReadyPaths")! == expected,"expected verified bidirectional bonded paths",budget);
        if (mode=="four")
        {
            var live=((Delegate)Get(Static("GetHudEndpoint")!,"ManagedSnapshot")!).DynamicInvoke()!;
            var relays=((System.Collections.IEnumerable)Get(live,"Peers")!).Cast<object>().Where(x=>(bool)Get(x,"Public")!).ToArray();
            Check(relays.Length==4 && relays.All(x=>((string)Get(x,"Name")!).StartsWith("自定义中继 ") &&
                ((string)Get(x,"ManagedDetail")!).Contains("127.0.0.1")), "F9 relay labels separate display title from address");
        }
        if(mode is "all" or "last-only")
        {
            var hud=Static("GetHudEndpoint")!;
            int localCount=isHost || mode=="all" ? 12 : 1;
            Check((int)Get(hud,"EnabledSourceCount")! ==localCount && (int)Get(hud,"ResolvedRelayCount")! ==localCount &&
                (int)Get(hud,"RoomRelayCount")! ==12 && (int)Get(hud,"ConfiguredPeerCount")! ==localCount,
                "all enabled nodes represented; full room list and guest subset distinguished");
            string code=(string)_room!.GetType().GetMethod("Encode",F)!.Invoke(_room,null)!;
            Check(code.StartsWith("sts2et6.") && code.Split('.').Length==15,
                "room code retains all twelve lanes");
        }
        if(Env("FIX_BOND")=="latency")
        {
            await Wait(()=>(int)Get(bond,"ActivePath")! ==1,"actual end-to-end slower primary avoided",12000);
            var ipToInspect=isHost?(uint)0x0a000040:(uint)0x0a000001;
            var pathSamples=((Array)bond.GetType().GetMethod("Observe",F)!.Invoke(bond,[ipToInspect])!).Cast<object>().ToArray();
            long rtt0=(long)Get(pathSamples.Single(x=>(int)Get(x,"Lane")! ==0),"Rtt")!;
            long rtt1=(long)Get(pathSamples.Single(x=>(int)Get(x,"Lane")! ==1),"Rtt")!;
            Check(rtt0-rtt1>=18,"selected backup measured at least 18 ms faster end to end");
            GD.Print("PASS RTT primary ",rtt0," ms, backup ",rtt1," ms");
            var snapshot=((Delegate)Get(Static("GetHudEndpoint")!,"ManagedSnapshot")!).DynamicInvoke()!;
            var rows=((System.Collections.IEnumerable)Get(snapshot,"Peers")!).Cast<object>().ToArray();
            Check(rows.Any(x=>Get(x,"ManagedDetail") is string d && d.Contains("选用") && d.Contains("就绪") &&
                (bool)Get(x,"ManagedFirstHop")!), "F9 reads per-player lanes from managed memory");
            return;
        }
        Check((int)Get(bond,"ActivePath")! == lane,"preferred available lane selected");
        Check((string?)Get(_room,"BackupKey") is {Length:16},"room carries primary and backup fingerprints");
        BindChat(service);
        Signal(myself+"-bond-up");
        await Wait(()=>Seen(theirs+"-bond-up"),"remote ready");
        string marker=myself+"-bond-chat";
        SendChat(marker);
        await Wait(()=>HasChat(theirs+"-bond-chat",other),"bidirectional traffic with both relays online");
        string desiredLadder = Env("FIX_LADDER") ?? "Stable225";
        int desiredLanes = desiredLadder == "Economy120" ? 1 : desiredLadder == "Dual120" ? 2 : 3;
        bool availabilityFixture = Env("FIX_TRI_POLICY") == "1";
        bool repeated = availabilityFixture || Env("FIX_PACKETS") is "Stable" or "Extreme" || Env("FIX_DUP")=="1" && !one;
        if (availabilityFixture)
        {
            await Wait(() => (int)Get(bond, "PeakAvailabilityLanes")! == desiredLanes,
                $"tier {desiredLadder} uses exactly {desiredLanes} of four verified relays");
            if (isHost)
            {
                object? FindGuest() => ((System.Collections.IEnumerable)bond.GetType().GetField("guests", F)!
                    .GetValue(bond)!).Cast<object>().Select(x => Get(x,"Value")).SingleOrDefault();
                await Wait(() => FindGuest() is { } guest && Get(guest,"Policy")?.ToString() == desiredLadder,
                    $"host receives {desiredLadder} from guest even when locally set to economy");
            }
            Check(true, $"verified {desiredLadder} fanout={desiredLanes} and guest-directed policy");
        }
        if (repeated) await Wait(()=>(long)Get(bond,"RedundantPackets")!>0,"extra game data sent");
        if(Env("FIX_PACKETS")=="Smart")
        {
            // A delayed probe during initial discovery may legitimately turn on redundancy.
            // Bound the relay charge, keep the unconditional exactly-once checks below.
            long ms=System.Environment.TickCount64-_fixtureStart+100;
            Check((long)Get(bond,"RelayCost")! <= 140*1024*(ms+250)/1000 &&
                (long)Get(bond,"RelayExtras")! <= 360*(ms+250)/1000,
                "smart extras bounded by one destination allowance during admission");
        }
        else Check(repeated == ((long)Get(bond,"RedundantPackets")!>0),"packet copies respect policy and path availability");
        int Copies() => ((System.Collections.IEnumerable)Chat.GetMethod("GetEntriesSnapshot",F)!.Invoke(null,null)!)
            .Cast<object>().Count(x=>(string)Get(x,"Text")! == theirs+"-bond-chat" && (ulong)Get(x,"SenderNetId")! == other);
        await Task.Delay(600);
        Check(Copies()==1,"exactly one native message delivered for one logical send");
        if(repeated)
        {
            await Wait(()=>(long)Get(bond,"DuplicatesBeforeEnet")!>0,"actual repeated overlay packets rejected before ENet");
            Check(true,"duplicates rejected at the managed UDP handoff before ENet");
            Signal(myself+"-singlecopy");
            await Wait(()=>Seen(theirs+"-singlecopy"),"both sides counted exactly one copy before identical resend");
            SendChat(marker);
            await Wait(()=>Copies()==2,"two legitimate identical messages not collapsed");
            await Task.Delay(300);
            Check(Copies()==2,"two legitimate identical messages delivered separately");
        }
        if (Env("FIX_PACKETS")=="Extreme")
            await Wait(()=>(long)Get(bond,"ParitySent")!>0,"experimental parity on game traffic");
        ReportPackets(bond);
        if(mode is "primary-only" or "last-only") return;
        Signal(myself+"-bond-precut");
        await Wait(()=>Seen("bond-cut"),"relay injection complete");
        bool SurvivingLane()
        {
            int active=(int)Get(bond,"ActivePath")!;
            return mode=="four" ? active is 2 or 3 : active==(mode=="all"?11:1);
        }
        await Wait(SurvivingLane,"a surviving backup is active");
        if(mode=="four")
        {
            uint target=isHost?0x0a000040u:0x0a000001u;
            bool Verified()
            {
                var observations=((Array)bond.GetType().GetMethod("Observe",F)!.Invoke(bond,[target])!).Cast<object>();
                var ready=observations.Where(row=>(bool)Get(row,"Ready")!).ToArray();
                return ready.Length==2 && ready.All(x=>(int)Get(x,"Lane")! is 2 or 3) &&
                    ready.Any(x=>(bool)Get(x,"Selected")! && (int)Get(x,"Lane")! == (int)Get(bond,"ActivePath")!);
            }
            await Wait(Verified,"both surviving lanes verified after the cut");
            GD.Print("PASS primary and secondary down; verified lanes 2 and 3; selected ",Get(bond,"ActivePath"));
        }
        Check(ReferenceEquals(CurrentTransport(),transport)&&service.IsConnected &&
            (uint)Get(Get(transport,"Peer")!,"VirtualIp")! ==ip &&
            (uint)Get(Get(transport,"Peer")!,"Id")! ==ident,
            "same transport, native ENet service, peer id and IPv4 retained");
        Signal(myself+"-switched");
        await Wait(()=>Seen(theirs+"-switched"),"both ends switched");
        SendChat(myself+"-backup-chat");
        await Wait(()=>HasChat(theirs+"-backup-chat",other),"bidirectional reliable game delivery over backup alone");
        Check(true,"received game message over backup alone");
        if (mode == "both" && Env("FIX_HEALTH") == "1")
        {
            // The headless display defaults to 64x64 even when project.godot specifies 1440x860.
            var rootWindow = GetTree().Root;
            rootWindow.ContentScaleSize = new Vector2I(1440,860);
            rootWindow.ContentScaleMode = Window.ContentScaleModeEnum.CanvasItems;
            rootWindow.ContentScaleAspect = Window.ContentScaleAspectEnum.Keep;
            await ToSignal(GetTree(),SceneTree.SignalName.ProcessFrame);
            var pingUi = _session.Assembly.GetType("Sts2LanConnect.Scripts.TeamPingUi")!;
            var owner = (Control)Activator.CreateInstance(_session.Assembly.GetType("Sts2LanConnect.Scripts.LanChatPanel")!)!;
            AddChild(owner);
            var f7 = new InputEventKey { Pressed = true, Keycode = Key.F7 };
            owner._UnhandledKeyInput(f7);
            Check(owner.FindChild("SendPing1",true,false) != null, "F7 opens team ping from collapsed chat");
            owner._UnhandledKeyInput(f7);
            await ToSignal(GetTree(),SceneTree.SignalName.ProcessFrame);
            await ToSignal(GetTree(),SceneTree.SignalName.ProcessFrame);
            pingUi.GetMethod("Open",F)!.Invoke(null,[owner,owner.GetViewportRect().Size / 2]);
            var pingButton = (Button)owner.FindChild("SendPing1", true, false);
            pingButton.EmitSignal(Button.SignalName.Pressed);
            await Wait(()=>HasChat("【Ping 50%,50%】 集火这里",other),"remote ping over backup");
            await Wait(()=>rootWindow.FindChildren("TeamPingTag", "PanelContainer", true, false).Count == 2,
                "local and remote markers");
            var tags = rootWindow.FindChildren("TeamPingTag", "PanelContainer", true, false).Cast<Control>().ToArray();
            GD.Print("Marker viewport ",rootWindow.GetVisibleRect(), " tags ",tags[0].GetRect(), " ",tags[1].GetRect());
            Check(!tags[0].GetRect().Intersects(tags[1].GetRect()), "simultaneous ping captions avoid overlap");
            await Wait(()=>rootWindow.FindChildren("TeamPingTag", "PanelContainer", true, false).Count == 0,
                "markers fade out",5000);
            Check(true,"team ping delivered over backup with normalized coordinates");
            owner.QueueFree();
            var histories = (Array)Static("ReportHistory")!;
            object history = histories.GetValue(0)!;
            Check((long)Get(history,"Up")! > 0 && (long)Get(history,"Down")! > 0 &&
                ((string[])Get(history,"Events")!).Length >= 2, "per-player payloads and failover recorded with HUD closed");
            Check((long)Get(history,"Switches")! + (long)Get(history,"Recoveries")! >= 1,
                "route change counted after primary failure");
            var hud = GetTree().Root.GetNode<Node>("Sts2LanConnectRuntimeMonitor/Sts2EasyTierNetworkHud");
            var manager = RunManager.Instance;
            var state = typeof(RunManager).GetProperty("State", F)!;
            var net = typeof(RunManager).GetProperty("NetService", F)!;
            var previousState = state.GetValue(manager);
            var previousService = net.GetValue(manager);
            var unlocks = new UnlockState([], [], 0, 0);
            var fool = Player.CreateForNewRun(ModelDb.Character<Fool>(), unlocks, 1UL);
            var ironclad = Player.CreateForNewRun(ModelDb.Character<Ironclad>(), unlocks, GuestId);
            var run = RunState.CreateForTest([fool, ironclad]);
            var portrait = ResourceLoader.Load<Texture2D>("res://images/ui/top_panel/character_icon_fool.png");
            void F9() => GetViewport().PushInput(new InputEventKey { Keycode = Key.F9, Pressed = true });
            void Tab(int index) => ((Button[])hud.GetType().GetField("_tabs",F)!.GetValue(hud)!)[index]
                .EmitSignal(Button.SignalName.Pressed);
            async Task Portrait(Node view, string label)
            {
                bool Visible() => view.FindChildren("*", "TextureRect", true, false).OfType<TextureRect>()
                    .Any(icon => icon.IsVisibleInTree() && icon.Texture == portrait);
                await Wait(Visible, label + " missing Fool portrait", 4000);
                Check(Visible(), label + " displays native FOOL texture");
            }
            try
            {
                state.SetValue(manager, run);
                net.SetValue(manager, service);
                var icons = _session.Assembly.GetType("Sts2LanConnect.Scripts.EasyTierHudCharacterIcons")!;
                var roster = (Dictionary<ulong,string>)icons.GetMethod("Read", F)!.Invoke(null,[service])!;
                Check(roster[1] == "FOOL" && roster[GuestId] == "IRONCLAD", "real run binds FOOL and IRONCLAD to native player IDs");
                var registry=_session.Assembly.GetType("Sts2LanConnect.Scripts.LanPlayerProfileRegistry")!;
                var set=registry.GetMethod("Set",F)!;
                set.Invoke(null,[1UL,"房主云"]);
                set.Invoke(null,[GuestId,"队友海"]);
                Check(fool.Creature.Name=="房主云" && ironclad.Creature.Name=="队友海",
                    "live Creature.Name resolves host and guest names in the actual run");
                F9();
                Tab(1);
                await Portrait(hud, "F9 list");
                await Wait(()=>hud.FindChild("PeerHistory",true,false) != null,"player history in real list");
                var historyPanel = (Control)hud.FindChild("PeerHistory",true,false);
                historyPanel.GetParent().GetParent().FindChild("EasyTierConnectionDetailsToggle",true,false).EmitSignal(Button.SignalName.Pressed);
                await Wait(()=>historyPanel.GetChildren().OfType<Label>().Any(x=>x.Text.Contains("累计")),"list renders history");
                Check(historyPanel.IsVisibleInTree(),"F9 expanded list shows per-player data");
                Tab(0);
                await Wait(()=>hud.GetType().GetField("_graph",F)!.GetValue(hud)!=null,"topology view ready");
                var graph = (Control)hud.GetType().GetField("_graph",F)!.GetValue(hud)!;
                await Portrait(graph, "F9 topology");
                var nodes = (Dictionary<uint,Rect2>)graph.GetType().GetField("_nodes",F)!.GetValue(graph)!;
                var pos = nodes.Values.Select(b=>b.GetCenter()).First(p=>graph.GetType().GetMethod("PlayerAt",F)!.Invoke(graph,[p])!=null);
                var viewport = graph.GetParent().GetParent();
                void Click(bool down)
                {
                    using var click = new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = down, Position = graph.Position + pos * graph.Scale };
                    viewport.GetType().GetMethod("CanvasInput",F)!.Invoke(viewport,[click]);
                }
                Click(true);
                Click(false);
                Check(hud.FindChild("PlayerDiagnostics",true,false)!=null,"topology click opens shared diagnostics");
                Tab(2);
                await ToSignal(GetTree(),SceneTree.SignalName.ProcessFrame);
                Check(hud.FindChild("PlayerDiagnostics",true,false)==null,"compact mode removes diagnostics popup");
                await Portrait(hud.FindChild("EasyTierCompactPlayerCards",true,false), "F9 compact cards");
                F9();
                Tab(1);
                F9();
            }
            finally
            {
                net.SetValue(manager, previousService);
                state.SetValue(manager, previousState);
            }
            var settings = _session.Assembly.GetType("Sts2LanConnect.Scripts.EasyTierNodeSettings")!;
            var entryType = _session.Assembly.GetType("Sts2LanConnect.Scripts.EasyTierSettingsEntrypoints")!;
            var general = new VBoxContainer { Size = new Vector2(700,200) };
            var settingsScreen = new Control();
            AddChild(settingsScreen);
            settingsScreen.AddChild(general);
            general.AddChild(new Label { Text="Language" });
            general.AddChild(new Label { Text="Next" });
            void RefreshSettings() => entryType.GetMethod("EnsureGeneralRow",F)!.Invoke(null,[general, settingsScreen]);
            string? Hints() => ModStorage.For("sts2_lan_connect").ReadText("settings-hint.txt");
            general.Hide();
            RefreshSettings();
            RefreshSettings();
            await ToSignal(GetTree(),SceneTree.SignalName.ProcessFrame);
            Check(Hints()==null, "hidden general tab costs no hint");
            general.Show();
            RefreshSettings();
            await ToSignal(GetTree(),SceneTree.SignalName.ProcessFrame);
            Check(general.GetChildCount()==3 && general.GetChild(1) is Button row && row.Size.X==general.Size.X
                && row.Text.Contains("四海联机设置"),"full width general settings entry inserted only once near top");
            var settingsButton = general.GetChild<Button>(1);
            Control? Glow() => settingsButton.GetNodeOrNull<Control>("SettingsHint");
            Check(Hints()=="1" && Glow()?.MouseFilter == Control.MouseFilterEnum.Ignore,
                "first gold sweep is click-through");
            await Wait(()=>Glow()==null,"gold sweep releases overlay",3500);
            general.Hide();
            general.Show();
            RefreshSettings();
            Check(Hints()=="1" && Glow()==null, "tab switching and monitor refresh never replay the hint");
            for(int opening=2;opening<=4;opening++)
            {
                settingsScreen.Hide();
                await ToSignal(GetTree(),SceneTree.SignalName.ProcessFrame);
                settingsScreen.Show();
                RefreshSettings();
                RefreshSettings();
                Check(Hints()==Math.Min(3,opening).ToString() && (Glow()!=null)==(opening<=3),
                    $"settings opening {opening} respects persistent three-visit limit");
            }
            settingsScreen.QueueFree();
            var entry = (Button)entryType.GetMethod("MakeButton",F)!.Invoke(null,null)!;
            AddChild(entry);
            Check(entry.Text.Contains("四海联机设置") && entry.HasThemeStyleboxOverride("normal"), "highlight multiplayer settings");
            entry.EmitSignal(Button.SignalName.Pressed);
            entry.QueueFree();
            await ToSignal(GetTree(),SceneTree.SignalName.ProcessFrame);
            var settingsPanel = GetTree().Root.FindChild("NodeSettingsPanel", true, false);
            Button ControlButton(string n) => (Button)settingsPanel.FindChild(n,true,false);
            var advanced = (Control)settingsPanel.FindChild("AdvancedOptions", true, false);
            Check(!advanced.Visible && settingsPanel.FindChild("LanQuickGuide",true,false)!=null, "onboarding and collapsed advanced settings");
            ControlButton("ToggleTeamPing").ButtonPressed = true;
            Check(((Control)settingsPanel.FindChild("TeamPingEditor",true,false)).IsVisibleInTree()
                && ((LineEdit)settingsPanel.FindChild("PingPhrase4",true,false)).Text=="走这条路",
                "custom team ping phrases accessible without advanced options");
            var turnText = (LineEdit)settingsPanel.FindChild("EndTurnPingText",true,false);
            Check(turnText.IsVisibleInTree() && turnText.MaxLength == 20 && turnText.Text == "",
                "turn ping editor defaults to native dialogue and is separate from F7");
            turnText.Text = "轮到你啦";
            ControlButton("ToggleAdvanced").ButtonPressed = true;
            Check(advanced.Visible, "advanced network options expand");
            var joint = ControlButton("ExperimentalDirect");
            Check(!joint.ButtonPressed, "joint TCP discovery is opt-in");
            ControlButton("direct").ButtonPressed = true;
            Check(!joint.Disabled, "P2P enables the experimental option");
            ControlButton("direct").ButtonPressed = false;
            Check(joint.Disabled, "P2P opt-out disables experimental discovery");
            var packets=(OptionButton)ControlButton("PacketPolicy");
            Check(packets.ItemCount==10 && new int[] {24,23,6,16,17,18,19,20,21,22}.All(id => packets.GetItemIndex(id)>=0),"advanced panel contains all packet policies");
            packets.Select(packets.GetItemIndex(22));
            ControlButton("recoveryGrace").ButtonPressed = false;
            var management=(OptionButton)ControlButton("NodeManagement");
            Check(management.GetSelectedId()==1 && !ControlButton("EnableRelayPool").Visible,
                "legacy settings keep manual selection and hide automatic pool expansion");
            ControlButton("RestoreDefaults").EmitSignal(Button.SignalName.Pressed);
            Check(management.GetSelectedId()==0 && ControlButton("EnableRelayPool").Visible,
                "reset enables automatic management and pool expansion");
            Check(!ControlButton("direct").ButtonPressed && packets.GetSelectedId()==6 &&
                ControlButton("recoveryGrace").ButtonPressed, "reset preserves P2P opt-out and restores recovery");
            ControlButton("CancelNodes").EmitSignal(Button.SignalName.Pressed);
            await ToSignal(GetTree(),SceneTree.SignalName.ProcessFrame);
            var panel = new PanelContainer { Size = new Vector2(680, 520) };
            AddChild(panel);
            var shell = new VBoxContainer();
            panel.AddChild(shell);
            settings.GetMethod("ShowHealth",F)!.Invoke(null,[panel,shell,Env("FIX_RELAYS").Split(' '),"自动优化",false]);
            Button Btn(string name) => (Button)panel.FindChild(name,true,false);
            var input = (LineEdit)panel.FindChild("RoomCheck",true,false);
            input.Text = "invalid";
            Btn("StartCheck").EmitSignal(Button.SignalName.Pressed);
            Check(Btn("ExportHealth").Disabled, "invalid code cannot produce stale report");
            input.Text = (string)_room.GetType().GetMethod("Encode",F)!.Invoke(_room,null)!;
            Btn("StartCheck").EmitSignal(Button.SignalName.Pressed);
            await Wait(()=>!Btn("ExportHealth").Disabled,"health result");
            Btn("ExportHealth").EmitSignal(Button.SignalName.Pressed);
            string report = ((Label)panel.FindChild("HealthReport",true,false)).Text;
            Check(report.Contains("本次游戏网络就绪") && report.Contains("线路恢复") && report.Contains("共同中继 2") && report.Contains("1 个节点通过") && report.Contains("近 60 秒") &&
                !report.Contains("127.0.0.1") && !report.Contains((string)Get(_room,"Secret")!) &&
                !report.Contains((string)Get(_room,"Name")!) && !report.Contains(GuestId.ToString()),
                "health check identifies surviving relay and exports anonymous history");
            Btn("SaveHealth").EmitSignal(Button.SignalName.Pressed);
            await Wait(()=>!Btn("SaveHealth").Disabled,"background health report export");
            string snapshot = ModStorage.For("sts2_lan_connect").ReadText("network-report.txt") ?? "";
            Check(snapshot.Contains("本次游戏网络就绪") && snapshot.Contains("Recent Mod events") &&
                snapshot.Contains("t_ms=") && !snapshot.Contains("127.0.0.1") &&
                !snapshot.Contains((string)Get(_room,"Secret")!) && !snapshot.Contains(GuestId.ToString()),
                "game storage receives a redacted health report and recent mod events");
            Btn("HealthBack").EmitSignal(Button.SignalName.Pressed);
            Check(shell.Visible, "return restores node settings");
            panel.QueueFree();
        }
        Signal(myself+"-backup-good");
        await Wait(()=>Seen(theirs+"-backup-good"),"both backup messages arrived");
    }

    Type Resume=>_session.Assembly.GetType("Sts2LanConnect.Scripts.EasyTierResumeLobby",true)!;
    Type Rooms=>_session.Assembly.GetType("Sts2LanConnect.Scripts.EasyTierRememberedRooms",true)!;
    void Cold()
    {
        var stored=Rooms.GetProperty("Current",F)!.GetValue(null)!;
        Check(Get(stored,"Host") is null && Get(stored,"Checkpoint") is null && ((Array)Get(stored,"Guests")!).Length==0,
            "session room codes absent after process restart");
        var storage=ModStorage.For("sts2_lan_connect");
        Check(!storage.Exists("remembered-rooms-managed-v1.json") && !storage.Exists("remembered-rooms-managed-vault-v1.txt"),
            "no plaintext or encrypted room store");
        var catalog=_session.Assembly.GetType("Sts2LanConnect.Scripts.EasyTierPeerCatalog")!;
        var selected=catalog.GetMethod("LoadCurrent",F)!.Invoke(null,null)!;
        Check(((string[])Get(selected,"Enabled")!).Length==2, "node preferences survive restart");
        var seats=_session.Assembly.GetType("Sts2LanConnect.Scripts.EasyTierResumeSeats")!;
        Check((ulong)seats.GetMethod("Find",F)!.Invoke(seats.GetMethod("Local",F)!.Invoke(null,[false]),["fixture",42UL])! == 23UL,
            "seat survives process restart");
    }

    private int _otherSeatsControlFrames;
    private void ObserveDirectControl<T>(T message,ulong sender) => _otherSeatsControlFrames++;
    async Task Observer(Assembly mod)
    {
        await Wait(()=>Seen("joined"),"primary guest already used the first virtual IPv4",24000);
        _room=_room.GetType().GetMethod("Decode",F)!.Invoke(null,[File.ReadAllText(Path.Combine(_sync,"host-code"))])!;
        var lease=await Lease(false);
        await Join(mod,lease);
        Check(_client!.IsConnected && _client.NetId==GuestId,"independent observer is a legitimate joined seat");
        var msg=mod.GetType("ManagedProof.DirectControlLab",true)!;
        var method=_client.GetType().GetMethods(F).Single(x=>x.Name=="RegisterMessageHandler" && x.IsGenericMethodDefinition).MakeGenericMethod(msg);
        var callback=typeof(Probe).GetMethod("ObserveDirectControl",F)!.MakeGenericMethod(msg)
            .CreateDelegate(method.GetParameters()[0].ParameterType,this);
        method.Invoke(_client,[callback]);
        Signal("observer-ready");
        await Wait(()=>Seen("observer-finish"),"host/primary exchange completes without observer receiving its messages",36000);
        Check(_otherSeatsControlFrames==0,"a third joined seat receives no consent, candidate or key confirmation frames");
        _client.Disconnect(NetError.Quit,true);
        Signal("observer-left");
    }

    async Task Host()
    {
        var lease=await Lease(true);
        var transport=_session.GetField("_process",F)!.GetValue(null);
        var h=Start(lease);
        var lobby=new StartRunLobby(GameMode.Standard,false,h,this,6);
        Check(lobby.AddLocalHostPlayer(new UnlockState([],[],0,0),0,0).HasValue,"native start lobby host added");
        File.WriteAllText(Path.Combine(_sync,"host-code"),(string)_room.GetType().GetMethod("Encode",F)!.Invoke(_room,null)!);
        Signal("open");
        await Wait(()=>lobby.Players.Count==2 && Seen("joined"),"native guest lobby join",26000);
        Check(h.ConnectedPeers.Any(x=>x.peerId==GuestId),"host roster includes original 64-bit guest ID");
        await CheckHud();
        if (Env("FIX_CHARACTER_ASSIGNMENT")=="1") await CheckCharacterHost(lobby);
        if (Env("FIX_OBSERVER")=="1")
            await Wait(()=>Seen("observer-ready")&&lobby.Players.Count==3,"third native seat monitoring messages");
        if (Env("FIX_BOND")=="steam-backup") { await CheckSteamBackup(h,true,GuestId); return; }
        else if (Env("FIX_BOND")=="managed-direct") await CheckManagedDirect(h,true,GuestId);
        else if (Env("FIX_BOND")=="direct") await CheckDirect(h,true,GuestId);
        else if (Env("FIX_BOND") is not null) await CheckBond(h,true,GuestId);
        if (Env("FIX_FAULT") is not null) await CheckRecovered(h,"host-postfault","guest-postfault",GuestId);
        if (Env("FIX_OBSERVER")=="1")
        {
            Signal("observer-finish");
            await Wait(()=>Seen("observer-left")&&lobby.Players.Count==2,"observer releases seat",20000);
        }
        Signal("leave");
        await Wait(()=>lobby.Players.Count==1 && Seen("left"),"guest releases prep-lobby seat");
        Check(!h.ConnectedPeers.Any(x=>x.peerId==GuestId),"native host cleared departing guest");
        Signal("rejoin");
        await Wait(()=>lobby.Players.Count==2 && Seen("rejoined"),"guest same seat rejoin");
        Check(h.ConnectedPeers.Any(x=>x.peerId==GuestId),"same native guest ID can rejoin");
        Check((bool)Static("TryArmQuickReload",h,_room)!,"host arms transport reuse");
        Signal("arm");
        await Wait(()=>Seen("armed"),"guest quick hold armed");
        h.Disconnect(NetError.Quit,false);
        var fresh=await Lease(true,true);
        Check(!ReferenceEquals(lease,fresh)&&ReferenceEquals(transport,_session.GetField("_process",F)!.GetValue(null)),
              "host quick reload issues new lease without restarting transport");
        Static("Stop",lease);
        Check(ReferenceEquals(transport,_session.GetField("_process",F)!.GetValue(null)),"stale host lease cannot stop resumed transport");
        h=Start(fresh);
        var run=Checkpoint();
        if(Env("FIX_COLD")=="1")
        {
            Resume.GetMethod("RememberHostedRoom",F)!.Invoke(null,[_room,run,2]);
            var state=Rooms.GetProperty("Current",F)!.GetValue(null)!;
            Check(Get(state,"Host") != null,"host room remembered during session");
        }
        var loaded=new LoadRunLobby(h,this,run);
        loaded.AddLocalHostPlayer();
        var report = _session.Assembly.GetType("Sts2LanConnect.Scripts.EasyTierSteamInvites")!.GetMethod("SeatReport",F)!;
        string Seats(Func<ulong,bool>? bound) => (string)report.Invoke(null,[loaded,bound])!;
        Check(Seats(_=>false).Contains("可申请接手") && Seats(_=>true).Contains("等待原好友")
            && Seats(null).Contains("状态未知"), "seat report distinguishes available, reserved and unknown");
        Signal("resume");
        await Wait(()=>Seen("resumed") && loaded.PlayerCount==2,"load-lobby roster received");
        Check(loaded.PlayerIds.Order().SequenceEqual(new ulong[]{1,GuestId}),"loaded native lobby preserves checkpoint IDs");
        Check(!Seats(_=>false).Contains("可申请接手"), "returning seat is no longer offered");
        Signal("done");
        await Wait(()=>Seen("guest-done"),"guest teardown");
        if (Env("FIX_MONITOR_EXIT") == "1")
        {
            var monitor = GetTree().Root.GetNode<Node>("Sts2LanConnectRuntimeMonitor");
            var completion = (Task)transport!.GetType().GetProperty("Completion",F)!.GetValue(transport)!;
            Check(!completion.IsCompleted, "transport active before monitor removal");
            GetTree().Root.RemoveChild(monitor);
            monitor.QueueFree();
            await Wait(()=>completion.IsCompleted, "transport stopped after monitor removal", 5000);
            Check(_session.GetField("_process",F)!.GetValue(null) is null,
                "monitor exit releases transport without application shutdown");
            Static("Stop");
        }
        else Static("DisconnectAndStop",new object?[]{fresh});
        Check(!(bool)_session.GetProperty("IsRunning",F)!.GetValue(null)!,"host stops transport");
    }

    async Task<JoinResult> Join(Assembly mod,object lease)
    {
        var init=(IClientConnectionInitializer)Activator.CreateInstance(
            mod.GetType("Sts2LanConnect.Scripts.EasyTierClientInitializer",true)!, F,null,[GuestId,lease],null)!;
        var client=new NetClientGameService(PeerVersionInfo.LocalDefault());
        _client=client;
        _joining=true;
        try { return await new JoinFlow(client,init).Begin(GetTree()); }
        finally { _joining=false; }
    }

    private async Task CheckHud()
    {
        var metadata=Static("GetHudEndpoint")!;
        var provider=Get(metadata,"ManagedSnapshot") as Delegate;
        Check(provider is not null,"F9 native provider does not need CLI");
        await Wait(()=>{
            var snapshot=provider!.DynamicInvoke()!;
            var rows=((System.Collections.IEnumerable)Get(snapshot,"Peers")!).Cast<object>().ToArray();
            var relay=rows.FirstOrDefault(x=>(bool)Get(x,"Public")!);
            if(relay is null)return false;
            return Get(relay,"LinkMs") is double rtt && rtt>=0 &&
                Get(relay,"RxPackets") is ulong rx && rx>0 && Get(relay,"TxPackets") is ulong tx && tx>0 &&
                rows.Any(x=>!(bool)Get(x,"Local")! && !(bool)Get(x,"Public")! && Get(x,"Ip") is string);
        },"F9 observed relay and routable peer");
        Check(true,"F9 snapshot reports sampled RTT, counters and visible peer; no CLI");
        if (Env("FIX_ADDRESS") == "1")
        {
            var transport = CurrentTransport();
            var peer = Get(transport, "Peer")!;
            var stamp = peer.GetType().GetField("networkChangedAt", F)!;
            Check(!(bool)Get(transport,"DirectEnabled")!, "relay-only session for address change");
            long start = System.Environment.TickCount64;
            Static("AddressChanged", null, EventArgs.Empty);
            Static("AddressChanged", null, EventArgs.Empty);
            await Wait(() => (long)stamp.GetValue(peer)! >= start, "debounced network callback", 5000);
            Check(System.Environment.TickCount64 - start >= 1500 && (bool)Get(peer,"LinkReady")!
                && (long)Get(peer,"Reconnects")! == 0, "healthy relay survives address notification with P2P off");
        }
        if(Env("FIX_REQUIRE_PATHS")=="2")
        {
            var bond=Get(CurrentTransport(),"Bond")!;
            await Wait(()=>(int)Get(bond,"ReadyPaths")! ==2,"both public paths bidirectional",12000);
            Check(true,"separate public relays both prove bidirectional reachability");
        }
    }

    private void ReportPackets(object bond)
    {
        string[] fields=["RedundantPackets","ParitySent","ExtraBytes","Recovered","DuplicatesBeforeEnet","Suppressed","RelayExtras","RelayCost","Limited","Expired"];
        Check(true,"overlay "+string.Join(" ",fields.Select(n=>n+"="+Get(bond,n))));
    }

    private async Task Soak(bool host)
    {
        if (!int.TryParse(Env("FIX_SOAK"), out int rounds) || rounds < 1) return;
        var bond = Get(CurrentTransport(),"Bond")!;
        long Sum(string field) => ((Array)Get(bond,"Peers")!).Cast<object>().Sum(peer=>(long)Get(peer,field)!);
        long Count(string field) => (long)Get(bond,field)!;
        int Copies(string text,ulong sender) => ((System.Collections.IEnumerable)Chat.GetMethod("GetEntriesSnapshot",F)!
            .Invoke(null,null)!).Cast<object>().Count(x=>(string)Get(x,"Text")! == text && (ulong)Get(x,"SenderNetId")! == sender);
        if (host)
        {
            await Wait(()=>Enumerable.Range(0,Capacity-1).All(i=>Seen("soak-ready-"+i)), "all soak participants ready");
            Signal("soak-open");
        }
        else
        {
            Signal("soak-ready-"+GuestIndex);
            await Wait(()=>Seen("soak-open"),"host starts soak",30000);
        }
        long start=System.Environment.TickCount64, sent=Sum("RelayTxBytes"), received=Sum("RelayRxBytes");
        long extras=Count("ExtraBytes"), dup=Count("DuplicatesBeforeEnet"), parity=Count("ParitySent");
        long skipped=Count("Suppressed"), drops=Count("Drops"),copies=Count("RedundantPackets");
        for(int i=0;i<rounds;i++)
        {
            string ping="check-"+i, reply="echo-"+i;
            if(host)
            {
                SendChat(ping);
                await Wait(()=>Enumerable.Range(0,Capacity-1).All(n=>HasChat(reply,GuestId-(ulong)n)),"missing soak reply "+i);
                if(_host!.ConnectedPeers.Count!=Capacity-1) throw new Exception("soak roster changed");
            }
            else
            {
                await Wait(()=>HasChat(ping,1),"missing soak request "+i);
                SendChat(reply);
            }
            long remaining = start + (i+1)*1000L - System.Environment.TickCount64;
            if (remaining>0) await Task.Delay((int)remaining);
            if(host ? Enumerable.Range(0,Capacity-1).Any(n=>Copies(reply,GuestId-(ulong)n)!=1) : Copies(ping,1)!=1)
                throw new Exception("soak duplicate or missing chat");
            if(host && Env("FIX_CASCADE")=="1" && (i+1)%30==0)
            {
                Signal("round-"+(i+1));
                GD.Print("PASS routes round=",i+1," active=",Get(bond,"ActivePath")," verified=",Get(bond,"ReadyPaths"));
            }
            if ((i+1)%60==0 || i==rounds-1)
                GD.Print($"PASS soak rounds={i+1} ms={System.Environment.TickCount64-start} tx={Sum("RelayTxBytes")-sent} rx={Sum("RelayRxBytes")-received} extra={Count("ExtraBytes")-extras} copies={Count("RedundantPackets")-copies} parity={Count("ParitySent")-parity} duplicates={Count("DuplicatesBeforeEnet")-dup} suppressed={Count("Suppressed")-skipped} drops={Count("Drops")-drops} heap={GC.GetTotalMemory(false)}");
        }
        if (!host) Signal("soak-done-"+GuestIndex);
        else await Wait(()=>Enumerable.Range(0,Capacity-1).All(i=>Seen("soak-done-"+i)), "soak finish");
    }

    private void BindTopologyProfile(INetGameService service) =>
        _session.Assembly.GetType("Sts2LanConnect.Scripts.LanPlayerProfileSync",true)!
            .GetMethod("ObserveService",F)!.Invoke(null,[service]);

    async Task ManyHost()
    {
        var lease=await Lease(true);
        var h=Start(lease);
        var lobby=new StartRunLobby(GameMode.Standard,false,h,this,Capacity);
        Check(lobby.AddLocalHostPlayer(new UnlockState([],[],0,0),0,0).HasValue,"native large-room lobby host added");
        File.WriteAllText(Path.Combine(_sync,"host-code"),(string)_room.GetType().GetMethod("Encode",F)!.Invoke(_room,null)!);
        long opened=System.Environment.TickCount64;
        Signal("open");
        await Wait(()=>lobby.Players.Count==Capacity && Enumerable.Range(0,Capacity-1).All(i=>Seen("guest-ready-"+i)),
            "all simultaneous guests complete game join",60000);
        var values=Enumerable.Range(0,Capacity-1).Select(i=>uint.Parse(File.ReadAllText(Path.Combine(_sync,"guest-ready-"+i)))).ToArray();
        Check(values.Distinct().Count()==Capacity-1 && h.ConnectedPeers.Count==Capacity-1,"large-room native lobby with distinct virtual addresses");
        Check(lobby.Players.Count == Capacity, $"native roster contains {Capacity} players");
        await CheckHud();
        if (Env("FIX_ROOM_TOPO") == "1") BindTopologyProfile(h);
        BindChat(h);
        if (Env("FIX_ROOM_TOPO") == "1")
        {
            var takeSnapshot = (Delegate)Get(Static("GetHudEndpoint")!, "ManagedSnapshot")!;
            await Wait(() => ((System.Collections.IEnumerable)Get(takeSnapshot.DynamicInvoke()!,"Peers")!).Cast<object>()
                .Any(row => Get(row,"PacketStrategy") is string policy && policy.Contains("成员发送")),
                "host sees actual guest-reported strategy, not just host send plan",15000);
            Check(true,"guest strategy report arrived on authenticated route");
        }
        var snapshot = Chat.GetMethod("GetEntriesSnapshot",F)!;
        Check(ReferenceEquals(snapshot.Invoke(null,null),snapshot.Invoke(null,null)), "chat snapshot reused until next change");
        Signal("done");
        await Wait(()=>Seen("paused"), "one peer paused");
        SendChat("healthy-check");
        await Wait(()=>HasChat("healthy-reply", GuestId-1), "healthy peer replies while another is stalled");
        Check(!Seen("unpaused") && h.ConnectedPeers.Count==Capacity-1, "one stalled guest does not block a healthy guest");
        await Wait(()=>HasChat("resumed-reply", GuestId), "paused peer resumes");
        Check(h.ConnectedPeers.Count==Capacity-1, "all guest IDs remain connected after the pause");
        await Soak(true);
        var provider=(Delegate)Get(Static("GetHudEndpoint")!,"ManagedSnapshot")!;
        var relay=((System.Collections.IEnumerable)Get(provider.DynamicInvoke()!,"Peers")!).Cast<object>().First(x=>(bool)Get(x,"Public")!);
        Check(Get(relay,"TxBytes") is ulong tx && tx>0 && Get(relay,"RxBytes") is ulong rx && rx>0,
            $"relay sample players={Capacity} elapsedMs={System.Environment.TickCount64-opened} txBytes={Get(relay,"TxBytes")} rxBytes={Get(relay,"RxBytes")}");
        if (Env("FIX_REJOIN")=="1")
        {
            var ui=_session.Assembly.GetType("Sts2LanConnect.Scripts.LanLobbyCharacterAssignmentUi",true)!;
            Control? surface=null;
            if (Env("FIX_TARGET")=="1")
            {
                // This isolated scene has no NGame menu. Drive Refresh manually while
                // the native lobby and ENet continue to tick in Probe._Process.
                GetTree().Root.GetNode<Node>("Sts2LanConnectRuntimeMonitor").SetProcess(false);
                var assignment=CharacterAssignment(lobby,()=>0,_=>false);
                ui.GetField("_lobby",F)!.SetValue(null,lobby);
                ui.GetField("_session",F)!.SetValue(null,assignment);
                surface=new Control();
                AddChild(surface);
                ui.GetMethod("Build",F)!.Invoke(null,[surface]);
                Signal("offers");
                await Wait(()=>lobby.Players.Where(p=>p.id!=1).All(p=>
                    (byte)assignment.GetType().GetMethod("GetOptions",F)!.Invoke(assignment,
                        [p.id,System.Environment.TickCount64])! != 0),"receive real assignment offers");
                ui.GetMethod("Refresh",F)!.Invoke(null,[System.Environment.TickCount64]);
                var options=(OptionButton)ui.GetField("_playerOptions",F)!.GetValue(null)!;
                int selected=Array.IndexOf((ulong[])ui.GetField("_players",F)!.GetValue(null)!,GuestId);
                Check(options.Selected==0 && selected>0,"no implicit assignment before choosing a player");
                options.Select(selected);
                options.EmitSignal(OptionButton.SignalName.ItemSelected,(long)selected);
                Check(!((Button)ui.GetField("_send",F)!.GetValue(null)!).Disabled,"chosen guest can be assigned");
            }
            Signal("cycle");
            await Wait(()=>Seen("out-0") && Seen("out-1") && lobby.Players.Count==Capacity-2,"two seats released");
            if (Env("FIX_TARGET")=="1")
            {
                ui.GetMethod("Refresh",F)!.Invoke(null,[System.Environment.TickCount64]);
                var options=(OptionButton)ui.GetField("_playerOptions",F)!.GetValue(null)!;
                var send=(Button)ui.GetField("_send",F)!.GetValue(null)!;
                Check(options.ItemCount>1 && options.Selected==0 && send.Disabled,
                    "selected guest left with other candidates present; no automatic retarget");
                send.EmitSignal(Button.SignalName.Pressed);
                Check(send.Disabled && options.Selected==0,"late click cannot assign a different player");
                options.Select(1);
                options.EmitSignal(OptionButton.SignalName.ItemSelected,1L);
                Check(!send.Disabled,"explicit reselection restores assignment");
                ui.GetMethod("Clear",F)!.Invoke(null,null);
                GetTree().Root.GetNode<Node>("Sts2LanConnectRuntimeMonitor").SetProcess(true);
            }
            surface?.Free();
            Signal("return");
            await Wait(()=>Seen("back-0") && Seen("back-1") && lobby.Players.Count==Capacity,"two simultaneous rejoins",45000);
            Check(h.ConnectedPeers.Count==Capacity-1,"full roster after simultaneous rejoin");
            SendChat("roster-check");
            bool AllReplied() => Enumerable.Range(0,Capacity-1).All(i=>HasChat("present-"+i,GuestId-(ulong)i));
            await Wait(AllReplied, "all guests reply after rejoin",20000);
            Check(AllReplied(),"bidirectional chat confirmed for every player after rejoin");
            ReportPackets(Get(CurrentTransport(),"Bond")!);
        }
        if (Env("FIX_BURST")=="1")
        {
            Signal("burst");
            await Wait(()=>h.ConnectedPeers.Count==1 && lobby.Players.Count==2 &&
                Enumerable.Range(1,Capacity-2).All(i=>Seen("guest-done-"+i)), "simultaneous departure", 45000);
            SendChat("still-here");
            await Wait(()=>HasChat("still-playing",GuestId), "remaining player replies");
            Check(h.ConnectedPeers.Count==1,"only survivor remains and reliable chat works");
            var guard=_session.Assembly.GetType("Sts2LanConnect.Scripts.LanHostSendGuard");
            Check(guard!=null && (bool)guard.GetField("Installed",F)!.GetValue(null)!,"send guard installed");
            Check(true,"inactive sends avoided="+guard!.GetField("Skipped",F)!.GetValue(null));
        }
        for (int i=0;i<(Env("FIX_BURST")=="1" ? 1 : Capacity-1);i++)
        {
            Signal("leave-"+i);
            await Wait(()=>Seen("guest-done-"+i) && h.ConnectedPeers.Count==(Env("FIX_BURST")=="1" ? 0 : Capacity-2-i), "release each seat");
        }
        Static("DisconnectAndStop",lease);
    }

    async Task ManyGuest(Assembly mod)
    {
        await Wait(()=>Seen("open"),"host ready",60000);
        _room=_room.GetType().GetMethod("Decode",F)!.Invoke(null,[File.ReadAllText(Path.Combine(_sync,"host-code"))])!;
        var lease=await Lease(false);
        var result=await Join(mod,lease);
        var message=Find<MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby.ClientLobbyJoinResponseMessage>(result);
        Check(message.HasValue,"large-room fixture received native roster");
        var lobby=new StartRunLobby(GameMode.Standard,false,_client!,this,Capacity);
        lobby.InitializeFromMessage(message!.Value);
        Check(_client!.IsConnected && _client.NetId==GuestId,"large-room fixture guest joined real lobby");
        uint assigned=(uint)Get(Get(_session.GetField("_process",F)!.GetValue(null)!,"Peer")!,"VirtualIp")!;
        await CheckHud();
        File.WriteAllText(Path.Combine(_sync,"guest-ready-"+GuestIndex),assigned.ToString());
        BindChat(_client);
        if (Env("FIX_ROOM_TOPO") == "1") BindTopologyProfile(_client);
        await Wait(()=>Seen("done"),"host confirms addresses",65000);
        if (Env("FIX_ROOM_TOPO") == "1")
        {
            var method = mod.GetType("Sts2LanConnect.Scripts.RoomTopologySession",true)!.GetMethod("Read",F)!;
            bool CompleteGraph()
            {
                if (method.Invoke(null,[_client]) is not Array array) return false;
                var rows = array.Cast<object>().ToArray();
                if (rows.Length != Capacity + 1) return false;
                var hostRoot = rows.Single(x=>(bool)Get(x,"Local")!);
                var relay = rows.Single(x=>(bool)Get(x,"Public")!);
                var players = rows.Where(x=>!(bool)Get(x,"Public")! && !(bool)Get(x,"Local")!).ToArray();
                return (ulong)Get(hostRoot,"GameId")! == 1 &&
                    Get(hostRoot,"PacketStrategy") is string hostPolicy && hostPolicy.Contains("按成员") &&
                    players.Length == Capacity-1 &&
                    players.All(x=>(int)Get(x,"Hops")! == 2 && (uint)Get(x,"NextHop")! == (uint)Get(relay,"Id")! &&
                        Get(x,"PacketStrategy") is string strategy && strategy.Length > 0) &&
                    players.Select(x=>(ulong)Get(x,"GameId")!).Distinct().Count() == Capacity-1 &&
                    rows.All(x=>Get(x,"Ip") is null && Get(x,"Token") is null);
            }
            if (GuestIndex == 0) await Wait(CompleteGraph,"host topology includes all five admitted seats on one known relay",20000);
            else await Wait(CompleteGraph,"all admitted guest paths present",20000);
            Check(true,"full private-free host graph, guest policy and confirmed relay edges for entire admitted roster");
            Signal("topology-"+GuestIndex);
            await Wait(()=>Enumerable.Range(0,Capacity-1).All(i=>Seen("topology-"+i)), "all guest graphs received",20000);
        }
        if (GuestIndex == 0)
        {
            // Stop pumping only this test client's game socket. Other processes keep ticking.
            _joining=true;
            Signal("paused");
            try { await Task.Delay(4000); }
            finally { _joining=false; }
            Signal("unpaused");
            await Wait(()=>HasChat("healthy-check",1), "paused peer receives host message");
            SendChat("resumed-reply");
        }
        if (GuestIndex == 1)
        {
            await Wait(()=>HasChat("healthy-check",1), "healthy peer receives host message");
            SendChat("healthy-reply");
        }
        await Soak(false);
        if (Env("FIX_TARGET")=="1" && Env("FIX_REJOIN")=="1")
        {
            await Wait(()=>Seen("offers"),"host prepares target selector",45000);
            using var offers=CharacterAssignment(lobby,()=>33,_=>false);
            offers.GetType().GetMethod("Tick",F)!.Invoke(offers,[System.Environment.TickCount64]);
            await Wait(()=>Seen("cycle"),"host selected one guest");
        }
        if (Env("FIX_REJOIN")=="1" && GuestIndex<2)
        {
            await Wait(()=>Seen("cycle"),"waiting for rejoin test");
            _client.Disconnect(NetError.Quit,true);
            await Wait(()=>!(bool)_session.GetProperty("IsRunning",F)!.GetValue(null)!, "guest session released");
            Signal("out-"+GuestIndex);
            await Wait(()=>Seen("return"),"host released both seats");
            var again=await Join(mod,await Lease(false));
            var response=Find<MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby.ClientLobbyJoinResponseMessage>(again);
            Check(response.HasValue && _client.IsConnected && _client.NetId==GuestId,"returning player keeps ID");
            lobby=new StartRunLobby(GameMode.Standard,false,_client,this,Capacity);
            lobby.InitializeFromMessage(response!.Value);
            BindChat(_client);
            Signal("back-"+GuestIndex);
        }
        if (Env("FIX_REJOIN")=="1")
        {
            await Wait(()=>HasChat("roster-check",1), "host sends after rejoin",60000);
            SendChat("present-"+GuestIndex);
        }
        if (Env("FIX_BURST")=="1" && GuestIndex==0)
        {
            await Wait(()=>HasChat("still-here",1),"remaining guest receives host chat",90000);
            SendChat("still-playing");
        }
        await Wait(()=>Seen("leave-"+GuestIndex) || (GuestIndex>0 && Seen("burst")), "host releases seat", 90000);
        _client.Disconnect(NetError.Quit,true);
        await Wait(()=>!(bool)_session.GetProperty("IsRunning",F)!.GetValue(null)!, "guest drain completes");
        Signal("guest-done-"+GuestIndex);
    }

    private IDisposable CharacterAssignment(StartRunLobby lobby, Func<byte> options, Func<byte,bool> apply)
    {
        var t=_session.Assembly.GetType("Sts2LanConnect.Scripts.LanLobbyCharacterAssignmentSession",true)!;
        return (IDisposable)Activator.CreateInstance(t,F,null,[lobby,(Func<bool>)(()=>true),options,apply],null)!;
    }

    private async Task CheckCharacterHost(StartRunLobby lobby)
    {
        using var assignment=CharacterAssignment(lobby,()=>0,_=>throw new Exception("host accepted guest assignment"));
        byte Options(ulong player)=>(byte)assignment.GetType().GetMethod("GetOptions",F)!.Invoke(assignment,[player,System.Environment.TickCount64])!;
        bool Request(ulong player,byte choice)=>(bool)assignment.GetType().GetMethod("Request",F)!.Invoke(assignment,[player,choice,System.Environment.TickCount64])!;
        string Status()=>(string)Get(assignment,"Status")!;
        await Wait(()=>Options(GuestId)==33,"host receives guest's two valid native character choices");
        Check(Options(1)==0 && !Request(1,2) && !Request(GuestId,4) && !Request(GuestId,3),
            "host cannot target self, a locked class or a multi-class request");
        Signal("assignment-host-ready");
        Check(Request(GuestId,32),"host sent one authentic targeted assignment");
        await Wait(()=>Status()=="已分配角色。" && lobby.Players.Single(p=>p.id==GuestId).character is Fool,
            "native character broadcast updated the authenticated guest seat on host");
        Check(lobby.Players.Single(p=>p.id==1).character is not Fool &&
            !lobby.Players.Single(p=>p.id==GuestId).isReady,"host character and guest readiness untouched");
        await Wait(()=>Seen("assignment-guest-ready-race"),"guest entered ready locally before host learned");
        Check(Request(GuestId,1),"host could not yet see guest's in-flight ready change");
        await Wait(()=>Status()=="队友不可更换角色。","guest rejects assignment once locally ready");
        Check(lobby.Players.Single(p=>p.id==GuestId).character is Fool,"rejected assignment did not replace character");
        Signal("assignment-host-done");
    }

    private async Task CheckCharacterGuest(Assembly mod,JoinResult result)
    {
        var message=Find<MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby.ClientLobbyJoinResponseMessage>(result);
        Check(message.HasValue,"assignment guest received ordinary native lobby response");
        var lobby=new StartRunLobby(GameMode.Standard,false,_client!,this,6);
        lobby.InitializeFromMessage(message!.Value);
        int applyCount=0;
        using var assignment=CharacterAssignment(lobby,()=>33,choice=>{
            applyCount++;
            lobby.SetLocalCharacter(choice==32?ModelDb.Character<Fool>():ModelDb.Character<Ironclad>());
            return true;
        });
        assignment.GetType().GetMethod("Tick",F)!.Invoke(assignment,[System.Environment.TickCount64]);
        await Wait(()=>Seen("assignment-host-ready") && lobby.LocalPlayer.character is Fool,
            "guest received host-only request and selected through native owning seat");
        await Task.Delay(800);
        int index=lobby.Players.FindIndex(p=>p.id==_client!.NetId);
        var seat=lobby.Players[index];
        seat.isReady=true;
        lobby.Players[index]=seat; // network delivery race: host has not seen this ready state yet.
        Signal("assignment-guest-ready-race");
        await Wait(()=>Seen("assignment-host-done"),"host observed guest's ready-race rejection");
        Check(applyCount==1 && lobby.LocalPlayer.character is Fool && lobby.LocalPlayer.isReady,
            "assignment invoked native own-seat selection only once and never cleared readiness");
    }

    private T? Find<T>(object x) where T:struct
    {
        foreach(var field in x.GetType().GetFields(F)) if (field.GetValue(x) is T value)return value;
        foreach(var p in x.GetType().GetProperties(F)) if (p.GetIndexParameters().Length==0 && p.GetValue(x) is T value)return value;
        return null;
    }

    async Task Guest(Assembly mod)
    {
        await Wait(()=>Seen("open"),"host ready");
        _room = _room.GetType().GetMethod("Decode",F)!.Invoke(null,[File.ReadAllText(Path.Combine(_sync,"host-code"))])!;
        Check(Get(_room,"RelayKey") is string{Length:16},"selected relay travels in room code");
        var method=_session.GetMethod("SelectRelays",F)!;
        try { await (Task)method.Invoke(null,[new[]{"tcp://127.0.0.1:1"},false,Get(_room,"RelayKey"),CancellationToken.None])!; throw new Exception("untrusted relay accepted"); }
        catch(InvalidOperationException)
        { Check(true,"guest refuses a room whose relay is not locally enabled"); }
        var first=await Lease(false);
        var result=await Join(mod,first);
        Check(_client!.IsConnected && _client.NetId==GuestId && _client.HostNetId==1,"guest version and lobby handshake completed");
        uint assigned=(uint)Get(Get(_session.GetField("_process",F)!.GetValue(null)!,"Peer")!,"VirtualIp")!;
        Check(assigned>=0x0a000040 && assigned<=0x0a0000f7,"host assigned the virtual UDP address automatically");
        GD.Print("JOIN_RESULT ", result);
        await CheckHud();
        Signal("joined");
        if (Env("FIX_CHARACTER_ASSIGNMENT")=="1") await CheckCharacterGuest(mod, result);
        if (Env("FIX_BOND")=="steam-backup") { await CheckSteamBackup(_client,false,1); return; }
        else if (Env("FIX_BOND")=="managed-direct") await CheckManagedDirect(_client,false,1);
        else if (Env("FIX_BOND")=="direct") await CheckDirect(_client,false,1);
        else if (Env("FIX_BOND") is not null) await CheckBond(_client,false,1);
        if (Env("FIX_FAULT") is not null) await CheckRecovered(_client,"guest-postfault","host-postfault",1);
        await Wait(()=>Seen("leave"),"host requests departure");
        _client.Disconnect(NetError.Quit,true);
        await Wait(()=>!(bool)_session.GetProperty("IsRunning",F)!.GetValue(null)!,"guest drain completes");
        Signal("left");
        await Wait(()=>Seen("rejoin"),"host ready for rejoin");
        var second=await Lease(false);
        await Join(mod,second);
        Check(_client!.IsConnected && _client.NetId==GuestId,"same guest rejoined native lobby");
        Signal("rejoined");
        await Wait(()=>Seen("arm"),"host armed");
        var transport=_session.GetField("_process",F)!.GetValue(null);
        Check((bool)Static("TryArmQuickReload",_client,_room)!,"guest arms transport reuse");
        Signal("armed");
        await Wait(()=>Seen("resume") && !_client.IsConnected,"host quit and restored load lobby");
        var fresh=await Lease(false,true);
        Check(!ReferenceEquals(second,fresh)&&ReferenceEquals(transport,_session.GetField("_process",F)!.GetValue(null)),
              "guest quick reload kept relay transport and re-bound adapter");
        Static("Stop",second);
        var resumed=await Join(mod,fresh);
        var message=Find<MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby.ClientLoadJoinResponseMessage>(resumed);
        Check(message.HasValue,"guest received a native load-join response");
        var run=message!.Value.GetType().GetFields(F).Select(x=>x.GetValue(message.Value)).OfType<SerializableRun>().SingleOrDefault();
        Check(run is not null && run.StartTime==117 && run.SerializableRng.Seed=="ABC123" &&
              run.Players.Select(x=>x.NetId).Order().SequenceEqual(new ulong[]{1,GuestId}) &&
              run.Players.All(x=>x.CurrentHp==21),"native load response preserves seed, IDs and HP");
        if(Env("FIX_COLD")=="1")
        {
            Rooms.GetMethod("RememberGuest",F)!.Invoke(null,[_room]);
            var state=Rooms.GetProperty("Current",F)!.GetValue(null)!;
            Check(((Array)Get(state,"Guests")!).Length>0,"guest room remembered during session");
        }
        Signal("resumed");
        await Wait(()=>Seen("done"),"host confirms restore");
        Static("DisconnectAndStop",fresh);
        Signal("guest-done");
    }

    private void CheckQuickReadyVisibility()
    {
        // Use the actual native screen/Control types and field names without
        // inserting incomplete synthetic scenes into the running game tree.
        var variants=new (string Group,string Name,string Field)[]
        {
            ("CharacterSelect","NMultiplayerLoadGameScreen","_confirmButton"),
            ("CustomRun","NCustomRunLoadScreen","_confirmButton"),
            ("DailyRun","NDailyRunLoadScreen","_embarkButton")
        };
        var assembly=typeof(NetHostGameService).Assembly;
        var confirmType=assembly.GetType("MegaCrit.Sts2.Core.Nodes.CommonUi.NConfirmButton",throwOnError:true)!;
        var find=Resume.GetMethod("FindReadyButton",F)!;
        var hide=Resume.GetMethod("HideAutoReadyButton",F)!;
        var tick=Resume.GetMethod("TickAutoReadyButton",F)!;
        // The real daily screen reads its date format during type init.
        // Seed only that localization value if this headless scene lacks LocManager.
        var lmType=typeof(MegaCrit.Sts2.Core.Localization.LocManager);
        var instance=lmType.GetField("<Instance>k__BackingField",F)!;
        object? previous=instance.GetValue(null);
        if(previous is null)
        {
            var manager=System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(lmType);
            lmType.GetField("_tables",F)!.SetValue(manager,new Dictionary<string,MegaCrit.Sts2.Core.Localization.LocTable>
            {
                ["main_menu_ui"]=new("main_menu_ui",new() { ["DAILY_RUN_MENU.DATE_FORMAT"]="yyyy-MM-dd" },null)
            });
            instance.SetValue(null,manager);
        }
        try
        {
            foreach(var variant in variants) CheckVariant(variant);
        }
        finally { if(previous is null) instance.SetValue(null,null); }

        void CheckVariant((string Group,string Name,string Field) variant)
        {
            var type=assembly.GetType($"MegaCrit.Sts2.Core.Nodes.Screens.{variant.Group}.{variant.Name}",throwOnError:true)!;
            var screen=(Control)Activator.CreateInstance(type)!;
            var button=(Control)Activator.CreateInstance(confirmType)!;
            try
            {
                type.GetField(variant.Field,F)!.SetValue(screen,button);
                button.Show();
                Check(ReferenceEquals(find.Invoke(null,[screen]),button) && button.Visible,
                    variant.Name+": ordinary lobby keeps native Ready visible");
                // Exercise the real suppression/expiration path. Expiry
                // short-circuits before reading the intentionally absent lobby.
                hide.Invoke(null,[screen,null,0L]);
                Check(!button.Visible,variant.Name+": Quick SL hides native Ready");
                tick.Invoke(null,[null,0L]);
                Check(button.Visible,variant.Name+": timeout restores manual Ready");
                button.Hide();
                hide.Invoke(null,[screen,null,0L]);
                tick.Invoke(null,[null,0L]);
                Check(!button.Visible,variant.Name+": intentionally hidden control stays hidden on fallback");
            }
            finally
            {
                screen.Free();
                button.Free();
            }
        }
    }


    public override void _Process(double delta) { if (_host?.IsConnected==true) _host.Update(); if (!_joining && _client?.IsConnected==true) _client.Update(); }
    public override async void _Ready()
    {
        try
        {
            await ToSignal(GetTree(),SceneTree.SignalName.ProcessFrame);
            _sync=Env("FIX_SYNC");
            Check(ProjectSettings.LoadResourcePack(Env("QUALITY_GAME_PCK"),false),"game resources loaded");
            Check(ProjectSettings.LoadResourcePack(Env("QUALITY_MOD_PCK"),false),"mod resources loaded");
            var alc=AssemblyLoadContext.GetLoadContext(typeof(Probe).Assembly)!;
            alc.Resolving+=(c,n)=>{
                var path=Path.Combine(Env("QUALITY_GAME"),n.Name+".dll");
                return File.Exists(path)?c.LoadFromAssemblyPath(path):null;
            };
            var mod=alc.LoadFromAssemblyPath(Env("QUALITY_MOD"));
            Type T(string n)=>mod.GetType("Sts2LanConnect.Scripts."+n,true)!;
            typeof(MegaCrit.Sts2.Core.Modding.ModManager).GetField("<State>k__BackingField",F)!.SetValue(null,MegaCrit.Sts2.Core.Modding.ModManagerState.Initialized);
            var mods=(List<Mod>)typeof(ModManager).GetField("_mods",F)!.GetValue(null)!;
            var loadedMod=new Mod { path=Env("QUALITY_MOD"),state=ModLoadState.Loaded, assemblies=[mod], manifest=new ModManifest {
                id="sts2_lan_connect",name="Managed transport candidate",author="fixture",version="0.2.0",affectsGameplay=true } };
            typeof(Mod).GetProperty("DiscoveredPath",F)!.SetValue(loadedMod,Path.GetDirectoryName(Env("QUALITY_MOD")));
            mods.Add(loadedMod);
            T("Entry").GetMethod("Init",F)!.Invoke(null,null);
            if(Env("FIX_CONFIG")=="1")
            {
                var store=ModStorage.For("sts2_lan_connect");
                Check((store.ReadText("config.json")??"").Contains("fixture-legacy")
                    && File.ReadAllText(Path.Combine(Path.GetDirectoryName(Env("QUALITY_MOD"))!,"config.json")).Contains("fixture-legacy"),
                    "legacy shipped configuration migrated into ModStorage from read-only folder");
            }
            await ToSignal(GetTree(),SceneTree.SignalName.ProcessFrame);
            Check(GetTree().Root.GetNodeOrNull<Node>("Sts2LanConnectRuntimeMonitor") is not null,"candidate entry and runtime monitor initialized");
            MegaCrit.Sts2.Core.Modding.AssemblyInfo.Init();
            ModelDb.Init(ModelDb.AllAbstractModelSubtypes);
            ModelIdSerializationCache.Init();
            ModelDb.InitIds();
            MessageTypes.Initialize();
            if (Env("FIX_HEALTH") == "1")
            {
                var icons = T("EasyTierHudCharacterIcons").GetMethod("Get", F)!;
                Texture2D? Icon(string? key) => (Texture2D?)icons.Invoke(null, [key]);
                Check(ModelDb.Character<Fool>().Id.Entry == "FOOL", "real ModelDb Fool key is FOOL");
                foreach (CharacterModel model in new CharacterModel[] { ModelDb.Character<Ironclad>(),
                    ModelDb.Character<Silent>(), ModelDb.Character<Regent>(), ModelDb.Character<Necrobinder>(),
                    ModelDb.Character<Defect>(), ModelDb.Character<Fool>() })
                {
                    var key = model.Id.Entry;
                    var path = $"res://images/ui/top_panel/character_icon_{key.ToLowerInvariant()}.png";
                    var native = ResourceLoader.Load<Texture2D>(path);
                    Check(native is not null && native.GetWidth() > 0 && Icon(key) == native,
                        $"HUD resolves native portrait for {key}");
                }
                var bit = T("LanLobbyCharacterAssignmentSession").GetMethod("CharacterBit", F)!;
                string[] entries = ["IRONCLAD","SILENT","REGENT","NECROBINDER","DEFECT","FOOL"];
                Check(entries.Select((key,i) => (byte)bit.Invoke(null,[key])! == 1 << i).All(ok=>ok)
                    && (byte)bit.Invoke(null,["UNKNOWN_CHARACTER"])! == 0, "six stable assignment bits and unknown fallback");
                Check(Icon("../FOOL") is null && Icon(null) is null && Icon("UNKNOWN_CHARACTER") is null,
                    "missing and unknown characters have no borrowed portrait");
            }
            if(Env("FIX_BOND")=="managed-direct")
            {
                var stun=mod.GetType("ManagedProof.ManagedStun",true)!;
                stun.GetProperty("FixtureServer",F)!.SetValue(null,
                    new System.Net.IPEndPoint(System.Net.IPAddress.Loopback,int.Parse(Env("AUTO_STUN_"+Env("FIX_ROLE").ToUpperInvariant()))));
                stun.GetProperty("FixtureAlternate",F)!.SetValue(null,
                    new System.Net.IPEndPoint(System.Net.IPAddress.Loopback,int.Parse(Env("AUTO_STUN_"+Env("FIX_ROLE").ToUpperInvariant()+"_ALT"))));
                if(int.TryParse(Env("AUTO_STUN_"+Env("FIX_ROLE").ToUpperInvariant()+"_V6"),out int v6Port))
                    stun.GetProperty("FixtureV6",F)!.SetValue(null,
                        new System.Net.IPEndPoint(System.Net.IPAddress.IPv6Loopback,v6Port));
            }
            _session=T("EasyTierSession");
            if(Env("FIX_QUICK_READY_UI")=="1") CheckQuickReadyVisibility();
            if (Env("FIX_PHASE")=="cold") { Cold(); GetTree().Quit(0); return; }
            var catalog=T("EasyTierPeerCatalog");
            var initial=catalog.GetMethod("LoadCurrent",F)!.Invoke(null,null)!;
            Check((bool)Get(initial,"AutoManage")! && ((string[])Get(initial,"Enabled")!).Distinct().Count()==15,
                "clean install starts with automatic management and fifteen distinct sources");
            catalog.GetMethod("SaveCurrent",F)!.Invoke(null,[initial]);
            var workshop=ModStorage.For("sts2_lan_connect");
            const string settingsPath="workshop-nodes.json";
            Check(T("EasyTierFriendRoomBrowser").GetMethod("CreateIcon",F)!.Invoke(null,null)!=null,"raw PCK icon through ModStorage");
            Check(workshop.ReadPackBytes("easytier-spire-art.webp") is { Length: > 0 }, "raw PCK portrait through ModStorage");
            Check(mod.GetType("Sts2LanConnect.Scripts.RoomCodeEnvelope")==null,"no vault in workshop assembly");
            var seats=T("EasyTierResumeSeats");
            object Local()=>seats.GetMethod("Local",F)!.Invoke(null,[false])!;
            Check((bool)seats.GetMethod("TryBind",F)!.Invoke(Local(),["fixture",42UL,23UL])!
                && (ulong)seats.GetMethod("Find",F)!.Invoke(Local(),["fixture",42UL])! == 23UL,
                "seat survives fresh store through ModStorage");
            workshop.WriteText(settingsPath,System.Text.Json.JsonSerializer.Serialize(new {
                Enabled=Env("FIX_RELAYS").Split(' '),Custom=Array.Empty<string>(),RecoveryGrace=true,
                // A direct connection would mask the loss of the tested relay.
                DirectEnabled=Env("FIX_BOND") is not ("auto" or "steam-backup" or "both" or "all" or "last-only" or "four")
                    && Env("FIX_ADDRESS")!="1" && Env("FIX_TRI_POLICY")!="1" && Env("FIX_FAULT") is null,
                Mode=Env("FIX_BOND")=="managed-direct" && Env("FIX_ONE_NODE")!="1" && Env("FIX_MAPPING")!="slow-direct" ? "PreferDirect" : (string?)null,
                LatencyFirst=Env("FIX_BOND")=="latency",RedundantGamePackets=Env("FIX_DUP")=="1",Packets=Env("FIX_TRI_POLICY") == "1" ? (Env("FIX_ROLE") == "host" ? "Economy120" : Env("FIX_LADDER") ?? "Stable225") :
                    string.IsNullOrEmpty(Env("FIX_PACKETS")) ? null : Env("FIX_PACKETS")
            }));
            bool disableHostDirect=Env("FIX_CONSENT")=="guest" && Env("FIX_ROLE")=="host";
            // Leave AutoManage absent in legacy scenarios to exercise migration.
            if (disableHostDirect || Env("FIX_BOND")=="auto")
            {
                var cfg=System.Text.Json.Nodes.JsonNode.Parse(workshop.ReadText(settingsPath)!)!.AsObject();
                if(disableHostDirect) cfg["DirectEnabled"]=false;
                if(Env("FIX_BOND")=="auto") cfg["AutoManage"]=true;
                workshop.WriteText(settingsPath,cfg.ToJsonString());
            }
            _room=T("EasyTierRoom").GetMethod("Decode",F)!.Invoke(null,[Env("FIX_ROOM")])!;
            if (Env("FIX_ROLE")=="observer") await Observer(mod);

            else if (Env("FIX_MANY")=="1")
            { if(Env("FIX_ROLE")=="host") await ManyHost(); else await ManyGuest(mod); }
            else if (Env("FIX_ROLE")=="host") await Host(); else await Guest(mod);
            GetTree().Quit(0);
        }
        catch(Exception e) { GD.PushError(e.ToString());GetTree().Quit(1); }
        finally { if(_session is not null) Static("Stop"); }
    }

    void IStartRunLobbyListener.PlayerConnected(StartRunLobbyPlayer p) {}
    void IStartRunLobbyListener.PlayerChanged(StartRunLobbyPlayer p) {}
    void IStartRunLobbyListener.AscensionChanged() {}
    void IStartRunLobbyListener.SeedChanged() {}
    void IStartRunLobbyListener.ModifiersChanged() {}
    void IStartRunLobbyListener.GameModeChanged() {}
    void IStartRunLobbyListener.MaxAscensionChanged() {}
    void IStartRunLobbyListener.RemotePlayerDisconnected(StartRunLobbyPlayer p) {}
    void IStartRunLobbyListener.BeginRun(string s, List<ActModel> acts, IReadOnlyList<ModifierModel> modifiers) {}
    void IStartRunLobbyListener.LocalPlayerDisconnected(NetErrorInfo e) {}
    void ILoadRunLobbyListener.PlayerConnected(LoadRunLobbyPlayer p) {}
    void ILoadRunLobbyListener.RemotePlayerDisconnected(ulong p) {}
    Task<bool> ILoadRunLobbyListener.ShouldAllowRunToBegin()=>Task.FromResult(false);
    void ILoadRunLobbyListener.BeginRun() {}
    void ILoadRunLobbyListener.PlayerReadyChanged(ulong p) {}
    void ILoadRunLobbyListener.LocalPlayerDisconnected(NetErrorInfo e) {}
}
