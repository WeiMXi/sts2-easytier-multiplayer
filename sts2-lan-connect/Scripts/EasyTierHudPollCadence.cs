namespace Sts2LanConnect.Scripts;

// Restrict expensive, periodic UI snapshots. Local navigation can still repaint
// from the current snapshot; connection diagnostics have separate clocks.
internal sealed class EasyTierHudPollCadence
{
    internal const long RefreshMs = 4_000;
    internal const double RefreshSeconds = RefreshMs / 1000.0;
    private double _remaining;

    internal void Reset() => _remaining = 0;

    internal void Advance(double delta) => _remaining = Math.Max(0, _remaining - delta);

    internal bool TryTake(bool expanded, bool pending)
    {
        if (!expanded || pending || _remaining > 0) return false;
        _remaining = RefreshSeconds;
        return true;
    }
}
