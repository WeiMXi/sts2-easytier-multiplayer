namespace ManagedProof;

// One sender per remote player. The delayed workers share the token buckets.
internal sealed class PacketPacing(AdaptiveAvailability? availability = null)
{
    internal PacketRepair.Encoder? Encoder;
    internal PacketRepair.BlockEncoder? BlockEncoder;
    internal readonly AdaptiveAvailability Availability = availability ?? new();
    // Directional: a recovery at the receiver can keep parity enabled at the sender.
    private long lastBenefit=-60000, nextFeedback, trialStart=-60000;
    private int pending;
    private bool inFlight;
    internal void Repaired() => Interlocked.Exchange(ref pending,1);
    internal void Benefit(long now) => Interlocked.Exchange(ref lastBenefit,now);
    internal bool FeedbackDue(long now)
    {
        lock (this) return !inFlight && now >= nextFeedback && Volatile.Read(ref pending) != 0;
    }
    internal bool BeginFeedback(long now)
    {
        lock (this)
        {
            if (inFlight || now < nextFeedback || Interlocked.Exchange(ref pending, 0) == 0) return false;
            return inFlight = true;
        }
    }
    internal void FinishFeedback(bool sent, long now)
    {
        lock (this)
        {
            inFlight = false;
            if (sent) nextFeedback = now + 10000;
            else Repaired();
        }
    }

    // Substitute one scheduled repeat, never the original or an independent lane's first copy.
    internal byte[] SmartRepeat(byte[] frame, PathQuality quality, long now, bool direct)
    {
        if (!UseParity(PacketPolicy.Smart, quality, now)) return frame;
        var parity = (Encoder ??= new PacketRepair.Encoder()).Push(frame, now);
        return parity != null && (!direct || parity.Length <= 1212) ? parity : frame;
    }

    internal void RecordOutgoingFrame(byte[] frame, long now) =>
        (BlockEncoder ??= new PacketRepair.BlockEncoder()).Record(frame, now);

    // Substitute a scheduled repeat slot with the next independent GF(256) block parity
    // (p=0 on first repeat slot, p=1 on second repeat slot across distinct lanes).
    // Never delays original frames; falls back to the original duplicate when traffic is sparse
    // or when the parity would exceed the target lane's MTU.
    internal byte[] BlockRepeat(byte[] frame, ulong sequence, long now, bool direct)
    {
        var parity = (BlockEncoder ??= new PacketRepair.BlockEncoder())
            .TryMakeParity(sequence, now, direct ? 1212 : 1416);
        return parity ?? frame;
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

// Track confirmed-path continuity per sender and peer. A switch between
// usable paths is not an outage; an unjoined peer cannot accrue one.
internal sealed class AdaptiveAvailability
{
    internal const long InitialInterval = 300_000, OutageThreshold = 2_000;
    private int tier = 8;
    private long interval = InitialInterval, startedAt;
    private long? lostSince;
    private bool connected;

    internal int Tier => Volatile.Read(ref tier);
    internal long Interval => Interlocked.Read(ref interval);
    internal (int Tier, long RemainingMs, bool Waiting) Snapshot(long now)
    {
        lock (this)
            return (tier, !connected || tier == 4 ? -1 :
                Math.Max(0, interval - Math.Max(0, (lostSince ?? now) - startedAt)), lostSince is not null);
    }

    internal void MarkDisconnected(long now)
    {
        lock (this)
            if (connected) lostSince = Math.Min(lostSince ?? now, now - OutageThreshold);
    }

    internal void Observe(bool anyVerifiedPath, long now)
    {
        lock (this) ObserveLocked(anyVerifiedPath, now);
    }

    private void ObserveLocked(bool anyVerifiedPath, long now)
    {
        if (!anyVerifiedPath)
        {
            if (connected && lostSince is null) lostSince = now;
            return;
        }
        if (!connected)
        {
            connected = true;
            startedAt = now;
        }
        else if (lostSince is { } disconnectedAt)
        {
            long lost = now - disconnectedAt;
            if (lost >= OutageThreshold)
            {
                Interlocked.Exchange(ref interval, Interval > long.MaxValue / 2 ? long.MaxValue : Interval * 2);
                Volatile.Write(ref tier, Math.Min(12, Math.Max(8, Tier + 1)));
                startedAt = now;
            }
            else
                startedAt += lost;
            lostSince = null;
        }
        if (Tier > 4 && now - startedAt >= Interval)
        {
            Volatile.Write(ref tier, Tier - 1);
            startedAt = now;
        }
    }

    internal static int FixedQuarters(PacketPolicy policy) => policy switch
    {
        PacketPolicy.Stable => 8,
        >= PacketPolicy.Stable150 and <= PacketPolicy.Stable300 => 6 + (int)policy - (int)PacketPolicy.Stable150,
        _ => 0,
    };

    internal static int LightCopies(ulong sequence, int laneRank) =>
        (sequence % 5 + (ulong)laneRank) % 5 == 0 ? 2 : 1;

    // An integer carry over a four-packet cycle. Offset the lanes so
    // fractional copies do not all consume the same moment's budget.
    internal static int TargetCopies(int quarters, ulong sequence, int laneRank) =>
        quarters / 4 + ((((int)(sequence & 3) + laneRank) * quarters & 3) + (quarters & 3) >= 4 ? 1 : 0);
}

// A sender has one session envelope. A denied reservation never consumes
// another bucket, especially not the budget of a different player.
internal sealed class ExtraLimiter(bool applyAggregate = true)
{
    internal sealed class Share
    {
        internal readonly ExtraBudget All = new(240*1024);
        internal readonly ExtraBudget Relay = new(80*1024);
        internal readonly ExtraBudget Packets = new(200);
        private long recoveryUntil;
        internal void Update(PacketPolicy policy,PathQuality q,long now,bool congested)
        {
            bool loss = !congested && (policy is PacketPolicy.Smart or PacketPolicy.Extreme) &&
                q.Samples >= 4 && q.Loss is >= .05 and < .5 && q.Rtt < 800 && q.Jitter < 250;
            Interlocked.Exchange(ref recoveryUntil,loss ? now+500 : 0);
        }
        internal bool Recovering(long now) => now < Interlocked.Read(ref recoveryUntil);
    }

    private readonly ExtraBudget all = new(1280*1024);
    private readonly ExtraBudget relay = new(480*1024);
    private readonly ExtraBudget packets = new(800);
    internal const int Envelope = 80; // inner IP/UDP + encrypted EasyTier + relay framing allowance
    internal bool Reserve(Share peer, int size, bool relayed, long now)
    {
        int cost = size + Envelope;
        lock (all)
        {
            if (!peer.All.CanSpend(size,now) || applyAggregate && !all.CanSpend(size,now)) return false;
            if (relayed)
            {
                bool recovery = peer.Recovering(now);
                if (!peer.Packets.CanSpend(1,now,recovery ? 360 : 200) ||
                    !peer.Relay.CanSpend(cost,now,recovery ? 140*1024 : 80*1024) ||
                    applyAggregate && (!packets.CanSpend(1,now) || !relay.CanSpend(cost,now))) return false;
                peer.Packets.Charge(1);
                if (applyAggregate) packets.Charge(1);
                peer.Relay.Charge(cost);
                if (applyAggregate) relay.Charge(cost);
            }
            peer.All.Charge(size);
            if (applyAggregate) all.Charge(size);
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
