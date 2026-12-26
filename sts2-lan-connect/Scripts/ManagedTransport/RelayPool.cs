using Sts2LanConnect.Scripts;
using Endpoint = ManagedProof.RelayDiscovery.Endpoint;

namespace ManagedProof;

// Short-lived probes finish before the room opens any persistent relay links.
// The published lane keys stay immutable for the lifetime of the room.
internal static class RelayPool
{
    private const int Limit = EasyTierPeerCatalog.AutoLimit;
    private sealed class Candidate(Endpoint endpoint,int order,HashSet<string> custom,long utc)
    {
        internal readonly Endpoint Endpoint=endpoint;
        internal readonly int Index=order;
        internal readonly bool Custom=custom.Contains(EasyTierPeerCatalog.Key((endpoint.Source??endpoint.Uri).AbsoluteUri));
        internal readonly bool Bootstrap=EasyTierPeerCatalog.Bootstrap.Contains(EasyTierPeerCatalog.Key(endpoint.Uri.AbsoluteUri));
        internal readonly int History=RelayLearning.Local.Prior(RelayLearning.Key(endpoint.Uri),utc);
        internal long? Rtt;
        internal bool Tried;
        internal long Score => (Rtt is long ms ? Math.Clamp(ms,0,5000) : Tried ? 20000 : 10000) + History;
    }

    internal static string[] Sources(EasyTierPeerSelection settings, string[] roomKeys, Func<Uri,string> key)
    {
        if(roomKeys.Length==0 || !settings.AutoManage)return settings.Enabled;
        var remaining=roomKeys.ToHashSet(StringComparer.Ordinal);
        var direct=new List<string>();
        foreach(string source in settings.Enabled)
        {
            var uri=new Uri(source);
            if(!RelayDiscovery.Direct(uri,true))continue;
            if(remaining.Remove(key(uri)))direct.Add(source);
        }
        // No DNS/HTTPS discovery is needed if all advertised lanes are local entries.
        return remaining.Count==0 ? direct.ToArray() : settings.Enabled;
    }

    internal static async Task<Endpoint[]> Pick(Endpoint[] input,EasyTierPeerSelection settings,
        bool existing,CancellationToken ct,Action<string> report,
        Func<Endpoint,CancellationToken,Task<long>>? probe=null)
    {
        ct.ThrowIfCancellationRequested();
        if (!settings.AutoManage || input.Length<=Limit) return input;
        long utc=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var custom=settings.Custom.Select(EasyTierPeerCatalog.Key).ToHashSet(StringComparer.Ordinal);
        var pool=input.Select((e,i)=>new Candidate(e,i,custom,utc)).ToArray();
        // A discovery source can expand to many endpoints. Give each source a
        // first turn before trying a second result of the same source.
        var queue=pool.GroupBy(c=>c.Endpoint.Source??c.Endpoint.Uri)
            .SelectMany(g=>g.OrderBy(c=>c.History).Select((c,i)=>(c,i)))
            .OrderBy(p=>p.i).ThenByDescending(p=>p.c.Custom).ThenByDescending(p=>p.c.Bootstrap)
            .ThenBy(p=>p.c.History).Select(p=>p.c).ToArray();
        using var budget=CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(2400);
        int cursor=-1;
        async Task Worker()
        {
            while(!budget.IsCancellationRequested)
            {
                int i=Interlocked.Increment(ref cursor);
                if(i>=queue.Length)return;
                var candidate=queue[i];
                using var one=CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
                one.CancelAfter(850);
                candidate.Tried=true;
                try
                {
                    var e=candidate.Endpoint;
                    long ms=probe is null
                        ? await Peer.ProbePool(e.Uri,one.Token,e.Discovered,line=>report($"{line} pool_index={candidate.Index}")).ConfigureAwait(false)
                        : await probe(e,one.Token).ConfigureAwait(false);
                    if(ms>=0)candidate.Rtt=ms;
                }
                catch(Exception)
                {
                    ct.ThrowIfCancellationRequested();
                    // A probe failure is advisory. Keep the endpoint as a last resort.
                }
            }
        }
        await Task.WhenAll(Enumerable.Range(0,Limit).Select(_=>Worker())).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var ranked=pool.OrderBy(c=>c.Score).ThenBy(c=>c.Index).ToArray();
        var good=ranked.Where(c=>c.Rtt.HasValue).ToArray();
        var chosen=new List<Candidate>(Limit);
        void Include(IEnumerable<Candidate> items,int count)
        {
            foreach(var c in items)
            {
                if(chosen.Count==Limit || count<=0)break;
                if(chosen.Contains(c))continue;
                chosen.Add(c);
                count--;
            }
        }
        // Keep overlap with old room codes and legacy installs. Prefer verified
        // results, then fill unused slots even if all quick probes timed out.
        if(existing) Include(good.OrderBy(c=>c.Index),2);
        Include(good.Where(c=>c.Custom),1);
        Include(good.Where(c=>c.Bootstrap),Math.Max(0,2-chosen.Count(c=>c.Bootstrap)));
        Include(good.GroupBy(c=>c.Endpoint.Uri.IdnHost).Select(g=>g.First()),Limit);
        Include(good,Limit);
        if(good.Length==0)
        {
            Include(pool.Where(c=>c.Custom),1);
            Include(pool.Where(c=>c.Bootstrap),2);
        }
        Include(ranked,Limit);
        foreach(var c in pool)
            report($"relay.pool.candidate index={c.Index} proto={c.Endpoint.Uri.Scheme} tried={c.Tried} rtt={c.Rtt??-1} prior={c.History} legacy={c.Bootstrap} custom={c.Custom} selected={chosen.Contains(c)}");
        return chosen.OrderBy(c=>c.Index).Select(c=>c.Endpoint).ToArray();
    }
}
