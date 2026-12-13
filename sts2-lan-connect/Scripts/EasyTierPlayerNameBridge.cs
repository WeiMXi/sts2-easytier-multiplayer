using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Platform;

namespace Sts2LanConnect.Scripts;

// Keep game/mod callers of PlatformUtil on the same display names as our own
// overlay. EasyTier's LAN transport still uses its original save/network IDs.
internal static class EasyTierPlayerNameBridge
{
    internal static void Install()
    {
        try
        {
            // Creature.Name and native nameplates call the raw overload directly.
            foreach (var method in new[] { nameof(PlatformUtil.GetPlayerName), "GetPlayerNameRaw" })
            {
                var target = AccessTools.Method(typeof(PlatformUtil), method,
                    new[] { typeof(PlatformType), typeof(ulong) });
                if (target is null) continue;
                new Harmony("sts2_lan_connect.easytier_display_names").Patch(target,
                    prefix: new HarmonyMethod(typeof(EasyTierPlayerNameBridge), nameof(UseRoomDisplayName)));
            }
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
