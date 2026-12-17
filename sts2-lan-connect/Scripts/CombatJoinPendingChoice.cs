using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Actions;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2LanConnect.Scripts;

// This observes native choice control flow; never completes or cancels any
// native choice task and never fabricates a PlayerChoiceResult.
internal static class CombatJoinPendingChoice
{
    internal readonly record struct Key(ulong Seat, uint ActionId, uint ChoiceId)
    {
        internal bool Matches(ulong authenticatedSeat, uint actionId, uint choiceId) =>
            Seat != 0 && Seat == authenticatedSeat && ActionId == actionId && ChoiceId == choiceId;
    }

    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
    private static readonly FieldInfo? Choices = typeof(PlayerChoiceSynchronizer).GetField("_receivedChoices", Private);
    private static readonly Type? RowType = typeof(PlayerChoiceSynchronizer).GetNestedType("ReceivedChoice", BindingFlags.NonPublic);
    private static readonly FieldInfo? RowSeat = RowType?.GetField("senderId");
    private static readonly FieldInfo? RowId = RowType?.GetField("choiceId");
    private static readonly FieldInfo? RowSource = RowType?.GetField("completionSource");
    private static readonly MethodInfo? TryGetAction = typeof(ActionQueueSet).GetMethod("TryGetAction", Private);
    private const int MaxContexts = 16, MaxNativeRows = 64;
    private sealed class Journal
    {
        internal readonly Dictionary<GameActionPlayerChoiceContext, Context> Selectors = new();
        internal readonly Dictionary<Task<PlayerChoiceResult>, Wait> Waits = new();
        internal readonly Dictionary<ulong, Reservation> LocalReservations = new();
        internal bool Uncertain;
    }
    private sealed record Context(object Run, GameAction Action, ulong Owner);
    private sealed record Wait(GameActionPlayerChoiceContext Source, Context Context, Key Key, Task NativeTask);
    private sealed record Reservation(object Run, INetGameService Service, GameAction Action, uint Choice);
    private static readonly ConditionalWeakTable<PlayerChoiceSynchronizer, Journal> Tracked = new();
    private static bool installed;

    internal static bool Install()
    {
        if (installed) return true;
        var queued = TryGetAction?.GetParameters();
        if (Choices?.FieldType.GetGenericArguments() is not [var row] || row != RowType ||
            RowSeat?.FieldType != typeof(ulong) || RowId?.FieldType != typeof(uint) ||
            RowSource?.FieldType != typeof(TaskCompletionSource<NetPlayerChoiceResult>) ||
            queued is not { Length: 3 } || queued[0].ParameterType != typeof(uint) ||
            queued[1].ParameterType != typeof(GameAction).MakeByRefType()) return false;
        var enter = AccessTools.DeclaredMethod(typeof(GameActionPlayerChoiceContext), nameof(GameActionPlayerChoiceContext.SignalPlayerChoiceBegun),
            [typeof(Player), typeof(PlayerChoiceOptions)]);
        var leave = AccessTools.DeclaredMethod(typeof(GameActionPlayerChoiceContext), nameof(GameActionPlayerChoiceContext.SignalPlayerChoiceEnded), Type.EmptyTypes);
        var wait = AccessTools.DeclaredMethod(typeof(PlayerChoiceSynchronizer), nameof(PlayerChoiceSynchronizer.WaitForRemoteChoice), [typeof(Player), typeof(uint)]);
        var reserve = AccessTools.DeclaredMethod(typeof(PlayerChoiceSynchronizer), nameof(PlayerChoiceSynchronizer.ReserveChoiceId), [typeof(Player)]);
        var syncLocal = AccessTools.DeclaredMethod(typeof(PlayerChoiceSynchronizer), nameof(PlayerChoiceSynchronizer.SyncLocalChoice),
            [typeof(Player), typeof(uint), typeof(PlayerChoiceResult)]);
        if (enter is null || leave is null || wait?.ReturnType != typeof(Task<PlayerChoiceResult>) ||
            reserve?.ReturnType != typeof(uint) || syncLocal is null) return false;
        var hook = new Harmony("sts2_lan_connect.combat_rejoin.pending_choice");
        try
        {
            hook.Patch(enter, postfix: new HarmonyMethod(typeof(CombatJoinPendingChoice), nameof(SelectBegan)));
            hook.Patch(leave, prefix: new HarmonyMethod(typeof(CombatJoinPendingChoice), nameof(SelectEnded)));
            hook.Patch(wait, postfix: new HarmonyMethod(typeof(CombatJoinPendingChoice), nameof(NativeWaitStarted)));
            hook.Patch(reserve, postfix: new HarmonyMethod(typeof(CombatJoinPendingChoice), nameof(LocalChoiceReserved)));
            hook.Patch(syncLocal, prefix: new HarmonyMethod(typeof(CombatJoinPendingChoice), nameof(LocalChoicePublished)));
            installed = true;
        }
        catch (Exception ex)
        {
            hook.UnpatchAll("sts2_lan_connect.combat_rejoin.pending_choice");
            MegaCrit.Sts2.Core.Logging.Log.Warn("SpireLink pending-choice observation unavailable: " + ex.GetType().Name);
            return false;
        }
        return true;
    }

    private static void Prune(Journal j)
    {
        foreach (var item in j.Waits.ToArray())
            if (item.Key.IsCompleted) j.Waits.Remove(item.Key);
        foreach (var item in j.Selectors.ToArray())
            if (item.Value.Action.State is GameActionState.Canceled or GameActionState.Finished)
                j.Selectors.Remove(item.Key);
        foreach (var item in j.LocalReservations.ToArray())
            if (item.Value.Action.State is GameActionState.Canceled or GameActionState.Finished)
                j.LocalReservations.Remove(item.Key);
    }

    // Only an ordinary action whose choice is owned by the action owner is
    // supported. Hook/branching/cross-player selectors fail closed.
    private static void SelectBegan(GameActionPlayerChoiceContext __instance, Player __0, Task __result)
    {
        if (!installed || __result.Status != TaskStatus.RanToCompletion ||
            __instance.Action.OwnerId != __0.NetId) return;
        var manager = RunManager.Instance;
        if (manager.DebugOnlyGetState() is not { } run || manager.PlayerChoiceSynchronizer is not { } sync ||
            manager.NetService is not { } service ||
            service.Type != NetGameType.Host && (service.Type != NetGameType.Client || service.NetId != __0.NetId)) return;
        var journal = Tracked.GetOrCreateValue(sync);
        Prune(journal);
        if (journal.Selectors.Count >= MaxContexts && !journal.Selectors.ContainsKey(__instance))
        {
            journal.Uncertain = true;
            return;
        }
        journal.Selectors[__instance] = new Context(run, __instance.Action, __0.NetId);
    }

    private static void SelectEnded(GameActionPlayerChoiceContext __instance)
    {
        if (!installed || RunManager.Instance.PlayerChoiceSynchronizer is not { } sync ||
            !Tracked.TryGetValue(sync, out var j)) return;
        if (j.Selectors.Remove(__instance, out var context) &&
            j.LocalReservations.TryGetValue(context.Owner, out var local) && ReferenceEquals(local.Action, context.Action))
            j.LocalReservations.Remove(context.Owner);
        foreach (var item in j.Waits.ToArray())
            if (ReferenceEquals(item.Value.Source, __instance)) j.Waits.Remove(item.Key);
    }

    // Stock card selectors reserve before calling SignalPlayerChoiceBegun.
    // Capture that actual reservation against the native currently executing
    // action, then require a matching same-owner choice context before reveal.
    private static void LocalChoiceReserved(PlayerChoiceSynchronizer __instance, Player __0, uint __result)
    {
        if (!installed) return;
        var manager = RunManager.Instance;
        if (manager.DebugOnlyGetState() is not { } run ||
            manager.NetService is not { Type: NetGameType.Client, IsConnected: true } service || service.NetId != __0.NetId ||
            !ReferenceEquals(manager.PlayerChoiceSynchronizer, __instance) ||
            manager.ActionExecutor?.CurrentlyRunningAction is not { } action || action.OwnerId != __0.NetId ||
            action.Id is null || action.State is not (GameActionState.Executing or GameActionState.GatheringPlayerChoice))
            return;
        var j = Tracked.GetOrCreateValue(__instance);
        Prune(j);
        if (j.LocalReservations.Count >= MaxContexts && !j.LocalReservations.ContainsKey(__0.NetId))
        {
            j.Uncertain = true;
            return;
        }
        j.LocalReservations[__0.NetId] = new Reservation(run, service, action, __result);
    }

    private static void LocalChoicePublished(PlayerChoiceSynchronizer __instance, Player __0, uint __1)
    {
        if (!installed || !Tracked.TryGetValue(__instance, out var j) ||
            !j.LocalReservations.TryGetValue(__0.NetId, out var local) || local.Choice != __1) return;
        // Observation only: let the original native method send exactly what
        // the player selected; it can no longer be presented as unresolved.
        j.LocalReservations.Remove(__0.NetId);
    }

    internal static bool TryFindLocal(RunManager manager, Key expected, out GameAction? action)
    {
        action = null;
        if (!installed || manager.DebugOnlyGetState() is not { } run ||
            manager.NetService is not { Type: NetGameType.Client, IsConnected: true } service || service.NetId != expected.Seat ||
            manager.PlayerChoiceSynchronizer is not { } sync || manager.ActionQueueSet is not { } queue ||
            !Tracked.TryGetValue(sync, out var j) || j.Uncertain ||
            !j.LocalReservations.TryGetValue(expected.Seat, out var pending) ||
            !ReferenceEquals(pending.Run,run) || !ReferenceEquals(pending.Service,service) ||
            pending.Action.Id is not uint id || !expected.Matches(service.NetId,id,pending.Choice) ||
            pending.Action.State != GameActionState.GatheringPlayerChoice || !Queued(queue,id,pending.Action)) return false;
        Prune(j);
        var matches = j.Selectors.Values.Where(c => c.Owner==expected.Seat && ReferenceEquals(c.Run,run) &&
            ReferenceEquals(c.Action,pending.Action)).Take(2).Count();
        if (matches != 1) return false;
        action = pending.Action;
        return true;
    }

    private static void NativeWaitStarted(PlayerChoiceSynchronizer __instance, Player __0, uint __1, Task<PlayerChoiceResult> __result)
    {
        if (!installed || __result.IsCompleted || !Tracked.TryGetValue(__instance, out var j) || j.Uncertain) return;
        Prune(j);
        var matching = j.Selectors.Where(item => item.Value.Owner == __0.NetId &&
            item.Value.Action.State == GameActionState.GatheringPlayerChoice).Take(2).ToArray();
        if (matching.Length != 1 || matching[0].Value.Action.Id is not { } actionId ||
            !TryReadSingle(__instance, out ulong seat, out uint choice, out Task? native) ||
            seat != __0.NetId || choice != __1 || native is null) return;
        if (j.Waits.Count >= MaxContexts) { j.Uncertain = true; return; }
        j.Waits.TryAdd(__result, new Wait(matching[0].Key, matching[0].Value, new(seat, actionId, choice), native));
    }

    // Snapshot at most MaxNativeRows; a second unresolved wait, unknown
    // native shape, or over-limit history means exact restoration is unsafe.
    internal static bool TryReadSingle(PlayerChoiceSynchronizer sync, out ulong seat, out uint choice, out Task? task)
    {
        seat = 0; choice = 0; task = null;
        if (Choices?.GetValue(sync) is not IList list || list.Count > MaxNativeRows) return false;
        foreach (object? row in list)
        {
            if (row is null || RowSeat?.GetValue(row) is not ulong who ||
                RowId?.GetValue(row) is not uint id ||
                RowSource?.GetValue(row) is not TaskCompletionSource<NetPlayerChoiceResult> source) return false;
            if (source.Task.IsCompleted) continue;
            if (task is not null) { seat = 0; choice = 0; task = null; return false; }
            seat = who; choice = id; task = source.Task;
        }
        return seat != 0 && task is not null;
    }

    internal sealed class Gate
    {
        internal readonly Key Id;
        internal GameAction PendingAction => action;
        private readonly object run;
        private readonly INetGameService service;
        private readonly PlayerChoiceSynchronizer sync;
        private readonly ActionQueueSet queue;
        private readonly GameAction action;
        private readonly Task wait;
        private bool cancelled;

        internal Gate(Key id, object generation, INetGameService net, PlayerChoiceSynchronizer choices,
            ActionQueueSet actions, GameAction pendingAction, Task nativeWait)
        {
            Id=id; run=generation; service=net; sync=choices; queue=actions; action=pendingAction; wait=nativeWait;
        }

        internal void Cancel() => cancelled = true;

        internal bool StillWaiting(RunManager manager) =>
            !cancelled && ReferenceEquals(run, manager.DebugOnlyGetState()) &&
            ReferenceEquals(service, manager.NetService) && service.IsConnected &&
            ReferenceEquals(sync, manager.PlayerChoiceSynchronizer) && ReferenceEquals(queue, manager.ActionQueueSet) &&
            action.Id == Id.ActionId && action.State == GameActionState.GatheringPlayerChoice &&
            Queued(queue, Id.ActionId, action) &&
            TryReadSingle(sync, out ulong seat, out uint choice, out Task? actual) &&
            Id.Matches(seat, Id.ActionId, choice) && ReferenceEquals(actual, wait);

        // Guard for the native receive path. The caller verifies the ENet
        // connection/seat; no booleans sent by the guest establish authority.
        internal bool CanReceive(RunManager manager, ulong authenticatedSeat, uint choiceId) =>
            Id.Matches(authenticatedSeat, Id.ActionId, choiceId) && StillWaiting(manager);
    }

    private static bool Queued(ActionQueueSet queue, uint actionId, GameAction expected)
    {
        try
        {
            object?[] args = [actionId, null, null];
            return TryGetAction?.Invoke(queue, args) is true && ReferenceEquals(args[1], expected);
        }
        catch (Exception e) when (e is ArgumentException or TargetInvocationException) { return false; }
    }

    internal static bool TryCapture(RunManager manager, ulong missingSeat, out Gate? gate)
    {
        gate = null;
        if (!installed || manager.DebugOnlyGetState() is not { } run || manager.NetService is not { IsConnected: true } service ||
            manager.PlayerChoiceSynchronizer is not { } sync || manager.ActionQueueSet is not { } queue ||
            !Tracked.TryGetValue(sync, out var j) || j.Uncertain ||
            !TryReadSingle(sync, out ulong seat, out uint choice, out Task? task) || task is null || seat != missingSeat)
            return false;
        Prune(j);
        var matches = j.Waits.Values.Where(w => w.Key.Seat == seat && w.Key.ChoiceId == choice &&
            ReferenceEquals(w.Context.Run, run) && ReferenceEquals(w.NativeTask, task)).Take(2).ToArray();
        if (matches.Length != 1) return false;
        var m = matches[0];
        if (m.Context.Action.Id != m.Key.ActionId ||
            m.Context.Action.State != GameActionState.GatheringPlayerChoice ||
            !Queued(queue, m.Key.ActionId, m.Context.Action)) return false;
        gate = new Gate(m.Key, run, service, sync, queue, m.Context.Action, task);
        return true;
    }
}
