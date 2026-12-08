// Deliberately independent of Godot, clocks and network I/O for deterministic tests.
namespace Sts2LanConnect.Scripts;

internal sealed class EasyTierRunRecoveryState(long since)
{
    internal const int HeartbeatSilenceMs = 2500;
    internal const int RecoveredNoticeMs = 2500;
    internal const int GuestTimeoutLimit = 32;
    internal const int GuestTimeoutMinMs = 15000;
    internal const int NativeGuestTimeoutMinMs = 5000;
    internal const int GuestTimeoutMaxMs = 30000;

    internal enum Change { None, Waiting, Recovered }
    private long _lastHeartbeat = since;
    private long _lastGamePacket = -1;
    internal bool Waiting { get; private set; }

    internal void ObserveGamePacket(long now) => _lastGamePacket = Math.Max(_lastGamePacket, now);

    internal (Change Change, long SilenceMs) Sample(long now, long? heartbeat)
    {
        long previous = _lastHeartbeat;
        if (heartbeat is long stamp && stamp > previous && stamp <= now)
            _lastHeartbeat = stamp;

        long silence = now - _lastHeartbeat;
        if (!Waiting && silence >= HeartbeatSilenceMs)
        {
            Waiting = true;
            return (Change.Waiting, silence);
        }

        if (Waiting && _lastHeartbeat > previous && silence < HeartbeatSilenceMs)
        {
            Waiting = false;
            return (Change.Recovered, _lastHeartbeat - previous);
        }

        return (Change.None, silence);
    }

    // A game packet includes any native application message, including a heartbeat.
    // Unlike a validated round trip, it may be evidence of only one-way connectivity.
    internal long GamePacketAge(long now) => _lastGamePacket < 0 ? -1 : now - _lastGamePacket;
}
