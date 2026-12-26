using System.Security.Cryptography;
using System.Text;
using Sts2LanConnect.Scripts;

namespace ManagedProof;

// Main thread owns storage. Network workers only contribute small, bounded samples.
internal sealed class RelayLearning
{
    internal const string FileName = "relay-health-v1.txt";
    private const int Limit = 128;
    private const long Week = 7 * 86400;
    private readonly record struct Entry(long At, int Risk, int Rtt);
    private readonly Dictionary<string, Entry> entries = new();
    private bool loaded, dirty;
    private long nextSave, nextLoad;
    internal static readonly RelayLearning Local = new();

    internal static string Key(Uri uri) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes("health-v1/" + uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped))).AsSpan(0,12));

    internal int Prior(string key, long utc)
    {
        lock (entries)
        {
            if (!entries.TryGetValue(key, out var e) || utc < e.At || utc-e.At >= Week) return 0;
            return (int)(Math.Min(40, e.Risk + Math.Min(10,e.Rtt/40)) * (Week-(utc-e.At))/Week);
        }
    }

    internal void Record(string key, long utc, bool failure, int rtt)
    {
        lock (entries)
        {
            if (!entries.TryGetValue(key, out var old) && entries.Count >= Limit)
                entries.Remove(entries.MinBy(p => p.Value.At).Key);
            if (utc < old.At || utc-old.At >= Week) old=default;
            int risk = failure ? Math.Min(40,old.Risk+10) : old.Risk*3/4;
            int timing = rtt is <=0 or >5000 ? old.Rtt : old.Rtt == 0 ? rtt : (3*old.Rtt+rtt)/4;
            entries[key]=new(utc,risk,timing);
            dirty=true;
        }
    }

    internal void Tick(long utc, long now, bool force=false)
    {
        try
        {
            if (!loaded)
            {
                if(now<nextLoad)return;
                nextLoad=now+30000;
                var text=WorkshopStorage.Read(FileName,8192) ?? "";
                lock (entries)
                {
                    foreach (var line in text.Split('\n'))
                    {
                        if (entries.Count>=Limit) break;
                        var f=line.Trim().Split(' ');
                        if (f.Length==4 && f[0].Length==24 && f[0].All(Uri.IsHexDigit) &&
                            long.TryParse(f[1],out long at) && at>0 && at<=utc && utc-at<Week &&
                            int.TryParse(f[2],out int risk) && risk is >=0 and <=40 &&
                            int.TryParse(f[3],out int rtt) && rtt is >=0 and <=5000)
                            entries.TryAdd(f[0],new(at,risk,rtt));
                    }
                    loaded=true;
                }
            }
            if (!force && now<nextSave) return;
            string snapshot;
            lock (entries)
            {
                if (!dirty) return;
                snapshot=string.Join("\n",entries.Where(p=>utc-p.Value.At<Week)
                    .Select(p=>FormattableString.Invariant($"{p.Key} {p.Value.At} {p.Value.Risk} {p.Value.Rtt}")));
                dirty=false;
            }
            nextSave=now+30000;
            WorkshopStorage.Data.WriteText(FileName,snapshot);
        }
        catch (Exception)
        {
            lock (entries) { if (loaded) dirty=true; }
        }
    }
}

internal enum ProbeTier { Startup, Hot, Warm, Cold, Sweep, Recovery }

internal sealed class ProbeSchedule
{
    private long first=-1;
    internal ProbeTier Tier { get; private set; }
    internal bool Due(long now, int tick, int index, bool valid, bool protectedPair,
        bool hot, bool warm, bool busy)
    {
        if (first<0) first=now;
        int phase=(tick+index*7)%60;
        Tier = now-first<4000 ? ProbeTier.Startup :
            !protectedPair ? ProbeTier.Recovery :
            hot ? ProbeTier.Hot : warm ? ProbeTier.Warm :
            phase<6 ? ProbeTier.Sweep : ProbeTier.Cold;
        if (hot || !protectedPair) return true;
        if (busy) return false;
        return Tier switch
        {
            ProbeTier.Cold => phase%(valid ? 3 : 6)==0,
            ProbeTier.Warm => !valid || (phase&1)==0,
            _ => true
        };
    }
}
