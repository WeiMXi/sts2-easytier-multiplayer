using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.Dread;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Platform.Steam;
using MegaCrit.Sts2.Core.Runs;
using Steamworks;

namespace Sts2LanConnect.Scripts;

internal static partial class EasyTierSteamInvites
{
    private const long InviteTtl = 10 * 60_000;
    private const long HandshakeTtl = 30_000;
    private const long DiscoveryHandshakeTtl = 12_000;
    private const long PresenceRefreshMs = 8_000;
    private const string ModePresenceKey = "sts2_easytier_mode_v1";
    private const EFriendFlags FriendFlag = EFriendFlags.k_EFriendFlagImmediate;
    private static readonly FieldInfo? IsBeginningRunField = typeof(StartRunLobby).GetField(
        "_isBeginningRun", BindingFlags.Instance | BindingFlags.NonPublic);
    private static string? _discoveryMarker;
    private static long _refreshPresenceAt;
    internal sealed record FriendRoom(ulong Host, string Name, string Marker, bool Resume = false, bool Dread = false, bool ViaMember = false, string? ResumeRequest = null, bool Live = false);
    private static (EasyTierRoom Room, NSubmenu Screen, NetHostGameService Host)? _resumeHost;
    private static string? _resumeMarker;
    private static string? _resumeRequestToken;
    private sealed record ResumeApproval(ulong Sender, string Token, string Nonce, ulong NetId, long Expires);
    private static ResumeApproval? _pendingResume;
    private static ConfirmationDialog? _resumeDialog;
    private static readonly Lazy<EasyTierResumeSeats> SeatBindings = new(() => EasyTierResumeSeats.Local());
    private static readonly Dictionary<ulong, (ResumeApproval Request, ulong Seat, bool Automatic)> ResumeReplies = new();
    private static long _refreshResumeAt;
    private static EasyTierRoom? _memberResumeRoom;
    private static string? _memberResumeMarker;
    private static ulong _memberResumeIdentity;
    private static long _refreshMemberResumeAt;
    internal static bool IsBusy => _guest is not null || _joining || _liveAsk is not null;
    internal static bool WaitingResume(NJoinFriendScreen screen) =>
        _guest is { ResumeRequest: not null } pending && ReferenceEquals(pending.DiscoveryScreen, screen);
    internal static bool SteamAvailable => SteamInitializer.Initialized && SteamUser.BLoggedOn();
    private static readonly Dictionary<ulong, EasyTierInviteGrant> Grants = new();
    private static readonly EasyTierDelegatedInvites DelegatedGrants = new();
    private static readonly MessageHandlerDelegate<EasyTierInviteLobbyMessage> LobbyHandler = HandleLobbyMessage;
    private static INetGameService? _lobbyService;
    private static PendingInvite? _pendingInvite;
    private static readonly IntPtr[] MessagePointers = new IntPtr[12];
    private static Callback<GameRichPresenceJoinRequested_t>? _richInvite;
    private static Callback<SteamNetworkingMessagesSessionRequest_t>? _sessionRequest;
    private static bool _coldChecked, _joining, _reportedError;
    private static GuestAttempt? _guest;
    private static GuestAttempt? _connectingFriendRoom;
    private static string? _memberMarker;
    private static NetClientGameService? _memberService;
    private static long _refreshMemberAt;
    private static readonly Dictionary<ulong, (string Nonce, string Reply, long Expires)> MemberReplies = new();
    private static EasyTierRoom? _hostRoom;
    private static NSubmenu? _hostScreen;

    private sealed record PendingInvite(ulong Recipient, string Nonce, long ExpiresAt, Action<string> Complete,
        Action<ulong, string>? OnMemberGrant = null);

    private sealed class GuestAttempt(ulong host, string ticket, long now,
        NJoinFriendScreen? discoveryScreen = null, string? discoveryMarker = null, ulong member = 0, string? resumeRequest = null)
    {
        internal readonly ulong Host = host;
        internal readonly string Ticket = ticket;
        internal readonly NJoinFriendScreen? DiscoveryScreen = discoveryScreen;
        internal readonly string? DiscoveryMarker = discoveryMarker;
        internal readonly string? ResumeRequest = resumeRequest;
        internal readonly ulong Member = member; // When Host == Member, still asking B for a ticket.
        internal readonly long ExpiresAt = now + (resumeRequest is not null ? 45_000 : discoveryScreen is null ? HandshakeTtl : DiscoveryHandshakeTtl);
        internal long RetryAt = now;
        internal bool UsedSteam;
        internal bool Cancelled;
    }

    internal static bool CanInvite => SteamInitializer.Initialized && (CanHostInvite || ClientLobby() is not null);

    private static bool CanHostInvite => SteamInitializer.Initialized && _hostRoom is not null && EasyTierSession.IsRunning
        && _hostScreen is not null && GodotObject.IsInstanceValid(_hostScreen) && _hostScreen.IsVisibleInTree()
        && !RunManager.Instance.IsInProgress;

    private static NetClientGameService? ClientLobby()
    {
        if (!EasyTierSession.IsRunning || RunManager.Instance.IsInProgress
            || ReadyMenu()?.SubmenuStack.Peek() is not { } screen || !screen.IsVisibleInTree())
            return null;
        return StartLobby(screen)?.NetService is NetClientGameService { IsConnected: true } client &&
            EasyTierSession.GetHudEndpointForService(client) is not null ? client : null;
    }

    private static StartRunLobby? StartLobby(NSubmenu? screen) => screen switch
    {
        NCharacterSelectScreen standard => standard.Lobby,
        NDreadScreen dread => dread.Lobby,
        _ => null
    };

    private static NetHostGameService? HostLobby()
    {
        if (!CanHostInvite || StartLobby(_hostScreen)?.NetService is not NetHostGameService { IsConnected: true } host)
            return null;
        return EasyTierSession.GetHudEndpointForService(host) is not null ? host : null;
    }

    private static bool IsDiscoveryOpen()
        => HostLobby() is not null && ReadyMenu()?.SubmenuStack.Peek() == _hostScreen
            && StartLobby(_hostScreen) is { } lobby && lobby.Players.Count < LanConnectConstants.DefaultMaxPlayers
            && IsBeginningRunField?.GetValue(lobby) is false;

    private static void UpdateDiscoveryPresence(long now)
    {
        if (!SteamAvailable || !IsDiscoveryOpen())
        {
            ClearDiscoveryPresence();
            return;
        }
        _discoveryMarker ??= EasyTierInviteWire.CreateTicket();
        if (now < _refreshPresenceAt) return;
        _refreshPresenceAt = now + PresenceRefreshMs;
        // Only touch our own key. Republish in case the game refreshed its own rich presence.
        SteamFriends.SetRichPresence(EasyTierDiscoveryWire.PresenceKey, _discoveryMarker);
        SteamFriends.SetRichPresence(ModePresenceKey, _hostScreen is NDreadScreen ? "dread" : "");
    }

    private static void ClearDiscoveryPresence()
    {
        if (_discoveryMarker is null) return;
        _discoveryMarker = null;
        _refreshPresenceAt = 0;
        if (SteamInitializer.Initialized)
        {
            SteamFriends.SetRichPresence(EasyTierDiscoveryWire.PresenceKey, "");
            SteamFriends.SetRichPresence(ModePresenceKey, "");
        }
    }

    internal static void BindResume(EasyTierRoom room, NSubmenu screen, NetHostGameService host)
    {
        ClearHost();
        ClearOriginalLobby();
        _resumeHost = (room, screen, host);
        try
        {
            AttachSeatPanel(screen, host);
            EasyTierResumeAutoOriginalUi.Attach(screen, host);
        }
        catch (Exception ex) { Log.Warn($"Resume panel unavailable: {ex.GetType().Name}"); }
    }

    private static void UpdateResumePresence(long now)
    {
        if (_resumeHost is not { } owner || !owner.Host.IsConnected || !GodotObject.IsInstanceValid(owner.Screen)
            || RunManager.Instance.IsInProgress || !owner.Screen.IsVisibleInTree())
        {
            ClearResume();
            return;
        }
        if (OpenResumeLobby() is null)
        {
            ClearResumePresence();
            return;
        }
        _resumeMarker ??= EasyTierResumeLobby.Marker(owner.Room);
        _resumeRequestToken ??= EasyTierInviteWire.CreateTicket();
        if (_pendingResume is { } stale && now >= stale.Expires) ClearPendingResume();
        foreach (var item in ResumeReplies.ToArray())
            if (now >= item.Value.Request.Expires) ResumeReplies.Remove(item.Key);
        if (now < _refreshResumeAt) return;
        _refreshResumeAt = now + PresenceRefreshMs;
        SteamFriends.SetRichPresence(EasyTierResumeLobby.PresenceKey, _resumeMarker);
        SteamFriends.SetRichPresence(EasyTierResumeDiscovery.RequestKey, _resumeRequestToken);
    }

    private static void ClearResumePresence()
    {
        if (_resumeMarker is null) return;
        _resumeMarker = null;
        _resumeRequestToken = null;
        _refreshResumeAt = 0;
        ClearPendingResume();
        ResumeReplies.Clear();
        if (SteamInitializer.Initialized)
        {
            SteamFriends.SetRichPresence(EasyTierResumeLobby.PresenceKey, "");
            SteamFriends.SetRichPresence(EasyTierResumeDiscovery.RequestKey, "");
        }
    }

    private static void ClearResume()
    {
        _resumeHost = null;
        ClearResumePresence();
    }

    private static LoadRunLobby? OpenResumeLobby()
        => _resumeHost is { } owner && SteamAvailable && owner.Host.IsConnected &&
            GodotObject.IsInstanceValid(owner.Screen) && owner.Screen.IsVisibleInTree() &&
            !RunManager.Instance.IsInProgress && ReadyMenu()?.SubmenuStack.Peek() == owner.Screen &&
            ReferenceEquals(EasyTierSession.GetRoomForService(owner.Host, host: true), owner.Room) &&
            EasyTierResumeLobby.GetLobby(owner.Screen) is { } lobby &&
            ReferenceEquals(lobby.NetService, owner.Host) && lobby.Players.Count < lobby.Run.Players.Count &&
            !lobby.IsAboutToBeginGame() ? lobby : null;

    private static bool HasOpenSeat(LoadRunLobby? lobby, ulong netId) => lobby is not null && netId > 1
        && lobby.Run.Players.Any(player => player.NetId == netId)
        && !lobby.Players.Any(player => player.id == netId);

    private static void ClearPendingResume()
    {
        _pendingResume = null;
        if (GodotObject.IsInstanceValid(_resumeDialog)) _resumeDialog!.QueueFree();
        _resumeDialog = null;
    }

    private static string? SeatScope(LoadRunLobby lobby)
    {
        if (lobby.Run.SerializableRng?.Seed is not { } seed || SteamUser.GetSteamID().m_SteamID is 0) return null;
        return SteamUser.GetSteamID().m_SteamID.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + ":" + EasyTierResumeLobby.CheckpointKey(
                MegaCrit.Sts2.Core.Saves.SaveManager.Instance.CurrentProfileId,
                lobby.Run.StartTime, seed, lobby.Run.Players.Select(p => p.NetId));
    }

    private static bool ReservedForAnother(ulong seat, ulong sender, long now) =>
        ResumeReplies.Values.Any(reply => reply.Seat == seat && reply.Request.Sender != sender &&
            now < reply.Request.Expires);

    private static void HandleResumeRequest(ulong sender, string message, long now)
    {
        if (!EasyTierResumeDiscovery.TryRead(message, out string token, out string nonce, out ulong netId)
            || !IsDiscoveryRequester(sender) || _resumeRequestToken != token || OpenResumeLobby() is not { } lobby
            || SeatScope(lobby) is not { } scope)
            return;
        var request = new ResumeApproval(sender, token, nonce, netId, now + 45_000);
        EasyTierResumeSeats seats;
        ulong[] available;
        bool verifiedOriginal = false;
        try
        {
            seats = SeatBindings.Value;
            var owner = (NetHostGameService)lobby.NetService;
            bool autoEnabled = EasyTierResumeAutoOriginalUi.IsEnabled(owner,lobby);
            if (seats.Find(scope, sender) is { } bound)
            {
                ReplyResume(request, bound, now);
                return;
            }
            if (ResumeReplies.TryGetValue(sender, out var prior) && now < prior.Request.Expires)
            {
                if (prior.Request.Nonce == nonce && prior.Request.NetId == netId && (!prior.Automatic || autoEnabled))
                {
                    ReplyResume(prior.Request, prior.Seat, now);
                    return;
                }
                // A new request is never granted from an old reply.
                if (prior.Seat == 0)
                {
                    Send(sender, EasyTierResumeDiscovery.Deny + nonce + " no");
                    return;
                }
                ResumeReplies.Remove(sender);
            }
            ulong? original = ReadOriginalSeat(scope, sender);
            var route = EasyTierResumeAutoPolicy.Decide(autoEnabled,
                original, id=>HasOpenSeat(lobby,id) && !ReservedForAnother(id,sender,now), id=>seats.IsAssigned(scope,id));
            if(route is EasyTierResumeAutoPolicy.Result.Unavailable)
            {
                Send(sender, EasyTierResumeDiscovery.Deny + nonce + " seat");
                return;
            }
            if(route is EasyTierResumeAutoPolicy.Result.Auto && original is ulong originalSeat)
            {
                // Automatic recognition isn't an explicit transfer. Hold
                // the seat only for this lobby/request, never save it as a binding.
                if(ResumeReplies.Count >= 32)
                    Send(sender,EasyTierResumeDiscovery.Deny + nonce + " busy");
                else
                {
                    ResumeReplies[sender] = (request,originalSeat,true);
                    ReplyResume(request,originalSeat,now);
                }
                return;
            }
            verifiedOriginal=route is EasyTierResumeAutoPolicy.Result.ConfirmOriginal;
            available = verifiedOriginal && original.HasValue ? [original.Value] :
                lobby.Run.Players.Select(p => p.NetId).Where(id => HasOpenSeat(lobby, id) &&
                    !seats.IsAssigned(scope, id) && !ReservedForAnother(id,sender,now)).ToArray();
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            Send(sender, EasyTierResumeDiscovery.Deny + nonce + " store");
            return;
        }
        if (available.Length == 0)
        {
            if (ResumeReplies.Count < 32) ResumeReplies[sender] = (request, 1, false);
            Send(sender, EasyTierResumeDiscovery.Deny + nonce + " seat");
            return;
        }
        if ((_pendingResume is { } pending && (pending.Sender != sender || pending.Nonce != nonce)) || ResumeReplies.Count >= 32)
        {
            Send(sender, EasyTierResumeDiscovery.Deny + nonce + " busy");
            return;
        }
        if (_pendingResume is not null || Engine.GetMainLoop() is not SceneTree tree)
            return;

        _pendingResume = request;
        string name = EasyTierHudIdentity.Clean(SteamFriends.GetFriendPersonaName(new CSteamID(sender)) ?? "", 50);
        var dialog = new ConfirmationDialog
        {
            Title = verifiedOriginal ? "允许原队友归队" : "核对续局席位",
            DialogText = verifiedOriginal
                ? $"「{(name.Length == 0 ? "未知昵称" : name)}」是已验证的原队友。此大厅关闭了自动绑定，只能确认他认回自己的角色。"
                : $"Steam 好友「{(name.Length == 0 ? "未知昵称" : name)}」请求续局，但房主没有此局的已验证原席位记录。请先核对他原来的角色；要让他接手别人的空位，再明确选中该角色。绑定后只认此 Steam 账号。",
            DialogAutowrap = true, OkButtonText = verifiedOriginal ? "允许归队" : "确认绑定并允许", CancelButtonText = "拒绝"
        };
        var selection = new OptionButton { CustomMinimumSize = new Vector2(400, 38) };
        selection.AddItem(verifiedOriginal ? "请确认原角色" : "请选择允许认回或接手的空位");
        for (int i = 0; i < available.Length; i++)
        {
            ulong id = available[i];
            var player = lobby.Run.Players.First(p => p.NetId == id);
            int originalOrder = lobby.Run.Players.FindIndex(p => p.NetId == id) + 1;
            string character = CharacterName(player.CharacterId?.Entry);
            selection.AddItem($"原存档第 {originalOrder} 位 · {character} · HP {player.CurrentHp}/{player.MaxHp}"
                + (id == netId ? "（与对方原配置吻合）" : ""));
        }
        selection.Select(0);
        var ok = dialog.GetOkButton();
        ok.Disabled = true;
        selection.ItemSelected += index =>
        {
            ok.Disabled = index <= 0;
            ok.Text = verifiedOriginal ? "允许归队" : index <= 0 ? "确认绑定并允许" : "确认绑定 · " + selection.GetItemText((int)index).Split(" · ")[0];
        };
        dialog.AddChild(selection);
        _resumeDialog = dialog;
        void Finish(bool approve)
        {
            if (!ReferenceEquals(_pendingResume, request)) return;
            int selected = selection.Selected - 1;
            ClearPendingResume();
            long current = System.Environment.TickCount64;
            if (current >= request.Expires || _resumeRequestToken != token ||
                !ReferenceEquals(OpenResumeLobby(), lobby) || SeatScope(lobby) != scope || !IsDiscoveryRequester(sender)) return;
            ulong seat = 0;
            if (approve && selected >= 0 && selected < available.Length && HasOpenSeat(lobby, available[selected]) &&
                !ReservedForAnother(available[selected],sender,current))
            {
                try
                {
                    ulong chosen = available[selected];
                    if (verifiedOriginal
                        ? ReadOriginalSeat(scope,sender) == chosen && !seats.IsAssigned(scope,chosen)
                        : seats.TryBind(scope,sender,chosen))
                        seat = chosen;
                }
                catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
                {
                    Send(sender, EasyTierResumeDiscovery.Deny + nonce + " store");
                    LanConnectPopupUtil.ShowInfo("无法写入本机的续局席位绑定，原存档未修改。请检查本机设置目录权限。");
                    return;
                }
            }
            ResumeReplies[sender] = (request, seat, false);
            ReplyResume(request, seat, current);
        }
        dialog.Confirmed += () => Finish(true);
        dialog.Canceled += () => Finish(false);
        dialog.CloseRequested += () => Finish(false);
        tree.Root.AddChild(dialog);
        EasyTierOverlayFont.Apply(dialog);
        dialog.PopupCentered(new Vector2I(530, 0));
    }

    private static void ReplyResume(ResumeApproval request, ulong seat, long now)
    {
        var lobby = OpenResumeLobby();
        if (_resumeHost is not { } owner || now >= request.Expires || lobby is null ||
            !IsDiscoveryRequester(request.Sender) || _resumeRequestToken != request.Token) return;
        if (seat > 1 && EasyTierResumeDiscovery.CanGrant(true, true, HasOpenSeat(lobby, seat), true,
            request.Sender, request.Sender, _resumeRequestToken, request.Token))
            Send(request.Sender, EasyTierResumeDiscovery.Reply(request.Nonce, seat, owner.Room.Encode()));
        else
            Send(request.Sender, EasyTierResumeDiscovery.Deny + request.Nonce + (seat > 0 ? " seat" : " no"));
    }

    private static void UpdateMemberResumePresence(long now)
    {
        // A guest can advertise a continuation only after the native game has
        // admitted them into its load lobby. Unvalidated transports don't qualify.
        NSubmenu? screen = ReadyMenu()?.SubmenuStack.Peek();
        if (!SteamAvailable || EasyTierResumeLobby.GetLobby(screen) is not
            { NetService: NetClientGameService { IsConnected: true } client } lobby ||
            EasyTierSession.GetRoomForService(client, host: false) is not { } room ||
            lobby.Players.Count >= lobby.Run.Players.Count || lobby.IsAboutToBeginGame() ||
            !lobby.Players.Any(player => player.id == client.NetId) ||
            !lobby.Run.Players.Any(player => player.NetId == client.NetId))
        {
            ClearMemberResumePresence();
            return;
        }

        ulong member = SteamUser.GetSteamID().m_SteamID;
        if (member == 0) { ClearMemberResumePresence(); return; }
        if (!ReferenceEquals(_memberResumeRoom, room) || _memberResumeIdentity != member)
        {
            _memberResumeRoom = room;
            _memberResumeIdentity = member;
            _memberResumeMarker = EasyTierResumeLobby.MemberMarker(room, member);
            _refreshMemberResumeAt = 0;
        }
        if (now < _refreshMemberResumeAt) return;
        _refreshMemberResumeAt = now + PresenceRefreshMs;
        SteamFriends.SetRichPresence(EasyTierResumeLobby.MemberPresenceKey, _memberResumeMarker);
    }

    private static void ClearMemberResumePresence()
    {
        if (_memberResumeMarker is null) return;
        _memberResumeRoom = null;
        _memberResumeMarker = null;
        _memberResumeIdentity = 0;
        _refreshMemberResumeAt = 0;
        if (SteamInitializer.Initialized)
            SteamFriends.SetRichPresence(EasyTierResumeLobby.MemberPresenceKey, "");
    }

    internal static EasyTierRoom? ResolveFriendResume(FriendRoom room)
    {
        if (!SteamAvailable || !room.Resume || !SameGameFriend(new CSteamID(room.Host))) return null;
        string marker = SteamFriends.GetFriendRichPresence(new CSteamID(room.Host),
            room.ViaMember ? EasyTierResumeLobby.MemberPresenceKey : EasyTierResumeLobby.PresenceKey);
        if (!string.Equals(room.Marker, marker, StringComparison.Ordinal)) return null;
        return room.ViaMember ? JoinFriendScreenPatches.FindRememberedRoomViaMember(room.Host, marker)
            : JoinFriendScreenPatches.FindRememberedRoom(marker);
    }

    // Presence is an advertiser-side discovery filter, not authentication for the
    // person asking to join. Steam Invisible hides game activity without removing friendship.
    private static bool SameGameFriend(CSteamID friend)
        => friend.IsValid() && SteamFriends.HasFriend(friend, FriendFlag)
            && SteamFriends.GetFriendGamePlayed(friend, out FriendGameInfo_t game)
            && game.m_gameID.AppID() == SteamUtils.GetAppID();

    // SteamNetworkingMessages already identifies the sender. Still require a current,
    // unblocked direct friendship, and verify the request's exact live marker before replying.
    private static bool IsDiscoveryRequester(ulong authenticatedSender)
    {
        CSteamID friend = new(authenticatedSender);
        return SteamAvailable && friend.IsValid() && SteamFriends.HasFriend(friend, FriendFlag)
            && !SteamFriends.HasFriend(friend, EFriendFlags.k_EFriendFlagBlocked
                | EFriendFlags.k_EFriendFlagIgnored | EFriendFlags.k_EFriendFlagIgnoredFriend);
    }

    private static string? FriendDiscoveryMarker(CSteamID friend)
    {
        if (!SameGameFriend(friend)) return null;
        string marker = SteamFriends.GetFriendRichPresence(friend, EasyTierDiscoveryWire.PresenceKey);
        return EasyTierInviteWire.ValidTicket(marker) ? marker : null;
    }

    private static string? FriendMemberMarker(ulong member)
    {
        var friend = new CSteamID(member);
        if (!SameGameFriend(friend)) return null;
        string marker = SteamFriends.GetFriendRichPresence(friend, EasyTierMemberDiscoveryWire.PresenceKey);
        return EasyTierInviteWire.ValidTicket(marker) ? marker : null;
    }

    private static NetClientGameService? OpenMemberLobby()
    {
        var screen = ReadyMenu()?.SubmenuStack.Peek();
        return ClientLobby() is { } guest && StartLobby(screen) is { } lobby
            && lobby.Players.Count < LanConnectConstants.DefaultMaxPlayers
            && IsBeginningRunField?.GetValue(lobby) is false ? guest : null;
    }

    private static void UpdateMemberPresence(long now)
    {
        if (!SteamAvailable || OpenMemberLobby() is not { } member)
        {
            ClearMemberPresence();
            return;
        }
        if (!ReferenceEquals(_memberService, member)) ClearMemberPresence();
        _memberService = member;
        _memberMarker ??= EasyTierInviteWire.CreateTicket();
        if (now < _refreshMemberAt) return;
        _refreshMemberAt = now + PresenceRefreshMs;
        SteamFriends.SetRichPresence(EasyTierMemberDiscoveryWire.PresenceKey, _memberMarker);
        SteamFriends.SetRichPresence(EasyTierMemberDiscoveryWire.ModeKey,
            ReadyMenu()?.SubmenuStack.Peek() is NDreadScreen ? "dread" : "");
        foreach (var item in MemberReplies.ToArray())
            if (item.Value.Expires <= now) MemberReplies.Remove(item.Key);
    }

    private static void ClearMemberPresence()
    {
        _memberService = null;
        MemberReplies.Clear();
        if (_memberMarker is null) return;
        _memberMarker = null;
        _refreshMemberAt = 0;
        if (SteamInitializer.Initialized)
        {
            SteamFriends.SetRichPresence(EasyTierMemberDiscoveryWire.PresenceKey, "");
            SteamFriends.SetRichPresence(EasyTierMemberDiscoveryWire.ModeKey, "");
        }
    }

    internal static List<FriendRoom> GetFriendRooms()
    {
        var rooms = new List<FriendRoom>();
        if (!SteamAvailable) return rooms;

        int count = SteamFriends.GetFriendCount(FriendFlag);
        for (int i = 0; i < count; i++)
        {
            CSteamID friend = SteamFriends.GetFriendByIndex(i, FriendFlag);
            if (!SameGameFriend(friend)) continue;
            string name = EasyTierHudIdentity.Clean(SteamFriends.GetFriendPersonaName(friend) ?? "", 50);
            if (name.Length == 0) name = "Steam 好友";
            if (FriendDiscoveryMarker(friend) is { } marker)
                rooms.Add(new FriendRoom(friend.m_SteamID, name, marker, Dread:
                    SteamFriends.GetFriendRichPresence(friend, ModePresenceKey) == "dread"));
            else if (FriendMemberMarker(friend.m_SteamID) is { } via)
                rooms.Add(new FriendRoom(friend.m_SteamID, name, via, ViaMember: true, Dread:
                    SteamFriends.GetFriendRichPresence(friend, EasyTierMemberDiscoveryWire.ModeKey) == "dread"));
            if (LiveFriendMarker(friend) is { } live)
            {
                rooms.Add(new FriendRoom(friend.m_SteamID, name, live, Resume: true, Live: true));
                continue;
            }
            string resume = SteamFriends.GetFriendRichPresence(friend, EasyTierResumeLobby.PresenceKey);
            string requestToken = SteamFriends.GetFriendRichPresence(friend, EasyTierResumeDiscovery.RequestKey);
            if (EasyTierResumeDiscovery.Visible(true, resume, requestToken,
                JoinFriendScreenPatches.FindRememberedRoom(resume) is not null))
                rooms.Add(new FriendRoom(friend.m_SteamID, name, resume, Resume: true,
                    ResumeRequest: EasyTierInviteWire.ValidTicket(requestToken) ? requestToken : null));
            else
            {
                string viaResume = SteamFriends.GetFriendRichPresence(friend, EasyTierResumeLobby.MemberPresenceKey);
                if (JoinFriendScreenPatches.FindRememberedRoomViaMember(friend.m_SteamID, viaResume) is not null)
                    rooms.Add(new FriendRoom(friend.m_SteamID, name, viaResume, Resume: true, ViaMember: true));
            }
        }
        rooms.Sort((left, right) =>
        {
            int order = StringComparer.CurrentCulture.Compare(left.Name, right.Name);
            return order != 0 ? order : left.Host.CompareTo(right.Host);
        });
        return rooms;
    }

    internal static bool JoinFriendRoom(NJoinFriendScreen screen, FriendRoom room)
    {
        if (IsBusy || !SteamAvailable || EasyTierSession.IsRunning || !DiscoveryScreenCurrent(screen))
            return false;
        if (room.Live) return BeginLiveRequest(screen, room);
        if (room.Resume)
        {
            var friend = new CSteamID(room.Host);
            if (room.ViaMember || !EasyTierInviteWire.ValidTicket(room.ResumeRequest) || !SameGameFriend(friend)
                || SteamFriends.GetFriendRichPresence(friend, EasyTierResumeLobby.PresenceKey) != room.Marker
                || SteamFriends.GetFriendRichPresence(friend, EasyTierResumeDiscovery.RequestKey) != room.ResumeRequest)
            {
                LanConnectPopupUtil.ShowInfo("这个续局已变化，或房主版本不支持从列表请求加入。请刷新列表或让房主发当前房间码。");
                return false;
            }
            _guest = new GuestAttempt(room.Host, EasyTierInviteWire.CreateTicket(),
                System.Environment.TickCount64, screen, room.Marker, resumeRequest: room.ResumeRequest);
            return true;
        }
        // Verify the cache again after the explicit click. Never switch to a newly opened
        // lobby under the same owner's name in place of the selected row.
        if ((room.ViaMember ? FriendMemberMarker(room.Host) : FriendDiscoveryMarker(new CSteamID(room.Host))) != room.Marker)
        {
            LanConnectPopupUtil.ShowInfo("该好友房间已变化或已关闭，请重新选择。");
            return false;
        }

        _guest = new GuestAttempt(room.Host, EasyTierInviteWire.CreateTicket(),
            System.Environment.TickCount64, screen, room.Marker, room.ViaMember ? room.Host : 0);
        return true;
    }

    internal static void CancelFriendRoom(NJoinFriendScreen screen)
    {
        if (CanCancelAuto && ReferenceEquals(_recovery?.Screen, screen)) CancelAuto();
        if (_liveAsk is { } live && ReferenceEquals(live.Screen, screen)) _liveAsk = null;
        if (ReferenceEquals(_guest?.DiscoveryScreen, screen)) _guest = null;
        if (_connectingFriendRoom is { } connecting && ReferenceEquals(connecting.DiscoveryScreen, screen))
            connecting.Cancelled = true;
    }

    private static bool DiscoveryScreenCurrent(NJoinFriendScreen screen)
        => GodotObject.IsInstanceValid(screen) && screen.IsInsideTree() && screen.IsVisibleInTree()
            && ReadyMenu()?.SubmenuStack.Peek() == screen;

    internal static void BindHost(EasyTierRoom room, NSubmenu screen)
    {
        ClearHost();
        _hostRoom = room;
        _hostScreen = screen;
        NoteOriginalLobby(room, StartLobby(screen)?.NetService as NetHostGameService);
        SetLobbyService(HostLobby());
    }

    internal static void ClearHost()
    {
        ClearDiscoveryPresence();
        ClearResume();
        Grants.Clear();
        DelegatedGrants.Clear();
        _hostRoom = null;
        _hostScreen = null;
        if (_lobbyService is NetHostGameService) SetLobbyService(null);
    }

    internal static void Reset()
    {
        CancelAuto();
        _liveAsk = null;
        ClearOriginalLobby();
        ClearVerifiedLiveSeats();
        ClearLiveHostPresence();
        ClearHost();
        ClearMemberPresence();
        ClearMemberResumePresence();
        SetLobbyService(null);
        _guest = null;
        if (_connectingFriendRoom is { } connecting) connecting.Cancelled = true;
        _connectingFriendRoom = null;
        _joinGeneration++;
        _joining = false;
        _coldChecked = false;
        _richInvite?.Dispose();
        _sessionRequest?.Dispose();
        _richInvite = null;
        _sessionRequest = null;
    }

    private static void SetLobbyService(INetGameService? service)
    {
        if (ReferenceEquals(_lobbyService, service)) return;
        if (_lobbyService is { } old)
        {
            old.UnregisterMessageHandler(LobbyHandler);
            if (old is NetHostGameService oldHost) oldHost.ClientDisconnected -= OnLobbyPeerDisconnected;
        }
        if (service is { } next)
        {
            next.RegisterMessageHandler(LobbyHandler);
            if (next is NetHostGameService newHost) newHost.ClientDisconnected += OnLobbyPeerDisconnected;
        }
        _lobbyService = service;
        if (_pendingInvite is { } pending)
        {
            _pendingInvite = null;
            pending.Complete("邀请未发送：已离开选角房间。");
        }
    }

    private static void OnLobbyPeerDisconnected(ulong peer, NetErrorInfo _) => DelegatedGrants.RevokePeer(peer);

    private static bool IsCurrentLobbyPeer(ulong peer) => HostLobby() is { } host
        && host.ConnectedPeers.Any(p => p.peerId == peer && p.readyForBroadcasting)
        && StartLobby(_hostScreen)?.Players.Any(player => player.id == peer) == true;

    internal static void Invite(CSteamID friend, Action<string> complete)
    {
        if (!CanInvite || !friend.IsValid() || !SteamFriends.HasFriend(friend, EFriendFlags.k_EFriendFlagImmediate))
        {
            complete("发送失败：Steam 或远程房间未就绪。");
            return;
        }
        ulong id = friend.m_SteamID;
        ulong local = SteamUser.GetSteamID().m_SteamID;
        long now = System.Environment.TickCount64;
        if (CanHostInvite)
        {
            if (Grants.Count >= 128 && !Grants.ContainsKey(id))
            {
                complete("邀请过多。请稍后重试。");
                return;
            }
            string ticket = EasyTierInviteWire.CreateTicket();
            // Original direct invitation format remains supported.
            if (!SendInvitation(friend, EasyTierInviteWire.BuildLaunch(local, ticket), complete)) return;
            Grants[id] = new EasyTierInviteGrant(id, ticket, now, InviteTtl);
            return;
        }

        if (ClientLobby() is not { } guestLobby)
        {
            complete("请先加入 EasyTier 选角房间。");
            return;
        }
        SetLobbyService(guestLobby);
        if (_pendingInvite is not null)
        {
            complete("正在等待房主确认上一条邀请。");
            return;
        }
        RequestDelegated(guestLobby, id, now, complete);
    }

    private static void RequestDelegated(NetClientGameService guestLobby, ulong id, long now,
        Action<string> complete, Action<ulong, string>? onMemberGrant = null)
    {
        string nonce = EasyTierInviteWire.CreateTicket();
        _pendingInvite = new PendingInvite(id, nonce, now + 12_000, complete, onMemberGrant);
        guestLobby.SendMessage(new EasyTierInviteLobbyMessage
        {
            Kind = EasyTierInviteLobbyKind.Request, Recipient = id, Nonce = nonce
        });
    }

    private static bool SendInvitation(CSteamID friend, string connect, Action<string> complete)
    {
        bool sent = SteamFriends.InviteUserToGame(friend, connect);
        complete(sent ? "Steam 已接受发送请求，等待好友接受。" : "Steam 发送失败。请检查在线状态或改用房间码。");
        return sent;
    }

    private static void HandleLobbyMessage(EasyTierInviteLobbyMessage message, ulong sender)
    {
        long now = System.Environment.TickCount64;
        if (_lobbyService is NetHostGameService host && ReferenceEquals(host, HostLobby())
            && message.Kind == EasyTierInviteLobbyKind.Request && IsCurrentLobbyPeer(sender))
        {
            CSteamID recipient = new(message.Recipient);
            ulong hostSteamId = SteamUser.GetSteamID().m_SteamID;
            // The server's game bus exposes a logical sender ID. The redeemable secret is minted
            // by the host and returned only to the real connected peer by a targeted unicast.
            // A spoofed sender in a request cannot see the actual ticket.
            string? ticket = recipient.IsValid() && message.Recipient != hostSteamId
                && IsDiscoveryOpen()
                ? DelegatedGrants.Issue(sender, message.Recipient, now, IsCurrentLobbyPeer) : null;
            var reply = new EasyTierInviteLobbyMessage
            {
                Kind = ticket is null ? EasyTierInviteLobbyKind.Rejected : EasyTierInviteLobbyKind.Granted,
                Recipient = message.Recipient, Nonce = message.Nonce
            };
            if (ticket is not null)
            {
                reply.HostSteamId = hostSteamId;
                reply.Ticket = ticket;
            }
            host.SendMessage(reply, sender);
            return;
        }

        if (_lobbyService is not NetClientGameService client || !ReferenceEquals(client, ClientLobby())
            || sender != client.HostNetId || _pendingInvite is not { } pending || now >= pending.ExpiresAt
            || message.Recipient != pending.Recipient || message.Nonce != pending.Nonce)
            return;
        if (message.Kind == EasyTierInviteLobbyKind.Rejected)
        {
            _pendingInvite = null;
            pending.Complete("房主无法签发邀请：房间已满或邀请过多。");
            return;
        }
        if (message.Kind != EasyTierInviteLobbyKind.Granted || !new CSteamID(message.HostSteamId).IsValid()
            || !EasyTierInviteWire.ValidTicket(message.Ticket) || message.Ticket == pending.Nonce)
            return;

        _pendingInvite = null;
        ulong local = SteamUser.GetSteamID().m_SteamID;
        CSteamID friend = new(pending.Recipient);
        if (message.HostSteamId == local || message.HostSteamId == pending.Recipient
            || !SteamFriends.HasFriend(friend, EFriendFlags.k_EFriendFlagImmediate))
        {
            pending.Complete("邀请未发送：好友已是房主或 Steam 好友状态已变化。");
            return;
        }
        if (pending.OnMemberGrant is { } granted)
        {
            granted(message.HostSteamId, message.Ticket);
            return;
        }
        SendInvitation(friend, EasyTierInviteWire.BuildDelegatedLaunch(local, message.HostSteamId, message.Ticket),
            pending.Complete);
    }

    internal static void Tick()
    {
        LanQuickReloadRejoin.Tick();
        if (!SteamInitializer.Initialized)
        {
            if (_richInvite is not null) Reset();
            return;
        }
        try
        {
            _richInvite ??= Callback<GameRichPresenceJoinRequested_t>.Create(OnRichInvite);
            _sessionRequest ??= Callback<SteamNetworkingMessagesSessionRequest_t>.Create(OnSessionRequest);
            if (!_coldChecked)
            {
                _coldChecked = true;
                if (SteamApps.GetLaunchCommandLine(out string launchArgs, 256) > 0 && !string.IsNullOrEmpty(launchArgs)
                    && EasyTierInviteWire.TryParseArguments(launchArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries), out var destination))
                    QueueGuest(destination, cold: true);
            }

            long now = System.Environment.TickCount64;
            if (_hostRoom is not null && !CanHostInvite) ClearHost();
            UpdateDiscoveryPresence(now);
            UpdateResumePresence(now);
            UpdateMemberResumePresence(now);
            UpdateMemberPresence(now);
            TickOriginalLobby(now);
            TickAuto(now);
            TickLiveSteam(now);
            SetLobbyService((INetGameService?)HostLobby() ?? ClientLobby());
            if (_pendingInvite is { } pending && pending.ExpiresAt <= now)
            {
                _pendingInvite = null;
                pending.Complete("等待房主确认超时。请确认双方使用同版 Mod 并仍在选角房间。");
            }
            foreach (var entry in Grants.ToArray())
                if (!entry.Value.CanAccept(entry.Key, now)) Grants.Remove(entry.Key);
            DelegatedGrants.Sweep(now, IsCurrentLobbyPeer);

            if (_guest is { } guest)
            {
                if (guest.DiscoveryScreen is { } from && (!DiscoveryScreenCurrent(from)
                    || (guest.Member != 0 && FriendMemberMarker(guest.Member) != guest.DiscoveryMarker)))
                {
                    _guest = null;
                }
                else if (guest.ExpiresAt <= now)
                {
                    _guest = null;
                    LanConnectPopupUtil.ShowInfo(guest.DiscoveryScreen is null
                        ? "Steam 邀请已超时。请让邀请人重新发送，或向房主要房间码。"
                        : guest.ResumeRequest is not null ? "等待房主允许续局超时。请确认房主仍在续局大厅，再点一次。"
                        : "未收到 Steam 好友房间的确认。请确认大厅仍开放；也可以向房主私下索取房间码，在加入页输入，不用更改隐身状态。读档请选带「续局」的房间。");
                }
                else if (now >= guest.RetryAt && ReadyMenu() is not null)
                {
                    guest.RetryAt = now + 1250;
                    guest.UsedSteam = true;
                    Send(guest.Host, guest.ResumeRequest is { } resume
                        ? EasyTierResumeDiscovery.Request(resume, guest.Ticket, LanConnectConfig.ExistingClientNetId)
                        : guest.Member != 0 && guest.Host == guest.Member
                        ? EasyTierMemberDiscoveryWire.Request(guest.DiscoveryMarker!, guest.Ticket)
                        : guest.Member == 0 && guest.DiscoveryMarker is { } marker
                            ? EasyTierDiscoveryWire.BuildRequest(marker, guest.Ticket)
                            : EasyTierInviteWire.RequestPrefix + guest.Ticket);
                }
            }
            Receive(now);
        }
        catch (Exception)
        {
            if (_reportedError) return;
            _reportedError = true;
            Log.Error("sts2_lan_connect: Steam invite processing failed (details suppressed); room codes remain available.");
        }
    }

    private static void OnRichInvite(GameRichPresenceJoinRequested_t notification)
    {
        if (EasyTierInviteWire.TryParseDestination(notification.m_rgchConnect ?? "", out var destination)
            && destination.Inviter == notification.m_steamIDFriend.m_SteamID)
            QueueGuest(destination, cold: false);
    }

    private static void QueueGuest(EasyTierInviteDestination destination, bool cold)
    {
        var inviter = new CSteamID(destination.Inviter);
        var host = new CSteamID(destination.Host);
        ulong local = SteamUser.GetSteamID().m_SteamID;
        if (!inviter.IsValid() || !host.IsValid() || destination.Host == local || destination.Inviter == local
            || !SteamFriends.HasFriend(inviter, EFriendFlags.k_EFriendFlagImmediate)) return;
        if (_guest is not null || _joining) return;
        if (EasyTierSession.IsRunning || RunManager.Instance.IsInProgress || (!cold && ReadyMenu() is null))
        {
            LanConnectPopupUtil.ShowInfo("请先结束当前联机并回到主菜单，再接受远程房间邀请。");
            return;
        }
        _guest = new GuestAttempt(destination.Host, destination.Ticket, System.Environment.TickCount64);
    }

    private static void OnSessionRequest(SteamNetworkingMessagesSessionRequest_t notification)
    {
        SteamNetworkingIdentity identity = notification.m_identityRemote;
        ulong sender = identity.GetSteamID64();
        long now = System.Environment.TickCount64;
        if (sender == 0) return;
        if ((_guest is { UsedSteam: true } g && g.Host == sender && now < g.ExpiresAt
                && (g.DiscoveryScreen is null || DiscoveryScreenCurrent(g.DiscoveryScreen)))
            || (CanHostInvite && ((Grants.TryGetValue(sender, out var grant) && grant.CanAccept(sender, now))
                || DelegatedGrants.CanAccept(sender, now, IsCurrentLobbyPeer)))
            || MayAcceptDiscoverySession(sender) || AcceptLiveSteamSession(sender, now))
            SteamNetworkingMessages.AcceptSessionWithUser(ref identity);
    }

    private static bool MayAcceptDiscoverySession(ulong sender)
    {
        bool memberOpen = _memberMarker is not null && _memberService is { } observed
            && ReferenceEquals(OpenMemberLobby(), observed);
        bool hostOpen = _discoveryMarker is not null && IsDiscoveryOpen();
        bool resumeOpen = _resumeRequestToken is not null && OpenResumeLobby() is not null;
        if ((!memberOpen && !hostOpen && !resumeOpen) || !IsDiscoveryRequester(sender)) return false;
        if (resumeOpen) return true;
        return EasyTierDiscoveryWire.MayReceiveRequest(memberOpen, true, _memberMarker)
            || EasyTierDiscoveryWire.MayReceiveRequest(hostOpen, true, _discoveryMarker);
    }

    private static void Send(ulong id, string value)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(value);
        var identity = new SteamNetworkingIdentity();
        identity.SetSteamID64(id);
        var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            SteamNetworkingMessages.SendMessageToUser(ref identity, pin.AddrOfPinnedObject(), (uint)bytes.Length,
                Constants.k_nSteamNetworkingSend_Reliable | Constants.k_nSteamNetworkingSend_AutoRestartBrokenSession,
                EasyTierInviteWire.Channel);
        }
        finally { pin.Free(); }
    }

    private static void Receive(long now)
    {
        int count = SteamNetworkingMessages.ReceiveMessagesOnChannel(EasyTierInviteWire.Channel, MessagePointers,
            MessagePointers.Length);
        for (int i = 0; i < count; i++)
        {
            IntPtr pointer = MessagePointers[i];
            try
            {
                var message = Marshal.PtrToStructure<SteamNetworkingMessage_t>(pointer);
                if (message.m_cbSize is <= 0 or > LiveMaxPacket || message.m_pData == IntPtr.Zero) continue;
                ulong sender = message.m_identityPeer.GetSteamID64();
                if (sender == 0) continue;
                byte[] bytes = new byte[message.m_cbSize];
                Marshal.Copy(message.m_pData, bytes, 0, bytes.Length);
                string payload = Encoding.ASCII.GetString(bytes);
                if (HandleLiveSteam(sender, payload, now)) continue;
                if (bytes.Length <= EasyTierInviteWire.MaxPacket) HandleMessage(sender, payload, now);
            }
            catch (Exception)
            {
                // Malformed packets and stale peers must not interrupt normal Steam callbacks.
            }
            finally
            {
                SteamNetworkingMessage_t.Release(pointer);
                MessagePointers[i] = IntPtr.Zero;
            }
        }
    }

    private static void HandleMessage(ulong sender, string message, long now)
    {
        if (message.StartsWith(EasyTierResumeDiscovery.Ask, StringComparison.Ordinal))
        {
            HandleResumeRequest(sender, message, now);
            return;
        }
        if (message.StartsWith(EasyTierMemberDiscoveryWire.RequestPrefix, StringComparison.Ordinal))
        {
            if (!EasyTierMemberDiscoveryWire.TryReadRequest(message, out string marker, out string nonce)
                || OpenMemberLobby() is not { } member || !ReferenceEquals(member, _memberService)
                || !EasyTierDiscoveryWire.MayShareRoom(true, IsDiscoveryRequester(sender), _memberMarker, marker))
                return;
            if (MemberReplies.TryGetValue(sender, out var known) && known.Expires > now)
            {
                if (known.Nonce == nonce) Send(sender, known.Reply);
                return; // One short-lived grant per requesting friend.
            }
            if (_pendingInvite is not null || MemberReplies.Count >= 8) return;
            RequestDelegated(member, sender, now, _ => { }, (host, ticket) =>
            {
                if (!EasyTierDiscoveryWire.MayShareRoom(ReferenceEquals(member, OpenMemberLobby()),
                    IsDiscoveryRequester(sender), _memberMarker, marker)) return;
                string reply = EasyTierMemberDiscoveryWire.Reply(nonce, host, ticket);
                MemberReplies[sender] = (nonce, reply, System.Environment.TickCount64 + 12_000);
                Send(sender, reply);
            });
            return;
        }
        if (message.StartsWith(EasyTierDiscoveryWire.RequestPrefix, StringComparison.Ordinal))
        {
            if (EasyTierDiscoveryWire.TryReadRequest(message, out string marker, out string nonce)
                && _hostRoom is { } openRoom
                && EasyTierDiscoveryWire.MayShareRoom(IsDiscoveryOpen(),
                    IsDiscoveryRequester(sender), _discoveryMarker, marker))
                Send(sender, EasyTierDiscoveryWire.ReplyPrefix + nonce + " " + openRoom.Encode());
            return;
        }
        if (message.StartsWith(EasyTierInviteWire.RequestPrefix, StringComparison.Ordinal))
        {
            string ticket = message[EasyTierInviteWire.RequestPrefix.Length..];
            if (CanHostInvite && _hostRoom is { } room && EasyTierInviteWire.ValidTicket(ticket))
            {
                bool direct = Grants.TryGetValue(sender, out var grant)
                    && SteamFriends.HasFriend(new CSteamID(sender), EFriendFlags.k_EFriendFlagImmediate)
                    && grant.MayReply(sender, ticket, now);
                if (direct || (IsDiscoveryOpen() && DelegatedGrants.MayReply(sender, ticket, now, IsCurrentLobbyPeer)))
                    Send(sender, EasyTierInviteWire.ReplyPrefix + ticket + " " + room.Encode());
            }
            return;
        }
        if (_guest is not { UsedSteam: true } guest || guest.Host != sender || now >= guest.ExpiresAt) return;
        string roomCode;
        ulong? resumeSeat = null;
        if (guest.ResumeRequest is { } requestToken)
        {
            var friend = new CSteamID(sender);
            if (guest.DiscoveryScreen is not { } source || !DiscoveryScreenCurrent(source) || !SameGameFriend(friend)
                || SteamFriends.GetFriendRichPresence(friend, EasyTierResumeDiscovery.RequestKey) != requestToken
                || SteamFriends.GetFriendRichPresence(friend, EasyTierResumeLobby.PresenceKey) != guest.DiscoveryMarker)
                return;
            string deny = EasyTierResumeDiscovery.Deny + guest.Ticket + " ";
            if (message == deny + "busy" || message == deny + "no" || message == deny + "seat" || message == deny + "store")
            {
                _guest = null;
                LanConnectPopupUtil.ShowInfo(message == deny + "busy"
                    ? "房主正在核对另一份席位请求，请稍后从好友列表重试。"
                    : message.EndsWith(" seat", StringComparison.Ordinal)
                    ? "此存档没有空出的可用席位，或你的原席位仍在线。"
                    : message.EndsWith(" store", StringComparison.Ordinal) ? "房主无法读取或保存本机的席位绑定，原存档未修改。"
                    : "房主未允许这个续局请求。");
                return;
            }
            if (!EasyTierResumeDiscovery.TryReadReply(message, guest.Ticket, out ulong seat, out roomCode)) return;
            resumeSeat = seat;
        }
        else if (guest.Member != 0)
        {
            if (guest.DiscoveryScreen is not { } via || !DiscoveryScreenCurrent(via)
                || FriendMemberMarker(guest.Member) != guest.DiscoveryMarker) return;
            if (guest.Host == guest.Member)
            {
                if (EasyTierMemberDiscoveryWire.TryReadReply(message, guest.Ticket, guest.Member, sender,
                    SteamUser.GetSteamID().m_SteamID, out ulong host, out string ticket)
                    && new CSteamID(host).IsValid())
                    _guest = new GuestAttempt(host, ticket, now, via, guest.DiscoveryMarker, guest.Member);
                return;
            }
            if(!EasyTierInviteWire.TryReadHostRoom(message,guest.Ticket,out roomCode))return;
        }
        else if (guest.DiscoveryScreen is { } screen)
        {
            if (!EasyTierDiscoveryWire.TryReadReply(message, DiscoveryScreenCurrent(screen),
                SteamAvailable && SameGameFriend(new CSteamID(sender)), guest.Host, sender,
                guest.Ticket, now, guest.ExpiresAt, out roomCode))
                return;
        }
        else
        {
            if(!EasyTierInviteWire.TryReadHostRoom(message,guest.Ticket,out roomCode))return;
        }
        EasyTierRoom decoded;
        try { decoded = EasyTierRoom.Decode(roomCode); }
        catch (InvalidOperationException) { return; }
        if (guest.ResumeRequest is not null && !EasyTierResumeLobby.Matches(decoded, guest.DiscoveryMarker)) return;
        _guest = null;
        _joining = true;
        int joinGeneration = ++_joinGeneration;
        _connectingFriendRoom = guest.DiscoveryScreen is not null ? guest : null;
        TaskHelper.RunSafely(JoinAcceptedAsync(decoded, _connectingFriendRoom, resumeSeat, joinGeneration));
    }

    private static int _joinGeneration;

    private static NMainMenu? ReadyMenu()
    {
        if (RunManager.Instance is not { } run || run.IsInProgress) return null;
        NMainMenu? menu = NGame.Instance?.MainMenu;
        return menu is not null && GodotObject.IsInstanceValid(menu) && menu.IsNodeReady()
            && menu.IsVisibleInTree() ? menu : null;
    }

    private static async Task JoinAcceptedAsync(EasyTierRoom room, GuestAttempt? discovery, ulong? resumeSeat, int joinGeneration)
    {
        NJoinFriendScreen? discoveryScreen = discovery?.DiscoveryScreen;
        bool CanContinue() => joinGeneration == _joinGeneration && (discoveryScreen is { } source
            ? !discovery!.Cancelled && DiscoveryScreenCurrent(source)
            : ReadyMenu() is not null);
        using var progress = EasyTierConnectProgress.Begin(false, EasyTierConnectProgress.Stage.GuestLocal, CanContinue);
        EasyTierSession.Lease? lease = null;
        try
        {
            if (joinGeneration != _joinGeneration) return;
            if (!LanExpandedLobby.CheckAvailable()) return;
            if (discoveryScreen is { } source && (discovery!.Cancelled || !DiscoveryScreenCurrent(source))) return;
            if (ReadyMenu() is null)
                throw new InvalidOperationException("请回到主菜单，再接受 Steam 邀请。");
            lease = await EasyTierSession.StartAsync(room, host: false, progress: progress);
            progress.Token.ThrowIfCancellationRequested();
            if (joinGeneration != _joinGeneration || (discoveryScreen is { } from && (discovery!.Cancelled || !DiscoveryScreenCurrent(from))))
            {
                EasyTierSession.Stop(lease);
                return;
            }
            NMainMenu menu = ReadyMenu()
                ?? throw new InvalidOperationException("当前已离开主菜单，请重新接受邀请。");
            NJoinFriendScreen screen = discoveryScreen ?? menu.SubmenuStack.GetSubmenuType<NJoinFriendScreen>();
            if (!screen.IsVisibleInTree()) menu.SubmenuStack.Push(screen);
            var initializer = new EasyTierClientInitializer(resumeSeat ?? LanConnectConfig.ClientNetId, lease);
            progress.MarkNativeEntry();
            await screen.JoinGameAsync(initializer);
            bool joined = GodotObject.IsInstanceValid(screen) && !screen.IsVisibleInTree()
                && EasyTierSession.GetHudGameService() is { IsConnected: true } service
                && ReferenceEquals(room, EasyTierSession.GetRoomForService(service, host: false));
            progress.FinishJoin(joined);
            if (joined) JoinFriendScreenPatches.RememberJoinedRoom(room);
            else EasyTierSession.Stop(lease);
        }
        catch (OperationCanceledException)
        {
            progress.FinishCancelled();
            if (lease is not null) EasyTierSession.DisconnectAndStop(lease);
        }
        catch (Exception ex)
        {
            progress.FinishJoin(false);
            if (lease is not null) EasyTierSession.DisconnectAndStop(lease);
            EasyTierUi.ShowFailure(ex);
        }
        finally
        {
            if (discovery is not null && ReferenceEquals(_connectingFriendRoom, discovery)) _connectingFriendRoom = null;
            if (joinGeneration == _joinGeneration) _joining = false;
        }
    }
}
