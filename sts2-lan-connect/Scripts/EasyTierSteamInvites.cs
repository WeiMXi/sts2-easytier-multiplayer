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

internal static class EasyTierSteamInvites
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
    internal sealed record FriendRoom(ulong Host, string Name, string Marker, bool Resume = false, bool Dread = false);
    private static (EasyTierRoom Room, NSubmenu Screen, NetHostGameService Host)? _resumeHost;
    private static string? _resumeMarker;
    private static long _refreshResumeAt;
    internal static bool IsBusy => _guest is not null || _joining;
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
    private static EasyTierRoom? _hostRoom;
    private static NSubmenu? _hostScreen;

    private sealed record PendingInvite(ulong Recipient, string Nonce, long ExpiresAt, Action<string> Complete);

    private sealed class GuestAttempt(ulong host, string ticket, long now,
        NJoinFriendScreen? discoveryScreen = null, string? discoveryMarker = null)
    {
        internal readonly ulong Host = host;
        internal readonly string Ticket = ticket;
        internal readonly NJoinFriendScreen? DiscoveryScreen = discoveryScreen;
        internal readonly string? DiscoveryMarker = discoveryMarker;
        internal readonly long ExpiresAt = now + (discoveryScreen is null ? HandshakeTtl : DiscoveryHandshakeTtl);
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
        _resumeHost = (room, screen, host);
    }

    private static void UpdateResumePresence(long now)
    {
        if (_resumeHost is not { } owner || !owner.Host.IsConnected || !GodotObject.IsInstanceValid(owner.Screen)
            || RunManager.Instance.IsInProgress || !owner.Screen.IsVisibleInTree())
        {
            ClearResume();
            return;
        }
        if (!SteamAvailable || ReadyMenu()?.SubmenuStack.Peek() != owner.Screen
            || EasyTierResumeLobby.GetLobby(owner.Screen) is not { } lobby
            || !ReferenceEquals(lobby.NetService, owner.Host)
            || lobby.Players.Count >= lobby.Run.Players.Count || lobby.IsAboutToBeginGame())
        {
            ClearResumePresence();
            return;
        }
        _resumeMarker ??= EasyTierResumeLobby.Marker(owner.Room);
        if (now < _refreshResumeAt) return;
        _refreshResumeAt = now + PresenceRefreshMs;
        SteamFriends.SetRichPresence(EasyTierResumeLobby.PresenceKey, _resumeMarker);
    }

    private static void ClearResumePresence()
    {
        if (_resumeMarker is null) return;
        _resumeMarker = null;
        _refreshResumeAt = 0;
        if (SteamInitializer.Initialized)
            SteamFriends.SetRichPresence(EasyTierResumeLobby.PresenceKey, "");
    }

    private static void ClearResume()
    {
        _resumeHost = null;
        ClearResumePresence();
    }

    internal static EasyTierRoom? ResolveFriendResume(FriendRoom room)
    {
        if (!SteamAvailable || !room.Resume || !SameGameFriend(new CSteamID(room.Host))) return null;
        string marker = SteamFriends.GetFriendRichPresence(new CSteamID(room.Host), EasyTierResumeLobby.PresenceKey);
        return string.Equals(room.Marker, marker, StringComparison.Ordinal)
            ? JoinFriendScreenPatches.FindRememberedRoom(marker) : null;
    }

    private static bool SameGameFriend(CSteamID friend)
        => friend.IsValid() && SteamFriends.HasFriend(friend, FriendFlag)
            && SteamFriends.GetFriendGamePlayed(friend, out FriendGameInfo_t game)
            && game.m_gameID.AppID() == SteamUtils.GetAppID();

    private static string? FriendDiscoveryMarker(CSteamID friend)
    {
        if (!SameGameFriend(friend)) return null;
        string marker = SteamFriends.GetFriendRichPresence(friend, EasyTierDiscoveryWire.PresenceKey);
        return EasyTierInviteWire.ValidTicket(marker) ? marker : null;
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
            string resume = SteamFriends.GetFriendRichPresence(friend, EasyTierResumeLobby.PresenceKey);
            if (JoinFriendScreenPatches.FindRememberedRoom(resume) is not null)
                rooms.Add(new FriendRoom(friend.m_SteamID, name, resume, Resume: true));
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
        if (room.Resume || IsBusy || !SteamAvailable || EasyTierSession.IsRunning || !DiscoveryScreenCurrent(screen))
            return false;
        // Verify the cache again after the explicit click. Never switch to a newly opened
        // lobby under the same owner's name in place of the selected row.
        if (FriendDiscoveryMarker(new CSteamID(room.Host)) != room.Marker)
        {
            LanConnectPopupUtil.ShowInfo("该好友房间已变化或已关闭，请重新选择。");
            return false;
        }

        _guest = new GuestAttempt(room.Host, EasyTierInviteWire.CreateTicket(),
            System.Environment.TickCount64, screen, room.Marker);
        return true;
    }

    internal static void CancelFriendRoom(NJoinFriendScreen screen)
    {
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
        ClearHost();
        SetLobbyService(null);
        _guest = null;
        if (_connectingFriendRoom is { } connecting) connecting.Cancelled = true;
        _connectingFriendRoom = null;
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
        string nonce = EasyTierInviteWire.CreateTicket();
        _pendingInvite = new PendingInvite(id, nonce, now + 12_000, complete);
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
                && StartLobby(_hostScreen) is { } lobby && lobby.Players.Count < LanConnectConstants.DefaultMaxPlayers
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
                if (EasyTierInviteWire.TryParseArguments(OS.GetCmdlineArgs(), out var destination))
                    QueueGuest(destination, cold: true);
            }

            long now = System.Environment.TickCount64;
            if (_hostRoom is not null && !CanHostInvite) ClearHost();
            UpdateDiscoveryPresence(now);
            UpdateResumePresence(now);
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
                if (guest.DiscoveryScreen is { } from && !DiscoveryScreenCurrent(from))
                {
                    _guest = null;
                }
                else if (guest.ExpiresAt <= now)
                {
                    _guest = null;
                    LanConnectPopupUtil.ShowInfo(guest.DiscoveryScreen is null
                        ? "Steam 邀请已超时。请让邀请人重新发送，或向房主要房间码。"
                        : "未收到房主确认。房间可能已关闭、已满，或 Steam 暂时未连通。");
                }
                else if (now >= guest.RetryAt && ReadyMenu() is not null)
                {
                    guest.RetryAt = now + 1250;
                    guest.UsedSteam = true;
                    Send(guest.Host, guest.DiscoveryMarker is { } marker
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
            || (SteamAvailable && _discoveryMarker is not null && IsDiscoveryOpen()
                && SameGameFriend(new CSteamID(sender))))
            SteamNetworkingMessages.AcceptSessionWithUser(ref identity);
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
                if (message.m_cbSize is <= 0 or > EasyTierInviteWire.MaxPacket || message.m_pData == IntPtr.Zero) continue;
                ulong sender = message.m_identityPeer.GetSteamID64();
                if (sender == 0) continue;
                byte[] bytes = new byte[message.m_cbSize];
                Marshal.Copy(message.m_pData, bytes, 0, bytes.Length);
                HandleMessage(sender, Encoding.ASCII.GetString(bytes), now);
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
        if (message.StartsWith(EasyTierDiscoveryWire.RequestPrefix, StringComparison.Ordinal))
        {
            if (EasyTierDiscoveryWire.TryReadRequest(message, out string marker, out string nonce)
                && _hostRoom is { } openRoom
                && EasyTierDiscoveryWire.MayShareRoom(IsDiscoveryOpen(),
                    SteamAvailable && SameGameFriend(new CSteamID(sender)), _discoveryMarker, marker))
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
                if (direct || DelegatedGrants.MayReply(sender, ticket, now, IsCurrentLobbyPeer))
                    Send(sender, EasyTierInviteWire.ReplyPrefix + ticket + " " + room.Encode());
            }
            return;
        }
        if (_guest is not { UsedSteam: true } guest || guest.Host != sender || now >= guest.ExpiresAt) return;
        string roomCode;
        if (guest.DiscoveryScreen is { } screen)
        {
            if (!EasyTierDiscoveryWire.TryReadReply(message, DiscoveryScreenCurrent(screen),
                SteamAvailable && SameGameFriend(new CSteamID(sender)), guest.Host, sender,
                guest.Ticket, now, guest.ExpiresAt, out roomCode))
                return;
        }
        else
        {
            string expected = EasyTierInviteWire.ReplyPrefix + guest.Ticket + " ";
            if (!message.StartsWith(expected, StringComparison.Ordinal)) return;
            roomCode = message[expected.Length..];
        }
        EasyTierRoom decoded;
        try { decoded = EasyTierRoom.Decode(roomCode); }
        catch (InvalidOperationException) { return; }
        _guest = null;
        _joining = true;
        _connectingFriendRoom = guest.DiscoveryScreen is not null ? guest : null;
        TaskHelper.RunSafely(JoinAcceptedAsync(decoded, _connectingFriendRoom));
    }

    private static NMainMenu? ReadyMenu()
    {
        if (RunManager.Instance.IsInProgress) return null;
        NMainMenu? menu = NGame.Instance?.MainMenu;
        return menu is not null && GodotObject.IsInstanceValid(menu) && menu.IsNodeReady()
            && menu.IsVisibleInTree() ? menu : null;
    }

    private static async Task JoinAcceptedAsync(EasyTierRoom room, GuestAttempt? discovery)
    {
        NJoinFriendScreen? discoveryScreen = discovery?.DiscoveryScreen;
        EasyTierSession.Lease? lease = null;
        try
        {
            if (!LanExpandedLobby.CheckAvailable()) return;
            if (discoveryScreen is { } source && (discovery!.Cancelled || !DiscoveryScreenCurrent(source))) return;
            if (ReadyMenu() is null)
                throw new InvalidOperationException("请回到主菜单，再接受 Steam 邀请。");
            lease = await EasyTierSession.StartAsync(room, host: false);
            if (discoveryScreen is { } from && (discovery!.Cancelled || !DiscoveryScreenCurrent(from)))
            {
                EasyTierSession.Stop(lease);
                return;
            }
            NMainMenu menu = ReadyMenu()
                ?? throw new InvalidOperationException("当前已离开主菜单，请重新接受邀请。");
            NJoinFriendScreen screen = discoveryScreen ?? menu.SubmenuStack.GetSubmenuType<NJoinFriendScreen>();
            if (!screen.IsVisibleInTree()) menu.SubmenuStack.Push(screen);
            var initializer = new EasyTierClientInitializer(LanConnectConfig.ClientNetId, lease);
            await screen.JoinGameAsync(initializer);
            if (!GodotObject.IsInstanceValid(screen) || screen.IsVisibleInTree()) EasyTierSession.Stop(lease);
            else if (EasyTierSession.GetHudGameService() is { IsConnected: true } service
                && ReferenceEquals(room, EasyTierSession.GetRoomForService(service, host: false)))
                JoinFriendScreenPatches.RememberJoinedRoom(room);
        }
        catch (OperationCanceledException)
        {
            if (lease is not null) EasyTierSession.DisconnectAndStop(lease);
        }
        catch (Exception ex)
        {
            if (lease is not null) EasyTierSession.DisconnectAndStop(lease);
            EasyTierUi.ShowFailure(ex);
        }
        finally
        {
            if (discovery is not null && ReferenceEquals(_connectingFriendRoom, discovery)) _connectingFriendRoom = null;
            _joining = false;
        }
    }
}
