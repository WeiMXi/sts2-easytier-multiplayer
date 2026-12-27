using System.Diagnostics;

namespace Sts2LanConnect.Scripts;

// Main thread only. Accumulate the work between successive monitor callbacks,
// including the HUD child. No text formatting or logging on normal frames.
internal static class RuntimeTimings
{
    private static long total, longest, nextSlow;
    private static string phase = "none";
    private static int collections = GC.CollectionCount(0);

    internal static long Mark(string name, long started)
    {
        long now = Stopwatch.GetTimestamp();
        long elapsed = now - started;
        total += elapsed;
        if (elapsed > longest) { longest = elapsed; phase = name; }
        return now;
    }

    internal static void FinishFrame(long now, double gapMs, bool reportGap, bool network, bool chat)
    {
        int current = GC.CollectionCount(0);
        if (reportGap || (total >= Stopwatch.Frequency * 12 / 1000 && now >= nextSlow))
        {
            nextSlow = now + Stopwatch.Frequency * 3;
            EasyTierDiagnostics.FrameCost(reportGap, (int)Math.Min(gapMs, 60_000), network, chat,
                (long)Stopwatch.GetElapsedTime(0, total).TotalMicroseconds, phase,
                (long)Stopwatch.GetElapsedTime(0, longest).TotalMicroseconds, current - collections);
        }
        collections = current;
        total = longest = 0;
        phase = "none";
    }
}
