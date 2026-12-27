using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace Sts2LanConnect.Scripts;

internal static class CombatSyncRecovery
{
    private const string PatchId = "sts2_lan_connect.combat_sync";
    private static readonly FieldInfo? Completion =
        AccessTools.DeclaredField(typeof(CombatStateSynchronizer), "_syncCompletionSource");
    private static readonly FieldInfo? Data =
        AccessTools.DeclaredField(typeof(CombatStateSynchronizer), "_syncData");
    private static bool _installed;
    private static CombatSyncWait? _wait;
    private static INetGameService? _service;
    private static CanvasLayer? _layer;
    private static Label? _status;
    private static Button? _action;
    private static ulong? _offered;
    private static bool _reported;

    internal static void Install()
    {
        if (_installed) return;
        var harmony = new Harmony(PatchId);
        try
        {
            var host = AccessTools.DeclaredMethod(typeof(LoadRunLobby), "OnDisconnectedFromClientAsHost",
                [typeof(ulong), typeof(NetErrorInfo)]) ?? throw new MissingMethodException();
            var client = AccessTools.DeclaredMethod(typeof(LoadRunLobby), "HandlePlayerLeftMessage",
                [typeof(PlayerLeftMessage), typeof(ulong)]) ?? throw new MissingMethodException();
            var prefix = new HarmonyMethod(typeof(CombatSyncRecovery), nameof(StillLoadingLobby));
            harmony.Patch(host, prefix: prefix);
            harmony.Patch(client, prefix: prefix);
            _installed = true;
        }
        catch (Exception ex)
        {
            harmony.UnpatchAll(PatchId);
            Log.Warn($"SpireLink load lobby handoff unavailable: {ex.GetType().Name}");
        }
    }

    // During saved-run loading both lobbies are subscribed until LoadRun returns.
    // Once RunLobby owns this connection it must be the sole departure handler.
    // The old host listener also broadcasts PlayerLeft and can throw updating a
    // freed MegaLabel before RunLobby gets the disconnect and checks combat sync.
    private static bool StillLoadingLobby(LoadRunLobby __instance) =>
        RunManager.Instance is not { IsInProgress: true, IsCleaningUp: false, RunLobby: not null } manager ||
        !ReferenceEquals(manager.NetService, __instance.NetService);

    internal static bool WaitingForCombat(INetGameService service) =>
        ReferenceEquals(_service, service) && _wait?.Visible(System.Environment.TickCount64) == true;

    internal static void Tick()
    {
        try { Refresh(System.Environment.TickCount64, false); }
        catch (Exception ex)
        {
            Clear();
            if (!_reported) Log.Warn($"SpireLink combat wait overlay unavailable: {ex.GetType().Name}");
            _reported = true;
        }
    }

    private static void Refresh(long now, bool clicked)
    {
        if (RunManager.Instance is not { IsInProgress: true, IsCleaningUp: false, RunLobby: { } lobby,
                CombatStateSynchronizer: { IsDisabled: false } sync, NetService: { IsConnected: true } service }
            || service is not (NetHostGameService or NetClientGameService) || SpectatorSession.IsBusy
            || Completion?.GetValue(sync) is not TaskCompletionSource { Task.IsCompleted: false } source
            || Data?.GetValue(sync) is not Dictionary<ulong, SerializablePlayer> received)
        {
            Clear();
            return;
        }

        if (_wait is null || !ReferenceEquals(_wait.Barrier, source.Task) || !ReferenceEquals(_service, service))
        {
            Clear();
            _service = service;
            bool recoveryGrace = service is NetHostGameService &&
                EasyTierSession.GetRecoveryEndpointForService(service)?.RecoveryGrace == true;
            _wait = new CombatSyncWait(source.Task, now, recoveryGrace);
        }
        var wait = _wait;
        bool changed = wait.Observe(now, lobby.PlayerIds, received.ContainsKey);
        if (!wait.Visible(now)) return;
        if (!GodotObject.IsInstanceValid(_layer))
        {
            if (Engine.GetMainLoop() is not SceneTree tree) return;
            Build(tree);
            changed = true;
        }
        if (changed)
            EasyTierDiagnostics.Boundary($"game.combat.wait players={wait.Total} missing={wait.Missing.Length}");

        bool host = service is NetHostGameService;
        ulong? target = wait.Target(now, service.NetId, host);
        if (service is NetHostGameService server && target is ulong peer &&
            (SpectatorSession.IsHostSpectator(peer) ||
             !server.ConnectedPeers.Any(p => p.peerId == peer && p.readyForBroadcasting)))
            target = null;

        // Re-read the same native barrier, roster, received data and transport
        // on every click. A late packet must invalidate even the second click.
        if (target != _offered) wait.CancelConfirmation();
        if (clicked && target is ulong id && _offered == id &&
            wait.Confirm(now, service.NetId, host, id))
        {
            Clear();
            if (service is NetHostGameService owner)
                RemoveDelayedPeer(owner, id);
            else
                service.Disconnect(NetError.Quit, now: true);
            return;
        }
        _offered = target;
        bool zh = LocManager.Instance?.Language?.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ?? true;
        string names = string.Join(zh ? "、" : ", ", wait.Missing.Take(3).Select(LanPlayerProfileRegistry.Resolve));
        if (wait.Missing.Length > 3) names += "…";
        string detail = wait.Missing.Length != 0 ? (zh ? $"等待 {names}" : $"Waiting for {names}") :
            (zh ? "等待房主确认战斗状态" : "Waiting for host confirmation");
        string count = $"{wait.Total - wait.Missing.Length}/{wait.Total}";
        long seconds = wait.Elapsed(now) / 1000;
        _status!.Text = zh ? $"正在同步战斗  {count}  ·  {seconds} 秒\n{detail}"
                           : $"Syncing combat  {count}  ·  {seconds}s\n{detail}";
        _action!.Visible = target.HasValue;
        if (target is ulong selected)
        {
            string action = host ? (zh ? $"移除玩家 {names}" : $"Kick {names}") :
                (zh ? "断开并返回主菜单" : "Disconnect and return to menu");
            _action.Text = wait.Confirming(now, selected)
                ? (zh ? $"再次点击确认 · {action}" : $"Click again to confirm · {action}") : action;
        }
    }

    private static void RemoveDelayedPeer(INetHostGameService host, ulong id)
    {
        // Flush the reason before disconnecting. Also remember it on the
        // host in case the link is already too broken to deliver it.
        host.DisconnectClient(id, NetError.Kicked, false, "Removed by host during combat sync.");
        LiveRejoinSession.NoteManualRemoval(host, id);
    }

    private static void Build(SceneTree tree)
    {
        _layer = new CanvasLayer { Name = "SpireLinkCombatWait", Layer = 110, ProcessMode = Node.ProcessModeEnum.Always };
        tree.Root.AddChild(_layer);
        var center = new CenterContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _layer.AddChild(center);
        center.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        var panel = new PanelContainer { Theme = EasyTierOverlayStyle.Controls, MouseFilter = Control.MouseFilterEnum.Ignore };
        panel.AddThemeStyleboxOverride("panel", EasyTierOverlayStyle.Panel());
        center.AddChild(panel);
        var rows = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        rows.AddThemeConstantOverride("separation", 14);
        panel.AddChild(rows);
        _status = new Label
        {
            HorizontalAlignment = HorizontalAlignment.Center, MouseFilter = Control.MouseFilterEnum.Ignore,
            CustomMinimumSize = new Vector2(Math.Clamp(tree.Root.GetVisibleRect().Size.X - 80, 200, 480), 0),
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        _status.AddThemeColorOverride("font_color", EasyTierOverlayStyle.Gold);
        _status.AddThemeFontSizeOverride("font_size", 21);
        rows.AddChild(_status);
        _action = new Button { Visible = false, FocusMode = Control.FocusModeEnum.None, ClipText = true };
        _action.Pressed += OnPressed;
        rows.AddChild(_action);
    }

    private static void OnPressed()
    {
        try { Refresh(System.Environment.TickCount64, true); }
        catch (Exception ex) { Log.Warn($"SpireLink combat wait action failed: {ex.GetType().Name}"); }
    }

    internal static void Clear()
    {
        if (GodotObject.IsInstanceValid(_layer))
        {
            _layer!.Hide();
            _layer.QueueFree();
        }
        _layer = null;
        _action = null;
        _status = null;
        _offered = null;
        _wait = null;
        _service = null;
    }
}
