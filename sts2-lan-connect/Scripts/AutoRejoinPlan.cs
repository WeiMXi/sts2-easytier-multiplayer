namespace Sts2LanConnect.Scripts;

// One in-memory retry budget for one disconnect. Only a valid Steam grant
// starts an ENet join, so waiting for a map never occupies a player slot.
internal sealed class AutoRejoinPlan(ulong seat, string run, long now)
{
    internal const int LifetimeMs = 240_000;
    internal const int MaxJoins = 3;
    internal readonly ulong Seat = seat;
    internal readonly string Run = run;
    internal readonly long Until = now + LifetimeMs;
    internal long RetryAt { get; private set; } = now + 3_000;
    internal bool Joining { get; private set; }
    internal int Attempts { get; private set; }
    internal ulong Host { get; private set; }
    internal bool Expired(long time) => time >= Until || Attempts >= MaxJoins && !Joining;
    internal bool Due(long time) => !Joining && time >= RetryAt && !Expired(time);

    internal bool BindHost(ulong host)
    {
        if (host == 0 || Host != 0 && Host != host) return false;
        Host = host;
        return true;
    }

    internal bool Start(long time, ulong host, ulong seat)
    {
        if (!Due(time) || host == 0 || Host != host || Seat != seat || seat <= 1) return false;
        Attempts++;
        Joining = true;
        return true;
    }

    internal void Retry(long time, bool mapPending = false)
    {
        Joining = false;
        RetryAt = time + (mapPending ? 2_500 : 4_000L << Attempts);
    }
}
