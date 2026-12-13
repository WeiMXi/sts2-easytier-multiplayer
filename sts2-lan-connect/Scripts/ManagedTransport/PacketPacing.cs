namespace ManagedProof;

// One sender per remote player. The delayed workers share the token buckets.
internal sealed class PacketPacing
{
    internal PacketRepair.Encoder? Encoder;
    private int level = 1;
    private long holdUntil;
    internal readonly ExtraBudget Budget = new(24 * 1024);
    internal int Copies(PacketPolicy policy, PathQuality q, long now, bool congested)
    {
        if (congested) { level = 1; holdUntil = 0; return 1; }
        if (policy == PacketPolicy.Single) return 1;
        if (policy != PacketPolicy.Smart) return 2;
        if (q.Samples < 4) { level = 1; return 1; }
        // Don't multiply traffic during sustained queueing or near-total outages.
        if (q.Rtt >= 800 || q.Jitter >= 250 || q.Loss >= .5) { level = 1; return 1; }
        int desired = q.Loss >= .20 ? 3 : q.Loss >= .05 || q.Jitter >= 65 ? 2 : 1;
        if (desired >= level || now >= holdUntil)
        {
            level = desired;
            holdUntil = now + 3000;
        }
        return level;
    }
}

// Credits are overlay bytes, including headers. Bucket holds 250 ms of extras.
// Baseline packets and route probes never wait on this budget.
internal sealed class ExtraBudget(int perSecond)
{
    private double credit = perSecond / 4d;
    private long last = -1;
    internal bool Spend(int bytes,long now)
    {
        lock (this)
        {
            if (last >= 0 && now > last)
                credit = Math.Min(perSecond / 4d, credit + (now-last) * (perSecond / 1000d));
            last = Math.Max(last,now);
            if (credit < bytes) return false;
            credit -= bytes;
            return true;
        }
    }
}
