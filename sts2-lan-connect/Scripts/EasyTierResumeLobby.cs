using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Godot;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.CustomRun;
using MegaCrit.Sts2.Core.Nodes.Screens.DailyRun;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace Sts2LanConnect.Scripts;

internal static class EasyTierResumeLobby
{
    internal const string PresenceKey = "sts2_easytier_resume_v1";
    internal const string MemberPresenceKey = "sts2_et_member_resume_v1";
    private static readonly BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly FieldInfo? StandardLobby = typeof(NMultiplayerLoadGameScreen).GetField("_runLobby", Fields);
    private static readonly FieldInfo? CustomLobby = typeof(NCustomRunLoadScreen).GetField("_lobby", Fields);
    private static readonly FieldInfo? DailyLobby = typeof(NDailyRunLoadScreen).GetField("_lobby", Fields);
    private static readonly FieldInfo? StartTime = typeof(RunManager).GetField("_startTime", Fields);
    private static EasyTierRoom? _recordedActiveRoom;
    private static (NSubmenu Screen, NetHostGameService Host, long Expires)? _autoHost;

    internal static LoadRunLobby? GetLobby(NSubmenu? screen)
    {
        if (!GodotObject.IsInstanceValid(screen) || !screen!.IsVisibleInTree()) return null;
        var field = screen switch
        {
            NMultiplayerLoadGameScreen => StandardLobby,
            NCustomRunLoadScreen => CustomLobby,
            NDailyRunLoadScreen => DailyLobby,
            _ => null
        };
        return field?.GetValue(screen) as LoadRunLobby;
    }

    internal static void ForgetHostedRoom() => _recordedActiveRoom = null;

    internal static void RememberHostedRoom(EasyTierRoom room, SerializableRun run, int profileId)
    {
        if (run.SerializableRng?.Seed is not { } seed) return;
        EasyTierRememberedRooms.SetHost(CheckpointKey(profileId, run.StartTime, seed, run.Players.Select(p => p.NetId)), room);
        _recordedActiveRoom = room;
    }

    internal static EasyTierRoom? ForCheckpoint(SerializableRun run, int profileId) =>
        run.SerializableRng?.Seed is { } seed &&
        EasyTierRememberedRooms.Current.Checkpoint == CheckpointKey(profileId, run.StartTime, seed, run.Players.Select(p => p.NetId))
            ? EasyTierRememberedRooms.Current.Host : null;

    internal static EasyTierRoom? SelectReusableRoom(EasyTierRoom? quickReloadRoom,
        EasyTierRoom? rememberedCheckpointRoom, bool renewRoom)
        => quickReloadRoom ?? (renewRoom ? null : rememberedCheckpointRoom);

    internal static string CheckpointKey(int profileId, long start, string seed, IEnumerable<ulong> players)
    {
        using var data = new System.IO.MemoryStream();
        using var writer = new System.IO.BinaryWriter(data, Encoding.UTF8, leaveOpen: true);
        writer.Write(profileId);
        writer.Write(start);
        writer.Write(seed);
        foreach (ulong player in players.Order()) writer.Write(player);
        return Convert.ToHexString(SHA256.HashData(data.ToArray()));
    }

    // Opaque presence marker only: it lets people who *already* have the code
    // recognize the room. The marker is never accepted as a room code or proof for sharing one.
    internal static string Marker(EasyTierRoom room) => Convert.ToHexString(
        HMACSHA256.HashData(Convert.FromHexString(room.Secret),
            Encoding.ASCII.GetBytes(PresenceKey + ":" + room.Name)).AsSpan(0, 16)).ToLowerInvariant();

    // Different members have different tags for the same room, so a viewer
    // who doesn't already know the room code cannot correlate the lists.
    internal static string MemberMarker(EasyTierRoom room, ulong member) => Convert.ToHexString(
        HMACSHA256.HashData(Convert.FromHexString(room.Secret),
            Encoding.ASCII.GetBytes(MemberPresenceKey + ":" + member.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + ":" + room.Name)).AsSpan(0, 16)).ToLowerInvariant();

    internal static bool MatchesMember(EasyTierRoom room, ulong member, string? marker) =>
        member != 0 && marker is not null && EasyTierInviteWire.ValidTicket(marker)
        && string.Equals(MemberMarker(room, member), marker, StringComparison.Ordinal);

    internal static bool Matches(EasyTierRoom room, string? marker) =>
        marker is not null && EasyTierInviteWire.ValidTicket(marker)
        && string.Equals(Marker(room), marker, StringComparison.Ordinal);

    internal static bool HasFullRoster(IEnumerable<ulong> expected, IEnumerable<ulong> actual) =>
        expected.Order().SequenceEqual(actual.Order());

    internal static void ArmHost(NSubmenu screen, NetHostGameService host) =>
        _autoHost = (screen, host, System.Environment.TickCount64 + 90_000);

    internal static bool AutoReadyGuest(NSubmenu? screen, EasyTierRoom room)
    {
        if (GetLobby(screen) is not { NetService: NetClientGameService { IsConnected: true } guest } lobby
            || !ReferenceEquals(room, EasyTierSession.GetRoomForService(guest, host: false)))
            return false;
        SetReady(lobby);
        LanQuickReloadProgress.NoteGuestReady(room);
        return true;
    }

    internal static void Tick()
    {
        try
        {
            var manager = RunManager.Instance;
            if (manager.IsInProgress && manager.ShouldSave && !manager.IsCleaningUp
                && manager.NetService is NetHostGameService { IsConnected: true } active
                && EasyTierSession.GetRoomForService(active, host: true) is { } room
                && !ReferenceEquals(_recordedActiveRoom, room)
                && manager.DebugOnlyGetState() is { } state && StartTime?.GetValue(manager) is long start)
            {
                EasyTierRememberedRooms.SetHost(CheckpointKey(SaveManager.Instance.CurrentProfileId, start, state.Rng.StringSeed, state.Players.Select(p => p.NetId)), room);
                _recordedActiveRoom = room;
            }

            if (_autoHost is not { } pending) return;
            if (System.Environment.TickCount64 >= pending.Expires || !pending.Host.IsConnected
                || RunManager.Instance.IsInProgress || !GodotObject.IsInstanceValid(pending.Screen)
                || !pending.Screen.IsVisibleInTree())
            {
                _autoHost = null;
                return;
            }
            if (GetLobby(pending.Screen) is not { } lobby || !ReferenceEquals(lobby.NetService, pending.Host)
                || !HasFullRoster(lobby.Run.Players.Select(p => p.NetId), lobby.Players.Select(p => p.id))
                || lobby.Players.Any(p => p.id != pending.Host.NetId &&
                    !pending.Host.ConnectedPeers.Any(peer => peer.peerId == p.id && peer.readyForBroadcasting)))
                return;
            _autoHost = null;
            SetReady(lobby);
        }
        catch (Exception ex)
        {
            _autoHost = null;
            Log.Warn($"sts2_lan_connect resume automation failed: {ex.GetType().Name}");
        }
    }

    private static void SetReady(LoadRunLobby lobby)
    {
        if (!lobby.IsPlayerReady(lobby.NetService.NetId)) lobby.SetReady(true);
        EasyTierDiagnostics.Boundary("game.quick_reload.auto_ready");
    }
}
