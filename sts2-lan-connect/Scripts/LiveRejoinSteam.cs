using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Godot;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using Steamworks;

namespace Sts2LanConnect.Scripts;

internal static partial class EasyTierSteamInvites
{
    private const string LivePresenceKey = "spirelink_live_rejoin_v1";
    private const string LiveAsk = "sl-live1-ask ", LiveReply = "sl-live1-ok ", LiveDeny = "sl-live1-no ";
    // Exact grammar: response prefix, nonce, decimal seat, Base64 grant, room.
    private const int LiveMaxPacket = EasyTierInviteWire.MaxRoomCodeChars + 128;
    private static readonly FieldInfo? LiveStartTime = typeof(RunManager).GetField("_startTime", BindingFlags.Instance | BindingFlags.NonPublic);
    private sealed class LiveAskState(ulong host, string marker, NJoinFriendScreen screen, long now,
        EasyTierRoom? expectedRoom = null, Recovery? automatic = null)
    {
        internal readonly Recovery? Automatic = automatic;
        internal readonly ulong Host = host;
        internal readonly string Marker = marker;
        internal readonly string Nonce = EasyTierInviteWire.CreateTicket();
        internal readonly NJoinFriendScreen Screen = screen;
        internal readonly EasyTierRoom? ExpectedRoom = expectedRoom;
        internal readonly long Expires = now + DiscoveryHandshakeTtl;
        internal long RetryAt = now;
    }
    private static LiveAskState? _liveAsk;
    private static NetHostGameService? _liveHost;
    private static EasyTierRoom? _liveRoom;
    private static string? _liveScope, _liveMarker;
    private static long _nextLivePresence;
    private static readonly LiveRejoinVerifiedSeats Verified = new();
    private static NetHostGameService? _verifiedHost;
    private static EasyTierRoom? _verifiedRoom;
    private static string? _verifiedScope;

    private static string? LiveFriendMarker(CSteamID friend)
    {
        if (!SameGameFriend(friend)) return null;
        string value = SteamFriends.GetFriendRichPresence(friend, LivePresenceKey);
        return EasyTierInviteWire.ValidTicket(value) ? value : null;
    }

    private static string LiveRoomMarker(EasyTierRoom room) =>
        LiveRejoinAdmission.RoomMarker(room.Name, room.Secret, string.Join(".", room.RelayKeys) + (room.BondSingle ? "/single" : ""));

    // Match one Steam friend by an exact one-way room index. A room code
    // identifies where to ask; only the Steam/seat check can issue a grant.
    internal static bool TryJoinLiveByKnownRoom(NJoinFriendScreen screen, EasyTierRoom room)
        => TryJoinLiveByKnownRoom(screen, room, null);

    private static bool TryJoinLiveByKnownRoom(NJoinFriendScreen screen, EasyTierRoom room, Recovery? automatic)
    {
        if (IsBusy || !SteamAvailable || EasyTierSession.IsRunning || !DiscoveryScreenCurrent(screen)) return false;
        string marker = LiveRoomMarker(room);
        if (automatic is { VerifiedHost: > 0 } verified)
        {
            // A verified friend may have disabled game presence. The host still
            // checks the exact room, run and seat, and its reply must match.
            if (!IsDiscoveryRequester(verified.VerifiedHost) || !verified.Plan.BindHost(verified.VerifiedHost))
                return false;
            _liveAsk = new LiveAskState(verified.VerifiedHost, marker, screen, System.Environment.TickCount64, room, verified);
            return true;
        }
        ulong owner = 0;
        int count = SteamFriends.GetFriendCount(FriendFlag);
        for (int i = 0; i < count; i++)
        {
            var friend = SteamFriends.GetFriendByIndex(i, FriendFlag);
            if (LiveFriendMarker(friend) != marker) continue;
            if (owner != 0) return false;
            owner = friend.m_SteamID;
        }
        if (owner == 0 || automatic is not null && !automatic.Plan.BindHost(owner)) return false;
        _liveAsk = new LiveAskState(owner, marker, screen, System.Environment.TickCount64, room, automatic);
        return true;
    }

    internal static bool WaitingLiveRejoin(NJoinFriendScreen screen) =>
        _liveAsk is { } ask && ReferenceEquals(ask.Screen, screen);

    private static bool BeginLiveRequest(NJoinFriendScreen screen, FriendRoom room)
    {
        if (LiveFriendMarker(new CSteamID(room.Host)) != room.Marker)
        {
            LanConnectPopupUtil.ShowInfo("正在游戏中的房间已变化，请刷新好友列表。");
            return false;
        }
        _liveAsk = new LiveAskState(room.Host, room.Marker, screen, System.Environment.TickCount64);
        return true;
    }

    private static string? ActiveSeatScope(NetHostGameService host)
    {
        var manager = RunManager.Instance;
        if (!ReferenceEquals(manager.NetService, host) || manager.DebugOnlyGetState() is not { } state ||
            LiveStartTime?.GetValue(manager) is not long start) return null;
        ulong steam = SteamUser.GetSteamID().m_SteamID;
        if (steam == 0) return null;
        return steam.ToString(CultureInfo.InvariantCulture) + ":" +
            EasyTierResumeLobby.CheckpointKey(SaveManager.Instance.CurrentProfileId, start,
                state.Rng.StringSeed, state.Players.Select(player => player.NetId));
    }

    private static void ClearLiveHostPresence()
    {
        if (_liveMarker is not null && SteamAvailable) SteamFriends.SetRichPresence(LivePresenceKey, "");
        _liveMarker = _liveScope = null;
        _mapRequestedHost = null;
        _liveHost = null;
        _liveRoom = null;
        _nextLivePresence = 0;
    }

    private static void ClearVerifiedLiveSeats()
    {
        Verified.Clear();
        _verifiedHost = null;
        _verifiedRoom = null;
        _verifiedScope = null;
    }

    private static void TickLiveSteam(long now)
    {
        if (_verifiedHost is { } previous &&
            (!previous.IsConnected || !ReferenceEquals(EasyTierSession.GetRoomForService(previous, true), _verifiedRoom)))
            ClearVerifiedLiveSeats();
        // Capture successful round trips in the lobby before a player can
        // disconnect on the first loading screen. Transfer only across the
        // exact same host, room and eventual run roster.
        if (SteamAvailable && !RunManager.Instance.IsInProgress &&
            (HostLobby() ?? OpenResumeLobby()?.NetService as NetHostGameService) is { } lobbyHost &&
            EasyTierSession.GetRoomForService(lobbyHost, true) is { } lobbyRoom)
        {
            if (!ReferenceEquals(_verifiedHost, lobbyHost) || !ReferenceEquals(_verifiedRoom, lobbyRoom))
            {
                ClearVerifiedLiveSeats();
                _verifiedHost = lobbyHost;
                _verifiedRoom = lobbyRoom;
            }
            if (_verifiedScope is null)
                foreach (var proof in SteamBackupSession.VerifiedHostSeats(lobbyHost, now))
                    Verified.Observe(proof.Steam, proof.Game);
        }

        if (SteamAvailable && LiveRejoinSession.ActiveHost is { } host &&
            EasyTierSession.GetRoomForService(host, host: true) is { } room && ActiveSeatScope(host) is { } scope &&
            RunManager.Instance.DebugOnlyGetState() is { GameMode: GameMode.Standard, IsCustomGame: false } run)
        {
            if (!ReferenceEquals(_verifiedHost, host) || !ReferenceEquals(_verifiedRoom, room) ||
                _verifiedScope is not null && _verifiedScope != scope)
            {
                ClearVerifiedLiveSeats();
                _verifiedHost = host;
                _verifiedRoom = room;
            }
            if (_verifiedScope is null)
            {
                Verified.KeepOnlySeats(run.Players.Select(p => p.NetId).ToHashSet());
                _verifiedScope = scope;
            }
            foreach (var proof in SteamBackupSession.VerifiedHostSeats(host, now))
                if (run.Players.Any(p => p.NetId == proof.Game))
                    Verified.Observe(proof.Steam, proof.Game);

            if (!ReferenceEquals(_liveHost, host) || !ReferenceEquals(_liveRoom, room) || _liveScope != scope)
            {
                ClearLiveHostPresence();
                _liveHost = host;
                _liveRoom = room;
                _liveScope = scope;
                _liveMarker = LiveRoomMarker(room);
            }
            if (_liveMarker is { } marker && now >= _nextLivePresence)
            {
                SteamFriends.SetRichPresence(LivePresenceKey, marker);
                _nextLivePresence = now + PresenceRefreshMs;
            }
        }
        else ClearLiveHostPresence();

        if (_liveAsk is not { } ask) return;
        if (!SteamAvailable || !DiscoveryScreenCurrent(ask.Screen) || EasyTierSession.IsRunning)
        {
            _liveAsk = null;
            return;
        }
        if (now >= ask.Expires)
        {
            _liveAsk = null;
            if (ask.Automatic is { } auto) RetryAuto(auto, now);
            else LanConnectPopupUtil.ShowInfo("未收到房主的对局重连确认。请刷新列表后重试。");
        }
        else if (now >= ask.RetryAt)
        {
            ask.RetryAt = now + 1_250;
            Send(ask.Host, ask.Automatic is { } auto
                ? AutoAsk + ask.Marker + " " + ask.Nonce + " " + auto.Plan.Run
                : LiveAsk + ask.Marker + " " + ask.Nonce);
        }
    }

    private static bool AcceptLiveSteamSession(ulong sender, long now) =>
        _liveAsk is { } ask && sender == ask.Host && now < ask.Expires && DiscoveryScreenCurrent(ask.Screen) ||
        _liveHost is { } host && ReferenceEquals(host, LiveRejoinSession.ActiveHost) && IsDiscoveryRequester(sender);

    private static void ReplyLiveAsk(ulong sender, string marker, string nonce, long now, string? runKey = null)
    {
        if (!EasyTierInviteWire.ValidTicket(marker) || !EasyTierInviteWire.ValidTicket(nonce) ||
            _liveMarker != marker || _liveHost is not { } host || _liveRoom is not { } room ||
            !ReferenceEquals(host, LiveRejoinSession.ActiveHost) ||
            !IsDiscoveryRequester(sender) || _liveScope is not { } scope || ActiveSeatScope(host) != scope)
            return;

        ulong originalSeat;
        try
        {
            var assignments = SeatBindings.Value;
            var assignedSeat = assignments.Find(scope,sender);
            if (!ReferenceEquals(_verifiedHost, host) || _verifiedScope != scope ||
                !EasyTierResumeAutoPolicy.TryResolveLive(Verified,sender,assignedSeat,
                    assignedSeat is null ? ReadOriginalSeat(scope,sender) : null,
                    id => assignments.IsAssigned(scope,id),out originalSeat))
            {
                Send(sender, LiveDeny + nonce + " binding");
                return;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            Send(sender, LiveDeny + nonce + " store");
            return;
        }
        if (runKey is not null)
        {
            if (RunManager.Instance.DebugOnlyGetState() is not { } actual || RunKey(actual) != runKey)
            {
                Send(sender, LiveDeny + nonce + " run");
                return;
            }
            if (!LiveRejoinSession.ReadyForAuto(originalSeat, out bool mapPending))
            {
                if (mapPending)
                {
                    _mapRequestedHost = host;
                    _mapRequestedUntil = now + 5_000;
                }
                string reason = LiveRejoinSession.WasManuallyRemoved(originalSeat) ? " removed" : mapPending ? " map" : " seat";
                Send(sender, LiveDeny + nonce + reason);
                return;
            }
            _mapRequestedHost = host;
            _mapRequestedUntil = now + 25_000;
        }
        if (!LiveRejoinSession.TryIssue(sender, originalSeat, now, out string grant))
        {
            Send(sender, LiveDeny + nonce + " seat");
            return;
        }
        string response = LiveReply + nonce + " " + originalSeat.ToString(CultureInfo.InvariantCulture) + " " +
            grant + " " + room.Encode();
        if (response.Length <= LiveMaxPacket) Send(sender, response);
    }

    // The caller already extracted an authenticated Steam sender from Valve's
    // callback. No account or seat claimed by the guest is used to authorize.
    private static bool HandleLiveSteam(ulong sender, string message, long now)
    {
        if (message.StartsWith(AutoAsk, StringComparison.Ordinal))
        {
            string[] p = message[AutoAsk.Length..].Split(' ', 3, StringSplitOptions.None);
            if (p.Length == 3 && p[2].Length == 64 && p[2].All(Uri.IsHexDigit))
                ReplyLiveAsk(sender, p[0], p[1], now, p[2]);
            return true;
        }
        if (message.StartsWith(LiveAsk, StringComparison.Ordinal))
        {
            string[] p = message[LiveAsk.Length..].Split(' ', 2, StringSplitOptions.None);
            if (p.Length == 2) ReplyLiveAsk(sender, p[0], p[1], now);
            return true;
        }

        bool denied = message.StartsWith(LiveDeny, StringComparison.Ordinal);
        if (!denied && !message.StartsWith(LiveReply, StringComparison.Ordinal)) return false;
        if (_liveAsk is not { } ask || sender != ask.Host || now >= ask.Expires || EasyTierSession.IsRunning ||
            !DiscoveryScreenCurrent(ask.Screen) ||
            (ask.Automatic is { VerifiedHost: > 0 } pinned
                ? pinned.VerifiedHost != sender || !IsDiscoveryRequester(sender)
                : LiveFriendMarker(new CSteamID(sender)) != ask.Marker))
            return true;

        string prefix = (denied ? LiveDeny : LiveReply) + ask.Nonce + " ";
        if (!message.StartsWith(prefix, StringComparison.Ordinal)) return true;
        string remainder = message[prefix.Length..];
        if (denied)
        {
            _liveAsk = null;
            string help = remainder switch
            {
                "run" => "房主对局已变化，已停止自动归队。",
                "removed" => "房主已移除该席位，已停止自动归队。",
                "binding" => "房主没有记录这个 Steam 账号对应的原角色。请在下次续局大厅请房主核对并绑定席位。",
                "store" => "房主无法读取已绑定的续局席位。本次重连没有影响当前对局。",
                _ => "原席位仍在线或当前无法重连。若刚掉线，请等旧连接释放后重试。"
            };
            if (ask.Automatic is { } retry)
            {
                if (remainder is "seat" or "map") RetryAuto(retry, now, remainder == "map");
                else FinishRecovery(help);
            }
            else LanConnectPopupUtil.ShowInfo(help);
            return true;
        }
        var parts = remainder.Split(' ', 3, StringSplitOptions.None);
        if (parts.Length != 3 || !ulong.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out ulong seat) ||
            seat <= 1 || !LiveRejoinAdmission.IsToken(parts[1]))
            return true;
        EasyTierRoom decoded;
        try { decoded = EasyTierRoom.Decode(parts[2]); }
        catch (InvalidOperationException) { return true; }
        if (LiveRoomMarker(decoded) != ask.Marker ||
            ask.ExpectedRoom is { } expected && !StringComparer.Ordinal.Equals(expected.Encode(), decoded.Encode()))
            return true;
        _liveAsk = null;
        if (ask.Automatic is { } auto)
        {
            if (ReferenceEquals(auto, _recovery))
            {
                if (seat != auto.Plan.Seat) FinishRecovery("席位与掉线前不一致，已停止自动归队。");
                else TaskHelper.RunSafely(ConnectAuto(auto, ask, decoded, seat, parts[1]));
            }
            return true;
        }
        TaskHelper.RunSafely(LiveRejoinSession.BeginAuthorizedJoin(ask.Screen, decoded, seat, parts[1]));
        return true;
    }
}
