using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Sts2LanConnect.Scripts;

internal sealed record EasyTierHudMember(string Name, ulong SteamId, ulong GameId);

internal static class EasyTierHudIdentity
{
    // EasyTier 2.6.4 truncates host names to 32 characters. Only an opaque, per-session token is advertised.
    internal static string NewToken() => "s2hud-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(10)).ToLowerInvariant();

    internal static bool IsToken(string value)
    {
        if (value.Length != 26 || !value.StartsWith("s2hud-", StringComparison.Ordinal)) return false;
        for (int i = 6; i < value.Length; i++)
            if (value[i] is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')) return false;
        return true;
    }

    internal static string Clean(string value, int limit)
    {
        if (string.IsNullOrEmpty(value) || limit <= 0) return string.Empty;
        var text = new StringBuilder(Math.Min(value.Length, limit));
        Span<char> buffer = stackalloc char[2];
        foreach (Rune rune in value.EnumerateRunes())
        {
            if (text.Length + rune.Utf16SequenceLength > limit) break;
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format) continue;
            int written = rune.EncodeToUtf16(buffer);
            text.Append(buffer[..written]);
        }
        return text.ToString().Trim();
    }

    internal static EasyTierHudMember? ReadMember(string token, string hostname, string steamId, ulong sender)
    {
        if (!IsToken(token) || sender == 0 || hostname.Length > 128 || steamId.Length > 20) return null;
        ulong id = 0;
        if (steamId.Length > 0 && (!ulong.TryParse(steamId, NumberStyles.None, CultureInfo.InvariantCulture, out id)
            || id < 76561197960265728UL || id > 76561202255233023UL)) return null;
        string name = Clean(hostname, 55);
        return new EasyTierHudMember(name.Length == 0 ? "房间成员" : name, id, sender);
    }
}

internal static class EasyTierHudRoster
{
    internal const long MemberTtlMs = 180_000;
    private static EasyTierHudEndpoint? _endpoint;
    private static readonly Dictionary<string, (EasyTierHudMember Member, long Until)> Members = new(StringComparer.Ordinal);
    private static readonly Dictionary<ulong, string> TokenBySender = new();

    internal static void Clear()
    {
        _endpoint = null;
        Members.Clear();
        TokenBySender.Clear();
    }

    internal static bool Observe(EasyTierHudEndpoint endpoint, string token, string name, string steamId, ulong sender, long? at = null)
    {
        ResetIfNeeded(endpoint);
        if (endpoint.Token == token) return false;
        EasyTierHudMember? member = EasyTierHudIdentity.ReadMember(token, name, steamId, sender);
        if (member is null) return false;

        long now = at ?? Environment.TickCount64;
        if (Members.TryGetValue(token, out var previous) && previous.Member.GameId != sender)
        {
            if (previous.Until > now) return false;
            Remove(token, previous.Member.GameId);
        }

        // A replacement bearing the same game ID should not leave an old label alive
        // for the rest of the longer TTL. Token collisions cannot evict the owner.
        if (TokenBySender.TryGetValue(sender, out var old) && old != token)
            Remove(old, sender);
        if (Members.Count >= 64 && !Members.ContainsKey(token))
        {
            foreach (var record in new List<KeyValuePair<string, (EasyTierHudMember Member, long Until)>>(Members))
                if (record.Value.Until <= now) Remove(record.Key, record.Value.Member.GameId);
            if (Members.Count >= 64) return false;
        }

        Members[token] = (member, now + MemberTtlMs);
        TokenBySender[sender] = token;
        return true;
    }

    internal static EasyTierHudMember? Find(EasyTierHudEndpoint endpoint, EasyTierHudPeer peer, long? at = null)
    {
        ResetIfNeeded(endpoint);
        if (peer.Local) return new EasyTierHudMember(endpoint.Hostname, endpoint.SteamId, 0);
        if (peer.Token is { } token && Members.TryGetValue(token, out var entry))
        {
            if (entry.Until > (at ?? Environment.TickCount64)) return entry.Member;
            Remove(token, entry.Member.GameId);
        }
        return null;
    }

    internal static string? DirectToken(EasyTierHudEndpoint endpoint,ulong sender)
    {
        ResetIfNeeded(endpoint);
        if(TokenBySender.TryGetValue(sender,out string? token) && Members.TryGetValue(token,out var entry) &&
           entry.Member.GameId==sender && entry.Until>Environment.TickCount64) return token;
        return null;
    }

    internal static bool HasObservedNoSteam(EasyTierHudEndpoint? endpoint, ulong sender, long? at = null)
    {
        if (endpoint is null || sender == 0) return false;
        ResetIfNeeded(endpoint);
        long now = at ?? Environment.TickCount64;
        if (!TokenBySender.TryGetValue(sender, out string? token) || !Members.TryGetValue(token, out var entry))
            return false;
        if (entry.Until <= now)
        {
            Remove(token, entry.Member.GameId);
            return false;
        }
        return entry.Member.GameId == sender && entry.Member.SteamId == 0;
    }

    private static void Remove(string token, ulong sender)
    {
        Members.Remove(token);
        if (TokenBySender.TryGetValue(sender, out var current) && current == token)
            TokenBySender.Remove(sender);
    }

    private static void ResetIfNeeded(EasyTierHudEndpoint endpoint)
    {
        if (ReferenceEquals(_endpoint, endpoint)) return;
        Clear();
        _endpoint = endpoint;
    }
}
