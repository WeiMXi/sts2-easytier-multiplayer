using System;
using System.Globalization;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;

namespace Sts2LanConnect.Scripts;

internal readonly record struct EasyTierInviteDestination(ulong Inviter, ulong Host, string Ticket);

internal static class EasyTierInviteWire
{
    internal const string LaunchFlag = "+sts2et_join";
    internal const string DelegatedLaunchFlag = "+sts2et_guest";
    internal const int Channel = 13271;
    internal const int MaxRoomCodeChars = 4096;
    internal const int MaxPacket = MaxRoomCodeChars + 64;
    internal const string RequestPrefix = "STS2ET1? ";
    internal const string ReplyPrefix = "STS2ET1! ";

    internal static string CreateTicket() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    internal static string BuildLaunch(ulong host, string ticket) =>
        $"{LaunchFlag} {host.ToString(CultureInfo.InvariantCulture)} {ticket}";

    internal static string BuildDelegatedLaunch(ulong inviter, ulong host, string ticket) =>
        $"{DelegatedLaunchFlag} {inviter.ToString(CultureInfo.InvariantCulture)} {host.ToString(CultureInfo.InvariantCulture)} {ticket}";

    internal static bool TryParseDestination(string connect, out EasyTierInviteDestination destination)
    {
        destination = default;
        if (TryParseLaunch(connect, out ulong host, out string ticket))
        {
            destination = new EasyTierInviteDestination(host, host, ticket);
            return true;
        }

        if (connect.Length > 110) return false;
        string[] parts = connect.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 4 || parts[0] != DelegatedLaunchFlag
            || !ulong.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out ulong inviter)
            || !ulong.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out host)
            || inviter == 0 || host == 0 || inviter == host || !ValidTicket(parts[3])) return false;
        destination = new EasyTierInviteDestination(inviter, host, parts[3]);
        return true;
    }

    internal static bool TryParseArguments(string[] args, out EasyTierInviteDestination destination)
    {
        for (int i = 0; i < args.Length; i++)
        {
            int count = args[i] switch { LaunchFlag => 3, DelegatedLaunchFlag => 4, _ => 0 };
            if (count == 0) continue;
            if (args.Length - i >= count)
                return TryParseDestination(string.Join(" ", args, i, count), out destination);
            break;
        }
        destination = default;
        return false;
    }

    internal static bool TryParseLaunch(string connect, out ulong host, out string ticket)
    {
        host = 0;
        ticket = "";
        if (connect.Length > 100) return false;
        string[] words = connect.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length != 3 || words[0] != LaunchFlag
            || !ulong.TryParse(words[1], NumberStyles.None, CultureInfo.InvariantCulture, out host)
            || host == 0 || !ValidTicket(words[2])) return false;
        ticket = words[2];
        return true;
    }

    internal static bool ValidRoomCode(ReadOnlySpan<char> code)
    {
        if(code.Length is <86 or >MaxRoomCodeChars || !code.StartsWith("sts2et",StringComparison.Ordinal) ||
            !code[7..].StartsWith(".sts2-",StringComparison.Ordinal) || code[37]!='.') return false;
        static bool Hex(ReadOnlySpan<char> chars)
        {
            foreach(char c in chars) if(c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f'))return false;
            return true;
        }
        if(!Hex(code.Slice(13,24))||!Hex(code.Slice(38,48)))return false;
        int lanes=(code.Length-86)/17;
        if(code.Length!=86+17*lanes || !(code[6] switch
          {'1'=>lanes==0,'2' or '5'=>lanes==1,'3'=>lanes==2,'4'=>lanes is 3 or 4,'6'=>lanes>=5,_=>false}))return false;
        var keys = new HashSet<ulong>();
        for(int i=0;i<lanes;i++)
        {
            int start=86+17*i;
            if(code[start]!='.' || !Hex(code.Slice(start+1,16)))return false;
            if (!ulong.TryParse(code.Slice(start + 1, 16), NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture, out ulong key) || !keys.Add(key)) return false;
        }
        return true;
    }
    internal static bool TryReadHostRoom(string message,string ticket,out string code)
    {
        code="";
        string expected=ReplyPrefix+ticket+" ";
        if(!ValidTicket(ticket)|| !message.StartsWith(expected,StringComparison.Ordinal)
           || !ValidRoomCode(message.AsSpan(expected.Length)))return false;
        code=message[expected.Length..];
        return true;
    }

    internal static bool ValidTicket(string? ticket)
    {
        if (ticket is null || ticket.Length != 32) return false;
        foreach (char c in ticket)
            if (c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')) return false;
        return true;
    }
}

// This marker is public to friends. It only selects a live lobby generation and is not
// a join credential. The authenticated Steam identity/friendship is checked separately.
internal static class EasyTierDiscoveryWire
{
    internal const string PresenceKey = "sts2_easytier_open_v1";
    internal const string RequestPrefix = "STS2ETD1? ";
    internal const string ReplyPrefix = "STS2ETD1! ";

    internal static string BuildRequest(string marker, string nonce) => $"{RequestPrefix}{marker} {nonce}";

    internal static bool TryReadRequest(string packet, out string marker, out string nonce)
    {
        marker = nonce = "";
        int start = RequestPrefix.Length;
        if (packet.Length != start + 65 || !packet.StartsWith(RequestPrefix, StringComparison.Ordinal)
            || packet[start + 32] != ' ')
            return false;
        string requestMarker = packet.Substring(start, 32);
        string requestNonce = packet[(start + 33)..];
        if (!EasyTierInviteWire.ValidTicket(requestMarker) || !EasyTierInviteWire.ValidTicket(requestNonce)
            || string.Equals(requestMarker, requestNonce, StringComparison.Ordinal))
            return false;
        marker = requestMarker;
        nonce = requestNonce;
        return true;
    }

    // A transport session must be accepted before Steam will deliver the request.
    // This is only the transport gate. No credentials are sent without the exact live marker.
    internal static bool MayReceiveRequest(bool open, bool authenticatedFriend, string? currentMarker)
        => open && authenticatedFriend && EasyTierInviteWire.ValidTicket(currentMarker);

    internal static bool MayShareRoom(bool open, bool authenticatedFriend, string? currentMarker, string requestMarker)
        => MayReceiveRequest(open, authenticatedFriend, currentMarker)
            && string.Equals(currentMarker, requestMarker, StringComparison.Ordinal);

    internal static bool TryReadReply(string packet, bool stillOnJoinScreen, bool stillFriend,
        ulong selectedHost, ulong authenticatedSender, string nonce, long now, long deadline, out string roomCode)
    {
        roomCode = "";
        if (!stillOnJoinScreen || !stillFriend || selectedHost == 0 || authenticatedSender != selectedHost
            || !EasyTierInviteWire.ValidTicket(nonce) || now >= deadline)
            return false;
        string prefix = ReplyPrefix + nonce + " ";
        if (!packet.StartsWith(prefix, StringComparison.Ordinal) ||
            !EasyTierInviteWire.ValidRoomCode(packet.AsSpan(prefix.Length)))
            return false;
        roomCode = packet[prefix.Length..];
        return true;
    }
}

// Member presence advertises only an opaque lobby marker. The Steam reply
// carries a host-issued ticket for one recipient, never the actual room code.
internal static class EasyTierMemberDiscoveryWire
{
    internal const string PresenceKey = "sts2_et_member_v1";
    internal const string ModeKey = "sts2_et_member_mode_v1";
    internal const string RequestPrefix = "STS2ETF1? ";
    internal const string ReplyPrefix = "STS2ETF1! ";

    internal static string Request(string marker, string nonce) => RequestPrefix + marker + " " + nonce;

    internal static bool TryReadRequest(string message, out string marker, out string nonce)
    {
        marker = nonce = "";
        return message.StartsWith(RequestPrefix, StringComparison.Ordinal)
            && EasyTierDiscoveryWire.TryReadRequest(EasyTierDiscoveryWire.RequestPrefix
                + message[RequestPrefix.Length..], out marker, out nonce);
    }

    internal static string Reply(string nonce, ulong host, string ticket) =>
        ReplyPrefix + nonce + " " + host.ToString(CultureInfo.InvariantCulture) + " " + ticket;

    internal static bool TryReadReply(string message, string nonce, ulong member, ulong sender, ulong local,
        out ulong host, out string ticket)
    {
        host = 0; ticket = "";
        if (member == 0 || sender != member || !EasyTierInviteWire.ValidTicket(nonce)
            || message.Length > 110 || !message.StartsWith(ReplyPrefix + nonce + " ", StringComparison.Ordinal)) return false;
        var pieces = message[(ReplyPrefix.Length + nonce.Length + 1)..].Split(' ');
        if (pieces.Length != 2 || pieces[0].Length != 17
            || !ulong.TryParse(pieces[0], NumberStyles.None, CultureInfo.InvariantCulture, out host)
            || host == 0 || host == member || host == local || pieces[1] == nonce
            || !EasyTierInviteWire.ValidTicket(pieces[1])) return false;
        ticket = pieces[1];
        return true;
    }
}

internal sealed class EasyTierInviteGrant
{
    private readonly ulong _recipient;
    private readonly string _ticket;
    private readonly long _expiresAt;
    private long? _firstReply;

    internal EasyTierInviteGrant(ulong recipient, string ticket, long now, long ttl)
    {
        _recipient = recipient;
        _ticket = ticket;
        _expiresAt = now + ttl;
    }

    internal bool IsActive(long now) => now < _expiresAt
        && (_firstReply is null || now - _firstReply.Value < 20_000);

    internal bool CanAccept(ulong sender, long now) => sender == _recipient && IsActive(now);

    internal bool MayReply(ulong sender, string ticket, long now)
    {
        if (!CanAccept(sender, now) || !string.Equals(ticket, _ticket, StringComparison.Ordinal)) return false;
        _firstReply ??= now;
        return true;
    }
}

// Owned by the real host. A caller-provided correlation nonce is never a redeemable ticket.
internal sealed class EasyTierDelegatedInvites
{
    private const int MaxPerPeer = 8;
    private const int MaxRoom = 64;
    private const long Ttl = 5 * 60_000;
    private readonly Dictionary<string, (ulong Peer, EasyTierInviteGrant Grant)> _grants = new();

    internal string? Issue(ulong peer, ulong recipient, long now, Func<ulong, bool> isCurrentPeer)
    {
        if (peer == 0 || recipient == 0 || !isCurrentPeer(peer)) return null;
        Sweep(now, isCurrentPeer);
        if (_grants.Count >= MaxRoom || _grants.Values.Count(g => g.Peer == peer) >= MaxPerPeer) return null;
        string ticket = EasyTierInviteWire.CreateTicket();
        _grants.Add(ticket, (peer, new EasyTierInviteGrant(recipient, ticket, now, Ttl)));
        return ticket;
    }

    internal bool CanAccept(ulong recipient, long now, Func<ulong, bool> isCurrentPeer) =>
        _grants.Values.Any(g => g.Grant.CanAccept(recipient, now) && isCurrentPeer(g.Peer));

    internal bool MayReply(ulong recipient, string ticket, long now, Func<ulong, bool> isCurrentPeer) =>
        _grants.TryGetValue(ticket, out var entry) && isCurrentPeer(entry.Peer)
        && entry.Grant.MayReply(recipient, ticket, now);

    internal void RevokePeer(ulong peer)
    {
        foreach (var entry in _grants.ToArray())
            if (entry.Value.Peer == peer) _grants.Remove(entry.Key);
    }

    internal void Sweep(long now, Func<ulong, bool> isCurrentPeer)
    {
        foreach (var entry in _grants.ToArray())
            if (!entry.Value.Grant.IsActive(now) || !isCurrentPeer(entry.Value.Peer)) _grants.Remove(entry.Key);
    }

    internal void Clear() => _grants.Clear();
}
