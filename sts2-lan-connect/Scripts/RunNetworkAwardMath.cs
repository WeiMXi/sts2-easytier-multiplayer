using System.Globalization;

namespace Sts2LanConnect.Scripts;

internal enum RunNetworkAward : byte
{
    Fastest, Slowest, MostLoss, LeastLoss, MostSwitches, MostDisconnects,
    PerfectAttendance, MostTraffic, LeastTraffic, FewestHops, MostHops, NoSwitches, DisconnectRecord
}
internal readonly record struct RunNetworkAwardResult(RunNetworkAward Award, ulong PlayerId, string Value, string Name);
internal readonly record struct RunNetworkAwardRow(ulong Id, uint Delay, uint Loss, uint Switches, uint Disconnects, ulong Bytes, uint Hops)
{
    internal const uint Missing = uint.MaxValue;
    internal const ulong BytesMissing = ulong.MaxValue;
}

internal sealed class RunNetworkAwardCounter
{
    private const int MaxDelayMs = 60_000;
    private const int SamplesPerBucket = 512;
    private readonly SortedDictionary<int,int> _delay = new();
    private int _resolution = 1;
    private long _loss, _hops;
    private int _delayCount, _lossCount, _hopsCount, _trafficCount, _switchCount;
    private uint _switches, _disconnects;
    private ulong _bytes;
    private bool _attendanceEligible;
    private bool _pathContinuity = true;
    private object? _hist;
    private long _lastBytes, _lastSwitches, _lastInterruptions;

    internal RunNetworkAwardCounter(bool attendanceEligible) => _attendanceEligible = attendanceEligible;

    internal void Sample(double? delay, double? loss)
    {
        if (delay is double rtt && double.IsFinite(rtt) && rtt > 0 && rtt < MaxDelayMs && _delayCount < int.MaxValue)
        {
            int hundredths = (int)Math.Round(rtt * 100);
            int bin = hundredths / _resolution * _resolution;
            _delay[bin] = _delay.GetValueOrDefault(bin) + 1;
            _delayCount++;
            // Unusual multi-day runs cannot grow the map without bound. Merge
            // neighboring buckets only when necessary, preserving their mass.
            if (_delay.Count > SamplesPerBucket * 8)
            {
                var before = _delay.ToArray();
                _delay.Clear();
                _resolution *= 2;
                foreach (var pair in before)
                {
                    int target = pair.Key / _resolution * _resolution;
                    _delay[target] = _delay.GetValueOrDefault(target) + pair.Value;
                }
            }
        }
        if (loss is double drop && double.IsFinite(drop) && drop is >= 0 and <= 1 && _lossCount < int.MaxValue)
        {
            _loss += (long)Math.Round(drop * 10000);
            _lossCount++;
        }
    }

    internal void Path(object generation, long bytes, long switches, int? hops, long interruptions = 0)
    {
        if (hops is >= 1 and <= 2 && _hopsCount < int.MaxValue) { _hops += hops.Value; _hopsCount++; }
        // A fresh transport's counters are a new baseline, not a drop or pre-run traffic.
        if (_hist is not null && (!ReferenceEquals(generation, _hist) || switches < _lastSwitches || interruptions != _lastInterruptions))
            MissedPath();
        if (ReferenceEquals(generation, _hist))
        {
            if (bytes >= _lastBytes) { _bytes += (ulong)(bytes - _lastBytes); _trafficCount++; }
            if (switches >= _lastSwitches)
            {
                _switches = (uint)Math.Min(uint.MaxValue - 1L, _switches + switches - _lastSwitches);
                _switchCount++;
            }
        }
        _hist = generation; _lastBytes = bytes; _lastSwitches = switches; _lastInterruptions = interruptions;
    }

    internal void MissedPath() => _pathContinuity = false;

    internal void Left(bool genuineDisconnect)
    {
        MissedPath();
        if (genuineDisconnect && _disconnects < uint.MaxValue-1) _disconnects++;
        else if (!genuineDisconnect) _attendanceEligible = false;
    }

    internal RunNetworkAwardRow Result(ulong id, bool stillPresent)
    {
        uint Average(long sum, int count, double factor = 1) => count < 3 ? RunNetworkAwardRow.Missing
            : (uint)Math.Round(sum * factor / count);
        return new(id,
            _delayCount < 3 ? RunNetworkAwardRow.Missing : (uint)Math.Round(TrimmedMean(_delay, _delayCount)),
            Average(_loss, _lossCount),
            _switchCount == 0 || _switches == 0 && (!_pathContinuity || !_attendanceEligible || !stillPresent)
                ? RunNetworkAwardRow.Missing : _switches,
            _disconnects == 0 && (!_attendanceEligible || !stillPresent || _delayCount < 3) ? RunNetworkAwardRow.Missing : _disconnects,
            _trafficCount == 0 ? RunNetworkAwardRow.BytesMissing : _bytes,
            Average(_hops, _hopsCount, 100));
    }

    // Fractional sample mass at both 2.5% boundaries: even fewer than 40 samples
    // genuinely discard 5% instead of silently truncating each tail to zero.
    internal static double TrimmedMean(SortedDictionary<int,int> histogram, int count)
    {
        if (count == 0) return double.NaN;
        long begin = count, end = count * 39L, cumulative = 0, total = 0;
        foreach (var (value, occurrences) in histogram)
        {
            long next = cumulative + occurrences*40L;
            long weight = Math.Max(0,Math.Min(next,end)-Math.Max(cumulative,begin));
            total += weight * value;
            cumulative = next;
            if (cumulative >= end) break;
        }
        return total / (double)(end-begin);
    }
}

internal static class RunNetworkAwardRanking
{
    internal static RunNetworkAwardResult[] Rank(RunNetworkAwardRow[] rows, Func<ulong,string> name)
    {
        var awards = new List<RunNetworkAwardResult>();
        void Add(RunNetworkAward award, ulong id, string value) => awards.Add(new(award,id,value,name(id)));
        void Range(RunNetworkAward? low, RunNetworkAward? high, Func<RunNetworkAwardRow, ulong> pick,
            Func<ulong,string> format, ulong missing = uint.MaxValue, bool requirePositive = false)
        {
            var items = rows.Select(row => (row.Id, Value:pick(row))).Where(x=>x.Value != missing).ToArray();
            if (items.Length < 2) return;
            ulong min = items.Min(x=>x.Value), max = items.Max(x=>x.Value);
            if (requirePositive ? max == 0 : min == max) return;
            foreach (var item in items)
            {
                if (low is { } a && item.Value == min) Add(a,item.Id,format(min));
                if (high is { } b && item.Value == max) Add(b,item.Id,format(max));
            }
        }
        string Num(double n) => n.ToString("0.##", CultureInfo.InvariantCulture);
        Range(RunNetworkAward.Fastest,RunNetworkAward.Slowest,r=>r.Delay,n=>Num(n/100d)+" ms");
        Range(RunNetworkAward.LeastLoss,RunNetworkAward.MostLoss,r=>r.Loss,n=>Num(n/100d)+"%");
        Range(null,RunNetworkAward.MostSwitches,r=>r.Switches,n=>$"{n} 次",requirePositive:true);
        foreach (var r in rows.Where(r => r.Switches == 0))
            Add(RunNetworkAward.NoSwitches, r.Id, "0 次");
        // The host is not a row. Even a single returning guest has a meaningful
        // count. Keep the title for the joint leaders and show everyone else their own total.
        var disconnected = rows.Where(r=>r.Disconnects is >0 and <RunNetworkAwardRow.Missing).ToArray();
        if (disconnected.Length > 0)
        {
            uint max = disconnected.Max(r=>r.Disconnects);
            foreach (var r in disconnected)
                Add(r.Disconnects == max ? RunNetworkAward.MostDisconnects : RunNetworkAward.DisconnectRecord,
                    r.Id,$"{r.Disconnects} 次");
        }
        foreach (var r in rows.Where(r=>r.Disconnects == 0)) Add(RunNetworkAward.PerfectAttendance,r.Id,"0 次");
        Range(RunNetworkAward.LeastTraffic,RunNetworkAward.MostTraffic,r=>r.Bytes,n=>EasyTierHudPeer.FormatBytes(n),ulong.MaxValue);
        Range(RunNetworkAward.FewestHops,RunNetworkAward.MostHops,r=>r.Hops,n=>Num(n/100d)+" 已知跳");
        return awards.OrderBy(x=>x.Award).ThenBy(x=>x.PlayerId).ToArray();
    }
}
