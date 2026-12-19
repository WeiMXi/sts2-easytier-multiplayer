namespace ManagedProof;

// Only the guest starts a handshake. The host waits for a new hello.
internal sealed class DirectRetry
{
    private int failures;
    internal long Due { get; private set; }

    internal void Failed(long now, int jitterMs)
    {
        int seconds = failures switch { 0 => 10, 1 => 20, 2 => 40, _ => 60 };
        failures = Math.Min(failures + 1, 3);
        Due = now + seconds * 1000L + jitterMs;
    }

    internal void NetworkChanged(long now) => Due = Math.Min(Due, now + 2000);
    internal void ResetNow(long now) { failures = 0; Due = Math.Min(Due, now); }
    internal void Connected() { failures = 0; Due = 0; }
}
