using Godot;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Platform.Steam;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2LanConnect.Scripts;

internal static partial class EasyTierSteamInvites
{
    private const string AutoAsk = "sl-live1-auto ";
    private sealed class Recovery(NetClientGameService client, EasyTierRoom room, string run, long started)
    {
        internal readonly NetClientGameService Client = client;
        internal readonly EasyTierRoom Room = room;
        internal readonly AutoRejoinPlan Plan = new(client.NetId, run, started);
        internal readonly ulong VerifiedHost = SteamBackupSession.VerifiedGuestHost(client);
        internal NetClientGameService? AttemptClient;
        internal NErrorPopup? Popup;
        internal NJoinFriendScreen? Screen;
        internal string Status = "已掉线，正在等待返回主菜单…";
    }
    private static Recovery? _recovery;
    private static long _helpUntil;
    private static string? _help;
    private static long _mapRequestedUntil;
    private static NetHostGameService? _mapRequestedHost;

    internal static bool CanCancelAuto => _recovery is { Plan.Joining: false };
    internal static string? AutoNotice => _recovery?.Status ??
        (System.Environment.TickCount64 < _helpUntil ? _help : null);
    internal static string? MapRequest(INetGameService service) =>
        ReferenceEquals(service, _mapRequestedHost) && System.Environment.TickCount64 < _mapRequestedUntil
            ? "队友正在自动归队，请在战斗结算后的选路地图稍候，先不要投票。" : null;

    // The room marker is checked separately. A client and host can have
    // different local profile numbers and clocks. Never send the seed or IDs.
    private static string RunKey(RunState state) =>
        EasyTierResumeLobby.CheckpointKey(0, 0, state.Rng.StringSeed, state.Players.Select(p => p.NetId));

    internal static bool Unexpected(NetErrorInfo reason) => !reason.SelfInitiated &&
        reason.GetReason() is NetError.Timeout or NetError.UnknownNetworkError;

    internal static void ArmRecovery(INetGameService service, EasyTierRoom room)
    {
        try
        {
            if (_recovery != null || !SteamInitializer.Initialized || SpectatorSession.IsBusy ||
                service is not NetClientGameService { NetId: > 1 } client ||
                RunManager.Instance is not { IsInProgress: true, HasRunEnded: false, IsCleaningUp: false } manager ||
                !ReferenceEquals(manager.NetService, service) ||
                manager.DebugOnlyGetState() is not { GameMode: GameMode.Standard, IsCustomGame: false } run ||
                run.GetPlayer(client.NetId) is null) return;
            _recovery = new(client, room, RunKey(run), System.Environment.TickCount64);
            _help = null;
            EasyTierDiagnostics.Note(null, "game.auto_rejoin.armed");
        }
        catch (Exception) { EasyTierDiagnostics.Note(null, "game.auto_rejoin.unavailable"); }
    }

    internal static void CaptureRecoveryPopup(NetErrorInfo reason, NErrorPopup? popup)
    {
        if (popup is not null && _recovery is { } pending && Unexpected(reason) &&
            (pending.Screen is null || pending.AttemptClient is not null) &&
            (RunManager.Instance.NetService is null || !RunManager.Instance.IsInProgress ||
             ReferenceEquals(RunManager.Instance.NetService, pending.AttemptClient ?? pending.Client)))
            pending.Popup = popup;
    }

    internal static void TrackAutomaticJoin(NetClientGameService client)
    {
        if (_recovery is { Plan.Joining: true } pending) pending.AttemptClient = client;
    }

    internal static void StopUnfinishedJoin(NetClientGameService client)
    {
        // A late native task belongs to this attempt alone. Never race it
        // with an automatic retry or cancel a newer recovery plan.
        if (!ReferenceEquals(_recovery?.AttemptClient, client)) return;
        EasyTierDiagnostics.Note(null, "game.auto_rejoin.load_aborted");
        FinishRecovery("归队加载未完成，已停止自动重试。回到主菜单后可尝试「重进上次远程房间」。");
    }

    internal static void CancelAuto() => FinishRecovery(null);

    internal static void ClearMapRequest(NetHostGameService host)
    {
        if (ReferenceEquals(host, _mapRequestedHost)) _mapRequestedHost = null;
    }

    private static void FinishRecovery(string? help)
    {
        if (_liveAsk?.Automatic is not null) _liveAsk = null;
        _recovery = null;
        _help = help;
        _helpUntil = System.Environment.TickCount64 + 12_000;
    }

    private static void RetryAuto(Recovery pending, long now, bool map = false)
    {
        if (!ReferenceEquals(_recovery, pending)) return;
        pending.Plan.Retry(now, map);
        pending.Status = map ? "已联系房主，等待战斗结算后的选路地图，先不要投票…" : "等待原房间和席位恢复，稍后自动重试…";
    }

    private static void TickAuto(long now)
    {
        if (_recovery is not { } pending || pending.Plan.Joining) return;
        if (pending.Plan.Expired(now))
        {
            FinishRecovery("自动归队已超时。请等房主停在地图上，点击「重进上次远程房间」。");
            return;
        }
        if (EasyTierSession.IsRunning || SpectatorSession.IsBusy || _guest is not null || _joining ||
            _liveAsk is { Automatic: null })
        {
            CancelAuto();
            return;
        }
        if (RunManager.Instance is { IsInProgress: true } manager)
        {
            if (!ReferenceEquals(manager.NetService, pending.Client)) CancelAuto();
            return;
        }
        if (pending.Screen is { } opened && !DiscoveryScreenCurrent(opened))
        {
            CancelAuto();
            return;
        }
        if (_liveAsk is not null || !pending.Plan.Due(now) || ReadyMenu() is not { } menu) return;
        var stack = menu.SubmenuStack;
        if (stack.Peek() is not (null or NMultiplayerSubmenu or NJoinFriendScreen))
        {
            CancelAuto();
            return;
        }
        if (NModalContainer.Instance is { OpenModal: { } open } modals)
        {
            // Never close unrelated prompts, invitations, or save dialogs.
            if (!ReferenceEquals(open, pending.Popup) || open is not Node modal || !GodotObject.IsInstanceValid(modal)) return;
            modals.ClearIfOpen(modal);
            pending.Popup = null;
            return;
        }
        if (!SteamAvailable)
        {
            RetryAuto(pending, now);
            return;
        }
        if (pending.Screen is null)
        {
            if (stack.Peek() is null) stack.Push(stack.GetSubmenuType<NMultiplayerSubmenu>());
            var screen = stack.GetSubmenuType<NJoinFriendScreen>();
            if (!ReferenceEquals(stack.Peek(), screen)) stack.Push(screen);
            pending.Screen = screen;
            pending.Status = "正在查找原房主…";
            return;
        }
        pending.AttemptClient = null;
        if (!TryJoinLiveByKnownRoom(pending.Screen, pending.Room, pending))
            RetryAuto(pending, now);
        else
            pending.Status = "正在通过 Steam 核验原房间和席位…";
    }

    private static async Task ConnectAuto(Recovery pending, LiveAskState ask, EasyTierRoom room, ulong seat, string grant)
    {
        if (!ReferenceEquals(_recovery, pending) || !pending.Plan.Start(System.Environment.TickCount64, ask.Host, seat))
            return;
        pending.Status = $"正在恢复原席位 · 第 {pending.Plan.Attempts} 次";
        EasyTierDiagnostics.Note(null, "game.auto_rejoin.connecting");
        bool joined = false;
        try { joined = await LiveRejoinSession.Join(ask.Screen, room, seat, grant, automatic: true); }
        finally
        {
            if (ReferenceEquals(_recovery, pending))
            {
                if (joined)
                {
                    EasyTierDiagnostics.Note(null, "game.auto_rejoin.completed");
                    CancelAuto();
                }
                else
                {
                    if (!GodotObject.IsInstanceValid(ask.Screen) || !ask.Screen.IsInsideTree()) pending.Screen = null;
                    RetryAuto(pending, System.Environment.TickCount64);
                }
            }
        }
    }
}
