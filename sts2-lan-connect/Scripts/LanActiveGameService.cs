using System.Reflection;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2LanConnect.Scripts;

internal static class LanActiveGameService
{
    private static readonly FieldInfo? StartLobbyField = typeof(NRemoteLobbyPlayerContainer).GetField("_lobby", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? LoadLobbyField = typeof(NRemoteLoadLobbyPlayerContainer).GetField("_lobby", BindingFlags.Instance | BindingFlags.NonPublic);

    internal static INetGameService? VisibleLobby(NRemoteLobbyPlayerContainer container) =>
        container.IsVisibleInTree() && StartLobbyField?.GetValue(container) is StartRunLobby lobby ? lobby.NetService : null;

    internal static INetGameService? VisibleLobby(NRemoteLoadLobbyPlayerContainer container) =>
        container.IsVisibleInTree() && LoadLobbyField?.GetValue(container) is LoadRunLobby lobby ? lobby.NetService : null;

    internal static INetGameService? Resolve(INetGameService? existing, INetGameService? visibleLobby = null)
    {
        var room = EasyTierSession.GetHudGameService();
        var run = RunManager.Instance is { IsInProgress: true, IsCleaningUp: false } active ? active.NetService : null;
        return LanServiceSelection.Choose(existing, room, run, visibleLobby,
            static service => (service is NetHostGameService || service is NetClientGameService) && service.IsConnected);
    }
}
