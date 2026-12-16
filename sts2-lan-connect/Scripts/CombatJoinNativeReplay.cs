using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using HarmonyLib;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2LanConnect.Scripts;

// A returning peer reconstructs the battle using native game actions, not a
// serialized combat-object overwrite. The host remains authoritative. Only a
// fully reconciled guest may ask the host to activate the original seat.
internal static class CombatJoinNativeReplay
{
    private static readonly MethodInfo? setNextRoomId=AccessTools.PropertySetter(typeof(RunState),"NextRoomId");
    private static readonly MethodInfo? setMapGeneration=AccessTools.PropertySetter(typeof(MapSelectionSynchronizer),"MapGenerationCount");
    private static readonly MethodInfo? setChecksumId=AccessTools.PropertySetter(typeof(ChecksumTracker),"NextId");
    private static ENetClient? mutedTransport;
    private static bool installed;

    internal static bool Install()
    {
        if(installed)return true;
        if(setNextRoomId is null || setMapGeneration is null || setChecksumId is null)return false;
        var send=AccessTools.DeclaredMethod(typeof(ENetClient),nameof(ENetClient.SendMessageToHost),
            [typeof(byte[]),typeof(int),typeof(NetTransferMode),typeof(int)]);
        if(send is null)return false;
        try
        {
            new Harmony("sts2_lan_connect.combat_rejoin.replay").Patch(send,
                prefix:new HarmonyMethod(typeof(CombatJoinNativeReplay),nameof(BeforeReplaySend)));
            return installed=true;
        }
        catch(Exception ex)
        {
            MegaCrit.Sts2.Core.Logging.Log.Warn("SpireLink combat replay fence unavailable: "+ex.GetType().Name);
            return false;
        }
    }

    // An initializing/replaying guest must not transmit its historical game
    // requests. ENet's own ACK, ping, reliability and link teardown stay live.
    private static bool BeforeReplaySend(ENetClient __instance)=>!ReferenceEquals(__instance,mutedTransport);

    internal static bool ValidateEvents(CombatReplay replay,IReadOnlySet<ulong> seats)
    {
        if(replay.events is not { Count:<CombatJoinHostJournal.MaxEvents } ||
            replay.checksumData is not { Count:<CombatJoinHostJournal.MaxChecksums } ||
            replay.choiceIds is null || replay.rewardIds is null ||
            replay.choiceIds.Count>seats.Count || replay.rewardIds.Count>seats.Count)return false;
        var answered=new HashSet<(ulong,uint)>();
        var resumed=new HashSet<uint>();
        foreach(var e in replay.events)
        {
            if(e.eventType==CombatReplayEventType.ResumeAction)
            {
                if(e.actionId is not uint id || id<replay.nextActionId || !resumed.Add(id))return false;
                continue;
            }
            if(e.playerId is not ulong owner || !seats.Contains(owner))return false;
            if(e.eventType==CombatReplayEventType.GameAction && e.action is not null)continue;
            if(e.eventType==CombatReplayEventType.HookAction && e.hookId.HasValue && e.gameActionType.HasValue &&
                Enum.IsDefined(e.gameActionType.Value))continue;
            if(e.eventType==CombatReplayEventType.PlayerChoice && e.choiceId is uint choice && e.playerChoiceResult is {} result &&
                CombatJoinReplayChoices.Supports(result) && answered.Add((owner,choice)))continue;
            return false;
        }
        return true;
    }

    internal static Task Restore(INetClientGameService client,CombatReplay replay,
        LiveRejoinNativeGuest.Cursor target,byte[] targetDigest,Func<bool> stillAllowed) =>
        RestoreCore(client,replay,target,targetDigest,null,stillAllowed);

    // Not used by the normal quiet-turn restore; requires the original native
    // local hand chooser to exist and to belong to exactly the host's wait.
    // No selection is invented or submitted during this process.
    internal static Task RestorePending(INetClientGameService client,CombatReplay replay,
        LiveRejoinNativeGuest.Cursor target,byte[] targetDigest,CombatJoinPendingChoice.Key pending,Func<bool> stillAllowed) =>
        RestoreCore(client,replay,target,targetDigest,pending,stillAllowed);

    private static async Task RestoreCore(INetClientGameService client,CombatReplay replay,
        LiveRejoinNativeGuest.Cursor target,byte[] targetDigest,CombatJoinPendingChoice.Key? pending,Func<bool> stillAllowed)
    {
        if(!Install() || mutedTransport is not null || client is not NetClientGameService native ||
            native.NetClient is not ENetClient transport || !client.IsConnected || targetDigest.Length!=32)
            throw new InvalidOperationException("The native combat catch-up path is unavailable.");

        if(pending is {} pinned && (pinned.Seat!=client.NetId || pinned.ActionId>=target.NextActionId ||
            !CombatJoinPendingChoice.Install()))
            throw new InvalidOperationException("The exact original pending choice is unavailable.");
        var manager=RunManager.Instance;
        var game=NGame.Instance ?? throw new InvalidOperationException("No game scene is available for combat catch-up.");
        var saved=replay.serializableRun;
        if(manager.DebugOnlyGetState() is not null || saved?.Players is not { Count:>=2 and <=16 } ||
            saved.VisitedMapCoords is not { Count:>0 } || target.CurrentRoomId<0 ||
            target.CurrentRoomId==int.MaxValue || target.NextRoomId!=target.CurrentRoomId+1 ||
            target.MapGeneration<1 || target.ChoiceIds?.Length!=saved.Players.Count ||
            target.NextActionId<replay.nextActionId || target.NextHookId<replay.nextHookId ||
            target.NextChecksumId<replay.nextChecksumId)
            throw new InvalidOperationException("The battle snapshot cannot be loaded safely.");
        var seats=saved.Players.Select(p=>p.NetId).ToHashSet();
        if(seats.Count!=saved.Players.Count || native.HostNetId==client.NetId ||
            !seats.Contains(native.HostNetId) || !seats.Contains(client.NetId) || !ValidateEvents(replay,seats))
            throw new InvalidOperationException("The battle snapshot does not match the original seats or supported actions.");

        var checksums=new Dictionary<uint,uint>(replay.checksumData.Count);
        foreach(var check in replay.checksumData)
        {
            uint id=check.checksumData.id;
            if(id<replay.nextChecksumId || id>=target.NextChecksumId || !checksums.TryAdd(id,check.checksumData.checksum))
                throw new InvalidOperationException("The battle journal has an invalid checksum timeline.");
        }

        long expires=Stopwatch.GetTimestamp()+25*Stopwatch.Frequency;
        var state=RunState.FromSerializable(saved);
        var lobby=new LoadRunLobby(client,new ReplayLobby(),saved);
        ChecksumTracker? tracker=null;
        CombatStateSynchronizer? combatSync=null;
        CombatJoinReplayChoices? historical=null;
        bool mismatch=false;
        int observedChecksums=0;
        void ObserveChecksum(NetChecksumData actual,string _,NetFullCombatState __)
        {
            if(!checksums.TryGetValue(actual.id,out var expected) || actual.checksum!=expected)
                mismatch=true;
            observedChecksums++;
        }

        void AssertActive()
        {
            if(mismatch)throw new InvalidOperationException("Combat catch-up disagreed with the host's native checksum timeline.");
            if(!stillAllowed() || !client.IsConnected || Stopwatch.GetTimestamp()>=expires)
                throw new OperationCanceledException("The original combat checkpoint expired.");
        }

        bool ExactChoiceWaiting(ulong seat,uint choice) =>
            CombatJoinPendingChoice.TryReadSingle(manager.PlayerChoiceSynchronizer,out ulong owner,out uint id,out _) &&
            owner==seat && id==choice;

        async Task Wait(Func<bool> done)
        {
            while(true)
            {
                AssertActive();
                if(done())return;
                await Task.Delay(12);
            }
        }

        mutedTransport=transport;
        try
        {
            AssertActive();
            foreach(var player in saved.Players)
                lobby.Players.Add(new LoadRunLobbyPlayer { id=player.NetId,isModded=true });
            await manager.SetUpSavedMultiplayer(state,lobby);
            AssertActive();

            combatSync=manager.CombatStateSynchronizer;
            combatSync.IsDisabled=true;
            if(replay.events.Any(e=>e.eventType==CombatReplayEventType.PlayerChoice))
                historical=new CombatJoinReplayChoices(manager,client,replay);
            game.RemoteCursorContainer.Initialize(lobby.InputSynchronizer,lobby.PlayerIds);
            game.ReactionContainer.InitializeNetworking(client);

            // Match the stock debug replay sequence: mount the run, generate
            // its map, THEN restore the initial event counters before entering
            // the encounter. Loading tasks must drain even on disconnect.
            await PreloadManager.LoadRunAssets(state.Players.Select(p=>p.Character));
            AssertActive();
            await PreloadManager.LoadActAssets(state.Act);
            AssertActive();
            game.RootSceneContainer.SetCurrentScene(NRun.Create(manager.Launch()));
            await manager.GenerateMap();
            AssertActive();

            tracker=manager.ChecksumTracker;
            setChecksumId!.Invoke(tracker,[replay.nextChecksumId]);
            tracker.ChecksumGenerated+=ObserveChecksum;
            manager.ActionQueueSet.FastForwardNextActionId(replay.nextActionId);
            manager.ActionQueueSynchronizer.FastForwardHookId(replay.nextHookId);
            manager.PlayerChoiceSynchronizer.FastForwardChoiceIds(replay.choiceIds.ToList());
            manager.RewardsSetSynchronizer.FastForwardRewardIds(replay.rewardIds.ToList());
            setNextRoomId!.Invoke(state,[target.CurrentRoomId]);
            setMapGeneration!.Invoke(manager.MapSelectionSynchronizer,[target.MapGeneration]);
            var previous=saved.PreFinishedRoom is {} roomSnapshot ? AbstractRoom.FromSerializable(roomSnapshot,state) : null;
            await manager.LoadIntoLatestMapCoord(previous);
            AssertActive();
            if(manager.MapDrawingsToLoad is {} drawings && NRun.Instance is {} view)
            {
                view.GlobalUi.MapScreen.Drawings.LoadDrawings(drawings);
                manager.MapDrawingsToLoad=null;
            }
            if(state.CurrentRoomCount!=1 || state.CurrentRoom is not CombatRoom { IsPreFinished:false } room ||
                room.Id!=target.CurrentRoomId || state.NextRoomId!=target.NextRoomId)
                throw new InvalidOperationException("The battle restored at a different native location.");

            var combat=CombatManager.Instance;
            await Wait(()=>combat.IsInProgress && !manager.ActionExecutor.IsPaused);
            foreach(var e in replay.events)
            {
                AssertActive();
                if(e.eventType==CombatReplayEventType.ResumeAction)
                {
                    manager.ActionQueueSet.ResumeActionWithoutSynchronizing(e.actionId!.Value);
                    await Task.Yield();
                    continue;
                }
                var player=state.GetPlayer(e.playerId!.Value) ??
                    throw new InvalidOperationException("A replay event belongs to an unknown seat.");
                switch(e.eventType)
                {
                    case CombatReplayEventType.GameAction:
                        await Wait(()=>!combat.EndingPlayerTurnPhaseOne && !combat.EndingPlayerTurnPhaseTwo);
                        var action=e.action!.ToGameAction(player);
                        if(action.ActionType is GameActionType.None or GameActionType.NonCombat)
                            throw new InvalidOperationException("The replay cannot execute an action outside the battle.");
                        if(action.ActionType==GameActionType.CombatPlayPhaseOnly)
                            await Wait(()=>combat.DebugOnlyGetState()?.CurrentSide==CombatSide.Player && !combat.PlayerActionsDisabled);
                        manager.ActionQueueSet.EnqueueWithoutSynchronizing(action);
                        // The native debug player drains these transaction
                        // boundaries before feeding the next recorded event.
                        if(action is EndPlayerTurnAction or ReadyToBeginEnemyTurnAction)
                        {
                            var drained=manager.ActionExecutor.FinishedExecutingActions();
                            await Wait(()=>drained.IsCompleted);
                            await drained;
                        }
                        break;
                    case CombatReplayEventType.HookAction:
                        var hook=manager.ActionQueueSynchronizer.GetHookActionForId(e.hookId!.Value,player.NetId,e.gameActionType!.Value);
                        manager.ActionQueueSet.EnqueueWithoutSynchronizing(hook);
                        break;
                    case CombatReplayEventType.PlayerChoice:
                        uint choice=e.choiceId!.Value;
                        if(player.NetId==client.NetId)
                        {
                            if(historical is null)throw new InvalidOperationException("Missing authentic historical choice.");
                            await Wait(()=>historical.IsRouted(choice) && ExactChoiceWaiting(player.NetId,choice));
                            manager.PlayerChoiceSynchronizer.ReceiveReplayChoice(player,choice,e.playerChoiceResult!.Value);
                            if(!historical.MarkRead(choice))throw new InvalidOperationException("Historical choice reused.");
                        }
                        else
                        {
                            await Wait(()=>ExactChoiceWaiting(player.NetId,choice));
                            manager.PlayerChoiceSynchronizer.ReceiveReplayChoice(player,choice,e.playerChoiceResult!.Value);
                        }
                        break;
                    default:
                        throw new InvalidOperationException("The battle journal contains an unsupported historical choice.");
                }
                // Without prompt-bearing actions, each authoritative enqueue
                // should settle before the next independent event is restored.
                // Hook actions may depend on an already-running setup phase.
                await Task.Yield();
            }

            GameAction? pendingAction=null;
            if(pending is {} waitingFor)
            {
                // Restrict the experimental local handover to stock hand
                // selectors. Other overlay or branching selectors fail closed.
                await Wait(()=>NPlayerHand.Instance is { IsInCardSelection:true } hand && hand.IsVisibleInTree() &&
                    CombatJoinPendingChoice.TryFindLocal(manager,waitingFor,out pendingAction));
            }
            else await Wait(()=>CombatJoinHostJournal.IsQuietPlayerTurn(manager));
            AssertActive();
            if(historical is {AllRead:false} || observedChecksums!=checksums.Count ||
                !CombatJoinHostJournal.TryCursor(manager,out var restored) ||
                restored.NextActionId!=target.NextActionId || restored.NextHookId!=target.NextHookId ||
                restored.NextChecksumId!=target.NextChecksumId || restored.CurrentRoomId!=target.CurrentRoomId ||
                restored.NextRoomId!=target.NextRoomId || restored.MapGeneration!=target.MapGeneration ||
                !restored.ChoiceIds.SequenceEqual(target.ChoiceIds!) ||
                !CryptographicOperations.FixedTimeEquals(CombatJoinHostJournal.StateDigest(manager,pendingAction),targetDigest))
                throw new InvalidOperationException("Combat catch-up did not produce the authoritative checkpoint.");

            // Preserve the same native client instance and all native listeners.
            // The caller fences UI until the host commits the returning seat.
        }
        finally
        {
            historical?.Dispose();
            if(tracker is not null)tracker.ChecksumGenerated-=ObserveChecksum;
            if(combatSync is not null)combatSync.IsDisabled=false;
            try { lobby.CleanUp(false,NetError.Quit); }
            finally { mutedTransport=null; }
        }
    }

    private sealed class ReplayLobby : ILoadRunLobbyListener
    {
        public void PlayerConnected(LoadRunLobbyPlayer player) { }
        public void RemotePlayerDisconnected(ulong playerId) { }
        public Task<bool> ShouldAllowRunToBegin()=>Task.FromResult(false);
        public void BeginRun() { }
        public void PlayerReadyChanged(ulong playerId) { }
        public void LocalPlayerDisconnected(NetErrorInfo info) { }
    }
}
