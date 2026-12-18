using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Platform;

namespace Sts2LanConnect.Scripts;

// Keep game/mod callers of PlatformUtil on the same display names as our own
// overlay. EasyTier's LAN transport still uses its original save/network IDs.
internal static class EasyTierPlayerNameBridge
{
    private static bool _installed;

    internal static void Install()
    {
        if (_installed) return;
        try
        {
            var harmony = new Harmony("sts2_lan_connect.easytier_display_names");
            var prefix = new HarmonyMethod(typeof(EasyTierPlayerNameBridge), nameof(UseRoomDisplayName));
            var parameterTypes = new[] { typeof(PlatformType), typeof(ulong) };

            var getPlayerName = AccessTools.Method(typeof(PlatformUtil), nameof(PlatformUtil.GetPlayerName), parameterTypes);
            if (getPlayerName is not null)
                harmony.Patch(getPlayerName, prefix: prefix);

            // Creature.Name and native nameplates call the raw overload directly.
            var getPlayerNameRaw = AccessTools.Method(typeof(PlatformUtil), "GetPlayerNameRaw", parameterTypes);
            if (getPlayerNameRaw is not null)
                harmony.Patch(getPlayerNameRaw, prefix: prefix);

            _installed = true;
        }
        catch (Exception ex)
        {
            Log.Warn($"sts2_lan_connect display-name compatibility unavailable: {ex.GetType().Name}");
        }
    }

    internal static string? ResolveRoomName(bool easyTierRoom, ulong playerId, ulong localId)
    {
        if (!easyTierRoom || playerId == 0) return null;
        // Unknown LAN IDs deliberately fall through; do not create anonymous
        // roster entries simply because a third-party mod queried an ID.
        return LanPlayerProfileRegistry.RegisteredName(playerId)
            ?? (playerId == localId ? LanPlayerProfileSync.ResolveLocalName() : null);
    }

    private static bool UseRoomDisplayName(PlatformType __0, ulong __1, ref string __result)
    {
        // Steam queries, single-player and unrelated LAN play retain native behavior.
        if (__0 != PlatformType.None || __1 == 0) return true;
        if (EasyTierSession.GetHudGameService() is not { IsConnected: true } service
            || service.Platform != __0) return true;

        string? name = ResolveRoomName(true, __1, service.NetId);
        if (string.IsNullOrEmpty(name)) return true;
        __result = name;
        return false;
    }
}
