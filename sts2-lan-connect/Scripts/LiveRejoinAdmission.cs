using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace Sts2LanConnect.Scripts;

// One instance per host run/room. The caller must resolve the Steam account
// from Valve's authenticated sender, resolve its original seat from a trusted
// host binding, and recheck that seat's admission before enabling gameplay.
internal sealed class LiveRejoinAdmission
{
    internal const long LifetimeMs = 30_000;
    internal const int TokenLength = 44;
    private const int TokenBytes = 32, MaxGrants = 15;
    private readonly object _gate = new();
    private readonly Dictionary<ulong, Grant> _bySeat = new();
    private sealed class Grant(ulong steam, long issued, byte[] secret)
    {
        internal readonly ulong Steam = steam;
        internal readonly long Issued = issued;
        internal readonly byte[] Secret = secret;
    }


    internal bool TryIssue(ulong authenticatedSteamId, ulong originalSeat, long nowMs, out string token)
    {
        token = "";
        if (authenticatedSteamId == 0 || originalSeat <= 1 || nowMs < 0) return false;
        lock (_gate)
        {
            List<ulong> expired = new();
            foreach (var item in _bySeat)
                if (nowMs - item.Value.Issued >= LifetimeMs) expired.Add(item.Key);
            foreach (ulong seat in expired) Remove(seat);
            if (_bySeat.TryGetValue(originalSeat, out var existing))
            {
                if (nowMs < existing.Issued || existing.Steam != authenticatedSteamId) return false;
                // Reliable requests may be retried; replying again must not
                // invalidate an in-flight join or silently extend the deadline.
                token = Convert.ToBase64String(existing.Secret);
                return true;
            }
            if (_bySeat.Count >= MaxGrants) return false;
            foreach (var other in _bySeat.Values)
                if (other.Steam == authenticatedSteamId) return false;
            byte[] secret = RandomNumberGenerator.GetBytes(TokenBytes);
            _bySeat.Add(originalSeat, new Grant(authenticatedSteamId, nowMs, secret));
            token = Convert.ToBase64String(secret);
            return true;
        }
    }

    // Advertise only a domain-separated, one-way index for a pre-existing
    // room. This is discovery, never a proof of account or authority.
    internal static string RoomMarker(string name, string secret, string relayKey)
    {
        byte[] key = Encoding.UTF8.GetBytes(secret);
        try
        {
            byte[] label = Encoding.UTF8.GetBytes("SpireLink/live-rejoin/v1\0" + name + "\0" + relayKey);
            return Convert.ToHexString(HMACSHA256.HashData(key, label).AsSpan(0, 16)).ToLowerInvariant();
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    internal static bool IsToken(string? token) =>
        token is { Length: TokenLength } && token[^1] == '=' && ValidTokenText(token.AsSpan(0, TokenLength - 1));

    private static bool ValidTokenText(ReadOnlySpan<char> text)
    {
        foreach (char c in text)
            if (c is not (>= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '+' or '/'))
                return false;
        return true;
    }

    // connectedNetId must come from the new staged ENet peer, never the
    // message body. Consuming a proof neither overrides a live seat nor
    // marks it ready; the caller owns that gate and subsequent sync.
    internal bool TryConsume(ulong connectedNetId, string? token, long nowMs, out ulong steamId)
    {
        steamId = 0;
        if (connectedNetId <= 1 || nowMs < 0 || !IsToken(token)) return false;
        Span<byte> proof = stackalloc byte[TokenBytes];
        try
        {
            if (!Convert.TryFromBase64String(token!, proof, out int length) || length != TokenBytes)
                return false;
            lock (_gate)
            {
                if (!_bySeat.TryGetValue(connectedNetId, out var grant)) return false;
                if (nowMs < grant.Issued) return false;
                if (nowMs - grant.Issued >= LifetimeMs) { Remove(connectedNetId); return false; }
                if (!CryptographicOperations.FixedTimeEquals(proof, grant.Secret)) return false;
                steamId = grant.Steam;
                Remove(connectedNetId);
                return true;
            }
        }
        finally { CryptographicOperations.ZeroMemory(proof); }
    }

    private void Remove(ulong seat)
    {
        if (_bySeat.Remove(seat, out var grant)) CryptographicOperations.ZeroMemory(grant.Secret);
    }

    internal void Clear()
    {
        lock (_gate)
        {
            foreach (var grant in _bySeat.Values) CryptographicOperations.ZeroMemory(grant.Secret);
            _bySeat.Clear();
        }
    }
}

// Run-local evidence map. Observe is called only after the native ENet mapping
// and a Valve-authenticated Steam round trip on the same binding both passed.
// Keep evidence for absent peers; conflicting evidence is never a seat transfer.
internal sealed class LiveRejoinVerifiedSeats
{
    private const int Capacity = 15;
    private readonly Dictionary<ulong, ulong> _seatsByAccount = new();
    private readonly Dictionary<ulong, ulong> _accountsBySeat = new();
    private readonly HashSet<ulong> _blockedAccounts = new(), _blockedSeats = new();
    private bool _ambiguous;

    internal void Observe(ulong authenticatedAccount, ulong originalSeat)
    {
        if (authenticatedAccount == 0 || originalSeat <= 1) return;
        bool knownAccount = _seatsByAccount.TryGetValue(authenticatedAccount, out ulong earlierSeat);
        bool knownSeat = _accountsBySeat.TryGetValue(originalSeat, out ulong earlierAccount);
        if ((knownAccount && earlierSeat != originalSeat) || (knownSeat && earlierAccount != authenticatedAccount))
        {
            // Do not let ambiguous evidence grow memory indefinitely. The
            // normal case bounds every account to one seat for this run.
            if (_blockedAccounts.Count >= Capacity || _blockedSeats.Count >= Capacity)
            {
                _ambiguous = true;
                return;
            }
            _blockedAccounts.Add(authenticatedAccount);
            _blockedSeats.Add(originalSeat);
            if (knownAccount) _blockedSeats.Add(earlierSeat);
            if (knownSeat) _blockedAccounts.Add(earlierAccount);
            return;
        }
        if (_seatsByAccount.Count >= Capacity || _blockedSeats.Contains(originalSeat)) return;
        _seatsByAccount.TryAdd(authenticatedAccount, originalSeat);
        _accountsBySeat.TryAdd(originalSeat, authenticatedAccount);
    }

    internal bool TryResolve(ulong authenticatedAccount, ulong? persistedSeat, out ulong seat)
    {
        seat = 0;
        if (_ambiguous || authenticatedAccount == 0 || _blockedAccounts.Contains(authenticatedAccount)) return false;
        if (_seatsByAccount.TryGetValue(authenticatedAccount, out ulong liveSeat))
        {
            if (persistedSeat is not null && persistedSeat != liveSeat) return false;
            persistedSeat = liveSeat;
        }
        if (persistedSeat is not > 1 || _blockedSeats.Contains(persistedSeat.Value) ||
            (_accountsBySeat.TryGetValue(persistedSeat.Value, out ulong observedAccount) &&
                observedAccount != authenticatedAccount))
            return false;
        seat = persistedSeat.Value;
        return true;
    }

    internal (ulong Account, ulong Seat)[] Snapshot(IReadOnlySet<ulong> roster)
    {
        var verified=new List<(ulong,ulong)>();
        foreach(var item in _seatsByAccount)
            if(roster.Contains(item.Value) && TryResolve(item.Key,null,out ulong seat))
                verified.Add((item.Key,seat));
        return verified.ToArray();
    }

    internal void KeepOnlySeats(IReadOnlySet<ulong> roster)
    {
        List<ulong> remove = new();
        foreach (ulong seat in _accountsBySeat.Keys)
            if (!roster.Contains(seat)) remove.Add(seat);
        foreach (ulong seat in remove)
            if (_accountsBySeat.Remove(seat, out ulong account)) _seatsByAccount.Remove(account);
    }

    internal void Clear()
    {
        _ambiguous = false;
        _seatsByAccount.Clear();
        _accountsBySeat.Clear();
        _blockedAccounts.Clear();
        _blockedSeats.Clear();
    }
}
