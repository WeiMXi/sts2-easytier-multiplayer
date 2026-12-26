using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using RandomNumberGenerator = System.Security.Cryptography.RandomNumberGenerator;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2LanConnect.Scripts;

internal static class LanQuickReloadRejoin
{
    private const long GuestLifetimeMs = 90_000;
    private const long NoticeGraceMs = 2_500;
    private static INetGameService? _observedService;
    private static Action<NetErrorInfo>? _disconnected;
    private static readonly MessageHandlerDelegate<LanQuickReloadNotice> NoticeHandler = OnNotice;
    private static HostNotice? _hostNotice;
    private static GuestNotice? _guestNotice;
    private static bool _installed;

    internal static void Install()
    {
        if (_installed) return;
        try
        {
            var create = AccessTools.Method(typeof(NErrorPopup), nameof(NErrorPopup.Create), [typeof(NetErrorInfo)]);
            if (create is null) return;
            new Harmony("sts2_lan_connect.quick_reload_quit").Patch(create,
                postfix: new HarmonyMethod(typeof(LanQuickReloadRejoin), nameof(CaptureQuitPopup)));
            _installed = true;
        }
        catch (Exception ex)
        {
            Log.Warn($"sts2_lan_connect fast reload dialog hook unavailable: {ex.GetType().Name}");
        }
    }

    private static void CaptureQuitPopup(NetErrorInfo __0, NErrorPopup? __result)
    {
        EasyTierSteamInvites.CaptureRecoveryPopup(__0, __result);
        if (__result is not null && !__0.SelfInitiated && __0.GetReason() == NetError.Quit
            && _guestNotice is { } offer && System.Environment.TickCount64 < offer.ExpiresAt
            && (offer.HostQuit || ReferenceEquals(RunManager.Instance?.NetService, offer.Client)))
            offer.QuitPopup = __result;
    }

    internal sealed record HostNotice(NetHostGameService Host, ulong Token, HashSet<ulong> Waiting, ulong[] Recipients);

    private sealed class GuestNotice(NetClientGameService client, EasyTierRoom room, ulong token, long expiresAt)
    {
        internal NetClientGameService Client { get; } = client;
        internal EasyTierRoom Room { get; } = room;
        internal ulong ConfirmedSeat { get; } = client.NetId;
        internal ulong Token { get; } = token;
        internal long ExpiresAt { get; } = expiresAt;
        internal bool HostQuit { get; set; }
        internal NErrorPopup? QuitPopup { get; set; }
    }

    internal static async Task<HostNotice?> NotifyAsync(NetHostGameService host, IEnumerable<ulong> savedRoster)
    {
        EasyTierDiagnostics.Trace("reload.NotifyAsync");
        if (!host.IsConnected || EasyTierSession.GetRoomForService(host, host: true) is null) return null;
        Observe(host);
        var eligible = savedRoster.ToHashSet();
        var peers = host.ConnectedPeers.Where(p => p.readyForBroadcasting && eligible.Contains(p.peerId))
            .Select(p => p.peerId).Distinct().ToArray();
        if (peers.Length == 0) return null;
        ulong token;
        do { token = BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(sizeof(ulong))); } while (token == 0);

        var notice = new HostNotice(host, token, peers.ToHashSet(), peers);
        _hostNotice = notice;
        try
        {
            foreach (ulong peer in peers)
                Send(host, peer, LanQuickReloadNoticeKind.Notice, token);
            var wait = Stopwatch.StartNew();
            while (ReferenceEquals(_hostNotice, notice) && notice.Waiting.Count > 0 && host.IsConnected
                && wait.ElapsedMilliseconds < NoticeGraceMs)
                await Task.Delay(50);
            EasyTierDiagnostics.Boundary("game.quick_reload.notified");
            return notice;
        }
        catch
        {
            Cancel(notice);
            throw;
        }
        finally
        {
            if (ReferenceEquals(_hostNotice, notice)) _hostNotice = null;
        }
    }

    internal static void Cancel(HostNotice? notice)
    {
        EasyTierDiagnostics.Trace("reload.Cancel");
        if (notice?.Host is not { IsConnected: true } host) return;
        foreach (ulong peer in notice.Recipients)
            if (host.ConnectedPeers.Any(p => p.peerId == peer && p.readyForBroadcasting))
                Send(host, peer, LanQuickReloadNoticeKind.Cancel, notice.Token);
    }

    private static void Send(NetHostGameService host, ulong recipient, LanQuickReloadNoticeKind kind, ulong token)
    {
        try { host.SendMessage(new LanQuickReloadNotice { Kind = kind, Recipient = recipient, Token = token }, recipient); }
        catch (Exception ex) { Log.Warn($"sts2_lan_connect quick reload notice send failed: {ex.GetType().Name}"); }
    }

    internal static void Tick()
    {
        try
        {
            LanQuickReloadProgress.Tick();
            var current = EasyTierSession.GetHudGameService();
            Observe(RunManager.Instance.IsInProgress ? current : null);
            if (_guestNotice is not { } offer) return;
            if (System.Environment.TickCount64 >= offer.ExpiresAt ||
                (current is { IsConnected: true } && !ReferenceEquals(current, offer.Client)))
            {
                CancelGuestOffer(offer);
                return;
            }
            if (offer.HostQuit && !RunManager.Instance.IsInProgress && EasyTierSession.CanStartQuickReload(offer.Room, host: false)
                && !EasyTierSteamInvites.IsBusy && NGame.Instance?.MainMenu is { } menu
                && GodotObject.IsInstanceValid(menu) && menu.IsNodeReady() && menu.IsVisibleInTree()
                && menu.SubmenuStack.Peek() is null or NMultiplayerSubmenu or NJoinFriendScreen)
            {
                if (NModalContainer.Instance is { OpenModal: { } open } modals)
                {
                    if (open is not Node node) return;
                    if (GodotObject.IsInstanceValid(node) && !node.IsQueuedForDeletion())
                    {
                        if (!ReferenceEquals(node, offer.QuitPopup)) return;
                        modals.ClearIfOpen(node);
                    }
                }
                _guestNotice = null;
                try
                {
                    var stack = menu.SubmenuStack;
                    if (stack.Peek() is null) stack.Push(stack.GetSubmenuType<NMultiplayerSubmenu>());
                    var join = stack.GetSubmenuType<NJoinFriendScreen>();
                    if (!ReferenceEquals(stack.Peek(), join)) stack.Push(join);
                    EasyTierDiagnostics.Boundary("game.quick_reload.auto_join");
                    LanQuickReloadProgress.BeginGuestAttempt(offer.Room);
                    TaskHelper.RunSafely(JoinWithProgressAsync(join, offer, stack));
                }
                catch
                {
                    EasyTierSession.CancelQuickReload(offer.Client, offer.Room);
                    LanQuickReloadProgress.NoteGuestFailed(offer.Room);
                    throw;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"sts2_lan_connect quick reload rejoin UI failed: {ex.GetType().Name}");
        }
    }

    private static async Task JoinWithProgressAsync(NJoinFriendScreen screen, GuestNotice offer, NSubmenuStack stack)
    {
        EasyTierDiagnostics.Trace("reload.JoinWithProgressAsync");
        try { await JoinFriendScreenPatches.JoinQuickReloadAsync(screen, offer.Room, stack, offer.ConfirmedSeat); }
        finally
        {
            // Leaving the join screen before claim must not leave the old child running.
            // Once rebound the exact old service no longer owns a reservation.
            EasyTierSession.CancelQuickReload(offer.Client, offer.Room);
            // The native loaded lobby will already have marked success if it was reached.
            LanQuickReloadProgress.NoteGuestFailed(offer.Room);
        }
    }

    private static void CancelGuestOffer(GuestNotice offer)
    {
        EasyTierDiagnostics.Trace("reload.CancelGuestOffer");
        if (ReferenceEquals(_guestNotice, offer)) _guestNotice = null;
        EasyTierSession.CancelQuickReload(offer.Client, offer.Room);
        LanQuickReloadProgress.DismissGuest(offer.Room);
    }

    private static void Observe(INetGameService? service)
    {
        if (ReferenceEquals(service, _observedService)) return;
        INetGameService? previous = _observedService;
        Action<NetErrorInfo>? previousDisconnected = _disconnected;
        _observedService = null;
        _disconnected = null;
        if (previous is not null)
        {
            try { previous.UnregisterMessageHandler(NoticeHandler); } catch (Exception) { }
            if (previousDisconnected is not null)
                try { previous.Disconnected -= previousDisconnected; } catch (Exception) { }
        }
        if (service is null) return;
        Action<NetErrorInfo> disconnected = error =>
        {
            if (_guestNotice is not { } offer || !ReferenceEquals(offer.Client, service)) return;
            if (!error.SelfInitiated && CanPromptForQuit(error.GetReason(), System.Environment.TickCount64, offer.ExpiresAt))
                offer.HostQuit = true;
            else
                CancelGuestOffer(offer);
        };
        try
        {
            service.RegisterMessageHandler(NoticeHandler);
            service.Disconnected += disconnected;
            _observedService = service;
            _disconnected = disconnected;
        }
        catch (Exception ex)
        {
            try { service.UnregisterMessageHandler(NoticeHandler); } catch (Exception) { }
            Log.Warn($"sts2_lan_connect quick reload observer attach failed: {ex.GetType().Name}");
        }
    }

    internal static bool CanPromptForQuit(NetError reason, long now, long expiresAt) =>
        reason == NetError.Quit && now < expiresAt;

    private static void OnNotice(LanQuickReloadNotice message, ulong sender)
    {
        EasyTierDiagnostics.Trace("reload.OnNotice");
        if (_observedService is NetHostGameService host)
        {
            if (_hostNotice is { } pending && ReferenceEquals(host, pending.Host)
                && message.Accepts(LanQuickReloadNoticeKind.Acknowledge, host.NetId) && message.Token == pending.Token)
                pending.Waiting.Remove(sender);
            return;
        }
        if (_observedService is not NetClientGameService { IsConnected: true } client
            || sender != client.HostNetId
            || !ReferenceEquals(client, RunManager.Instance.NetService) || !RunManager.Instance.IsInProgress
            || EasyTierSession.GetRoomForService(client, host: false) is not { } room)
            return;

        if (message.Accepts(LanQuickReloadNoticeKind.Cancel, client.NetId) &&
            _guestNotice is { } cancel && ReferenceEquals(cancel.Client, client) && cancel.Token == message.Token)
        {
            CancelGuestOffer(cancel);
            return;
        }
        if (!message.Accepts(LanQuickReloadNoticeKind.Notice, client.NetId)) return;
        var current = _guestNotice;
        if (current is null || !ReferenceEquals(current.Client, client) || current.Token != message.Token)
        {
            if (current is not null) CancelGuestOffer(current);
            _guestNotice = new GuestNotice(client, room, message.Token, System.Environment.TickCount64 + GuestLifetimeMs);
            // EasyTier's disconnect handler is attached before ours. Arm before the ACK and
            // before a possible native Quit; a normal user-initiated exit cannot preserve it.
            EasyTierSession.TryArmQuickReload(client, room);
            JoinFriendScreenPatches.RememberJoinedRoom(room);
            LanQuickReloadProgress.BeginGuest(room);
            EasyTierDiagnostics.Boundary("game.quick_reload.notice_received");
        }
        try
        {
            client.SendMessage(new LanQuickReloadNotice
            {
                Kind = LanQuickReloadNoticeKind.Acknowledge, Recipient = client.HostNetId, Token = message.Token
            });
            EasyTierDiagnostics.Trace("reload.ack_sent");
        }
        catch (Exception ex) { Log.Warn($"sts2_lan_connect quick reload ack failed: {ex.GetType().Name}"); }
    }

}
