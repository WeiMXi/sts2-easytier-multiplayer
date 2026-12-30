using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;

namespace Sts2LanConnect.Scripts;

[ModInitializer(nameof(Init))]
public static class Entry
{
    public static void Init()
    {
        EasyTierNativeDiagnostics.Install();
        RunNetworkAwardsPanel.Install();
        EasyTierRunRecovery.Install();
        CombatSyncRecovery.Install();
        LanHostSendGuard.Install();
        LanQuickReloadRejoin.Install();
        InPlaceNativeReload.Install();
        NetworkViewGuards.Install();
        EndTurnPing.Install();
        LiveRejoinSession.Install();
        SpectatorSession.Install();
        LanConnectConfig.Load();
        LanExpandedLobby.Install();
        MultiplayerSubmenuPatches.InstallNativeLoadGuard();
        JoinFriendScreenPatches.InstallNonSteamJoinGuard();
        LanChatSync.Reset();
        LanCombatLog.Reset();
        LanLoanSync.Reset();
        LanProxySync.Install();
        LanProxySync.Reset();
        LanRelicRpsSync.Install();
        LanRelicRpsSync.Reset();
        LanTaxCurseCard.Install();
        LanPlayerProfileSync.Reset();
        EasyTierPlayerNameBridge.Install();
        LanConnectRuntimeMonitor.Install();
        SteamBackupSession.InstallShutdownGuard();
        Log.Info("sts2_lan_connect initialized with runtime monitor.");
    }
}
