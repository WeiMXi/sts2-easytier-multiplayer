namespace ManagedProof;

// One window per path and direction. 64 slots cover warmup, birthday waves and steady probe schedules.
internal sealed class ProbeWindow<T>(long lifetimeMs, Func<T, T, bool> matches)
{
    private readonly (T Value, long SentAt, bool Pending, bool CountTimeout)[] slots = new (T, long, bool, bool)[64];
    private int cursor, outcomes, samples;
    private uint expired;
    private long lastTiming = -10_000, previous;
    private double rtt, jitter;

    private void Outcome(bool timeout)
    {
        // Last 20 completed probes. In-flight, unknown and duplicate echoes don't count.
        expired = ((expired << 1) | (timeout ? 1u : 0u)) & 0xfffff;
        outcomes = Math.Min(outcomes + 1, 20);
    }

    private void Expire(long now)
    {
        foreach (ref var entry in slots.AsSpan())
        {
            if (!entry.Pending || now - entry.SentAt <= lifetimeMs) continue;
            if (entry.CountTimeout) Outcome(true);
            entry = default;
        }
    }

    internal PathQuality Quality(long now)
    {
        lock (slots)
        {
            Expire(now);
            if (samples == 0 || now - lastTiming > 3000) return default;
            return new(rtt, jitter, (double)System.Numerics.BitOperations.PopCount(expired) / outcomes, samples);
        }
    }

    internal void Issue(T value, long now, bool countTimeout = true)
    {
        lock (slots)
        {
            Expire(now);
            slots[cursor] = (value, now, true, countTimeout);
            cursor = (cursor + 1) % slots.Length;
        }
    }

    internal bool Consume(T value, long now, out long elapsed, bool measure = true)
    {
        lock (slots)
        {
            Expire(now);
            foreach (ref var entry in slots.AsSpan())
            {
                if (!entry.Pending || now < entry.SentAt || !matches(entry.Value, value)) continue;
                elapsed = now - entry.SentAt;
                entry = default;
                Outcome(false);
                if (!measure) return true; // piggybacked confirmation includes a scheduling delay
                if (now - lastTiming > 3000) samples = 0;
                rtt = samples == 0 ? elapsed : (3 * rtt + elapsed) / 4;
                jitter = samples == 0 ? 0 : (3 * jitter + Math.Abs(elapsed - previous)) / 4;
                previous = elapsed;
                lastTiming = now;
                samples = Math.Min(samples + 1, 20);
                return true;
            }
        }
        elapsed = -1;
        return false;
    }
}
