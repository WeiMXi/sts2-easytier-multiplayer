using System.Text.Json.Serialization;

namespace ManagedProof;

[JsonConverter(typeof(JsonStringEnumConverter<RoutingMode>))]
internal enum RoutingMode { Automatic, Stable, PreferDirect, LowLatency }

// Timings are in ms. Loss is the fraction of completed probes that expired,
// not ENet game packet loss. A verified route without timing is still a fallback.
internal readonly record struct PathQuality(double Rtt, double Jitter, double Loss, int Samples)
{
    internal string Describe() => Samples == 0 ? "延迟未知" :
        $"{Rtt:F0} ms · 抖动 {Jitter:F0} ms · 探测超时 {Loss:P0}";

    internal double Score(RoutingMode mode, bool direct)
    {
        if (direct && mode == RoutingMode.PreferDirect) return -1;
        if (Samples == 0) return 100_000;
        return mode switch
        {
            RoutingMode.Stable => Rtt + 4 * Jitter + 2500 * Loss,
            RoutingMode.LowLatency => Rtt + Jitter + 750 * Loss,
            _ => Rtt + 2 * Jitter + 1500 * Loss
        };
    }
}

// Indexes are local to one peer. The final slot is always the direct lane.
// Only verified paths participate. No hold time applies on loss of the incumbent.
internal sealed class PathSelection
{
    private int current = -1;
    internal readonly RouteHistory History = new();
    private long since;
    // Atomically publish primary and backup indexes so the send loop can use the
    // latest completed decision without scanning every relay on every game frame.
    private long published = -1;
    internal (int Primary, int Backup) Routes
    {
        get
        {
            long pair = Interlocked.Read(ref published);
            return ((int)pair, (int)(pair >> 32));
        }
    }
    internal int Current => Routes.Primary;

    internal int Update(ReadOnlySpan<PathQuality?> paths, RoutingMode mode, long now)
    {
        lock (this)
        {
            bool available = current >= 0 && paths[current].HasValue;
            int best = available ? current : -1;
            double bestScore = available ? paths[current]!.Value.Score(mode, current == paths.Length - 1)
                : double.PositiveInfinity;
            double incumbent = bestScore;
            for (int i = 0; i < paths.Length; i++)
            {
                if (paths[i] is not { } quality) continue;
                bool direct = i == paths.Length - 1;
                bool preferred = direct && mode == RoutingMode.PreferDirect;
                if (available && !preferred && (now - since < 1600 || quality.Samples < 3)) continue;
                double score = quality.Score(mode, direct);
                if (score < bestScore && (!available || preferred || incumbent - score >= 18))
                {
                    bestScore = score;
                    best = i;
                }
            }
            if (best != current)
            {
                since = now;
                current = best;
            }
            int backup = -1;
            double backupScore = double.PositiveInfinity;
            for (int i = 0; i < paths.Length; i++)
            {
                if (i == current || paths[i] is not { } quality) continue;
                double score = quality.Score(mode, i == paths.Length - 1);
                if (score >= backupScore) continue;
                backupScore = score;
                backup = i;
            }
            History.Record(now, current, backup, paths, mode);
            Interlocked.Exchange(ref published, ((long)backup << 32) | (uint)current);
            return current;
        }
    }

    // Re-rank after an enqueue failure or for the redundant copy. Never retry a used lane.
    internal static int TakeBest(Span<PathQuality?> paths, RoutingMode mode)
    {
        int best = -1;
        double score = double.PositiveInfinity;
        for (int i = 0; i < paths.Length; i++)
        {
            if (paths[i] is not { } q) continue;
            double candidate = q.Score(mode, i == paths.Length - 1);
            if (candidate >= score) continue;
            best = i;
            score = candidate;
        }
        if (best >= 0) paths[best] = null;
        return best;
    }
}
