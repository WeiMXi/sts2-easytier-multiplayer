namespace ManagedProof;

// Only the guest starts a handshake. The host waits for a new hello.
internal sealed class DirectRetry
{
    private int failures;
    internal long Due { get; private set; }

    internal void Failed(long now, int jitterMs)
    {
        int seconds = failures switch { 0 => 15, 1 => 30, 2 => 60, 3 => 120, _ => 300 };
        failures = Math.Min(failures + 1, 4);
        Due = now + seconds * 1000L + jitterMs;
    }

    internal void NetworkChanged(long now) => Due = Math.Min(Due, now + 2000);
    internal void Connected() { failures = 0; Due = 0; }
}
