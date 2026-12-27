namespace Sts2LanConnect.Scripts;

// Keep each group at four ticks per second. After a stall run each at most
// once, then resume the original phase rather than replaying missed ticks.
internal sealed class RuntimeCadence
{
    private const double Period = 0.25;
    private double lifecycle, routes = Period / 3, ui = 2 * Period / 3;

    internal (bool Lifecycle, bool Routes, bool Ui) Advance(double delta) =>
        (Due(ref lifecycle, delta), Due(ref routes, delta), Due(ref ui, delta));

    private static bool Due(ref double remaining, double delta)
    {
        remaining -= delta;
        if (remaining > 1e-9) return false;
        remaining = Period + remaining % Period;
        // A multiple of Period may round just below the boundary.
        if (remaining <= 1e-9) remaining = Period;
        return true;
    }
}
