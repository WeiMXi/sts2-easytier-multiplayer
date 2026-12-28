using MegaCrit.Sts2.Core.Nodes.Combat;
using HarmonyLib;
using Godot;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game.PeerInput;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Flavor;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;

namespace Sts2LanConnect.Scripts;

// Optional visual guards are independent of the transport and reload patches.
internal static class NetworkViewGuards
{
    private static long nextNotice;
    private static AccessTools.FieldRef<NRemoteMouseCursorContainer, List<NRemoteMouseCursor>>? cursors;
    internal static int Install()
    {
        var harmony = new Harmony("sts2_lan_connect.network_views");
        int installed=0;
        void TryInstall(Func<System.Reflection.MethodInfo?> resolve, Func<HarmonyMethod> prefix, string label)
        {
            try
            {
                if (resolve() is { } method)
                {
                    harmony.Patch(method,prefix:prefix());
                    installed++;
                    return;
                }
            }
            catch (Exception) { }
            EasyTierDiagnostics.Trace($"game.view_guard_unavailable hook={label}");
        }
        TryInstall(() => AccessTools.DeclaredMethod(typeof(NMapDrawings),"HandleDrawingMessage",
            [typeof(MapDrawingMessage),typeof(ulong)]),
            () => new HarmonyMethod(typeof(NetworkViewGuards),nameof(AllowDrawing)),nameof(AllowDrawing));
        TryInstall(() =>
        {
            cursors = AccessTools.FieldRefAccess<NRemoteMouseCursorContainer, List<NRemoteMouseCursor>>("_cursors");
            return AccessTools.DeclaredMethod(typeof(NMultiplayerPlayerIntentHandler), "_Process", [typeof(double)]);
        }, () => new HarmonyMethod(typeof(NetworkViewGuards), nameof(AllowIntent)), nameof(AllowIntent));
        return installed;
    }


    internal static bool Orphan(bool drawing, DrawingMode current, DrawingMode? message, DrawingMode? line) =>
        !drawing && (line ?? message ?? current) == DrawingMode.None;

    // The native handler dereferences GetCursor(playerId) even after a peer leaves.
    // Check again each frame so a newly initialized cursor resumes without a reload.
    private static bool AllowIntent(Player? ____player, NRemoteTargetingIndicator? ____targetingIndicator)
    {
        if (____player is null || !Live(____targetingIndicator) || NGame.Instance is not { } game ||
            !GodotObject.IsInstanceValid(game) || game.RemoteCursorContainer is not { } container ||
            !Live(container) || cursors?.Invoke(container) is not { } list) return false;
        foreach (var cursor in list)
            if (cursor != null && cursor.PlayerId == ____player.NetId) return Live(cursor);
        return false;
    }

    private static bool Live(Node? node) => GodotObject.IsInstanceValid(node) &&
        !node!.IsQueuedForDeletion() && node.IsInsideTree();

    // Keep the original message intact for other handlers. Copy only on a bad stroke.
    internal static MapDrawingMessage Filter(MapDrawingMessage message, bool active, DrawingMode mode)
    {
        MapDrawingMessage? filtered = null;
        var events = message.Events;
        for (int i = 0; i < events.Count; ++i)
        {
            var item = events[i];
            bool begin = item.type == MapDrawingEventType.BeginLine;
            bool resume = item.type == MapDrawingEventType.ContinueLine && !active;
            if (begin || resume)
            {
                if (Orphan(false, mode, resume ? message.drawingMode : null, item.overrideDrawingMode))
                {
                    if (filtered == null)
                    {
                        filtered = new MapDrawingMessage { drawingMode = message.drawingMode };
                        for (int j = 0; j < i; ++j) filtered.TryAddEvent(events[j]);
                    }
                    continue;
                }
                if (resume) mode = message.drawingMode ?? mode;
                active = true;
            }
            else if (item.type != MapDrawingEventType.ContinueLine) active = false;
            filtered?.TryAddEvent(item);
        }
        return filtered ?? message;
    }

    private static bool AllowDrawing(NMapDrawings __instance, ref MapDrawingMessage __0, ulong __1)
    {
        try
        {
            var filtered = Filter(__0, __instance.IsDrawing(__1), __instance.GetDrawingMode(__1));
            if (ReferenceEquals(filtered, __0)) return true;
            __0 = filtered;
            long now = System.Environment.TickCount64;
            if (now >= nextNotice)
            {
                nextNotice = now + 2000;
                EasyTierDiagnostics.Trace("game.map.orphan_stroke");
            }
            return filtered.Events.Count != 0;
        }
        catch (Exception) { return true; }
    }
}
