using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2LanConnect.Scripts;

// Experimental host-side adapter. Borrow the engine's native event journal,
// not its debug-only file dump or its offline replay network service.
internal static class CombatJoinHostJournal
{
    internal const int MaxEvents=1024, MaxChecksums=256, MaxReplayBytes=768*1024;
    private static readonly FieldInfo? CurrentReplay=AccessTools.Field(typeof(CombatReplayWriter),"_replay");
    private static readonly ConditionalWeakTable<CombatReplayWriter,OwnedJournal> Owned=new();
    private sealed class OwnedJournal { internal bool Overflow; }
    private static bool installed;

    internal static bool Install()
    {
        if(installed)return true;
        var setup=AccessTools.DeclaredMethod(typeof(RunManager),"InitializeShared");
        var record=AccessTools.DeclaredMethod(typeof(CombatReplayWriter),nameof(CombatReplayWriter.RecordInitialState));
        var dump=AccessTools.DeclaredMethod(typeof(CombatReplayWriter),nameof(CombatReplayWriter.WriteReplay));
        var recordGameAction=AccessTools.DeclaredMethod(typeof(CombatReplayWriter),"RecordGameAction");
        var recordActionResume=AccessTools.DeclaredMethod(typeof(CombatReplayWriter),"RecordActionResume");
        var recordPlayerChoice=AccessTools.DeclaredMethod(typeof(CombatReplayWriter),"RecordPlayerChoice");
        var recordChecksum=AccessTools.DeclaredMethod(typeof(CombatReplayWriter),"RecordChecksum");
        if(CurrentReplay is null || setup is null || record is null || dump is null ||
            recordGameAction is null || recordActionResume is null || recordPlayerChoice is null || recordChecksum is null)return false;
        const string key="sts2_lan_connect.combat_rejoin_journal";
        var h=new Harmony(key);
        try
        {
            var beforeObservation=new HarmonyMethod(typeof(CombatJoinHostJournal),nameof(BeforeObservation));
            var afterObservation=new HarmonyMethod(typeof(CombatJoinHostJournal),nameof(AfterObservation));
            h.Patch(setup,postfix:new HarmonyMethod(typeof(CombatJoinHostJournal),nameof(AfterInitializeShared)));
            h.Patch(record,prefix:new HarmonyMethod(typeof(CombatJoinHostJournal),nameof(BeforeNewJournal)),postfix:afterObservation);
            h.Patch(dump,prefix:new HarmonyMethod(typeof(CombatJoinHostJournal),nameof(BeforeDump)));
            h.Patch(recordGameAction,prefix:beforeObservation,postfix:afterObservation);
            h.Patch(recordActionResume,prefix:beforeObservation,postfix:afterObservation);
            h.Patch(recordPlayerChoice,prefix:beforeObservation,postfix:afterObservation);
            h.Patch(recordChecksum,prefix:beforeObservation,postfix:afterObservation);
            installed=true;
            return true;
        }
        catch(Exception ex)
        {
            h.UnpatchAll(key);
            Log.Warn("SpireLink combat rejoin journal unavailable: "+ex.GetType().Name);
            return false;
        }
    }

    private static void AfterInitializeShared(RunManager __instance)
    {
        if(__instance.NetService is NetHostGameService service &&
            EasyTierSession.GetRoomForService(service,true) is not null &&
            __instance.DebugOnlyGetState() is { GameMode:GameMode.Standard, IsCustomGame:false } &&
            __instance.CombatReplayWriter is { IsEnabled:false } writer)
        {
            Owned.GetValue(writer,_=>new());
            writer.IsEnabled=true;
        }
    }

    private static void BeforeNewJournal(CombatReplayWriter __instance)
    {
        if(!Owned.TryGetValue(__instance,out var own))return;
        own.Overflow=false;
        __instance.IsEnabled=true;
    }

    private static bool BeforeDump(CombatReplayWriter __instance)=>!Owned.TryGetValue(__instance,out _);

    private static bool BeforeObservation(CombatReplayWriter __instance)
    {
        if(!Owned.TryGetValue(__instance,out var own))return true;
        if(own.Overflow || CurrentReplay?.GetValue(__instance) is not CombatReplay replay)return false;
        if(WithinBounds(replay))return true;
        Invalidate(__instance,own);
        return false;
    }

    private static void AfterObservation(CombatReplayWriter __instance)
    {
        if(Owned.TryGetValue(__instance,out var own) &&
            CurrentReplay?.GetValue(__instance) is CombatReplay replay && !WithinBounds(replay))
            Invalidate(__instance,own);
    }

    private static void Invalidate(CombatReplayWriter writer,OwnedJournal own)
    {
        own.Overflow=true;
        // Do not disable IsEnabled: the game would then skip its next
        // RecordInitialState call and we'd never start another journal.
        writer.StopRecording();
    }

    internal static bool WithinBounds(CombatReplay replay) => replay.events.Count<MaxEvents &&
        replay.checksumData.Count<MaxChecksums && replay.serializableRun is { Players.Count:>=2 and <=16 };

    internal static bool HasContiguousChecksums(CombatReplay replay,uint fence)
    {
        if(fence<=replay.nextChecksumId || fence-replay.nextChecksumId!=replay.checksumData.Count)return false;
        uint expected=replay.nextChecksumId;
        foreach(var entry in replay.checksumData)
            if(entry.checksumData.id!=expected++)return false;
        return true;
    }

    internal static bool TryCursor(RunManager manager,out LiveRejoinNativeGuest.Cursor cursor)
    {
        cursor=default;
        if(manager.DebugOnlyGetState() is not { } state ||
            state.CurrentRoom?.Id is not int room || state.NextRoomId<=room ||
            manager.PlayerChoiceSynchronizer.ChoiceIds.Count>state.Players.Count)return false;
        var full=new uint[state.Players.Count];
        for(int i=0;i<manager.PlayerChoiceSynchronizer.ChoiceIds.Count;i++)
            full[i]=manager.PlayerChoiceSynchronizer.ChoiceIds[i];
        cursor=new(manager.ActionQueueSet.NextActionId,manager.ActionQueueSynchronizer.NextHookId,
            manager.ChecksumTracker.NextId,full,manager.MapSelectionSynchronizer.MapGenerationCount,room,state.NextRoomId);
        return cursor.CurrentRoomId>=0 && cursor.MapGeneration>0;
    }

    internal static byte[] StateDigest(RunManager manager,GameAction? action=null)
    {
        if(manager.DebugOnlyGetState() is not { } state)
            throw new InvalidOperationException("Combat run not available.");
        var snapshot=NetFullCombatState.FromRun(state,action)
            ?? throw new InvalidOperationException("Combat snapshot not available.");
        var w=new PacketWriter{WarnOnGrow=false};
        snapshot.Serialize(w);
        int used=(w.BitPosition+7)/8;
        if(used is <=0 or >MaxReplayBytes)throw new InvalidDataException("Combat snapshot too large.");
        return SHA256.HashData(w.Buffer.AsSpan(0,used));
    }

    // First playable fence is an ordinary player's turn with no outstanding
    // action, phase transition, choice, extra turn or readiness barrier.
    internal static bool IsQuietPlayerTurn(RunManager manager)
    {
        var c=CombatManager.Instance;
        return manager.IsInProgress && !manager.HasRunEnded && !manager.IsCleaningUp && !manager.IsChangingRooms &&
            manager.DebugOnlyGetState() is { CurrentRoomCount:1, CurrentRoom:CombatRoom { IsPreFinished:false } } run &&
            c.IsInProgress && !c.IsStarting && !c.IsPaused && !c.PlayerActionsDisabled && !c.IsEnemyTurnStarted &&
            !c.EndingPlayerTurnPhaseOne && !c.EndingPlayerTurnPhaseTwo && c.PlayersTakingExtraTurn.Count==0 &&
            c.DebugOnlyGetState() is { CurrentSide:CombatSide.Player } battle && ReferenceEquals(battle.RunState,run) &&
            !manager.ActionExecutor.IsRunning && manager.ActionQueueSet.IsEmpty &&
            battle.Players.All(p=>!c.IsPlayerReadyToEndTurn(p));
    }

    internal static bool IsPendingWindow(RunManager manager,CombatJoinPendingChoice.Gate gate)
    {
        var combat=CombatManager.Instance;
        return manager.IsInProgress && !manager.IsCleaningUp && !manager.IsChangingRooms && !manager.HasRunEnded &&
            manager.DebugOnlyGetState() is { CurrentRoomCount:1, CurrentRoom:CombatRoom { IsPreFinished:false } } state &&
            combat.IsInProgress && !combat.IsStarting && !combat.IsEnemyTurnStarted &&
            !combat.EndingPlayerTurnPhaseOne && !combat.EndingPlayerTurnPhaseTwo &&
            combat.DebugOnlyGetState() is { CurrentSide:CombatSide.Player } battle &&
            ReferenceEquals(state,battle.RunState) && gate.StillWaiting(manager);
    }

    internal static bool TryCapture(RunManager manager,out CombatJoinReplayEnvelope? envelope)
    {
        envelope=null;
        return IsQuietPlayerTurn(manager) && CaptureAt(manager,null,out envelope);
    }

    internal static bool TryCapturePending(RunManager manager,ulong seat,out CombatJoinReplayEnvelope? envelope,
        out CombatJoinPendingChoice.Gate? gate)
    {
        envelope=null; gate=null;
        if(!CombatJoinPendingChoice.TryCapture(manager,seat,out var captured) || captured is null ||
            !IsPendingWindow(manager,captured) || !CaptureAt(manager,captured,out envelope))return false;
        gate=captured;
        return true;
    }

    private static bool CaptureAt(RunManager manager,CombatJoinPendingChoice.Gate? pending,
        out CombatJoinReplayEnvelope? envelope)
    {
        envelope=null;
        if(!TryCursor(manager,out var cursor) ||
            CurrentReplay?.GetValue(manager.CombatReplayWriter) is not CombatReplay replay ||
            !WithinBounds(replay) || !HasContiguousChecksums(replay,cursor.NextChecksumId) ||
            manager.DebugOnlyGetState() is not { } state ||
            replay.serializableRun.CurrentActIndex!=state.CurrentActIndex ||
            !replay.serializableRun.VisitedMapCoords.SequenceEqual(state.VisitedMapCoords) ||
            !CombatJoinNativeReplay.ValidateEvents(replay,state.Players.Select(p=>p.NetId).ToHashSet()))return false;
        try
        {
            // Detached copy; the native journal would otherwise mutate on
            // the next action while its chunks are in flight.
            envelope=CombatJoinReplayEnvelope.Create(replay,cursor,StateDigest(manager,pending?.PendingAction))
                with { Pending=pending?.Id };
            return true;
        }
        catch(Exception ex)
        {
            Log.Warn("SpireLink could not capture the current battle replay: "+ex.GetType().Name);
            return false;
        }
    }
}
