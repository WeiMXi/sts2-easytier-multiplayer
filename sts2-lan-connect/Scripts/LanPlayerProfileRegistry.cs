using System.Collections.Generic;

namespace Sts2LanConnect.Scripts;

internal static class LanPlayerProfileRegistry
{
    private static readonly object Sync = new();
    private static readonly Dictionary<ulong, string> DisplayNames = [];
    private static readonly List<ulong> ObservationOrder = [];
    private static readonly Dictionary<ulong, string> ResolvedNames = [];
    private static bool _resolvedNamesDirty = true;
    private static int _version;

    public static int Version
    {
        get
        {
            lock (Sync)
            {
                return _version;
            }
        }
    }

    public static void Clear()
    {
        lock (Sync)
        {
            if (DisplayNames.Count == 0 && ObservationOrder.Count == 0)
            {
                return;
            }

            DisplayNames.Clear();
            ObservationOrder.Clear();
            ResolvedNames.Clear();
            InvalidateNamesUnsafe();
        }
    }

    public static void Observe(ulong netId)
    {
        lock (Sync)
        {
            if (EnsureObservedUnsafe(netId))
            {
                InvalidateNamesUnsafe();
            }
        }
    }

    public static void Set(ulong netId, string? displayName)
    {
        string normalized = NormalizeDisplayName(displayName);
        lock (Sync)
        {
            bool added = EnsureObservedUnsafe(netId);
            string existingName = DisplayNames[netId];
            if (!added && string.Equals(existingName, normalized, System.StringComparison.Ordinal))
            {
                return;
            }

            DisplayNames[netId] = normalized;
            InvalidateNamesUnsafe();
        }
    }

    internal static string? GetKnownName(ulong netId)
    {
        lock (Sync)
        {
            if (!DisplayNames.TryGetValue(netId, out string? name) || name.Length == 0) return null;
            if (_resolvedNamesDirty) RebuildResolvedNamesUnsafe();
            return ResolvedNames[netId];
        }
    }

    internal static string? RegisteredName(ulong id)
    {
        lock(Sync)
        {
            if(!DisplayNames.ContainsKey(id)) return null;
            if(_resolvedNamesDirty) RebuildResolvedNamesUnsafe();
            return ResolvedNames[id];
        }
    }

    public static string Resolve(ulong netId)
    {
        lock (Sync)
        {
            if (EnsureObservedUnsafe(netId))
            {
                InvalidateNamesUnsafe();
            }

            if (_resolvedNamesDirty) RebuildResolvedNamesUnsafe();
            return ResolvedNames[netId];
        }
    }

    private static void InvalidateNamesUnsafe()
    {
        _resolvedNamesDirty = true;
        _version++;
    }

    private static void RebuildResolvedNamesUnsafe()
    {
        ResolvedNames.Clear();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        const ulong hostId = LanConnectConstants.LanHostNetId;
        if (DisplayNames.TryGetValue(hostId, out string? hostName))
            ResolvedNames[hostId] = MakeUnique(hostName.Length > 0 ? hostName : "[房主]", used);

        int guestNumber = 0;
        foreach (ulong netId in ObservationOrder)
        {
            if (netId == hostId) continue;
            guestNumber++;
            string name = DisplayNames[netId];
            ResolvedNames[netId] = MakeUnique(name.Length > 0 ? name : $"玩家{guestNumber}", used);
        }

        _resolvedNamesDirty = false;
    }

    public static string NormalizeDisplayName(string? value) => LanPlayerDisplayName.Normalize(value);

    private static string MakeUnique(string baseName, HashSet<string> usedNames)
    {
        string normalizedBaseName = NormalizeDisplayName(baseName);
        if (usedNames.Add(normalizedBaseName))
        {
            return normalizedBaseName;
        }

        for (int suffix = 2; ; suffix++)
        {
            string suffixText = $"({suffix})";
            int maxBaseLength = LanConnectConstants.MaxDisplayNameLength - suffixText.Length;
            string truncatedBaseName = LanPlayerDisplayName.Normalize(normalizedBaseName, maxBaseLength);
            string candidate = truncatedBaseName + suffixText;
            if (usedNames.Add(candidate))
            {
                return candidate;
            }
        }
    }

    private static bool EnsureObservedUnsafe(ulong netId)
    {
        if (DisplayNames.ContainsKey(netId))
        {
            return false;
        }

        DisplayNames[netId] = string.Empty;
        ObservationOrder.Add(netId);
        return true;
    }
}
