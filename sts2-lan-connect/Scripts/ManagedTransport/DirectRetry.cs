namespace ManagedProof;

// Count completed silent attempts only. Keep periodic full attempts even on
// difficult NATs and preserve authenticated replies and established paths.
internal sealed class DirectBudget
{
    private int silent;
    private int lastFull;
    private bool predictable;

    // Use both advertised classifications so host and guest can recognize the
    // same opportunity without a new control message. Never stack boosts.
    internal int Begin(NatMappingKind local, NatMappingKind peer)
    {
        bool favorable = local is NatMappingKind.Cone or NatMappingKind.SymmetricLinear ||
                         peer is NatMappingKind.Cone or NatMappingKind.SymmetricLinear;
        bool improved = favorable && !predictable;
        predictable = favorable;
        int gap = silent - lastFull;
        if (silent < 2 || gap >= 4 || (improved && gap >= 2))
        {
            lastFull = silent;
            return 1;
        }
        return favorable || silent < 5 ? 2 : 4;
    }

    internal void Complete(bool answered)
    {
        if (answered) { silent = lastFull = 0; predictable = false; }
        else silent++;
    }
}

// Only the guest starts a handshake. The host waits for a new hello.
internal sealed class DirectRetry
{
    internal int Failures { get; private set; }
    internal static int Divisor(int failures) => failures switch { <2 => 1, <5 => 2, <10 => 4, _ => 8 };
    internal long Due { get; private set; }

    internal void Failed(long now, int jitterMs, long elapsedMs=0)
    {
        int seconds = Failures switch { 0 => 10, 1 => 20, 2 => 30, <5 => 45, _ => 60 };
        Failures = Math.Min(Failures + 1, 11);
        // Keep retries staggered even at the upper bound.
        int jitter = Math.Clamp(jitterMs, 0, 1500);
        if(elapsedMs>0)
        {
            // A verified exchange already spent time discovering and probing.
            int target=Failures switch { 1=>10, 2=>15, 3=>25, _=>40 };
            Due=now+Math.Max(10000,target*1000L-Math.Min(elapsedMs,25000))+jitter;
            return;
        }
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

// Each target has one game-thread writer and concurrent transport readers.
internal sealed class DirectPressure
{
    private long? previous;
    private long until = long.MinValue;

    internal void Observe(long now, bool high)
    {
        if (high && previous is long last && now - last is >= 0 and <= 5000)
            Hold(now);
        previous = high ? now : null;
    }

    internal void Hold(long now) => System.Threading.Interlocked.Exchange(ref until, now + 10000);
    internal bool Active(long now) => now < System.Threading.Interlocked.Read(ref until);
}
