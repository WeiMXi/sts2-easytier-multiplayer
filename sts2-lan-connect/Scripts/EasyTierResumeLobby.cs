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
    private static readonly FieldInfo? StandardReadyButton = typeof(NMultiplayerLoadGameScreen).GetField("_confirmButton", Fields);
    private static readonly FieldInfo? CustomReadyButton = typeof(NCustomRunLoadScreen).GetField("_confirmButton", Fields);
    private static readonly FieldInfo? DailyReadyButton = typeof(NDailyRunLoadScreen).GetField("_embarkButton", Fields);
    private const long AutoReadyTimeoutMs = 90_000;
    private static readonly FieldInfo? StartTime = typeof(RunManager).GetField("_startTime", Fields);
    private static EasyTierRoom? _recordedActiveRoom;
    private static (NSubmenu Screen, NetHostGameService Host, long Expires)? _autoHost;
    private static (NSubmenu Screen, LoadRunLobby Lobby, ReadyButtonVisibility Button, long Expires)? _autoReadyUi;

    // Do not touch the native button's readiness, enabled state, signals or
    // siblings. Hiding the Control removes it from both mouse and controller
    // navigation, and disposal restores only the visibility we took over.
    internal sealed class ReadyButtonVisibility(Control button) : IDisposable
    {
        private readonly bool _wasVisible = button.Visible;
        internal void Hide()
        {
            if (GodotObject.IsInstanceValid(button) && button.Visible) button.Hide();
        }
        public void Dispose()
        {
            if (GodotObject.IsInstanceValid(button) && _wasVisible) button.Show();
        }
    }

    internal static Control? FindReadyButton(NSubmenu screen)
    {
        var field = screen switch
        {
            NMultiplayerLoadGameScreen => StandardReadyButton,
            NCustomRunLoadScreen => CustomReadyButton,
            NDailyRunLoadScreen => DailyReadyButton,
            _ => null
        };
        return field?.GetValue(screen) is Control button && GodotObject.IsInstanceValid(button) ? button : null;
    }

    private static void HideAutoReadyButton(NSubmenu screen, LoadRunLobby lobby, long expires)
    {
        ClearAutoReadyButton();
        try
        {
            if (FindReadyButton(screen) is not { } button) return;
            var visibility = new ReadyButtonVisibility(button);
            _autoReadyUi = (screen, lobby, visibility, expires);
            visibility.Hide();
        }
        catch (Exception ex)
        {
            // Cosmetic integration may fail after a native UI change; keep
            // auto-ready and the normal manual controls working regardless.
            ClearAutoReadyButton();
            Log.Warn($"sts2_lan_connect quick reload ready UI unavailable: {ex.GetType().Name}");
        }
    }

    private static void ClearAutoReadyButton()
    {
        if (_autoReadyUi is not { } ui) return;
        _autoReadyUi = null;
        try { ui.Button.Dispose(); }
        catch (Exception ex) { Log.Warn($"sts2_lan_connect quick reload ready UI restore failed: {ex.GetType().Name}"); }
    }

    private static void TickAutoReadyButton(RunManager manager, long now)
    {
        if (_autoReadyUi is not { } ui) return;
        try
        {
            if (now >= ui.Expires || manager.IsInProgress ||
                !ReferenceEquals(GetLobby(ui.Screen), ui.Lobby) || !ui.Lobby.NetService.IsConnected)
            {
                ClearAutoReadyButton();
                return;
            }
            ui.Button.Hide();
        }
        catch (Exception ex)
        {
            ClearAutoReadyButton();
            Log.Warn($"sts2_lan_connect quick reload ready UI unavailable: {ex.GetType().Name}");
        }
    }

    internal static LoadRunLobby? GetLobby(NSubmenu? screen) =>
        GodotObject.IsInstanceValid(screen) && screen!.IsVisibleInTree() ? ReadLobby(screen) : null;

    // The lobby room-code UI already checks the active visible screen. Keep
    // the native saved-lobby field selection shared between the two callers.
    internal static LoadRunLobby? ReadLobby(NSubmenu? screen)
    {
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

    internal static void ArmHost(NSubmenu screen, NetHostGameService host)
    {
        long expires = System.Environment.TickCount64 + AutoReadyTimeoutMs;
        _autoHost = (screen, host, expires);
        if (GetLobby(screen) is { } lobby && ReferenceEquals(lobby.NetService, host))
            HideAutoReadyButton(screen, lobby, expires);
    }

    internal static bool AutoReadyGuest(NSubmenu? screen, EasyTierRoom room)
    {
        if (GetLobby(screen) is not { NetService: NetClientGameService { IsConnected: true } guest } lobby
            || !ReferenceEquals(room, EasyTierSession.GetRoomForService(guest, host: false)))
            return false;
        HideAutoReadyButton(screen!, lobby, System.Environment.TickCount64 + AutoReadyTimeoutMs);
        try
        {
            SetReady(lobby);
            LanQuickReloadProgress.NoteGuestReady(room);
            return true;
        }
        catch
        {
            ClearAutoReadyButton();
            throw;
        }
    }

    internal static void Tick()
    {
        try
        {
            var manager = RunManager.Instance;
            long now = System.Environment.TickCount64;
            TickAutoReadyButton(manager, now);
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
            if (now >= pending.Expires || !pending.Host.IsConnected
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
            ClearAutoReadyButton();
            Log.Warn($"sts2_lan_connect resume automation failed: {ex.GetType().Name}");
        }
    }

    internal static string ReadyProgress(long now)
    {
        if (_autoHost is not { } pending || !GodotObject.IsInstanceValid(pending.Screen)
            || GetLobby(pending.Screen) is not { } lobby || !ReferenceEquals(lobby.NetService, pending.Host))
            return "等待队友准备，超时后可手动准备。";
        int total = lobby.Run.Players.Count;
        int joined = lobby.Players.Count;
        int ready = lobby.Players.Count(p => lobby.IsPlayerReady(p.id));
        return $"归队 {joined}/{total} · 准备 {ready}/{total} · 自动等待 {Math.Max(0, (pending.Expires-now+999)/1000)} 秒";
    }

    private static void SetReady(LoadRunLobby lobby)
    {
        if (!lobby.IsPlayerReady(lobby.NetService.NetId)) lobby.SetReady(true);
        EasyTierDiagnostics.Boundary("game.quick_reload.auto_ready");
    }
}
