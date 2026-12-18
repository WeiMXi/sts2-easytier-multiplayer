using System;
using System.Globalization;
using System.Reflection;
using Godot;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Platform.Steam;
using Steamworks;
using MegaCrit.Sts2.addons.mega_text;

namespace Sts2LanConnect.Scripts;

internal static class LanPlayerProfileSync
{
    // Steam's local alias/persona cache can warm after the first received profile.
    // Refresh names locally at the previous cadence, without another reliable broadcast.
    private const double LocalNameRefreshSeconds = 5d;

    private static readonly FieldInfo? LobbyNameplateField = typeof(NRemoteLobbyPlayer)
        .GetField("_nameplateLabel", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? RunNameplateField = typeof(NMultiplayerPlayerState)
        .GetField("_nameplateLabel", BindingFlags.Instance | BindingFlags.NonPublic);

    private static readonly MessageHandlerDelegate<LanPlayerProfileMessage> ProfileHandler = HandleProfileMessage;

    private static INetGameService? _registeredService;
    internal static INetGameService? CurrentService => _registeredService;
    private static Action<NetErrorInfo>? _onDisconnected;
    private static double _secondsUntilLocalRefresh;
    private static readonly LanProfileCadence Cadence = new();
    private static readonly LanReadyPeerTracker ReadyPeers = new();
    private static readonly Dictionary<ulong, RemoteProfile> RemoteProfiles = new();
    private readonly record struct RemoteProfile(string Custom, string Persona, ulong SteamId);

    public static void Reset()
    {
        UnregisterFromCurrentService();
        LanPlayerProfileRegistry.Clear();
        EasyTierHudRoster.Clear();
        RemoteProfiles.Clear();
        _registeredService = null;
        _secondsUntilLocalRefresh = 0;
        Cadence.Clear();
        ReadyPeers.Clear();
    }

    public static void MarkLocalProfileDirty()
    {
        Cadence.MarkDirty();
    }

    public static void Tick(double delta)
    {
        Cadence.Advance(delta);
        _secondsUntilLocalRefresh -= delta;
        ObserveService(LanActiveGameService.Resolve(_registeredService));

        if (_registeredService is not { IsConnected: true } service) return;

        // Stay silent in an empty host lobby, and send at once when a new peer becomes ready.
        if (service is NetHostGameService host)
        {
            foreach (var peer in host.ConnectedPeers)
                if (peer.readyForBroadcasting) ReadyPeers.Add(peer.peerId);
            if (ReadyPeers.Finish()) Cadence.MarkDirty();
        }

        var hud = EasyTierSession.GetHudEndpointForService(service);
        bool lan = hud is not null || service.Platform == PlatformType.None;
        bool eligibleGuest = lan && service is NetClientGameService;
        if (eligibleGuest && RunManager.Instance is { IsInProgress: true, IsCleaningUp: false } run
            && ReferenceEquals(run.NetService, service))
            Cadence.ObserveNativeReady();
        // An early reliable broadcast made between version validation and host roster
        // admission could make the other guests reply before this guest can hear them.
        // Host broadcast proves readiness; a visible native lobby/run starts a bounded fallback.
        bool send = Cadence.Due && (!eligibleGuest || Cadence.GuestMayPublish);
        if (!send && _secondsUntilLocalRefresh > 0) return;
        _secondsUntilLocalRefresh = LocalNameRefreshSeconds;
        string custom = LanConnectConfig.PreferredPlayerName;
        string? localPersona = SteamInitializer.Initialized ? TrySteam(SteamFriends.GetPersonaName, null) : null;
        LanPlayerProfileRegistry.Set(service.NetId, LanPlayerDisplayName.Prefer(custom, localPersona));
        foreach (var remote in RemoteProfiles) ApplyRemoteProfile(remote.Key, remote.Value);

        if (!send) return;
        if (service is not NetHostGameService || ReadyPeers.Count > 0)
        {
            // Preserve the existing scope of the EasyTier identity hint. Do not
            // start transmitting Steam identities in plain LAN sessions.
            ulong steamId = hud?.SteamId ?? 0;
            SpectatorSession.RunAllowedOutbound(() => service.SendMessage(new LanPlayerProfileMessage
            {
                displayName = LanPlayerDisplayName.EncodeProfile(custom, localPersona),
                HudToken = hud?.Token ?? string.Empty,
                HudHostname = hud?.Hostname ?? string.Empty,
                HudSteamId = steamId > 0 ? steamId.ToString(CultureInfo.InvariantCulture) : string.Empty
            }));
        }

        Cadence.CompleteTick(lan);
    }

    public static void ObserveStartLobbyContainer(NRemoteLobbyPlayerContainer container)
    {
        ObserveVisibleLobby(LanActiveGameService.VisibleLobby(container));
    }

    public static void ObserveLoadLobbyContainer(NRemoteLoadLobbyPlayerContainer container)
    {
        ObserveVisibleLobby(LanActiveGameService.VisibleLobby(container));
    }

    private static void ObserveVisibleLobby(INetGameService? visible)
    {
        ObserveService(LanActiveGameService.Resolve(_registeredService, visible));
        if (visible is NetClientGameService { IsConnected: true } && ReferenceEquals(_registeredService, visible))
            Cadence.ObserveNativeReady();
    }

    public static void ObservePlayerStateContainer()
    {
        ObserveService(LanActiveGameService.Resolve(_registeredService));
    }

    public static void ApplyDisplayName(NRemoteLobbyPlayer playerNode)
    {
        if (!playerNode.IsVisibleInTree() || playerNode.PlayerId == 0) return;
        ulong playerId = playerNode.PlayerId;

        EasyTierRosterQuality.Refresh(playerNode, playerId, lobby: true);
        if (!UsesLanNames()) return;

        MegaLabel? nameplate = playerNode.GetNodeOrNull<MegaLabel>("%NameplateLabel")
            ?? LobbyNameplateField?.GetValue(playerNode) as MegaLabel;
        if (nameplate == null)
        {
            return;
        }

        string name = ResolveDisplayName(playerId);
        if (!string.Equals(nameplate.Text, name, StringComparison.Ordinal)) nameplate.SetTextAutoSize(name);
    }

    public static void ApplyDisplayName(NMultiplayerPlayerState playerState)
    {
        if (!playerState.IsVisibleInTree() || playerState.Player == null)
        {
            return;
        }

        ulong playerId = playerState.Player.NetId;
        if (!UsesLanNames()) return;

        MegaLabel? nameplate = playerState.GetNodeOrNull<MegaLabel>("%NameplateLabel")
            ?? RunNameplateField?.GetValue(playerState) as MegaLabel;
        if (nameplate == null)
        {
            return;
        }

        string name = ResolveDisplayName(playerId);
        if (!string.Equals(nameplate.Text, name, StringComparison.Ordinal)) nameplate.SetTextAutoSize(name);
    }

    private static bool UsesLanNames() =>
        _registeredService is { IsConnected: true } service
        && (service.Platform == PlatformType.None || EasyTierSession.GetHudEndpointForService(service) is not null);

    private static void ObserveService(INetGameService? service)
    {
        if (ReferenceEquals(_registeredService, service)) return;
        Reset();
        if (service is null) return;
        _registeredService = service;
        _onDisconnected = _ =>
        {
            if (ReferenceEquals(_registeredService, service)) Reset();
        };
        service.RegisterMessageHandler(ProfileHandler);
        service.Disconnected += _onDisconnected;
        LanPlayerProfileRegistry.Set(service.NetId, ResolveLocalName());
        Log.Info($"sts2_lan_connect profile sync attached to {service.GetType().Name}");
    }

    private static void UnregisterFromCurrentService()
    {
        if (_registeredService == null)
        {
            return;
        }

        if (_onDisconnected is { } disconnected) _registeredService.Disconnected -= disconnected;
        _onDisconnected = null;
        try
        {
            _registeredService.UnregisterMessageHandler(ProfileHandler);
        }
        catch (Exception ex)
        {
            Log.Warn($"sts2_lan_connect failed to unregister profile handler: {ex.Message}");
        }
    }

    private static void HandleProfileMessage(LanPlayerProfileMessage message, ulong senderId)
    {
        if (_registeredService is not { IsConnected: true } service || senderId == 0 || senderId == service.NetId)
            return;
        if (!RemoteProfiles.ContainsKey(senderId) && RemoteProfiles.Count >= LanProfileCadence.MaxSenders) return;

        var (custom, persona) = LanPlayerDisplayName.DecodeProfile(message.displayName);
        LanPlayerDisplayName.TryReadSteamId(message.HudSteamId, out ulong steamId);
        var profile = new RemoteProfile(custom, persona, steamId);
        RemoteProfiles[senderId] = profile;
        ApplyRemoteProfile(senderId, profile);
        string? validToken = null;
        var hud = EasyTierSession.GetHudEndpointForService(service);
        if (hud is not null && EasyTierHudRoster.Observe(hud, message.HudToken, message.HudHostname, message.HudSteamId, senderId))
            validToken = message.HudToken;
        if (service is NetClientGameService client && (hud is not null || service.Platform == PlatformType.None))
        {
            if (senderId == client.HostNetId) Cadence.ConfirmHostAdvertisement();
            Cadence.ObserveGuest(senderId, validToken);
        }
    }

    private static void ApplyRemoteProfile(ulong netId, RemoteProfile profile) =>
        LanPlayerProfileRegistry.Set(netId, profile.Custom.Length != 0
            ? profile.Custom : LanPlayerDisplayName.Prefer(null, ResolveFriendName(profile.SteamId), null, profile.Persona));

    internal static string ResolveLocalName()
    {
        string preferred = LanConnectConfig.PreferredPlayerName;
        return LanPlayerDisplayName.Prefer(preferred, SteamInitializer.Initialized && preferred.Length == 0
            ? TrySteam(SteamFriends.GetPersonaName, null) : null);
    }

    internal static string ResolveFriendName(ulong steamId)
    {
        if (steamId == 0 || !SteamInitializer.Initialized) return string.Empty;
        var id = new CSteamID(steamId);
        if (!TrySteam(() => SteamFriends.HasFriend(id, EFriendFlags.k_EFriendFlagImmediate), false))
            return string.Empty;
        // Query independently: on some Steam runtimes the nickname API can be unavailable
        // while the ordinary Steam persona is still cached and readable.
        string? alias = TrySteam(() => SteamFriends.GetPlayerNickname(id), null);
        string? persona = TrySteam(() => SteamFriends.GetFriendPersonaName(id), null);
        return LanPlayerDisplayName.Prefer(null, alias, persona, null);
    }

    private static T TrySteam<T>(Func<T> obtain, T fallback)
    {
        try { return obtain(); }
        catch (Exception ex) when (ex is InvalidOperationException or EntryPointNotFoundException
            or DllNotFoundException or TypeInitializationException) { return fallback; }
    }

    private static string ResolveDisplayName(ulong netId) => LanPlayerProfileRegistry.Resolve(netId);
}
