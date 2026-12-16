namespace Sts2LanConnect.Scripts;

// A missing/occupied/transferred original never falls through to takeover.
// Request.NET ID is deliberately not an input to this decision.
internal static class EasyTierResumeAutoPolicy
{
    internal enum Result { VerifyManually, Auto, ConfirmOriginal, Unavailable }
    internal static Result Decide(bool enabled, ulong? attestedOriginal, Func<ulong,bool> isOpen, Func<ulong,bool> isAssigned)
    {
        if(attestedOriginal is not >1)return Result.VerifyManually;
        ulong seat=attestedOriginal.Value;
        if(!isOpen(seat) || isAssigned(seat))return Result.Unavailable;
        return enabled ? Result.Auto : Result.ConfirmOriginal;
    }
    // An explicit host assignment overrides historical/volatile proof. An
    // unassigned claimant may never recover somebody else's assigned seat,
    // regardless of whether its original proof is from disk or this session.
    internal static bool TryResolveLive(LiveRejoinVerifiedSeats verified, ulong account, ulong? assignedSeat,
        ulong? originalSeat, Func<ulong,bool> assignedToAnyone, out ulong seat)
    {
        seat = 0;
        if(account == 0)return false;
        if(assignedSeat is >1) { seat = assignedSeat.Value; return true; }
        if(!verified.TryResolve(account,originalSeat,out ulong candidate) || assignedToAnyone(candidate))
            return false;
        seat = candidate;
        return true;
    }
}
