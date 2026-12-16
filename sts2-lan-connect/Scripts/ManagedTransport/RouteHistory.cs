namespace ManagedProof;

// One per transport peer. Only game payloads are counted, once before duplication
// (successful queue admission) and once after receive-side deduplication.
internal sealed class RouteHistory
{
    internal sealed record Snapshot(long Up, long Down, long UpRate, long DownRate,
        double?[] Delay, string Current, string Backup, string[] Events,
        long Switches, long Interruptions, long Recoveries, long LastRecoveryMs, long WaitingMs)
    {
        internal string Summary => $"切换 {Switches} 次 · 线路恢复 {Recoveries}/{Interruptions} 次"
            + (WaitingMs >= 0 ? $" · 等待恢复 {WaitingMs / 1000d:F1} 秒"
               : LastRecoveryMs >= 0 ? $" · 上次中断 {LastRecoveryMs} ms" : "");
    }
    private long switches, interruptions, recoveries, lastRecoveryMs = -1, outageAt = -1;
    private readonly double?[] delay = new double?[60];
    private readonly Queue<string> events = new(12);
    private long up, down, lastUp, lastDown, upRate, downRate;
    private long second = -1, lastAt;
    private string current = "等待连接", backup = "无";
    private int previous = -1, reserve = -1;
    private int? awardHops;
    private string[] relayLabels = [];

    internal void SetRelayLabels(string[] labels)
    {
        lock (delay) relayLabels = (string[])labels.Clone();
    }

    private string Label(int index, int direct) => index < 0 ? "无" : index == direct ? "P2P"
        : (uint)index < (uint)relayLabels.Length && !string.IsNullOrWhiteSpace(relayLabels[index])
            ? relayLabels[index] : $"中继 {index + 1}";
    internal void Sent(int size) => Interlocked.Add(ref up, size);
    internal void Received(int size) => Interlocked.Add(ref down, size);

    internal void Record(long now, int primary, int alternate, ReadOnlySpan<PathQuality?> paths, RoutingMode mode)
    {
        int direct = paths.Length - 1;
        lock (delay)
        {
            // One known direct leg, or a confirmed route with at least the two
            // member-to-relay and relay-to-host legs. Hidden hops are not invented.
            awardHops = primary < 0 ? null : primary == direct ? 1 : 2;
            if (previous != primary)
            {
                if (primary < 0) { interruptions++; outageAt = now; }
                else if (previous >= 0) switches++;
                else if (outageAt >= 0)
                {
                    recoveries++;
                    lastRecoveryMs = now - outageAt;
                    outageAt = -1;
                }
                string reason = previous < 0 ? (events.Count == 0 ? "首次连接" : "恢复连接")
                    : previous >= paths.Length || paths[previous] is null ? "原线路不可用"
                    : paths[previous] is { Degraded: true } ? "原线路质量下降"
                    : mode == RoutingMode.PreferDirect && primary == direct ? "优先直连" : "线路评分更优";
                current = Label(primary,direct);
                if (events.Count == 12) events.Dequeue();
                events.Enqueue($"{DateTime.Now:HH:mm:ss}   {Label(previous,direct)} → {current}   {reason}");
                previous = primary;
            }
            if (reserve != alternate) { reserve = alternate; backup = Label(alternate,direct); }
            long tick = now / 1000;
            if (tick <= second) return;
            for (long i = Math.Max(second + 1, tick - 59); i < tick; i++) delay[i % 60] = null;
            delay[tick % 60] = primary >= 0 && paths[primary] is { Samples: > 0 } q ? q.Rtt : null;
            long tx = Interlocked.Read(ref up), rx = Interlocked.Read(ref down);
            if (second >= 0)
            {
                upRate = (tx - lastUp) * 1000 / (now - lastAt);
                downRate = (rx - lastDown) * 1000 / (now - lastAt);
            }
            (second,lastAt,lastUp,lastDown) = (tick,now,tx,rx);
        }
    }

    internal (object Identity,long Bytes,long Switches,int? Hops,long Interruptions) AwardCounters()
    {
        lock (delay) return (this,Interlocked.Read(ref up)+Interlocked.Read(ref down),switches,awardHops,interruptions);
    }

    internal Snapshot Read(long now)
    {
        lock (delay)
        {
            var samples = new double?[60];
            for (int i = 0; i < 60; i++)
            {
                long t = now / 1000 - 59 + i;
                if (t >= 0 && t <= second && t > second - 60) samples[i] = delay[t % 60];
            }
            return new(Interlocked.Read(ref up), Interlocked.Read(ref down), upRate, downRate,
                samples, current, backup, events.Reverse().ToArray(),
                switches, interruptions, recoveries, lastRecoveryMs, outageAt < 0 ? -1 : now - outageAt);
        }
    }
}
