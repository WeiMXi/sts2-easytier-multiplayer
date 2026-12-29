using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2LanConnect.Scripts;

// Live rejoin is deliberately separate from load-lobby joins and Quick SL.
// Before commit the host never joins the fresh connection to game broadcasts.
internal static class LiveRejoinSession
{
    private const int WindowMs=25_000;
    private static readonly System.Reflection.FieldInfo? HostBus=AccessTools.Field(typeof(NetHostGameService),"_messageBus");
    private static readonly ConditionalWeakTable<JoinFlow,GuestWork> GuestFlows=new();
    private static System.Reflection.MethodInfo? nativeRejoin;
    // Native admission also emits its ordinary response at commit. The
    // snapshot was already consumed while staged; do not apply it twice.
    private static readonly MessageHandlerDelegate<ClientRejoinResponseMessage> IgnoreCommittedNativeReply = (_,_)=>{ };
    private static NetHostGameService? host;
    private static RunLobby? lobby;
    private static RunState? state;
    private static readonly LiveRejoinAdmission admission=new();
    private static readonly HashSet<ulong> manuallyRemoved=new();
    private static HostWork? pending;
    private static HostWork? committing;
    private static bool joining, installed;
    // Battle replay is opt-in only in STS2_DIRECT_LAB builds.
    private static bool combatExperiment = false, pendingChoiceExperiment = false;
    private static GuestWork? restoring;

    private sealed class HostWork(ulong peer,ulong attempt,long until)
    {
        internal readonly ulong Peer=peer, Attempt=attempt;
        internal readonly long Until=until;
        internal bool Requested, Sent, AllowsBattle, AllowsPendingChoice;
        internal LiveRejoinNativeGuest.Cursor Cursor;
        internal byte[]? Fingerprint;
        internal ClientRejoinRequestMessage Original;
        internal CombatJoinReplayEnvelope? Battle;
        internal CombatJoinPendingChoice.Gate? PendingChoice;
        internal SerializableRun? ReplayStart;
        internal byte[]? BattleBytes;
        internal int BattlePos;
        internal long NextBattleCapture;
    }

    private sealed class GuestWork(NetClientGameService client,ulong attempt,byte[] secret)
    {
        internal readonly NetClientGameService Client=client;
        internal readonly ulong Attempt=attempt;
        internal readonly byte[] Secret=secret;
        internal readonly CombatJoinReplayTransfer Replay=new(attempt);
        internal bool Accepted, Rejected, Claimed;
        internal NGame? Game;
        internal LiveRejoinNativeGuest.Cursor? Cursor;
        internal InPlaceReloadCurtain? Curtain;

        internal void ReceiveReplay(CombatJoinReplayFrame frame,ulong sender)
        {
            if(!combatExperiment || sender!=Client.HostNetId || frame.Attempt!=Attempt)return;
            if(!Replay.Add(frame)) { Rejected=true; return; }
            Curtain?.Status("正在接收这场战斗的回放…");
        }
        internal void Receive(LiveRejoinFrame frame,ulong sender)
        {
            if(!frame.Valid || frame.Attempt!=Attempt || sender!=Client.HostNetId)return;
            switch(frame.Step)
            {
                case LiveRejoinStep.Waiting: Curtain?.Status("已连接房主，等待可归队的时机…"); break;
                case LiveRejoinStep.Snapshot: Cursor??=Unpack(frame.Data); break;
                case LiveRejoinStep.Accepted: Accepted=true; break;
                case LiveRejoinStep.Rejected: Rejected=true; break;
            }
        }
    }

    private static long Now=>System.Environment.TickCount64;
    internal static NetHostGameService? ActiveHost
    {
        get
        {
            return installed && RunManager.Instance is { IsInProgress: true, HasRunEnded: false } run &&
                run.DebugOnlyGetState() is { GameMode:GameMode.Standard, IsCustomGame:false } &&
                run.NetService is NetHostGameService { IsConnected:true } h &&
                EasyTierSession.GetRoomForService(h,true)!=null ? h : null;
        }
    }

    internal static void Install()
    {
        if(installed)return;
        nativeRejoin=AccessTools.DeclaredMethod(typeof(RunLobby),"HandleClientRejoinRequestMessage",
            [typeof(ClientRejoinRequestMessage),typeof(ulong)]);
        var attempt=AccessTools.DeclaredMethod(typeof(JoinFlow),"AttemptRejoin",Type.EmptyTypes);
        var packet=AccessTools.DeclaredMethod(typeof(NetHostGameService),nameof(NetHostGameService.OnPacketReceived),
            [typeof(ulong),typeof(byte[]),typeof(NetTransferMode),typeof(int)]);
        if(nativeRejoin is null || attempt is null || packet is null || HostBus is null)return;
        var h=new Harmony("sts2_lan_connect.live_rejoin");
        try
        {
            h.Patch(nativeRejoin,prefix:new HarmonyMethod(typeof(LiveRejoinSession),nameof(BeforeNativeRejoin)));
            h.Patch(attempt,prefix:new HarmonyMethod(typeof(LiveRejoinSession),nameof(BeforeGuestRequest)));
            h.Patch(packet,prefix:new HarmonyMethod(typeof(LiveRejoinSession),nameof(BeforeHostPacket)) { priority=Priority.First });
            installed=true;
        }
        catch(Exception ex)
        {
            h.UnpatchAll("sts2_lan_connect.live_rejoin");
            Log.Warn("SpireLink live rejoin hook unavailable: "+ex.GetType().Name);
            return;
        }
#if STS2_DIRECT_LAB
        // Local developer opt-in in the unshipped candidate. Map rejoin
        // remains the only offered path in an ordinary launch.
        if(System.Environment.GetEnvironmentVariable("SPIRELINK_EXPERIMENT_COMBAT_REJOIN")=="1")
            combatExperiment=CombatJoinNativeReplay.Install() && CombatJoinHostJournal.Install();
        pendingChoiceExperiment=combatExperiment &&
            System.Environment.GetEnvironmentVariable("SPIRELINK_EXPERIMENT_COMBAT_CHOICE_REJOIN")=="1" &&
            CombatJoinPendingChoice.Install();
#endif
    }

    private static bool RefreshHost()
    {
        var next=ActiveHost;
        var manager=RunManager.Instance;
        var nextLobby=next is null || manager is null ? null : manager.RunLobby;
        var nextState=next is null || manager is null ? null : manager.DebugOnlyGetState();
        if(!ReferenceEquals(host,next) || !ReferenceEquals(lobby,nextLobby) || !ReferenceEquals(state,nextState))
        {
            pending=null;
            admission.Clear();
            manuallyRemoved.Clear();
            (host,lobby,state)=(next,nextLobby,nextState);
        }
        return host is not null && state is not null && lobby is not null;
    }

    internal static bool TryIssue(ulong authenticatedSteam,ulong originalSeat,long now,out string grant)
    {
        grant="";
        return RefreshHost() && IsOnlyMissingSeat(originalSeat) &&
            (pending is null || pending.Peer==originalSeat) &&
            admission.TryIssue(authenticatedSteam,originalSeat,now,out grant);
    }

    // A manual request still goes through the normal identity and seat
    // checks. Only a committed return makes this seat eligible again.
    internal static void NoteManualRemoval(INetHostGameService owner, ulong seat)
    {
        if (RefreshHost() && ReferenceEquals(owner, host)) manuallyRemoved.Add(seat);
    }

    internal static bool WasManuallyRemoved(ulong seat) => manuallyRemoved.Contains(seat);

    internal static bool ReadyForAuto(ulong seat, out bool mapPending)
    {
        mapPending = false;
        if (!RefreshHost() || WasManuallyRemoved(seat) || pending is not null || !IsOnlyMissingSeat(seat)) return false;
        // Wait outside the native join until we can take a consistent snapshot.
        // The host rechecks the map and cursor again at capture and commit.
        mapPending = !SafeMap() || !LiveRejoinNativeGuest.TryReadCursor(RunManager.Instance, out _);
        return !mapPending;
    }

    private static bool IsOnlyMissingSeat(ulong seat)
    {
        if(host is not { } h || state is not { } run || lobby is not { } l ||
           seat==h.NetId || l.Players.Any(p=>p.id==seat) ||
           !run.Players.Any(p=>p.NetId==seat))return false;
        var others=h.ConnectedPeers.Where(p=>p.readyForBroadcasting && !SpectatorSession.IsHostSpectator(p.peerId)).Select(p=>p.peerId).ToHashSet();
        return others.Count==run.Players.Count-2 &&
            run.Players.All(p=>p.NetId==seat || p.NetId==h.NetId || others.Contains(p.NetId));
    }

    private static bool BeforeHostPacket(NetHostGameService __instance,ulong __0,byte[] __1,NetTransferMode __2)
    {
        // Native dispatch accepts gameplay messages even from a connected
        // peer that is not ready, and may replace the sender with packet
        // metadata. Staging has its own allowlist keyed to the actual link.
        if(!__instance.ConnectedPeers.Any(p=>p.peerId==__0 && !p.readyForBroadcasting) ||
            !ReferenceEquals(__instance,ActiveHost))return true;
        // Waiting observers share the unready transport state with rejoining
        // players. Allow their chat/profile messages only, never rejoin actions.
        bool waiting=SpectatorSession.IsWaitingPeer(__instance,__0);
        if(__1.Length < 1 || __1.Length > (waiting ? 4096 : 192))return false;
        try
        {
            if(HostBus?.GetValue(__instance) is not NetMessageBus bus ||
                !bus.TryDeserializeMessage(__1,out var message,out var routed) ||
                (routed.HasValue && routed.Value!=__0))return false;
            if(waiting)return message is LanChatMessage { IsTurnPing: false } or LanPlayerProfileMessage;
            if(message is LiveRejoinFrame frame)ReceiveHost(frame,__0);
            else if(message is ClientRejoinRequestMessage request)StageNativeRequest(__0,request);
        }
        catch(Exception ex) { Log.Warn("SpireLink discarded a staged rejoin packet: "+ex.GetType().Name); }
        return false;
    }

    private static bool BeforeNativeRejoin(RunLobby __instance,ClientRejoinRequestMessage __0,ulong __1)
    {
        if(!RefreshHost() || !ReferenceEquals(__instance,lobby))return true;
        return committing is { } c && c.Peer==__1;
    }

    private static void StageNativeRequest(ulong sender,ClientRejoinRequestMessage request)
    {
        if(!RefreshHost() || host is not { } h)return;
        if(pending is not { } w || w.Peer!=sender || !IsOnlyMissingSeat(sender))
        {
            h.DisconnectClient(sender,NetError.InvalidJoin,false,"Live rejoin requires original-seat verification.");
            return;
        }
        if(w.Requested)return;
        w.Requested=true;
        w.Original=request;
        Send(h,sender,LiveRejoinStep.Waiting,w.Attempt);
    }

    private static void BeforeGuestRequest(JoinFlow __instance)
    {
        if(!GuestFlows.TryGetValue(__instance,out var guest) || guest.Claimed)return;
        guest.Claimed=true;
        byte[] claim=combatExperiment ? [..guest.Secret,pendingChoiceExperiment ? (byte)3 : (byte)1] : guest.Secret;
        try { Send(guest.Client,guest.Client.HostNetId,LiveRejoinStep.Claim,guest.Attempt,claim); }
        finally
        {
            CryptographicOperations.ZeroMemory(claim);
            CryptographicOperations.ZeroMemory(guest.Secret);
        }
    }

    private static void ReceiveHost(LiveRejoinFrame frame,ulong sender)
    {
        if(!frame.Valid || !RefreshHost() || host is not { } h || !IsOnlyMissingSeat(sender) ||
            !h.ConnectedPeers.Any(p=>p.peerId==sender && !p.readyForBroadcasting))return;
        if(frame.Step==LiveRejoinStep.Claim)
        {
            try
            {
                if(pending is null && frame.Data.Length is 32 or 33 &&
                    (frame.Data.Length==32 || frame.Data[32] is 1 or 3) &&
                    admission.TryConsume(sender,Convert.ToBase64String(frame.Data.AsSpan(0,32)),Now,out _))
                    pending=new(sender,frame.Attempt,Now+WindowMs)
                    { AllowsBattle=frame.Data.Length==33, AllowsPendingChoice=frame.Data.Length==33 && frame.Data[32]==3 };
            }
            finally { CryptographicOperations.ZeroMemory(frame.Data); }
            return;
        }
        if(frame.Step!=LiveRejoinStep.Ready || pending is not { Sent:true } work ||
            work.Peer!=sender || work.Attempt!=frame.Attempt)return;
        if(!StillSafe(work) || !StillMatchesSnapshot(work)){ Reject(work); return; }
        pending=null;
        committing=work;
        try
        {
            // Use the native join bookkeeping only AFTER the joining guest
            // has loaded the authoritative map and the original run still matches.
            nativeRejoin!.Invoke(lobby,[work.Original,sender]);
            if(h.ConnectedPeers.Any(p=>p.peerId==sender && p.readyForBroadcasting))
            {
                manuallyRemoved.Remove(sender);
                EasyTierSteamInvites.ClearMapRequest(h);
                Send(h,sender,LiveRejoinStep.Accepted,work.Attempt);
            }
            else Reject(work);
        }
        catch(Exception ex) { Log.Warn("Live rejoin commit failed: "+ex.GetType().Name); Reject(work); }
        finally { committing=null; }
    }

    private static bool SafeMap()
    {
        var r=RunManager.Instance;
        return state is { } run && run.GameMode==GameMode.Standard && !run.IsCustomGame &&
            !r.IsChangingRooms && !r.IsCleaningUp && !r.ActionExecutor.IsRunning && r.ActionQueueSet.IsEmpty &&
            NMapScreen.Instance is { IsOpen:true, IsTravelEnabled:true, IsTraveling:false } &&
            run.Players.All(p=>r.MapSelectionSynchronizer.GetVote(p) is null);
    }

    private static bool StillSafe(HostWork work)
    {
        if(Now>=work.Until || !IsOnlyMissingSeat(work.Peer))return false;
        var manager=RunManager.Instance;
        if(work.Battle is not null)
            return (work.PendingChoice is { } choice ?
                    CombatJoinHostJournal.IsPendingWindow(manager,choice) : CombatJoinHostJournal.IsQuietPlayerTurn(manager)) &&
                CombatJoinHostJournal.TryCursor(manager,out var battleCursor) && SameCursor(work.Cursor,battleCursor);
        return SafeMap() && LiveRejoinNativeGuest.TryReadCursor(manager,out var cursor) && SameCursor(work.Cursor,cursor);
    }

    internal static void Tick()
    {
        if(!installed || !RefreshHost() || pending is not { } w || host is not { } h)return;
        if(!h.ConnectedPeers.Any(p=>p.peerId==w.Peer && !p.readyForBroadcasting))
        { pending=null; return; }
        if(Now>=w.Until || ((w.Sent || w.Battle is not null) && !StillSafe(w))){ Reject(w); return; }
        if(!w.Requested || w.Sent || !IsOnlyMissingSeat(w.Peer))return;
        try
        {
            if(w.BattleBytes is not null) { StreamReplay(h,w); return; }
            var manager=RunManager.Instance;
            if(SafeMap() && LiveRejoinNativeGuest.TryCapture(manager,out var save,out var cursor))
            {
                w.Fingerprint=Fingerprint(save);
                w.Cursor=cursor;
                w.Sent=true;
                Send(h,w.Peer,LiveRejoinStep.Snapshot,w.Attempt,Pack(cursor));
                h.SendMessage(new ClientRejoinResponseMessage { serializableRun=save },w.Peer);
                return;
            }
            long now=Now;
            if(!combatExperiment || !w.AllowsBattle || now<w.NextBattleCapture)return;
            // Long fights can have hundreds of journal events. Do not scan
            // the entire journal on every rendered frame while waiting.
            w.NextBattleCapture=now+200;
            CombatJoinPendingChoice.Gate? pinned=null;
            if(!CombatJoinHostJournal.TryCapture(manager,out var battle) &&
                !(pendingChoiceExperiment && w.AllowsPendingChoice &&
                  CombatJoinHostJournal.TryCapturePending(manager,w.Peer,out battle,out pinned)))return;
            if(battle is null)return;
            w.PendingChoice=pinned;
            // CaptureAt already checked the detached replay's exact roster and
            // event stream. Decode once for the native entry snapshot.
            var start=battle.ReadNative().serializableRun;
            w.Battle=battle;
            w.ReplayStart=start;
            w.BattleBytes=battle.Encode();
            w.Cursor=battle.Cursor;
            h.SendMessage(new CombatJoinReplayFrame {
                Step=CombatJoinReplayStep.Offer, Attempt=w.Attempt, Position=w.BattleBytes.Length,
                Data=CombatJoinReplayEnvelope.TransferDigest(w.BattleBytes)
            },w.Peer);
        }
        catch(Exception ex) { Log.Warn("Live rejoin snapshot failed: "+ex.GetType().Name); Reject(w); }
    }

    private static void StreamReplay(NetHostGameService host,HostWork w)
    {
        byte[] buffer=w.BattleBytes!;
        // Paced reliable transfer over the same staged link. Never let a large
        // replay starve normal game traffic or enter the chat/Steam channel.
        for(int i=0;i<4 && w.BattlePos<buffer.Length;i++)
        {
            int end=Math.Min(w.BattlePos+CombatJoinReplayEnvelope.ChunkBytes,buffer.Length);
            host.SendMessage(new CombatJoinReplayFrame { Step=CombatJoinReplayStep.Chunk,
                Attempt=w.Attempt, Position=w.BattlePos, Data=buffer[w.BattlePos..end] },w.Peer);
            w.BattlePos=end;
        }
        if(w.BattlePos==buffer.Length)
        {
            w.Sent=true;
            w.BattleBytes=null;
            host.SendMessage(new ClientRejoinResponseMessage { serializableRun=w.ReplayStart! },w.Peer);
        }
    }

    private static bool StillMatchesSnapshot(HostWork work)
    {
        try
        {
            var manager=RunManager.Instance;
            if(work.Battle is { } battle)
                return CryptographicOperations.FixedTimeEquals(battle.StateDigest,
                    CombatJoinHostJournal.StateDigest(manager,work.PendingChoice?.PendingAction));
            return work.Fingerprint is { } expected &&
                LiveRejoinNativeGuest.TryCapture(manager,out var save,out _) &&
                CryptographicOperations.FixedTimeEquals(expected,Fingerprint(save));
        }
        catch(Exception ex) { Log.Warn("Live rejoin checkpoint verification failed: "+ex.GetType().Name); return false; }
    }

    private static byte[] Fingerprint(SerializableRun save)
    {
        // ToSave constructs a detached snapshot; exclude clocks and cosmetic
        // map drawing from the epoch comparison without altering live state.
        long saved=save.SaveTime, played=save.RunTime;
        var drawings=save.MapDrawings;
        try
        {
            save.SaveTime=0; save.RunTime=0; save.MapDrawings=null;
            var writer=new PacketWriter { WarnOnGrow=false };
            save.Serialize(writer);
            int used=(writer.BitPosition+7)/8;
            if(used is <=0 or >512*1024)throw new InvalidDataException("Live rejoin snapshot exceeds its size limit.");
            return SHA256.HashData(writer.Buffer.AsSpan(0,used));
        }
        finally { save.SaveTime=saved; save.RunTime=played; save.MapDrawings=drawings; }
    }

    private static void Reject(HostWork work)
    {
        if(ReferenceEquals(pending,work))pending=null;
        work.PendingChoice?.Cancel();
        if(host is not { } h)return;
        try { Send(h,work.Peer,LiveRejoinStep.Rejected,work.Attempt); }
        finally { h.DisconnectClient(work.Peer,NetError.TryAgainLater,false,"Live rejoin checkpoint expired."); }
    }

    private static void Send(INetGameService s,ulong peer,LiveRejoinStep step,ulong attempt,byte[]? data=null)=>
        s.SendMessage(new LiveRejoinFrame { Step=step, Attempt=attempt, Data=data??[] },peer);

    internal static bool DeferNativeMenuExit(NGame game)
    {
        if(restoring is not { } w || !ReferenceEquals(game,w.Game) ||
            (RunManager.Instance.NetService is { } s && !ReferenceEquals(s,w.Client)))return false;
        w.Rejected=true;
        w.Curtain?.Status("归队中止，正在等待游戏收尾…");
        return true;
    }

    internal static Task BeginAuthorizedJoin(NJoinFriendScreen screen,EasyTierRoom room,ulong seat,string grant)=>
        Join(screen,room,seat,grant);

    internal static async Task<bool> Join(NJoinFriendScreen screen,EasyTierRoom room,ulong seat,string grant,bool automatic=false)
    {
        if(!installed || joining || EasyTierSession.IsRunning || !LiveRejoinAdmission.IsToken(grant))return false;
        joining=true;
        EasyTierSession.Lease? lease=null;
        GuestWork? guest=null;
        JoinFlow? flow=null;
        LiveRejoinLoad? load=null;
        bool success=false;
        try
        {
            if(!GodotObject.IsInstanceValid(screen) || !screen.IsVisibleInTree())return false;
            var tree=screen.GetTree();
            var curtain=new InPlaceReloadCurtain { Name="SpireLinkLiveRejoin" };
            ulong attempt;
            do { attempt=BinaryPrimitives.ReadUInt64LittleEndian(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8)); } while(attempt==0);
            var client=new NetClientGameService(PeerVersionInfo.LocalDefault());
            if(automatic) EasyTierSteamInvites.TrackAutomaticJoin(client);
            guest=new(client,attempt,Convert.FromBase64String(grant)) { Curtain=curtain };
            tree.Root.AddChild(curtain);
            curtain.Status("正在重新连接房主…");
            lease=await EasyTierSession.StartAsync(room,false);
            flow=new JoinFlow(client,new EasyTierClientInitializer(seat,lease));
            GuestFlows.Add(flow,guest);
            client.RegisterMessageHandler<LiveRejoinFrame>(guest.Receive);
            if(combatExperiment)client.RegisterMessageHandler<CombatJoinReplayFrame>(guest.ReceiveReplay);
            JoinResult result;
            using(var deadline=new CancellationTokenSource(WindowMs+3_000))
            using(var cancel=deadline.Token.Register(()=>flow.CancelToken.Cancel()))
                result=await flow.Begin(tree);
            // Begin can complete inline while NetMessageBus is iterating its handlers.
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            if(result.sessionState!=RunSessionState.Running || result.rejoinResponse is not { } reply ||
                client.NetId!=seat || !client.IsConnected || guest.Rejected)
                throw new InvalidOperationException("Invalid live reply.");
            client.RegisterMessageHandler(IgnoreCommittedNativeReply);
            curtain.Status("正在恢复你的角色和地图…");
            // Once JoinFlow returns, keep networking alive until the game
            // takes over or the attempt fails; never pump on a background thread.
            long until=Now+WindowMs;
            guest.Game=NGame.Instance;
            restoring=guest;
            bool Allowed()=>ReferenceEquals(restoring,guest) && ReferenceEquals(NGame.Instance,guest.Game) &&
                (RunManager.Instance.NetService is not { } current || ReferenceEquals(current,client)) &&
                client.IsConnected && !guest.Rejected && Now<until;
            load=new LiveRejoinLoad(until,Allowed,()=>client.Update());
            if(combatExperiment && guest.Replay.Started)
            {
                curtain.Status("正在追上这场战斗…");
                var battle=guest.Replay.Finish();
                var replay=battle.ReadNative();
                Task replayTask;
                if(battle.Pending is { } choice)
                {
                    if(!pendingChoiceExperiment || choice.Seat!=client.NetId)
                        throw new InvalidOperationException("This client did not opt into pending selector handover.");
                    replayTask=CombatJoinNativeReplay.RestorePending(client,replay,battle.Cursor,battle.StateDigest,choice,Allowed);
                }
                else replayTask=CombatJoinNativeReplay.Restore(client,replay,battle.Cursor,battle.StateDigest,Allowed);
                await load.WaitAsync(replayTask);
            }
            else if(guest.Cursor is { } cursor)
                await LiveRejoinNativeGuest.Restore(client,reply.serializableRun,cursor,load);
            else throw new InvalidOperationException("Live rejoin reply has no verified cursor.");
            load.Check();
            if(!ReferenceEquals(RunManager.Instance.NetService,client))throw new OperationCanceledException();
            Send(client,client.HostNetId,LiveRejoinStep.Ready,attempt);
            while(!guest.Accepted && !guest.Rejected && client.IsConnected && Now<until)
            { client.Update(); await Task.Delay(16); }
            load.Check();
            if(!guest.Accepted || !ReferenceEquals(RunManager.Instance.NetService,client))throw new TimeoutException();
            restoring=null;
            JoinFriendScreenPatches.RememberJoinedRoom(room);
            success=true;
        }
        catch(Exception ex)
        {
            if(guest is not null)guest.Rejected=true;
            if(ReferenceEquals(restoring,guest))restoring=null;
            Log.Warn("SpireLink live rejoin failed: "+ex.GetType().Name);
            bool stopRetry=load?.Unfinished==true;
            if(guest is { Game: { } game } w && ReferenceEquals(game,NGame.Instance) &&
                ReferenceEquals(RunManager.Instance.NetService,w.Client) && !RunManager.Instance.IsCleaningUp)
            {
                try
                {
                    w.Curtain?.Status("归队中止，正在返回主菜单…");
                    await LiveRejoinLoad.ReturnToMenuAsync(game.ReturnToMainMenu());
                }
                catch(Exception recovery)
                {
                    stopRetry=true;
                    Log.Warn("Live rejoin menu recovery: "+recovery.GetType().Name);
                }
            }
            if(automatic && stopRetry && guest is not null)
                EasyTierSteamInvites.StopUnfinishedJoin(guest.Client);
            if(!automatic) LanConnectPopupUtil.ShowInfo("未能归队。请等房主完成当前房间，再尝试重进；房主进度未回档。");
        }
        finally
        {
            if(ReferenceEquals(restoring,guest))restoring=null;
            if(flow is not null)GuestFlows.Remove(flow);
            if(guest is { } w)
            {
                w.Client.UnregisterMessageHandler<LiveRejoinFrame>(w.Receive);
                if(combatExperiment)w.Client.UnregisterMessageHandler<CombatJoinReplayFrame>(w.ReceiveReplay);
                w.Client.UnregisterMessageHandler(IgnoreCommittedNativeReply);
                CryptographicOperations.ZeroMemory(w.Secret);
                if(w.Curtain is { } curtain && GodotObject.IsInstanceValid(curtain))curtain.Release();
            }
            if(!success && lease is not null)EasyTierSession.DisconnectAndStop(lease);
            joining=false;
        }
        return success;
    }

    private static byte[] Pack(LiveRejoinNativeGuest.Cursor c)
    {
        using var output=new MemoryStream();
        using var w=new BinaryWriter(output);
        w.Write(c.NextActionId); w.Write(c.NextHookId); w.Write(c.NextChecksumId);
        w.Write(c.MapGeneration); w.Write(c.CurrentRoomId); w.Write(c.NextRoomId);
        w.Write((byte)c.ChoiceIds.Length);
        foreach(uint id in c.ChoiceIds)w.Write(id);
        return output.ToArray();
    }

    private static LiveRejoinNativeGuest.Cursor? Unpack(byte[] bytes)
    {
        using var input=new MemoryStream(bytes,false);
        using var r=new BinaryReader(input);
        uint a=r.ReadUInt32(), h=r.ReadUInt32(), check=r.ReadUInt32();
        int gen=r.ReadInt32(), room=r.ReadInt32(), next=r.ReadInt32();
        int count=r.ReadByte();
        if(count is <2 or >16 || bytes.Length!=25+4*count)return null;
        var choices=new uint[count];
        for(int i=0;i<count;i++)choices[i]=r.ReadUInt32();
        return new(a,h,check,choices,gen,room,next);
    }

    private static bool SameCursor(LiveRejoinNativeGuest.Cursor a,LiveRejoinNativeGuest.Cursor b) =>
        a.NextActionId==b.NextActionId && a.NextHookId==b.NextHookId && a.NextChecksumId==b.NextChecksumId &&
        a.MapGeneration==b.MapGeneration && a.CurrentRoomId==b.CurrentRoomId && a.NextRoomId==b.NextRoomId &&
        a.ChoiceIds.SequenceEqual(b.ChoiceIds);
}
