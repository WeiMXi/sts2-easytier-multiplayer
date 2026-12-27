using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace Sts2LanConnect.Scripts;

// Only restores the returning client's base-game state at a quiescent route
// map. The original host and the other clients keep their active RunManager.
internal static class LiveRejoinNativeGuest
{
    internal readonly record struct Cursor(uint NextActionId,uint NextHookId,uint NextChecksumId,
        uint[] ChoiceIds,int MapGeneration,int CurrentRoomId,int NextRoomId);

    private static readonly MethodInfo? setNextRoomId=AccessTools.PropertySetter(typeof(RunState),"NextRoomId");
    private static readonly MethodInfo? setMapGeneration=AccessTools.PropertySetter(typeof(MapSelectionSynchronizer),"MapGenerationCount");
    private static readonly MethodInfo? setChecksumId=AccessTools.PropertySetter(typeof(ChecksumTracker),"NextId");
    private static readonly MethodInfo? updateLocation=AccessTools.DeclaredMethod(typeof(RunManager),"AfterMapLocationChanged");
    private static bool NativeApiReady=>setNextRoomId is not null && setMapGeneration is not null &&
        setChecksumId is not null && updateLocation is not null;

    // Caller must separately hold/check the route-map input and network barrier,
    // including an idle queue, no votes and exactly one missing member.
    internal static bool TryCapture(RunManager manager,out SerializableRun save,out Cursor cursor)
    {
        save=null!;
        cursor=default;
        if(!TryReadCursor(manager,out var position))return false;
        // Null deliberately: native loading of PreFinishedRoom, or even of the
        // latest coordinate with no PreFinishedRoom, may reopen a finished room.
        var snapshot=manager.ToSave(null);
        if(!CanRestore(snapshot,position))return false;
        save=snapshot;
        cursor=position;
        return true;
    }

    internal static bool TryCaptureForSpectator(RunManager manager,out SerializableRun save,out Cursor cursor)
    {
        save=null!;
        cursor=default;
        if(!TryReadCursorCore(manager,requireSingleMissingSeat:false,out var position))return false;
        var snapshot=manager.ToSave(null);
        if(!CanRestore(snapshot,position))return false;
        save=snapshot;
        cursor=position;
        return true;
    }

    internal static bool TryReadSpectatorCursor(RunManager manager,out Cursor cursor) =>
        TryReadCursorCore(manager,requireSingleMissingSeat:false,out cursor);

    internal static bool TryReadCursor(RunManager manager,out Cursor cursor) =>
        TryReadCursorCore(manager,requireSingleMissingSeat:true,out cursor);

    private static bool TryReadCursorCore(RunManager manager,bool requireSingleMissingSeat,out Cursor cursor)
    {
        cursor=default;
        if(!NativeApiReady || !manager.IsInProgress || manager.HasRunEnded || manager.IsChangingRooms ||
            manager.IsCleaningUp || manager.NetService is not NetHostGameService { IsConnected:true } ||
            manager.DebugOnlyGetState() is not { CurrentRoomCount:1 } state ||
            state.CurrentRoom is not (MapRoom or CombatRoom { IsPreFinished:true }) ||
            state.CurrentRoom.Id is not int currentRoomId)
            return false;
        var lobby=manager.RunLobby;
        if(lobby is null ||
            (requireSingleMissingSeat ? state.Players.Count!=lobby.Players.Count+1 : lobby.Players.Count>state.Players.Count) ||
            lobby.Players.Select(p=>p.id).Distinct().Count()!=lobby.Players.Count ||
            lobby.Players.Any(p=>!state.Players.Any(x=>x.NetId==p.id)))
            return false;
        // Native choice counters are sparse by suffix. A never-used slot
        // has counter zero even when the backing list has no entry for it.
        var choiceCounters=manager.PlayerChoiceSynchronizer.ChoiceIds;
        if(choiceCounters.Count>state.Players.Count)return false;
        var choiceIds=new uint[state.Players.Count];
        for(int i=0;i<choiceCounters.Count;i++)choiceIds[i]=choiceCounters[i];
        cursor=new Cursor(manager.ActionQueueSet.NextActionId,manager.ActionQueueSynchronizer.NextHookId,
            manager.ChecksumTracker.NextId,choiceIds,
            manager.MapSelectionSynchronizer.MapGenerationCount,currentRoomId,state.NextRoomId);
        return cursor.MapGeneration>0 && cursor.CurrentRoomId>=0 && cursor.NextRoomId>cursor.CurrentRoomId;
    }

    internal static bool CanRestore(SerializableRun save,Cursor cursor)
    {
        return NativeApiReady && save.PreFinishedRoom is null &&
            save.Players is { Count:>=2 and <=16 } && save.Players.Select(p=>p.NetId).Distinct().Count()==save.Players.Count &&
            cursor.ChoiceIds?.Length==save.Players.Count && cursor.CurrentRoomId>=0 &&
            cursor.NextRoomId>cursor.CurrentRoomId && cursor.MapGeneration>0 &&
            save.CurrentActIndex>=0 && save.Acts is {} acts && save.CurrentActIndex<acts.Count &&
            acts[save.CurrentActIndex].SavedMap is not null;
    }

    internal static Task Restore(INetClientGameService client,SerializableRun save,Cursor cursor,LiveRejoinLoad load) =>
        RestoreCore(client,save,cursor,spectatorWatchedSeat:null,load);

    internal static Task RestoreForSpectator(INetClientGameService client,SerializableRun save,Cursor cursor,ulong watchedSeat) =>
        RestoreCore(client,save,cursor,spectatorWatchedSeat:watchedSeat,load:null);

    private static async Task RestoreCore(INetClientGameService client,SerializableRun save,Cursor cursor,
        ulong? spectatorWatchedSeat,LiveRejoinLoad? load)
    {
        var game=NGame.Instance ?? throw new InvalidOperationException("No game scene is available for live rejoin.");
        var manager=RunManager.Instance;

        Task WaitFor(Task step) => load?.WaitAsync(step) ?? step;
        void EnsureConnected(RunState? expected = null)
        {
            load?.Check();
            if(!client.IsConnected || (load is not null && expected is not null &&
                (!ReferenceEquals(manager.NetService,client) ||
                 !ReferenceEquals(manager.DebugOnlyGetState(),expected) || manager.IsCleaningUp)))
                throw new OperationCanceledException("The live rejoin connection or run changed during load.");
        }

        ulong expectedLocalSeat = spectatorWatchedSeat ?? client.NetId;
        if(!CanRestore(save,cursor) || manager.DebugOnlyGetState() is not null ||
            client is not NetClientGameService native || native.HostNetId==client.NetId ||
            !save.Players.Any(p=>p.NetId==native.HostNetId) || !save.Players.Any(p=>p.NetId==expectedLocalSeat))
            throw new InvalidOperationException("This snapshot cannot be restored onto this client.");
        EnsureConnected();

        var state=RunState.FromSerializable(save);
        var lobby=new LoadRunLobby(client,new PassiveLoadListener(),save);
        try
        {
            // v1's host gate permits only one missing seat: us. All saved
            // players therefore belong in the active roster after commit.
            foreach(var player in save.Players)
                lobby.Players.Add(new LoadRunLobbyPlayer { id=player.NetId,isModded=true });
            await WaitFor(manager.SetUpSavedMultiplayer(state,lobby));
            EnsureConnected(state);
            manager.ActionQueueSet.FastForwardNextActionId(cursor.NextActionId);
            manager.ActionQueueSynchronizer.FastForwardHookId(cursor.NextHookId);
            manager.PlayerChoiceSynchronizer.FastForwardChoiceIds(cursor.ChoiceIds.ToList());
            setChecksumId!.Invoke(manager.ChecksumTracker,[cursor.NextChecksumId]);

            await WaitFor(PreloadManager.LoadRunAssets(state.Players.Select(p=>p.Character)));
            EnsureConnected(state);
            await WaitFor(PreloadManager.LoadActAssets(state.Act));
            EnsureConnected(state);

            game.RemoteCursorContainer.Initialize(lobby.InputSynchronizer,lobby.PlayerIds);
            game.ReactionContainer.InitializeNetworking(lobby.NetService);
            game.RootSceneContainer.SetCurrentScene(NRun.Create(manager.Launch()));

            await WaitFor(manager.GenerateMap());
            EnsureConnected(state);
            setMapGeneration!.Invoke(manager.MapSelectionSynchronizer,[cursor.MapGeneration]);
            // A presentation-only map room stands in for the old, completed
            // combat room. Preserve the native live room ID without executing
            // the completed encounter's entry hooks/rewards or revisiting it.
            var mapRoom=new MapRoom();
            setNextRoomId!.Invoke(state,[cursor.CurrentRoomId]);
            state.PushRoom(mapRoom);
            await WaitFor(mapRoom.Enter(state,false));
            EnsureConnected(state);
            setNextRoomId.Invoke(state,[cursor.NextRoomId]);
            if(mapRoom.Id!=cursor.CurrentRoomId)
                throw new InvalidOperationException("The rebuilt room has the wrong live route epoch.");

            updateLocation!.Invoke(manager,null);
            var view=NRun.Instance ?? throw new InvalidOperationException("The rebuilt run scene was not mounted.");
            var map=view.GlobalUi.MapScreen;
            if(manager.MapDrawingsToLoad is {} drawings)
            {
                map.Drawings.LoadDrawings(drawings);
                manager.MapDrawingsToLoad=null;
            }
            // The caller's input fence remains active until the host confirms.
            manager.ActionExecutor.Unpause();
            map.SetTravelEnabled(true);
            map.Open(false);
        }
        finally
        {
            // The native non-disconnecting cleanup retains the new live input
            // synchronizer. It only detaches the temporary load lobby's hooks.
            lobby.CleanUp(false,NetError.Quit);
        }
    }

    private sealed class PassiveLoadListener : ILoadRunLobbyListener
    {
        public void PlayerConnected(LoadRunLobbyPlayer player) { }
        public void RemotePlayerDisconnected(ulong playerId) { }
        public Task<bool> ShouldAllowRunToBegin()=>Task.FromResult(false);
        public void BeginRun() { }
        public void PlayerReadyChanged(ulong playerId) { }
        public void LocalPlayerDisconnected(NetErrorInfo info) { }
    }
}
