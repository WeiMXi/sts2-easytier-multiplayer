using HarmonyLib;
using System.Runtime.CompilerServices;
using MegaCrit.Sts2.Core.Multiplayer.Game.PeerInput;
using Godot;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace Sts2LanConnect.Scripts;

// No proxy assembly and no suppression outside the exact, synchronous cleanup
// for a validated operation. Real timeouts, kicks and normal quits remain native.
internal static class InPlaceNativeReload
{
    [ThreadStatic] private static INetGameService? protectedConnection;
    [ThreadStatic] private static bool intercepted;
    private static bool installed;
    private static readonly ConditionalWeakTable<PeerInputSynchronizer, object> RetiredInput=new();
    internal static bool Available=>installed;

    internal static void Install()
    {
        if(installed)return;
        var host=AccessTools.DeclaredMethod(typeof(NetHostGameService),nameof(INetGameService.Disconnect),[typeof(NetError),typeof(bool)]);
        var guest=AccessTools.DeclaredMethod(typeof(NetClientGameService),nameof(INetGameService.Disconnect),[typeof(NetError),typeof(bool)]);
        var menu=AccessTools.DeclaredMethod(typeof(NGame),nameof(NGame.ReturnToMainMenu),Type.EmptyTypes);
        if(host is null || guest is null || menu is null)return;
        var h=new Harmony("sts2_lan_connect.quicksl.preserve_connection");
        try
        {
            var prefix=new HarmonyMethod(typeof(InPlaceNativeReload),nameof(DisconnectPrefix));
            h.Patch(host,prefix:prefix); h.Patch(guest,prefix:prefix);
            h.Patch(menu,prefix:new HarmonyMethod(typeof(InPlaceNativeReload),nameof(ReturnPrefix)) { priority=Priority.First });
            if(AccessTools.DeclaredMethod(typeof(PeerInputSynchronizer),"SendSyncMessage",Type.EmptyTypes) is { } send)
                h.Patch(send,prefix:new HarmonyMethod(typeof(InPlaceNativeReload),nameof(RejectRetiredInput)));
            installed=true;
        }
        catch(Exception ex)
        {
            h.UnpatchAll("sts2_lan_connect.quicksl.preserve_connection");
            MegaCrit.Sts2.Core.Logging.Log.Warn("SpireLink in-place Quick SL hook is unavailable: "+ex.GetType().Name);
        }
    }
    private static bool DisconnectPrefix(object __instance,NetError __0)
    {
        if(__0!=NetError.Quit || !ReferenceEquals(__instance,protectedConnection) ||
            !RunManager.Instance.IsCleaningUp || intercepted) return true;
        intercepted=true;
        return false;
    }

    private static bool ReturnPrefix(NGame __instance,ref Task __result)
    {
        if(!InPlaceReloadSession.DeferNativeMenuExit(__instance) && !LiveRejoinSession.DeferNativeMenuExit(__instance))return true;
        __result=Task.CompletedTask;
        return false;
    }

    private static bool RejectRetiredInput(PeerInputSynchronizer __instance)=>!RetiredInput.TryGetValue(__instance,out _);

    internal static LoadRunLobby ResetRun(RunManager manager,INetGameService connection,SerializableRun save)
    {
        if(!Available || !ReferenceEquals(manager.NetService,connection) || !connection.IsConnected ||
            manager.IsCleaningUp || manager.IsChangingRooms || manager.ActionExecutor.IsRunning)
            throw new InvalidOperationException("Quick SL reached an unsafe scene boundary.");

        // Native cleanup handles action/reward/rest/site/shop/lobby handlers in
        // this beta. These four lifetime-bound handlers otherwise survive when
        // the native network service stays alive.
        manager.ActionExecutor.Cancel();
        manager.CombatStateSynchronizer?.Dispose();
        manager.EventSynchronizer?.Dispose();
        manager.OneOffSynchronizer?.Dispose();
        if(manager.InputSynchronizer is { } oldInput)
        {
            RetiredInput.GetValue(oldInput,_=>new object());
            oldInput.Dispose();
        }

        if(protectedConnection is not null)throw new InvalidOperationException("A network cleanup is already scoped.");
        protectedConnection=connection;
        intercepted=false;
        try
        {
            manager.CleanUp(false);
            if(!intercepted || !connection.IsConnected || manager.DebugOnlyGetState() is not null)
                throw new InvalidOperationException("Native cleanup did not preserve the active connection.");
        }
        finally { protectedConnection=null; intercepted=false; }

        var lobby=new LoadRunLobby(connection,new PassiveLoadListener(),save);
        // The authoritative snapshot was checked against the complete connected
        // roster. Populate the ordinary lobby objects without a second join.
        foreach(var player in save.Players)
            lobby.Players.Add(new LoadRunLobbyPlayer { id=player.NetId, isModded=true, isReady=false });
        return lobby;
    }

    internal static async Task RestoreScene(NGame game,RunManager manager,RunState state,LoadRunLobby lobby,Func<bool> canLoad)
    {
        game.RemoteCursorContainer.Initialize(lobby.InputSynchronizer,lobby.PlayerIds);
        game.ReactionContainer.InitializeNetworking(lobby.NetService);
        await manager.SetUpSavedMultiplayer(state,lobby);
        if(!canLoad())throw new OperationCanceledException("Quick SL ended before scene loading.");
        await game.LoadRun(state,lobby.Run.PreFinishedRoom);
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
