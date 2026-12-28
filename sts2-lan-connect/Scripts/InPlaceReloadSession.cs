using System.Buffers.Binary;
using System.Security.Cryptography;
using Godot;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace Sts2LanConnect.Scripts;

internal static class InPlaceReloadSession
{
    private const int PrepareMs=10_000, StageMs=25_000;
    private static readonly MessageHandlerDelegate<InPlaceReloadFrame> Handler=Receive;
    private static INetGameService? current;
    private static Work? active;
    private static ulong lastFinished;
    private sealed class Work(INetGameService service,ulong token,ulong[] peers)
    {
        internal readonly INetGameService Service=service;
        internal readonly ulong Token=token;
        internal readonly ulong[] Peers=peers;
        internal readonly HashSet<ulong> Ack=[];
        internal InPlaceReloadStep Phase;
        internal InPlaceReloadStep HostSignal;
        internal InPlaceCheckpointBuffer? Input;
        internal SerializableRun? Save;
        internal RunState? Restored;
        internal bool Resetting, Broken, Committed, Running, AbortSent, RecoveryStarted, MenuEntryPermit;
        internal NGame? Game;
        internal RunState? Before;
        internal InPlaceReloadCurtain? Curtain;
        internal long Until=Now+PrepareMs;

        internal void Expect(InPlaceReloadStep phase,int timeout)
        {
            Phase=phase; Ack.Clear(); Until=Now+timeout;
        }
    }

    private static long Now=>System.Environment.TickCount64;

    internal static void Attach(INetGameService? next)
    {
        if(ReferenceEquals(current,next))return;
        if(current is { } old)old.UnregisterMessageHandler(Handler);
        if(active is { } prior)
        {
            prior.Broken=true;
            // A real disconnect detaches the service before its coroutine
            // wakes. Let the old operation keep its screen-recovery ownership.
            // A newly attached service supersedes that ownership and input lock.
            if(next is not null && !ReferenceEquals(next,prior.Service))
            {
                ReleaseCurtain(prior);
                active=null;
            }
            else if(!prior.Running) Finish(prior);
        }
        lastFinished=0;
        current=next;
        next?.RegisterMessageHandler(Handler);
    }

    // The new native RunLobby can request a menu transition on disconnect
    // while LoadRun is still awaiting assets. Let this operation drain its
    // native task and own the one safe menu exit, never open a competing scene.
    internal static bool DeferNativeMenuExit(NGame game)
    {
        if(active is not { Committed:true,Running:true } work ||
            !ReferenceEquals(work.Game,game) ||
            current is not null && !ReferenceEquals(current,work.Service))return false;
        var manager=RunManager.Instance;
        if(manager.NetService is { } bound && !ReferenceEquals(bound,work.Service))return false;
        // Only the coordinator's synchronous entry may pass the gate.
        // Native disconnects during the async menu transition still defer.
        if(work.MenuEntryPermit)
        {
            work.MenuEntryPermit=false;
            return false;
        }
        work.Broken=true;
        return true;
    }

    internal static bool CanTry(INetGameService connection)=>InPlaceNativeReload.Available &&
        ReferenceEquals(connection,current) && connection.IsConnected && active is null;

    private static bool Stable(INetGameService live,SerializableRun? save=null,bool allowRunning=false)
    {
        var run=RunManager.Instance;
        if(!live.IsConnected || !ReferenceEquals(live,current) || !ReferenceEquals(run.NetService,live)
            || !run.IsInProgress || run.HasRunEnded || run.IsChangingRooms || run.IsCleaningUp ||
            SaveManager.Instance.CurrentRunSaveTask is { IsCompletedSuccessfully:false } ||
            run.DebugOnlyGetState() is not { } state || (!allowRunning && run.ActionExecutor.IsRunning)) return false;
        if(save is null)return true;
        if(live is NetClientGameService)
            return LanQuickReload.MatchesGuestCheckpoint(save,state.Rng.StringSeed,state.Players.Select(p=>p.NetId)) &&
                save.Players.Zip(state.Players).All(pair=>pair.First.CharacterId==pair.Second.Character.Id);
        return LanQuickReload.HasSameActiveCheckpoint(save,run,state);
    }

    private static bool CompleteRoster(NetHostGameService host,ulong[] peers)
    {
        var ids=host.ConnectedPeers.Where(p=>p.readyForBroadcasting && !SpectatorSession.IsHostSpectator(p.peerId)).Select(p=>p.peerId).Distinct().Order().ToArray();
        return ids.SequenceEqual(peers) && peers.Length is >0 and <=15;
    }

    private static bool Present(Work work)=>!work.Broken && ReferenceEquals(active,work) &&
        ReferenceEquals(current,work.Service) && work.Service.IsConnected &&
        (work.Service is not NetHostGameService h || CompleteRoster(h,work.Peers));

    internal static async Task Start(NetHostGameService host,SerializableRun checkpoint)
    {
        if(!CanTry(host) || !Stable(host,checkpoint,allowRunning:true)) { Notify("当前状态不适合原地读档，请等操作结束后重试。"); return; }
        var ids=checkpoint.Players.Select(x=>x.NetId).Where(id=>id!=host.NetId).Distinct().Order().ToArray();
        if(!CompleteRoster(host,ids)) { Notify("原地读档需要存档里的所有队友仍在房间。"); return; }
        var writer=new PacketWriter{WarnOnGrow=false}; checkpoint.Serialize(writer);
        int used=(writer.BitPosition+7)/8;
        if(used is <=0 or >InPlaceReloadFrame.Capacity)
        { Notify("存档超出原地读档的大小上限，请用普通快速 SL。"); return; }
        byte[] bytes=writer.Buffer[..used];
        ulong ticket;
        do { ticket=BinaryPrimitives.ReadUInt64LittleEndian(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8)); } while(ticket==0);
        var work=new Work(host,ticket,ids) { Save=checkpoint, Running=true };
        try { work.Restored=RunState.FromSerializable(checkpoint); }
        catch(Exception e) { Log.Warn("SpireLink in-place checkpoint validation: "+e.GetType().Name); Notify("原地读档未开始：本局存档无法验证。"); return; }
        active=work;
        try
        {
            OwnScene(work);
            BlockInput(work);
            work.Expect(InPlaceReloadStep.Received,PrepareMs);
            Broadcast(work,InPlaceReloadStep.Offer,used,SHA256.HashData(bytes));
            for(int i=0;i<bytes.Length;i+=InPlaceReloadFrame.SliceSize)
            {
                if(!Present(work) || Now>=work.Until) throw new InvalidOperationException("Checkpoint send interrupted.");
                Broadcast(work,InPlaceReloadStep.Slice,i,bytes[i..Math.Min(i+InPlaceReloadFrame.SliceSize,bytes.Length)]);
                if((i/InPlaceReloadFrame.SliceSize)%4==3) await Task.Delay(15);
            }
            await Wait(work,()=>work.Ack.Count==work.Peers.Length);
            await WaitForQuiet(work,checkpoint);
            if(!Present(work) || !ReferenceEquals(work.Game,NGame.Instance) || !Stable(host,checkpoint))
                throw new InvalidOperationException("Game state changed before commit.");
            work.Expect(InPlaceReloadStep.Prepared,StageMs);
            work.Committed=true;
            Broadcast(work,InPlaceReloadStep.Commit);
            await Execute(work);
        }
        catch(Exception ex) { await Fail(work,ex); }
        finally { Finish(work); }
    }

    private static async Task Wait(Work work,Func<bool> condition)
    {
        while(Present(work) && Now<work.Until)
        {
            if(condition())return;
            await Task.Delay(25);
        }
        if(work.Broken)throw new OperationCanceledException($"Quick SL aborted during {work.Phase}.");
        throw new TimeoutException($"Quick SL {work.Phase} expired or lost a member, acknowledged={work.Ack.Count}/{work.Peers.Length}.");
    }

    internal static bool SkipIntentUpdate() =>
        active is { Resetting:true } work && ReferenceEquals(work.Game,NGame.Instance) &&
        (current is null || ReferenceEquals(current,work.Service));

    private static void BlockInput(Work work)
    {
        if(work.Curtain is not null || Engine.GetMainLoop() is not SceneTree tree)return;
        work.Curtain=new InPlaceReloadCurtain { Name="SpireLinkQuickSlInputBarrier" };
        work.Curtain.Status("正在等待全队操作和保存结束…");
        tree.Root.AddChild(work.Curtain);
    }

    private static async Task WaitForQuiet(Work work,SerializableRun checkpoint)
    {
        var quiet=new ReloadQuietWindow();
        while(Present(work) && Now<work.Until-500)
        {
            var manager=RunManager.Instance;
            if(!ReferenceEquals(work.Before,manager.DebugOnlyGetState()) || manager.IsCleaningUp ||
                manager.HasRunEnded || manager.IsChangingRooms || !ReferenceEquals(manager.NetService,work.Service))
                throw new InvalidOperationException("Run or room changed during Quick SL preparation.");
            if(quiet.Ready(Now,Stable(work.Service)))
            {
                if(!Stable(work.Service,checkpoint))throw new InvalidDataException("Quick SL checkpoint changed.");
                return;
            }
            await Task.Delay(25);
        }
        if(!Present(work))throw new OperationCanceledException("Quick SL session changed.");
        throw new TimeoutException("Quick SL actions or save still busy.");
    }

    private static void OwnScene(Work work)
    {
        work.Game=NGame.Instance;
        work.Before=RunManager.Instance.DebugOnlyGetState();
    }

    private static void CurtainStatus(Work work,string text)
    {
        if(work.Curtain is { } curtain && GodotObject.IsInstanceValid(curtain))curtain.Status(text);
    }

    private static void ReleaseCurtain(Work work)
    {
        if(work.Curtain is { } curtain && GodotObject.IsInstanceValid(curtain))curtain.Release();
        work.Curtain=null;
    }

    private static void AbortPeers(Work work)
    {
        if(work.AbortSent)return;
        work.AbortSent=true;
        foreach(ulong peer in work.Peers)
        {
            try { Send(work,peer,InPlaceReloadStep.Abort); }
            catch(Exception error)
            {
                // Notification is best-effort, even when the transport fails.
                Log.Warn("SpireLink could not notify a peer of Quick SL cancellation: "+error.GetType().Name);
            }
        }
    }

    private static async Task NativeStage(Work work,Task task,CancellationTokenSource? cancellable=null)
    {
        while(!task.IsCompleted)
        {
            if(!Present(work) || Now>=work.Until)
            {
                work.Broken=true;
                AbortPeers(work);
                CurtainStatus(work,"读档中止，正在等待游戏收尾…\n若长时间没有响应，可退出游戏后从存档继续。");
                // The engine can cancel its fade. LoadRun cannot safely be
                // abandoned: it could replace a newer scene after a timeout.
                try { cancellable?.Cancel(); }
                catch(AggregateException error)
                { Log.Warn("SpireLink Quick SL fade cancellation failed: "+error.GetType().Name); }
                // Keep ownership without polling indefinitely after abort.
                break;
            }
            await Task.WhenAny(task,Task.Delay(25));
        }
        await task;
        if(!Present(work) || Now>=work.Until)throw new TimeoutException("Native Quick SL phase expired.");
    }

    private static async Task Execute(Work work)
    {
        var game=work.Game ?? throw new InvalidOperationException("Game scene is not available.");
        var manager=RunManager.Instance;
        var save=work.Save ?? throw new InvalidOperationException("Quick SL checkpoint missing.");
        var state=work.Restored ?? throw new InvalidOperationException("Quick SL restored state missing.");
        var host=work.Service is NetHostGameService;
        LoadRunLobby? lobby=null;
        using var fade=new CancellationTokenSource();
        try
        {
            if(!Present(work) || !Stable(work.Service,save))throw new InvalidOperationException("Game changed before original connection could be retained.");
            BlockInput(work);
            CurtainStatus(work,"正在同步读档…");
            await NativeStage(work,game.Transition.FadeOut(.18f,cancelToken:fade.Token),fade);
            if(!Present(work) || !Stable(work.Service,save))throw new InvalidOperationException("Game changed while fading into Quick SL.");
            work.Resetting=true;
            lobby=InPlaceNativeReload.ResetRun(manager,work.Service,save);
            CurtainStatus(work,"正在等待队友载入存档…");

            if(host)
            {
                await Wait(work,()=>work.Ack.Count==work.Peers.Length);
                work.Expect(InPlaceReloadStep.Loaded,StageMs);
                Broadcast(work,InPlaceReloadStep.Load);
            }
            else
            {
                Send(work,work.Peers[0],InPlaceReloadStep.Prepared);
                await Wait(work,()=>work.HostSignal==InPlaceReloadStep.Load);
            }

            await NativeStage(work,InPlaceNativeReload.RestoreScene(game,manager,state,lobby,
                () => Present(work) && Now<work.Until));
            if(!Present(work) || !ReferenceEquals(manager.NetService,work.Service))
                throw new InvalidOperationException("Connection changed during scene reload.");

            work.Resetting=false;
            var loadedLobby=lobby;
            lobby=null;
            loadedLobby.CleanUp(false,NetError.Quit);

            // Fading in is still part of preparation. No player can launch
            // actions until the host and every guest have finished this stage.
            await NativeStage(work,game.Transition.FadeIn(.18f,cancelToken:fade.Token),fade);
            CurtainStatus(work,"本机已载入，等待全队完成…");
            if(host)
            {
                await Wait(work,()=>work.Ack.Count==work.Peers.Length);
                Broadcast(work,InPlaceReloadStep.Resume);
            }
            else
            {
                Send(work,work.Peers[0],InPlaceReloadStep.Loaded);
                await Wait(work,()=>work.HostSignal==InPlaceReloadStep.Resume);
            }
        }
        finally
        {
            if(lobby is not null)lobby.CleanUp(false,NetError.Quit);
        }
    }

    private static void Receive(InPlaceReloadFrame frame,ulong sender)
    {
        if(!frame.Valid || current is not { IsConnected:true } service)return;
        if(service is NetHostGameService)
        {
            if(active is not { } w || !ReferenceEquals(w.Service,service) || w.Token!=frame.Ticket || !w.Peers.Contains(sender))return;
            if(frame.Step==InPlaceReloadStep.Abort)
            {
                Log.Warn($"SpireLink Quick SL peer declined during {w.Phase}, acknowledged={w.Ack.Count}/{w.Peers.Length}.");
                w.Broken=true;
            }
            else if(frame.Step==w.Phase) w.Ack.Add(sender);
            return;
        }
        if(service is not NetClientGameService guest || sender!=guest.HostNetId)return;
        try
        {
            if(frame.Step==InPlaceReloadStep.Offer)
            {
                if(active?.Token==frame.Ticket || lastFinished==frame.Ticket)return;
                if(active is not null || !InPlaceNativeReload.Available || RunManager.Instance.DebugOnlyGetState() is not { } before)
                {
                    AbortPeers(new Work(guest,frame.Ticket,[sender]));
                    return;
                }
                active=new Work(guest,frame.Ticket,[sender]) { Before=before, Input=new(frame.OffsetOrSize,frame.Bytes) };
                return;
            }
            if(active is not { } work || work.Token!=frame.Ticket || !ReferenceEquals(work.Service,guest))return;
            if(frame.Step==InPlaceReloadStep.Abort)
            {
                work.Broken=true;
                if(!work.Running)Finish(work);
                return;
            }
            if(frame.Step==InPlaceReloadStep.Slice && !work.Committed && work.Input is { } input)
            {
                if(!input.Add(frame.OffsetOrSize,frame.Bytes))throw new InvalidDataException("Invalid Quick SL chunk sequence.");
                if(!input.Complete)return;
                // Decode outside the network callback. Complex parsing and scene
                // operations never run while the native receive queue is draining.
                work.Input=null;
                work.Running=true;
                Callable.From(() => { TaskHelper.RunSafely(PrepareGuest(work,input)); }).CallDeferred();
                return;
            }
            if(frame.Step==InPlaceReloadStep.Commit && !work.Committed && work.Save is not null && !work.Running)
            {
                if(!ReferenceEquals(work.Before,RunManager.Instance.DebugOnlyGetState()) || Now>=work.Until)
                    throw new InvalidOperationException("Quick SL offer expired or run changed.");
                OwnScene(work);
                work.Committed=true;
                work.Running=true;
                work.Until=Now+StageMs;
                Callable.From(() => { TaskHelper.RunSafely(ExecuteGuest(work)); }).CallDeferred();
            }
            else if(work.Committed && (byte)frame.Step>(byte)work.HostSignal &&
                frame.Step is InPlaceReloadStep.Load or InPlaceReloadStep.Resume)
            {
                work.HostSignal=frame.Step;
                work.Until=Now+StageMs;
            }
        }
        catch(Exception e)
        {
            if(active is { } w)
            {
                w.Broken=true;
                try { Send(w,sender,InPlaceReloadStep.Abort); } catch(Exception) { }
                if(!w.Running)Finish(w);
            }
            Log.Warn("SpireLink rejected a Quick SL message: "+e.GetType().Name);
        }
    }

    private static async Task PrepareGuest(Work work,InPlaceCheckpointBuffer input)
    {
        await Task.Yield();
        try
        {
            if(!Present(work) || Now>=work.Until || !ReferenceEquals(work.Before,RunManager.Instance.DebugOnlyGetState()))
                throw new OperationCanceledException("Quick SL request expired or the run changed.");
            var reader=new PacketReader(); reader.Reset(input.Checkpoint());
            var save=new SerializableRun(); save.Deserialize(reader);
            // Block input before acknowledging. A late play must drain on both
            // ends while the connection and the original run are still intact.
            BlockInput(work);
            await WaitForQuiet(work,save);
            if(!Present(work) || !ReferenceEquals(work.Before,RunManager.Instance.DebugOnlyGetState()) ||
                !Stable(work.Service,save))throw new InvalidOperationException("Quick SL preparation interrupted.");
            work.Restored=RunState.FromSerializable(save);
            work.Save=save;
            work.Running=false;
            work.Until=Now+PrepareMs;
            Send(work,work.Peers[0],InPlaceReloadStep.Received);
        }
        catch(Exception e) { await Fail(work,e); Finish(work); }
    }

    private static async Task ExecuteGuest(Work work)
    {
        try { await Execute(work); }
        catch(Exception e) { await Fail(work,e); }
        finally { Finish(work); }
    }

    private static async Task Fail(Work work,Exception e)
    {
        Log.Warn("SpireLink in-place Quick SL did not complete: "+e.GetType().Name+" · "+e.Message);
        AbortPeers(work);
        var manager=RunManager.Instance;
        var state=manager.DebugOnlyGetState();
        if(!work.RecoveryStarted && work.Committed && work.Game is { } game && GodotObject.IsInstanceValid(game) &&
            ReferenceEquals(game,NGame.Instance) && (current is null || ReferenceEquals(current,work.Service)) &&
            (manager.NetService is null || ReferenceEquals(manager.NetService,work.Service)) &&
            (state is null || ReferenceEquals(state,work.Before) || ReferenceEquals(state,work.Restored)))
        {
            // Network detach may already have cleared current. The abandoned
            // scene is nonetheless ours. Never tear down another run/session.
            work.RecoveryStarted=true;
            CurtainStatus(work,"同步失败，正在返回主菜单…");
            try { await EnterRecoveryMenu(work,game); }
            catch(Exception recovery)
            {
                Log.Warn("SpireLink failed to leave interrupted Quick SL: "+recovery.GetType().Name);
                if(GodotObject.IsInstanceValid(game.Transition))game.Transition.Hide();
            }
            if(work.Service.IsConnected && !ReferenceEquals(RunManager.Instance?.NetService,work.Service))
            {
                try { work.Service.Disconnect(NetError.Quit); }
                catch(Exception disconnect)
                {
                    Log.Warn("SpireLink failed to close orphaned Quick SL transport: "+disconnect.GetType().Name);
                }
            }
        }
        ReleaseCurtain(work);
        if(current is not null && !ReferenceEquals(current,work.Service))return;
        Notify(work.Committed ? "原地读档未能同步完成，可从多人菜单继续原存档。"
                              : e is OperationCanceledException ? "队友未能确认存档。请等操作和保存结束后重试，或使用普通快速 SL。"
                              : "原地读档未开始：未能在时限内确认全队存档，当前对局未退出。");
    }

    private static Task EnterRecoveryMenu(Work work,NGame game)
    {
        work.MenuEntryPermit=true;
        try { return game.ReturnToMainMenu(); }
        finally { work.MenuEntryPermit=false; }
    }

    internal static void Tick()
    {
        if(active is { Running:false } w && (!Present(w) || Now>=w.Until)) Finish(w);
    }

    private static void Finish(Work work)
    {
        ReleaseCurtain(work);
        if(!ReferenceEquals(active,work))return;
        lastFinished=work.Token;
        active=null;
    }

    private static void Broadcast(Work work,InPlaceReloadStep step,int value=0,byte[]? bytes=null)
    {
        foreach(ulong id in work.Peers)Send(work,id,step,value,bytes);
    }
    private static void Send(Work work,ulong id,InPlaceReloadStep step,int value=0,byte[]? bytes=null)
    {
        if(work.Service.IsConnected)
            work.Service.SendMessage(new InPlaceReloadFrame { Ticket=work.Token, Step=step, OffsetOrSize=value, Bytes=bytes??[] },id);
    }

    private static void Notify(string text)=>LanConnectPopupUtil.ShowInfo(text);
}
