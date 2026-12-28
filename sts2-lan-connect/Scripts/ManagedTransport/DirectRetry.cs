namespace ManagedProof;

// Only the guest starts a handshake. The host waits for a new hello.
internal sealed class DirectRetry
{
    internal int Failures { get; private set; }
    internal static int Divisor(int failures) => failures switch { <2 => 1, <5 => 2, <10 => 4, _ => 8 };
    internal long Due { get; private set; }

    internal void Failed(long now, int jitterMs)
    {
        int seconds = Failures switch { 0 => 10, 1 => 20, 2 => 30, <5 => 45, _ => 60 };
        Failures = Math.Min(Failures + 1, 11);
        // Keep retries staggered even at the upper bound.
        int jitter = Math.Clamp(jitterMs, 0, 1500);
        Due = now + seconds * 1000L + (seconds == 60 ? -jitter : jitter);
    }

    internal void NetworkChanged(long now) => ResetNow(now + 2000);
    internal void ResetNow(long now) { Failures = 0; Due = Math.Min(Due, now); }
    internal void Connected() { Failures = 0; Due = 0; }
}

// Shared by all lanes of one transport. Only optional candidate exploration
// spends this budget. Established paths, primary probes and replies are exempt.
internal sealed class RoomProbeBudget
{
    internal const int PerSecond=2000, Burst=256;
    private long last;
    private double tokens=Burst;
    private readonly object gate=new();

    internal bool Take(long now)
    {
        lock(gate)
        {
            if(now>last)
            {
                tokens=Math.Min(Burst,tokens+(now-last)*(PerSecond/1000.0));
                last=now;
            }
            if(tokens<1)return false;
            tokens--;
            return true;
        }
    }
}
