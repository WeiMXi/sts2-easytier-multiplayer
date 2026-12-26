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
    private const double ScanIntervalSeconds = 0.25d;

    private double _timeUntilScan;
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
        _timeUntilScan = 0d;
        _networkHud = new EasyTierNetworkHud { Name = "Sts2EasyTierNetworkHud" };
        AddChild(_networkHud);
        Log.Info("sts2_lan_connect runtime monitor ready.");
    }

    public override void _ExitTree()
    {
        // Tear down on the game thread, even if a UI callback fails during shutdown.
        try
        {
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
        if (_lastFrameAt != 0)
        {
            double frameGap = Stopwatch.GetElapsedTime(_lastFrameAt, now).TotalMilliseconds;
            if (frameGap >= 250 && (_lastUiGapAt == 0 || Stopwatch.GetElapsedTime(_lastUiGapAt, now).TotalSeconds >= 3)
                && EasyTierSession.GetHudGameService() is { IsConnected: true })
            {
                _lastUiGapAt = now;
                EasyTierDiagnostics.FrameGap((int)System.Math.Min(frameGap, 60_000),
                    _networkHud.IsExpanded, LanChatPanel.IsAnyTranscriptVisible);
            }
        }
        _lastFrameAt = now;
        EasyTierDiagnostics.Tick();
        LanChatSync.Tick();
        LanCombatLog.Tick();
        LanLoanSync.Tick();
        LanProxySync.Tick();
        LanPlayerProfileSync.Tick(delta);
        SteamBackupSession.Tick();
        InPlaceReloadSession.Tick();
        LiveRejoinSession.Tick();
        SpectatorSession.Tick();

        _timeUntilScan -= delta;
        if (_timeUntilScan > 0d)
        {
            return;
        }

        _timeUntilScan = ScanIntervalSeconds;
        LanTaxCurseCard.EnsureLocalizationInstalled();
        EasyTierSession.TickLifecycle();
        EasyTierSession.TickDirectConnections();
        EasyTierRunRecovery.Tick();
        CombatSyncRecovery.Tick();
        EasyTierResumeLobby.Tick();
        LanLobbyCharacterAssignmentUi.Tick();
        EasyTierLobbyRoomCode.Tick();
        EasyTierConnectProgress.Tick();
        SpectatorOverlay.Tick();
        LanProxyBanner.Tick();
        EasyTierSteamInvites.Tick();
        EasyTierGameQuality.Refresh();
        RunNetworkAwards.Tick();
        ScanTree();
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

    private void ScanTree()
    {
        if (Engine.GetMainLoop() is not SceneTree tree || tree.Root == null)
        {
            return;
        }

        ScanNode(tree.Root);
    }

    private void ScanNode(Node node)
    {
        if (node is EasyTierNetworkHud or LanChatPanel or EasyTierRunRosterQuality or EasyTierRosterQuality) return;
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

        if (node.GetChildCount() == 0) return;

        foreach (Node child in node.GetChildren())
        {
            ScanNode(child);
        }
    }
}
