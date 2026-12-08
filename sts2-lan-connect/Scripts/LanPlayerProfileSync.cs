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
using MegaCrit.Sts2.Core.Platform.Steam;
using Steamworks;
using MegaCrit.Sts2.addons.mega_text;

namespace Sts2LanConnect.Scripts;

internal static class LanPlayerProfileSync
{
    private const double ResendIntervalSeconds = 60d;

    private static readonly FieldInfo? LobbyNameplateField = typeof(NRemoteLobbyPlayer)
        .GetField("_nameplateLabel", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? RunNameplateField = typeof(NMultiplayerPlayerState)
        .GetField("_nameplateLabel", BindingFlags.Instance | BindingFlags.NonPublic);

    private static readonly MessageHandlerDelegate<LanPlayerProfileMessage> ProfileHandler = HandleProfileMessage;

    private static INetGameService? _registeredService;
    internal static INetGameService? CurrentService => _registeredService;
    private static Action<NetErrorInfo>? _onDisconnected;
    private static double _secondsUntilResend;
    private static bool _localProfileDirty = true;
    private static int _lastReadyPeers;
    private static readonly Dictionary<ulong, RemoteProfile> RemoteProfiles = new();
    private readonly record struct RemoteProfile(string Custom, string Persona, ulong SteamId, string HudToken);

    public static void Reset()
    {
        UnregisterFromCurrentService();
        LanPlayerProfileRegistry.Clear();
        EasyTierHudRoster.Clear();
        RemoteProfiles.Clear();
        _registeredService = null;
        _secondsUntilResend = 0d;
        _localProfileDirty = true;
        _lastReadyPeers = 0;
    }

    public static void MarkLocalProfileDirty()
    {
        _localProfileDirty = true;
        _secondsUntilResend = 0d;
    }

    public static void Tick(double delta)
    {
        _secondsUntilResend -= delta;
        ObserveService(LanActiveGameService.Resolve(_registeredService));

        if (_registeredService is not { IsConnected: true } service) return;

        // Stay silent in an empty host lobby, and send at once when a new peer becomes ready.
        if (service is NetHostGameService host)
        {
            int readyPeers = 0;
            foreach (var peer in host.ConnectedPeers)
                if (peer.readyForBroadcasting) readyPeers++;
            if (readyPeers > _lastReadyPeers) _localProfileDirty = true;
            _lastReadyPeers = readyPeers;
        }

        if (!_localProfileDirty && _secondsUntilResend > 0d) return;
        string custom = LanConnectConfig.PreferredPlayerName;
        string? localPersona = SteamInitializer.Initialized ? TrySteam(SteamFriends.GetPersonaName, null) : null;
        LanPlayerProfileRegistry.Set(service.NetId, LanPlayerDisplayName.Prefer(custom, localPersona));
        foreach (var remote in RemoteProfiles) ApplyRemoteProfile(remote.Key, remote.Value);

        if (service is not NetHostGameService || _lastReadyPeers > 0)
        {
            var hud = EasyTierSession.GetHudEndpointForService(service);
            // Preserve the existing scope of the EasyTier identity hint. Do not
            // start transmitting Steam identities in plain LAN sessions.
            ulong steamId = hud?.SteamId ?? 0;
            service.SendMessage(new LanPlayerProfileMessage
            {
                displayName = LanPlayerDisplayName.EncodeProfile(custom, localPersona),
                HudToken = hud?.Token ?? string.Empty,
                HudHostname = hud?.Hostname ?? string.Empty,
                HudSteamId = steamId > 0 ? steamId.ToString(CultureInfo.InvariantCulture) : string.Empty
            });
        }

        _localProfileDirty = false;
        _secondsUntilResend = ResendIntervalSeconds;
    }

    public static void ObserveStartLobbyContainer(NRemoteLobbyPlayerContainer container)
    {
        ObserveService(LanActiveGameService.Resolve(_registeredService, LanActiveGameService.VisibleLobby(container)));
    }

    public static void ObserveLoadLobbyContainer(NRemoteLoadLobbyPlayerContainer container)
    {
        ObserveService(LanActiveGameService.Resolve(_registeredService, LanActiveGameService.VisibleLobby(container)));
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
        bool known = RemoteProfiles.TryGetValue(senderId, out var previous);
        if (!known && RemoteProfiles.Count >= 64) return;

        var (custom, persona) = LanPlayerDisplayName.DecodeProfile(message.displayName);
        LanPlayerDisplayName.TryReadSteamId(message.HudSteamId, out ulong steamId);
        string hudToken = message.HudToken ?? string.Empty;
        var profile = new RemoteProfile(custom, persona, steamId, hudToken);
        RemoteProfiles[senderId] = profile;
        ApplyRemoteProfile(senderId, profile);
        if (EasyTierSession.GetHudEndpointForService(service) is { } hud)
            EasyTierHudRoster.Observe(hud, message.HudToken, message.HudHostname, message.HudSteamId, senderId);
        if (service is not NetHostGameService && (!known || !string.Equals(previous.HudToken, hudToken, StringComparison.Ordinal)))
            _localProfileDirty = true;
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
