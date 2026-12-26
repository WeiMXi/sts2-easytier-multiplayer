// Deliberately independent of Godot, clocks and network I/O for deterministic tests.
namespace Sts2LanConnect.Scripts;

internal sealed class EasyTierRunRecoveryState(long since)
{
    internal const int HeartbeatSilenceMs = 2500;
    internal const int RecoveredNoticeMs = 2500;
    internal const int GuestTimeoutLimit = 32;
    // ENet backs reliable packets off exponentially. In a 32 s outage a retry
    // just before the route recovers can delay the next attempt past 65 s.
    internal const int GuestTimeoutMinMs = 80_000;
    internal const int NativeGuestTimeoutMinMs = 5000;
    internal const int GuestTimeoutMaxMs = 95_000;
    internal const int NativeHostTimeoutLimit = 24;
    internal const int NativeHostTimeoutMs = 20_000;
    internal const int NativeGuestTimeoutMaxMs = 30_000;

    internal enum Change { None, Waiting, Recovered }
    private long _lastHeartbeat = since;
    private long _lastGamePacket = -1;
    internal enum Phase { Healthy, Waiting }
    internal Phase Current { get; private set; }
    internal bool Waiting => Current == Phase.Waiting;

    internal void ObserveGamePacket(long now) => _lastGamePacket = Math.Max(_lastGamePacket, now);

    internal (Change Change, long SilenceMs) Sample(long now, long? heartbeat)
    {
        long previous = _lastHeartbeat;
        if (heartbeat is long stamp && stamp > previous && stamp <= now)
            _lastHeartbeat = stamp;

        long silence = now - _lastHeartbeat;
        if (!Waiting && silence >= HeartbeatSilenceMs)
        {
            Current = Phase.Waiting;
            return (Change.Waiting, silence);
        }

        if (Waiting && _lastHeartbeat > previous && silence < HeartbeatSilenceMs)
        {
            Current = Phase.Healthy;
            return (Change.Recovered, _lastHeartbeat - previous);
        }

        return (Change.None, silence);
    }

    // A game packet includes any native application message, including a heartbeat.
    // Unlike a validated round trip, it may be evidence of only one-way connectivity.
    internal long GamePacketAge(long now) => _lastGamePacket < 0 ? -1 : now - _lastGamePacket;
}

// This is a UI/check cadence only. The monitor handles the once-per-recovery ping.
internal sealed class EasyTierGuestRecoveryWait
{
    internal const long CheckIntervalMs = 1_000;
    internal const long CancelDelayMs = 5_000;
    internal const long TerminalNoticeMs = 12_000;
    private long _checkAt;
    private long? _waitingSince;

    internal bool ShouldCheck(long now)
    {
        if (now < _checkAt) return false;
        _checkAt = now + CheckIntervalMs; // never run catch-up checks after a long frame
        return true;
    }

    internal void SetWaiting(bool waiting, long now)
    {
        if (waiting) _waitingSince ??= now;
        else _waitingSince = null;
    }

    internal long? ElapsedSeconds(long now) => _waitingSince is long since ? (now - since) / 1000 : null;
    internal long? SecondsUntilCancel(long now) =>
        _waitingSince is long since ? Math.Max(0, (since + CancelDelayMs - now + 999) / 1000) : null;

    internal bool CanCancel(long now, long? lastHeartbeat) =>
        SecondsUntilCancel(now) == 0 &&
        (lastHeartbeat is not long last || last > now || now - last >= EasyTierRunRecoveryState.HeartbeatSilenceMs);

    internal void Clear()
    {
        _checkAt = 0;
        _waitingSince = null;
    }
}
