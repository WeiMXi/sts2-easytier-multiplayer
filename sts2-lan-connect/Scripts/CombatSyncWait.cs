namespace Sts2LanConnect.Scripts;

// Tied to one native combat barrier. Heartbeats can remain healthy while a
// different player is still loading or the host has yet to publish the RNG.
internal sealed class CombatSyncWait(Task barrier, long started, bool recoveryGrace)
{
    internal const long ShowAfterMs = 2_500;
    private const long ConfirmMs = 6_000;
    private long _changedAt;
    private long _confirmUntil;
    private ulong? _armed;
    private ulong[] _players = [];

    internal Task Barrier => barrier;
    internal ulong[] Missing { get; private set; } = [];
    internal int Total => _players.Length;
    internal long Elapsed(long now) => Math.Max(0, now - started);
    internal bool Visible(long now) => !barrier.IsCompleted && Elapsed(now) >= ShowAfterMs;

    internal bool Observe(long now, IEnumerable<ulong> players, Func<ulong, bool> received)
    {
        var roster = players.Distinct().Order().ToArray();
        var missing = roster.Where(id => !received(id)).ToArray();
        if (_players.SequenceEqual(roster) && Missing.SequenceEqual(missing)) return false;
        _players = roster;
        Missing = missing;
        _changedAt = now;
        _armed = null;
        return true;
    }

    // Only offer a manual disconnect for a single, identified peer. A client
    // may leave its own connection but cannot select or evict another player.
    internal ulong? Target(long now, ulong local, bool host)
    {
        // The host must allow the full recovery window after the latest
        // progress. A guest can still choose to leave on the original timer.
        long delay = host && recoveryGrace ? EasyTierRunRecoveryState.GuestTimeoutMaxMs
            : EasyTierRunRecoveryState.NativeGuestTimeoutMaxMs;
        if (!Visible(now) || now - _changedAt < delay ||
            !_players.Contains(local) || Missing.Contains(local)) return null;
        if (!host) return local;
        return Missing.Length == 1 ? Missing[0] : null;
    }

    internal void CancelConfirmation() => _armed = null;

    internal bool Confirming(long now, ulong id) => !barrier.IsCompleted && _armed == id && now < _confirmUntil;

    internal bool Confirm(long now, ulong local, bool host, ulong expected)
    {
        if (Target(now, local, host) != expected) return false;
        if (Confirming(now, expected))
        {
            _armed = null;
            return true;
        }
        _armed = expected;
        _confirmUntil = now + ConfirmMs;
        return false;
    }
}
