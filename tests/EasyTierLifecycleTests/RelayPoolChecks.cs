using ManagedProof;
using Sts2LanConnect.Scripts;
using Endpoint = ManagedProof.RelayDiscovery.Endpoint;

internal static class RelayPoolChecks
{
    internal static async Task Run(Action<bool,string> check)
    {
        var local=Enumerable.Range(0,12).Select(i=>new Endpoint(new Uri($"tcp://test{i}.invalid:11010"),false)).ToArray();
        var legacy=EasyTierPeerCatalog.Public.Where(p=>p.Default).Select(p=>new Endpoint(new Uri(p.Endpoint),false)).ToArray();
        Endpoint[] input=[..legacy,..local];
        var automatic=new EasyTierPeerSelection(EasyTierPeerCatalog.Defaults,[local[^1].Uri.AbsoluteUri],AutoManage:true);
        var directKeys=legacy.Take(2).Select(e=>e.Uri.AbsoluteUri).ToArray();
        check(RelayPool.Sources(automatic,directKeys,u=>u.AbsoluteUri).Length==2 &&
            ReferenceEquals(RelayPool.Sources(automatic,["unknown"],u=>u.AbsoluteUri),automatic.Enabled),
            "known room skips discovery, unknown room still resolves selected sources");
        int live=0, peak=0, count=0;
        var logs=new List<string>();
        async Task<long> Fake(Endpoint ep,CancellationToken token)
        {
            lock(input){count++;peak=Math.Max(peak,++live);}
            try
            {
                await Task.Delay(10,token);
                if(ep==legacy[0])throw new IOException("fake unavailable");
                return 200-Array.IndexOf(input,ep);
            }
            finally {lock(input)live--;}
        }
        var chosen=await RelayPool.Pick(input,automatic,false,default,logs.Add,Fake);
        check(peak is >0 and <=6 && live==0 && count==input.Length,"bounded probes complete and release before active sessions");
        check(chosen.Length==6 && chosen.Distinct().Count()==6 && chosen.Intersect(legacy).Count()>=2 &&
            !chosen.Contains(legacy[0]) && chosen.Contains(local[^1]),"healthy legacy overlap plus custom and bounded active pool");
        check(chosen.SequenceEqual(input.Intersect(chosen)) && logs.Count==input.Length &&
            logs.All(s=>!s.Contains("://") && !s.Contains("invalid")),"preserves sparse lane order and keeps candidate logs address-free");
        int before=count;
        var small=local.Take(6).ToArray();
        check(ReferenceEquals(await RelayPool.Pick(small,automatic,true,default,logs.Add,Fake),small)
            && ReferenceEquals(await RelayPool.Pick(input,automatic with {AutoManage=false},false,default,logs.Add,Fake),input)
            && count==before,"manual selection and rooms at or below cap skip preliminary handshakes");
        var fallback=await RelayPool.Pick(input,automatic,false,default,logs.Add,(_,_)=>throw new IOException());
        check(fallback.Length==6 && fallback.Any(legacy.Contains) && fallback.Contains(local[^1]),"all probe failures still allow the transport to try the real handshake");
        var sparse=await RelayPool.Pick(local,automatic,true,default,logs.Add,Fake);
        check(sparse.Contains(local[0]) && sparse.Contains(local[1]) && sparse.Length==6,
            "large existing room preserves reachable room-order anchors");
        using var cancel=new CancellationTokenSource();
        async Task<long> Pending(Endpoint ep,CancellationToken token)
        {
            Interlocked.Increment(ref live);
            try { cancel.CancelAfter(10);await Task.Delay(1000,token);return 1; }
            finally {Interlocked.Decrement(ref live);}
        }
        bool stopped=false;
        try { await RelayPool.Pick(input,automatic,false,cancel.Token,logs.Add,Pending); }
        catch(OperationCanceledException){stopped=true;}
        check(stopped && live==0,"cancelling startup drains probes and cannot open persistent connections");
    }
}
