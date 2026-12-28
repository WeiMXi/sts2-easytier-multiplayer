using System.Net;
using Sts2LanConnect.Scripts;

namespace ManagedProof;

// Only compare observations from a single UDP socket and public exit.
// Fit port delta = ordinary allocation step + drift * seconds. No persistent endpoints.
internal sealed class ExitRate
{
    private readonly Queue<(double Gap,int Delta)> points=new();
    private long last;
    internal sbyte Observe(long now,long gapMs,int delta)
    {
        if(now-last>300000 || now<last) points.Clear();
        if(gapMs is >=20 and <=2000 && Math.Abs(delta) is >0 and <=32)
        {
            if(points.Count>0 && Math.Sign(points.Peek().Delta)!=Math.Sign(delta)) points.Clear();
            points.Enqueue((gapMs/1000d,delta));
            if(points.Count>8) points.Dequeue();
            last=now;
        }
        else if(gapMs>0) points.Clear();
        if(points.Count<3) return 0;
        double x=points.Average(p=>p.Gap),y=points.Average(p=>p.Delta);
        double variance=points.Sum(p=>(p.Gap-x)*(p.Gap-x));
        if(variance<0.01) return 0;
        double slope=points.Sum(p=>(p.Gap-x)*(p.Delta-y))/variance;
        if(Math.Abs(slope)>32 || points.Any(p=>Math.Abs(p.Delta-y-slope*(p.Gap-x))>1.5)) return 0;
        return (sbyte)Math.Round(slope);
    }

    internal static IPEndPoint Project(IPEndPoint measured,sbyte rate,long ageMs)
    {
        if(rate==0 || ageMs is <=0 or >3000) return measured;
        int shift=Math.Clamp((int)Math.Round(rate*ageMs/1000d),-16,16);
        int port=measured.Port+shift;
        return port is >=1024 and <=65535 ? new(measured.Address,port) : measured;
    }
}

internal enum DirectPreference { Neutral, Udp, Tcp }

// Aggregate by protocol-independent NAT classes only. Recommendations are
// allowed to nudge the tie break, never to replace current path validation.
internal sealed class DirectLearning
{
    internal static readonly DirectLearning Local=new();
    internal const string FileName="direct-history-v1.txt";
    private const long Lifetime=7*86400;
    private readonly Dictionary<int,(long Time,int Score)> rows=new();
    private bool dirty,loaded;
    private long next;
    internal static int Key(NatMappingKind local,NatMappingKind peer)=>(int)local*5+(int)peer;
    internal DirectPreference Preference(int key,long utc)
    {
        lock(rows)
        {
            if(!rows.TryGetValue(key,out var row) || row.Time>utc || utc-row.Time>=Lifetime)
                return DirectPreference.Neutral;
            return row.Score>=2?DirectPreference.Tcp:row.Score<=-2?DirectPreference.Udp:DirectPreference.Neutral;
        }
    }
    internal void Record(int key,long utc,bool tcp)
    {
        if(key is <0 or >=25) return;
        lock(rows)
        {
            rows.TryGetValue(key,out var old);
            int score=utc>=old.Time && utc-old.Time<Lifetime ? old.Score : 0;
            rows[key]=(utc,Math.Clamp(score+(tcp?1:-1),-5,5));
            dirty=true;
        }
    }
    internal void Tick(long utc,long now,bool force=false)
    {
        if(!force && now<next)return;
        next=now+30000;
        try
        {
            if(!loaded)
            {
                string data=WorkshopStorage.Read(FileName,2048)??"";
                lock(rows)
                {
                    foreach(var line in data.Split('\n'))
                    {
                        string[] fields=line.Trim().Split(' ');
                        if(fields.Length==3 && int.TryParse(fields[0],out int key) && key is >=0 and <25 &&
                            long.TryParse(fields[1],out var time) && time>0 && time<=utc && utc-time<Lifetime &&
                            int.TryParse(fields[2],out var score) && score is >=-5 and <=5)
                            rows.TryAdd(key,(time,score));
                    }
                    loaded=true;
                }
            }
            string snapshot;
            lock(rows)
            {
                if(!dirty)return;
                snapshot=string.Join("\n",rows.Where(p=>utc-p.Value.Time<Lifetime)
                    .Select(p=>FormattableString.Invariant($"{p.Key} {p.Value.Time} {p.Value.Score}")));
                dirty=false;
            }
            WorkshopStorage.Data.WriteText(FileName,snapshot);
        }
        catch(Exception) { lock(rows) { if(loaded)dirty=true; } }
    }
}
