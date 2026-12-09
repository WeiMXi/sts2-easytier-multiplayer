using System;
using System.Globalization;

namespace Sts2LanConnect.Scripts;

internal static class EasyTierResumeDiscovery
{
    internal const string RequestKey = "sts2_et_resume_request_v1";
    internal const string Ask = "sts2erq1 ";
    internal const string Grant = "sts2erg1 ";
    internal const string Deny = "sts2erd1 ";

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
            || !ulong.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out netId) || netId <= 1)
            return false;
        token = fields[0]; nonce = fields[1]; return true;
    }

    // A claimed LAN ID filters requests but never authorizes secret disclosure.
    // Only the host's explicit approval allows a reply to this Steam identity.
    internal static bool CanGrant(bool live, bool authenticatedFriend, bool rosterSeatAvailable, bool explicitlyApproved,
        ulong approvedSender, ulong actualSender, string? currentToken, string requestedToken)
        => live && authenticatedFriend && rosterSeatAvailable && explicitlyApproved &&
           approvedSender != 0 && approvedSender == actualSender && EasyTierInviteWire.ValidTicket(currentToken)
           && string.Equals(currentToken, requestedToken, StringComparison.Ordinal);
}
