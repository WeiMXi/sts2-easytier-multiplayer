namespace ManagedProof;

// One sender per remote player. The delayed workers share the token buckets.
internal sealed class PacketPacing
{
    internal PacketRepair.Encoder? Encoder;
    // Directional: a recovery at the receiver can keep parity enabled at the sender.
    private long lastBenefit=-60000, nextFeedback, trialStart=-60000;
    private int pending;
    internal void Repaired() => Interlocked.Exchange(ref pending,1);
    internal void Benefit(long now) => Interlocked.Exchange(ref lastBenefit,now);
    internal bool FeedbackDue(long now)
    {
        if(now<nextFeedback || Interlocked.Exchange(ref pending,0)==0) return false;
        nextFeedback=now+10000;
        return true;
    }
    internal bool UseParity(PacketPolicy policy,PathQuality q,long now)
    {
        if(policy==PacketPolicy.Extreme) return true;
        // Severe measured loss already spends the budget on a third copy.
        if(policy!=PacketPolicy.Smart || q.Samples<4 || q.Loss<.05 || q.Loss>=.20 ||
            q.Rtt>=800 || q.Jitter>=250) return false;
        if(now-Interlocked.Read(ref lastBenefit)<30000) return true;
        if(now-trialStart>=30000) trialStart=now;
        return now-trialStart<8000;
    }

    private int level = 1;
    private long holdUntil;
    internal readonly ExtraLimiter.Share Budget = new();
    internal int Copies(PacketPolicy policy, PathQuality q, long now, bool congested)
    {
        // Permit recovery bursts only on measured loss, not on a user's setting alone.
        Budget.Update(policy,q,now,congested);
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
        private long recoveryUntil;
        internal void Update(PacketPolicy policy,PathQuality q,long now,bool congested)
        {
            bool loss = !congested && (policy is PacketPolicy.Smart or PacketPolicy.Extreme) &&
                q.Samples >= 4 && q.Loss is >= .05 and < .5 && q.Rtt < 800 && q.Jitter < 250;
            Interlocked.Exchange(ref recoveryUntil,loss ? now+500 : 0);
        }
        internal bool Recovering(long now) => now < Interlocked.Read(ref recoveryUntil);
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
                bool recovery = peer.Recovering(now);
                if (!peer.Packets.CanSpend(1,now,recovery ? 36 : 20) || !packets.CanSpend(1,now) ||
                    !peer.Relay.CanSpend(cost,now,recovery ? 14*1024 : 8*1024) || !relay.CanSpend(cost,now)) return false;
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
internal sealed class ExtraBudget
{
    private readonly int perSecond;
    private double credit;
    private long last = -1;
    private int previousRate;
    internal ExtraBudget(int rate)
    {
        perSecond=previousRate=rate;
        credit=rate/4d;
    }
    internal bool CanSpend(int amount,long now,int? rate = null)
    {
        int current = rate ?? perSecond;
        if (last >= 0 && now > last)
            credit += (now-last) * (Math.Min(previousRate,current) / 1000d);
        credit = Math.Min(current/4d,credit);
        previousRate = current;
        last = Math.Max(last,now);
        return credit >= amount;
    }
    internal void Charge(int amount) => credit -= amount;
}
