using System;
using System.Globalization;

namespace Sts2LanConnect.Scripts;

internal static class EasyTierResumeDiscovery
{
    internal const string RequestKey = "sts2_et_resume_claim_v2";
    internal const string Ask = "sts2erq2 ";
    internal const string Grant = "sts2erg2 ";
    internal const string Deny = "sts2erd2 ";

    internal static bool Visible(bool sameGameFriend, string? marker, string? requestToken, bool remembered)
        => sameGameFriend && EasyTierInviteWire.ValidTicket(marker) &&
            (remembered || EasyTierInviteWire.ValidTicket(requestToken));

    internal static string Request(string token, string nonce, ulong netId)
        => Ask + token + " " + nonce + " " + netId.ToString(CultureInfo.InvariantCulture);

    internal static bool TryRead(string message, out string token, out string nonce, out ulong netId)
    {
        token = nonce = ""; netId = 0;
        if (!message.StartsWith(Ask, StringComparison.Ordinal)) return false;
        var fields = message[Ask.Length..].Split(' ');
        if (fields.Length != 3 || !EasyTierInviteWire.ValidTicket(fields[0]) || !EasyTierInviteWire.ValidTicket(fields[1])
            || !ulong.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out netId) || netId == 1)
            return false;
        token = fields[0]; nonce = fields[1]; return true;
    }

    internal static string Reply(string nonce, ulong seat, string code)
        => Grant + nonce + " " + seat.ToString(CultureInfo.InvariantCulture) + " " + code;

    internal static bool TryReadReply(string message, string nonce, out ulong seat, out string code)
    {
        seat = 0; code = "";
        if (!EasyTierInviteWire.ValidTicket(nonce)) return false;
        string expected = Grant + nonce + " ";
        if (!message.StartsWith(expected, StringComparison.Ordinal)) return false;
        ReadOnlySpan<char> tail = message.AsSpan(expected.Length);
        int split = tail.IndexOf(' ');
        if (split is < 1 or > 20 || !EasyTierInviteWire.ValidRoomCode(tail[(split+1)..]) ||
            !ulong.TryParse(tail[..split], NumberStyles.None, CultureInfo.InvariantCulture, out ulong parsed) || parsed <= 1)
            return false;
        seat = parsed; code = tail[(split + 1)..].ToString(); return true;
    }

    // A claimed LAN ID may suggest a seat but never authorizes secret disclosure.
    // Only the host's explicit approval allows a reply to this Steam identity.
    internal static bool CanGrant(bool live, bool authenticatedFriend, bool rosterSeatAvailable, bool explicitlyApproved,
        ulong approvedSender, ulong actualSender, string? currentToken, string requestedToken)
        => live && authenticatedFriend && rosterSeatAvailable && explicitlyApproved &&
           approvedSender != 0 && approvedSender == actualSender && EasyTierInviteWire.ValidTicket(currentToken)
           && string.Equals(currentToken, requestedToken, StringComparison.Ordinal);
}
