namespace ManagedProof;

// One sender per remote player. The delayed workers share the token buckets.
internal sealed class PacketPacing
{
    internal PacketRepair.Encoder? Encoder;
    private int level = 1;
    private long holdUntil;
    internal readonly ExtraLimiter.Share Budget = new();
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

// A sender has one session envelope. A denied reservation never consumes
// another bucket, especially not the budget of a different player.
internal sealed class ExtraLimiter
{
    internal sealed class Share
    {
        internal readonly ExtraBudget All = new(24*1024);
        internal readonly ExtraBudget Relay = new(8*1024);
        internal readonly ExtraBudget Packets = new(20);
    }

    private readonly ExtraBudget all = new(128*1024);
    private readonly ExtraBudget relay = new(48*1024);
    private readonly ExtraBudget packets = new(80);
    internal const int Envelope = 80; // inner IP/UDP + encrypted EasyTier + relay framing allowance
    internal bool Reserve(Share peer, int size, bool relayed, long now)
    {
        int cost = size + Envelope;
        lock (all)
        {
            if (!peer.All.CanSpend(size,now) || !all.CanSpend(size,now)) return false;
            if (relayed)
            {
                if (!peer.Packets.CanSpend(1,now) || !packets.CanSpend(1,now) ||
                    !peer.Relay.CanSpend(cost,now) || !relay.CanSpend(cost,now)) return false;
                peer.Packets.Charge(1);
                packets.Charge(1);
                peer.Relay.Charge(cost);
                relay.Charge(cost);
            }
            peer.All.Charge(size);
            all.Charge(size);
            return true;
        }
    }
}

// Token bucket. Reserve under the common limiter lock. The burst is 250 ms.
internal sealed class ExtraBudget(int perSecond)
{
    private double credit = perSecond / 4d;
    private long last = -1;
    internal bool CanSpend(int amount,long now)
    {
        if (last >= 0 && now > last)
            credit = Math.Min(perSecond / 4d, credit + (now-last) * (perSecond / 1000d));
        last = Math.Max(last,now);
        return credit >= amount;
    }
    internal void Charge(int amount) => credit -= amount;
}
