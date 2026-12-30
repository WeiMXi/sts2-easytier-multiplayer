using System.Diagnostics;
using Godot;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Screens.Dread;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.PauseMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.Settings;

namespace Sts2LanConnect.Scripts;

internal sealed partial class LanConnectRuntimeMonitor : Node
{
    private const string MonitorName = "Sts2LanConnectRuntimeMonitor";
    private readonly RuntimeCadence _cadence = new();
    private readonly RuntimeUiIndex _ui = new(static node => node is
        NJoinFriendScreen or NDreadScreen or NMultiplayerSubmenu or NMultiplayerHostSubmenu or
        NRemoteLobbyPlayerContainer or NRemoteLoadLobbyPlayerContainer or NSettingsScreen or
        NPauseMenu or NGlobalUi or NMultiplayerPlayerStateContainer or NRemoteLobbyPlayer or
        NMultiplayerPlayerState);
    private EasyTierNetworkHud _networkHud = null!;
    private long _lastFrameAt;
    private long _lastUiGapAt;

    internal static void Install()
    {
        Callable.From(InstallDeferred).CallDeferred();
    }

    public override void _Ready()
    {
        ProcessMode = ProcessModeEnum.Always;
        _ui.Attach(GetTree());
        _networkHud = new EasyTierNetworkHud { Name = "Sts2EasyTierNetworkHud" };
        AddChild(_networkHud);
        Log.Info("sts2_lan_connect runtime monitor ready.");
    }

    public override void _ExitTree()
    {
        // Tear down on the game thread, even if a UI callback fails during shutdown.
        try
        {
            _ui.Detach();
            LanLobbyCharacterAssignmentUi.Clear();
            EasyTierLobbyRoomCode.Clear();
            EasyTierGameQuality.Clear();
            EasyTierSteamInvites.Reset();
            EasyTierRunRecovery.Clear();
            CombatSyncRecovery.Clear();
            SpectatorOverlay.Clear();
            SpectatorSession.Shutdown();
            LanLoanSync.Reset();
            LanProxyBanner.Clear();
            LanProxySync.Reset();
            LanRelicRpsOverlay.Clear();
            LanRelicRpsSync.Reset();
            SteamBackupSession.Shutdown();
        }
        finally
        {
            EasyTierSession.Stop();
        }
    }

    public override void _Process(double delta)
    {
        long now = Stopwatch.GetTimestamp();
        double gap = _lastFrameAt == 0 ? 0 : Stopwatch.GetElapsedTime(_lastFrameAt, now).TotalMilliseconds;
        bool report = gap >= 250 && (_lastUiGapAt == 0 || Stopwatch.GetElapsedTime(_lastUiGapAt, now).TotalSeconds >= 3)
            && EasyTierSession.GetHudGameService() is { IsConnected: true };
        if (report) _lastUiGapAt = now;
        RuntimeTimings.FinishFrame(now, gap, report, _networkHud.IsExpanded, LanChatPanel.IsAnyTranscriptVisible);
        _lastFrameAt = now;

        // Preserve per-frame ordering for gameplay, message pumps and reload barriers.
        EasyTierDiagnostics.Tick();
        now = RuntimeTimings.Mark("storage", now);
        LanChatSync.Tick();
        LanCombatLog.Tick();
        LanLoanSync.Tick();
        LanProxySync.Tick();
        LanRelicRpsSync.Tick();
        LanPlayerProfileSync.Tick(delta);
        now = RuntimeTimings.Mark("game_sync", now);
        SteamBackupSession.Tick();
        now = Stopwatch.GetTimestamp();
        InPlaceReloadSession.Tick();
        LiveRejoinSession.Tick();
        SpectatorSession.Tick();
        now = RuntimeTimings.Mark("reload_rejoin_spectator", now);

        var due = _cadence.Advance(delta);
        if (due.Lifecycle)
        {
            EasyTierSession.TickLifecycle();
            EasyTierRunRecovery.Tick();
            CombatSyncRecovery.Tick();
            EasyTierResumeLobby.Tick();
            EasyTierSteamInvites.Tick();
            now = RuntimeTimings.Mark("lifecycle", now);
        }
        if (due.Routes)
        {
            EasyTierSession.TickDirectConnections();
            now = RuntimeTimings.Mark("direct", now);
            EasyTierGameQuality.Refresh();
            RunNetworkAwards.Tick();
            now = RuntimeTimings.Mark("quality", now);
        }
        if (due.Ui)
        {
            LanTaxCurseCard.EnsureLocalizationInstalled();
            LanLobbyCharacterAssignmentUi.Tick();
            EasyTierLobbyRoomCode.Tick();
            EasyTierConnectProgress.Tick();
            SpectatorOverlay.Tick();
            LanProxyBanner.Tick();
            LanRelicRpsOverlay.Tick();
            now = RuntimeTimings.Mark("overlays", now);
            _ui.Visit(RefreshNode);
            RuntimeTimings.Mark("controls", now);
        }
    }

    private static void InstallDeferred()
    {
        if (Engine.GetMainLoop() is not SceneTree tree || tree.Root == null)
        {
            Callable.From(InstallDeferred).CallDeferred();
            return;
        }

        if (tree.Root.GetNodeOrNull<Node>(MonitorName) != null)
        {
            return;
        }

        LanConnectRuntimeMonitor monitor = new()
        {
            Name = MonitorName
        };
        tree.Root.AddChild(monitor);
        Log.Info("sts2_lan_connect runtime monitor installed.");
    }

    private static void RefreshNode(Node node)
    {
        if (node is NJoinFriendScreen joinScreen)
        {
            JoinFriendScreenPatches.ScheduleEnsureLanJoinControls(joinScreen, "runtime_monitor");
        }
        else if (node is NDreadScreen dreadScreen)
        {
            EasyTierDreadLobbyPresentation.Refresh(dreadScreen);
        }
        else if (node is NMultiplayerSubmenu multiplayerSubmenu)
        {
            MultiplayerSubmenuPatches.ScheduleEnsureLanCreateButton(multiplayerSubmenu, "runtime_monitor");
        }
        else if (node is NMultiplayerHostSubmenu hostSubmenu)
        {
            HostSubmenuPatches.ScheduleEnsureLanHostButton(hostSubmenu, "runtime_monitor");
        }
        else if (node is NRemoteLobbyPlayerContainer lobbyPlayerContainer)
        {
            LanChatSync.ObserveStartLobbyContainer(lobbyPlayerContainer);
            LanChatUiPatches.EnsureLobbyChatPanel(lobbyPlayerContainer);
            LanPlayerProfileSync.ObserveStartLobbyContainer(lobbyPlayerContainer);
        }
        else if (node is NRemoteLoadLobbyPlayerContainer loadLobbyPlayerContainer)
        {
            LanChatSync.ObserveLoadLobbyContainer(loadLobbyPlayerContainer);
            LanChatUiPatches.EnsureLobbyChatPanel(loadLobbyPlayerContainer);
            LanPlayerProfileSync.ObserveLoadLobbyContainer(loadLobbyPlayerContainer);
        }
        else if (node is NSettingsScreen settingsScreen)
        {
            EasyTierSettingsEntrypoints.EnsureSettingsButton(settingsScreen);
        }
        else if (node is NPauseMenu pauseMenu)
        {
            LanQuickReload.EnsurePauseButton(pauseMenu);
        }
        else if (node is NGlobalUi globalUi)
        {
            LanChatSync.ObserveRunUi();
            LanChatUiPatches.EnsureRunChatPanel(globalUi);
        }
        else if (node is NMultiplayerPlayerStateContainer)
        {
            LanPlayerProfileSync.ObservePlayerStateContainer();
        }
        else if (node is NRemoteLobbyPlayer remoteLobbyPlayer)
        {
            LanPlayerProfileSync.ApplyDisplayName(remoteLobbyPlayer);
        }
        else if (node is NMultiplayerPlayerState multiplayerPlayerState)
        {
            LanPlayerProfileSync.ApplyDisplayName(multiplayerPlayerState);
            EasyTierRunRosterQuality.Refresh(multiplayerPlayerState);
        }
    }
}
