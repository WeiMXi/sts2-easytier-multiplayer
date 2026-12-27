using System.Text.Json.Serialization;

namespace ManagedProof;

[JsonConverter(typeof(JsonStringEnumConverter<RoutingMode>))]
internal enum RoutingMode { Automatic, Stable, PreferDirect, LowLatency }

[JsonConverter(typeof(JsonStringEnumConverter<PacketPolicy>))]
internal enum PacketPolicy
{
    Single = 1, DualPath = 2, Stable = 5, Smart = 6, Extreme = 7,
    Stable150 = 16, Stable175, Stable200, Stable225, Stable250, Stable275, Stable300,
    Dual120, Economy120
}

// Timings are in ms. Loss is the fraction of completed probes that expired,
// not ENet game packet loss. A verified route without timing is still a fallback.
internal readonly record struct PathQuality(double Rtt, double Jitter, double Loss, int Samples)
{
    internal string Describe() => Samples == 0 ? "延迟未知" :
        $"{Rtt:F0} ms · 抖动 {Jitter:F0} ms · 探测超时 {Loss:P0}";

    // Completed probes only. One late echo cannot disqualify a new lane.
    internal bool Degraded => Samples >= 4 && (Loss >= .25 || Rtt >= 650 || Jitter >= 250);

    internal double Score(RoutingMode mode, bool direct)
    {
        if (Samples == 0) return 100_000;
        if (direct && mode == RoutingMode.PreferDirect && !Degraded) return -1;
        double score = mode switch
        {
            RoutingMode.Stable => Rtt + 4 * Jitter + 2500 * Loss,
            RoutingMode.LowLatency => Rtt + Jitter + 750 * Loss,
            _ => Rtt + 2 * Jitter + 1500 * Loss
        };
        if (Degraded) return score + 10_000;
        if (direct && mode == RoutingMode.Automatic && Loss < 0.05)
            score -= 15;
        return score;
    }
}

// Indexes are local to one peer. The final slot is always the direct lane.
// Only verified paths participate. No hold time applies on loss of the incumbent.
internal sealed class PathSelection
{
    private int current = -1;
    internal readonly RouteHistory History = new();
    private long since, challengerAt;
    private long directChallengerAt = -1;
    private int challenger = -1;
    private const long HealthyHoldMs = 10_000, RequiredLeadMs = 6_000, DirectUpgradeLeadMs = 2_500;
    private int failed = -1;
    private long recoverAfter;
    private long avoidDirectUntil;
    private bool directWasDegraded;
    // Pack three signed 16-bit lane indices so senders get one consistent snapshot.
    private long published = -1;
    internal (int Primary,int Backup) Routes => CurrentPair();
    private (int,int) CurrentPair()
    {
        var r=Plan;
        return (r.Primary,r.Backup);
    }
    internal (int Primary,int Backup,int Reserve) Plan
    {
        get
        {
            long pair = Interlocked.Read(ref published);
            return ((short)pair, (short)(pair >> 16), (short)(pair >> 32));
        }
    }
    internal int Current => Routes.Primary;

    internal int Update(ReadOnlySpan<PathQuality?> paths, RoutingMode mode, long now, ReadOnlySpan<int> bias = default, int shared = -1)
    {
        lock (this)
        {
            bool available = current >= 0 && current < paths.Length && paths[current].HasValue;
            // Revalidate a failed lane before preferring it again. Last-path
            // restoration must remain immediate, even during this hold.
            if (!available && current>=0)
            {
                failed=current;
                recoverAfter=now+8000;
            }
            bool degraded = available && paths[current]!.Value.Degraded;
            bool staleIncumbent = available && paths[current]!.Value.Samples == 0;
            bool unhealthy = degraded || staleIncumbent;
            if (mode == RoutingMode.PreferDirect && paths.Length > 0)
            {
                if (paths[^1] is { Degraded: true })
                {
                    directWasDegraded = true;
                    avoidDirectUntil = now + 4000;
                }
                else if (directWasDegraded && paths[^1] is { Degraded: false } recovered &&
                    now >= avoidDirectUntil && recovered.Samples >= 3)
                    directWasDegraded = false;
            }
            // A failed relay must not promote a cooling direct path over a healthy spare.
            bool healthyRelay = false;
            if (directWasDegraded && mode == RoutingMode.PreferDirect)
                for (int i = 0; i < paths.Length - 1; i++)
                    if (paths[i] is { Samples: >= 3, Degraded: false }) { healthyRelay = true; break; }
            int best = available ? current : -1;
            double bestScore = available ? paths[current]!.Value.Score(mode, current == paths.Length - 1) + (bias.IsEmpty ? 0 : bias[current])
                : double.PositiveInfinity;
            double incumbent = bestScore;
            bool priorChallengerValid = false;
            bool directQualifies = false;
            for (int i = 0; i < paths.Length; i++)
            {
                if (paths[i] is not { } quality) continue;
                if (available && !unhealthy && i==failed && now<recoverAfter) continue;
                bool direct = i == paths.Length - 1;
                bool preferred = direct && mode == RoutingMode.PreferDirect && !directWasDegraded;
                if (i != current && direct && directWasDegraded && mode == RoutingMode.PreferDirect &&
                    (healthyRelay || (available && !unhealthy)))
                    continue;
                if (available && i != current && (quality.Samples < 3 || degraded && quality.Degraded && !preferred)) continue;
                double score = quality.Score(mode, direct) + (bias.IsEmpty ? 0 : bias[i]);
                double minGain = direct && current != paths.Length - 1 && !quality.Degraded && quality.Loss < 0.05 ? 5 : 18;
                bool qualifies = !available || unhealthy || preferred || incumbent - score >= minGain;
                if (available && i == challenger && i != current && !quality.Degraded && score < incumbent && qualifies)
                    priorChallengerValid = true;
                if (available && direct && i != current && !quality.Degraded && quality.Loss < 0.05 && score < incumbent && qualifies)
                    directQualifies = true;
                if (score < bestScore && qualifies)
                {
                    bestScore = score;
                    best = i;
                }
            }
            if (best == current || !available || unhealthy)
            {
                challenger = -1;
                directChallengerAt = -1;
            }
            else
            {
                if (challenger != best)
                {
                    if (!priorChallengerValid)
                        challengerAt = now;
                    challenger = best;
                }
                if (!directQualifies)
                    directChallengerAt = -1;
                else if (directChallengerAt < 0)
                    directChallengerAt = now;

                bool directUpgrade = best == paths.Length - 1 && current != paths.Length - 1 &&
                    paths[best] is { Samples: >= 4, Degraded: false, Loss: < 0.05 };
                if (directUpgrade && directChallengerAt >= 0 && now - directChallengerAt >= DirectUpgradeLeadMs)
                {
                    challenger = -1;
                    directChallengerAt = -1;
                }
                else if (now - since < HealthyHoldMs || now - challengerAt < RequiredLeadMs)
                    best = current;
                else
                {
                    challenger = -1;
                    directChallengerAt = -1;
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
                double score = quality.Score(mode, i == paths.Length - 1) + (bias.IsEmpty ? 0 : bias[i]);
                if (score >= backupScore) continue;
                backupScore = score;
                backup = i;
            }
            // A room recommendation only breaks close relay backup choices. Never
            // promote a stale path, displace direct, or change primary selection.
            if (shared >= 0 && shared < paths.Length-1 && shared != current &&
                backup >= 0 && backup != paths.Length-1 &&
                paths[shared] is { Samples: >=3, Degraded:false } common &&
                common.Score(mode,false)+(bias.IsEmpty ? 0 : bias[shared]) <= backupScore+20)
                backup=shared;
            History.Record(now, current, backup, paths, mode);
            int reserve=-1;
            double reserveScore=double.PositiveInfinity;
            for(int i=0;i<paths.Length;i++)
            {
                if(i==current || i==backup || paths[i] is not {} q || q.Degraded) continue;
                double score=q.Score(mode,i==paths.Length-1) + (bias.IsEmpty ? 0 : bias[i]);
                if(score>=reserveScore) continue;
                reserve=i;
                reserveScore=score;
            }
            Interlocked.Exchange(ref published, ((long)reserve<<32) | ((long)(ushort)backup<<16) | (ushort)current);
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
