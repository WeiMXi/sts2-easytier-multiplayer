using static ManagedProof.Expansion;

namespace ManagedProof;

internal sealed partial class BondTransport
{
    // Watch owns the slot state. Indices, network names, encryption contexts and
    // queues are never reassigned to a different endpoint, even after rollback.
    internal int InitialLinks { get; set; }
    private readonly Expansion ownerPlan=new();
    private Path? trial,scanning;
    private volatile Path? draining;
    private Task<int>? scan;
    private long nextPlan,nextScan,trialAt,betterSince,settleUntil,nextSwap;
    private int cursor;
    private ulong rescue,second;
    private long rescueAt;
    private long networkEpoch;
    private Path? contender;
    internal void RecheckCandidates()
    {
        pressureByTarget.Clear();
        lock (_directGate) { budgets.Clear(); drift.Clear(); }
        Interlocked.Increment(ref networkEpoch);
    }
    private long observedEpoch;
    private int reloadPending;
    private long nextTrialSample;
    internal void ResumeExpansion()=>Interlocked.Exchange(ref reloadPending,1);
    private void Event(string text)
    {
        try { report("route.dynamic "+text); } catch(Exception) { }
    }

    private void OpenSlot(Path p,CancellationToken stop)
    {
        if(p.Worker!=null)return;
        p.RunStop=CancellationTokenSource.CreateLinkedTokenSource(stop);
        p.Worker=RunSlot(p,p.RunStop.Token);
    }
    private async Task RunSlot(Path p,CancellationToken ct)
    {
        try
        {
            await p.Peer.RunBondLink(p.Endpoint.Uri,p.Endpoint.Discovered,ct,()=>OtherRelayAvailable(p));
        }
        catch(Exception e) when(!ct.IsCancellationRequested)
        {
            Event($"worker_error lane={p.Lane} error={e.GetType().Name}");
        }
        catch(Exception) when(ct.IsCancellationRequested) { }
        finally { await p.Peer.Park(); }
    }
    private async Task StopSlots()
    {
        if(scan!=null)try{await scan;}catch(Exception){}
        foreach(var p in paths)
        {
            if(p.Worker!=null)try{await p.Worker;}catch(Exception){}
            p.RunStop?.Dispose();
        }
    }
    private void CloseSlot(Path p,long now)
    {
        p.Enabled=false;
        p.RetryAfter=now+60000;
        p.Estimate=65535;
        p.RunStop?.Cancel();
    }
    private void Reap(Path p,long now)
    {
        if(p.Worker is not {IsCompleted:true} done)return;
        _=done.Exception;
        p.Worker=null;
        p.RunStop?.Dispose();
        p.RunStop=null;
        p.Schedule=new();
        p.Probes=new(FreshMs,static(a,b)=>a==b);
        Interlocked.Exchange(ref p.LastConfirm,-100000);
        Interlocked.Exchange(ref p.Echo,0);
        foreach(var g in guests.Values)
        {
            g.Probes[p.Index]=null;
            Interlocked.Exchange(ref g.Confirm[p.Index],-100000);
        }
        if(p.Enabled)p.RetryAfter=now+3000;
    }
    private bool Guarded(Path p,uint target,Guest? guest)
    {
        var plan=(guest?.Choice??_guestChoice).Plan;
        return p.Index<Math.Min(2,InitialLinks) || p.Index==plan.Primary ||
            p.Index==plan.Backup || p.Lane==Shared(Environment.TickCount64) || Busy(p.Index,target) ||
            Viable(p,target,guest) && !paths.Any(x=>x!=p && Viable(x,target,guest));
    }

    private bool Verified(Path p,uint address,Guest? g,long now) =>
        Reachable(p,address,g) && Quality(p,g,now) is { Samples:>=6,Degraded:false,Loss:<0.1 };

    private void Publish(uint target,Guest? g,long now)
    {
        var exchange=g?.Dynamic??ownerPlan;
        if(host ? exchange.Read(now,RescueLifetime)==null : !hostHints.Fresh(now) && exchange.Read(now,RescueLifetime)==null)return;
        // A validated probe exchange can recover control when the last old relay has failed.
        var via=paths.FirstOrDefault(p=>p.Enabled && Reachable(p,target,g) && !Busy(p.Index,target));
        if(via==null && trial is {} t && Reachable(t,target,g))via=t;
        if(via==null && draining is {} d && Viable(d,target,g))via=d;
        if(via==null || Busy(via.Index,target))return;
        var rows=new Row[paths.Length];
        foreach(var p in paths)
        {
            byte flags=0;
            if(p.Enabled)flags|=Live;
            if(p.Index<InitialLinks)flags|=Original;
            if(host && p.Key==second && !p.Enabled)flags|=Alternate;
            if(p.Enabled && Guarded(p,target,g))flags|=Expansion.Protected;
            bool ok=Verified(p,target,g,now);
            if(ok && !host && !p.Enabled && p==trial && paths.Count(x=>x.Enabled)>=6 &&
                !paths.Any(x=>SafeToPark(x,now))) ok=false;
            if(ok)flags|=Expansion.Verified;
            int score=ok ? (int)Quality(p,g,now).Score(mode,false)+p.Peer.RoutingPenalty(now) : p.Estimate;
            rows[p.Index]=new(p.Key,flags,(ushort)Math.Clamp(score,0,65535));
        }
        byte[] frame=exchange.Encode(host,trial?.Key??0,host?rescue:0,rows);
        via.Queue.Writer.TryWrite((target,host?ProbePort:GuestPort,host?GuestPort:ProbePort,frame,g?.Owner??0,now+500,null));
    }

    private bool SafeToPark(Path p,long now)
    {
        if(!p.Enabled || p==trial || p.Index<Math.Min(2,InitialLinks))return false;
        if(!host)
        {
            var plan=ownerPlan.Read(now);
            return plan!=null && !Guarded(p,HostIp,null) && !plan.Get(p.Key).Has(Expansion.Protected);
        }
        foreach(var pair in guests)
        {
            var other=pair.Value.Dynamic.Read(now);
            if(Guarded(p,pair.Key,pair.Value) || other==null && p.Index<InitialLinks ||
                other?.Get(p.Key).Has(Expansion.Protected)==true)return false;
        }
        return !guests.IsEmpty;
    }

    private double Cost(Path p,long now)
    {
        double Worst(uint address,Guest? g)
        {
            if(!Reachable(p,address,g))return 100000;
            double local=Quality(p,g,now).Score(mode,false)+p.Peer.RoutingPenalty(now);
            var row=(g?.Dynamic??ownerPlan).Read(now)?.Get(p.Key);
            return row is { Cost:<65535 } r ? Math.Max(local,r.Cost) : local;
        }
        return host ? guests.Select(pair=>Worst(pair.Key,pair.Value)).DefaultIfEmpty(100000).Max() : Worst(HostIp,null);
    }

    private async Task<int> Scan(Path p,CancellationToken stop)
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(1800);
        int denied=0;
        try
        {
            long ms=await Peer.ProbePool(p.Endpoint.Uri,timeout.Token,p.Endpoint.Discovered,line=>
            {
                if(line.Contains("http=403 ") || line.Contains("http=401 ") ||
                   line.Contains("http=404 ") || line.Contains("http=410 "))denied=1;
                Event($"scan lane={p.Lane} {line}");
            }).ConfigureAwait(false);
            return (int)Math.Clamp(ms,0,60000);
        }
        catch(Exception){return denied!=0 ? -2 : -1;}
    }

    private void BeginTrial(Path p,long now,CancellationToken ct)
    {
        if(p.Enabled || p.Worker!=null || scan!=null || paths.Count(x=>x.Worker!=null)>=7)return;
        trial=p;
        contender=null;
        trialAt=now;
        betterSince=0;
        nextPlan=nextTrialSample=0;
        OpenSlot(p,ct);
        Event($"verify lane={p.Lane} active={paths.Count(x=>x.Enabled)}");
    }
    private bool Matched(Path p,long now,bool committed=false)
    {
        bool Ok(uint target,Guest? g)
        {
            var remote=(g?.Dynamic??ownerPlan).Read(now);
            if(remote==null || remote.At<trialAt || !Verified(p,target,g,now))return false;
            var row=remote.Get(p.Key);
            return row.Has(Expansion.Verified) && (row.Has(Live) || !committed && remote.Trial==p.Key);
        }
        if(!host)return Ok(HostIp,null);
        bool any=false;
        foreach(var pair in guests)
        {
            if(pair.Value.Dynamic.Read(now,RescueLifetime)?.Rows.ContainsKey(p.Key)!=true)continue;
            any=true;
            if(!Ok(pair.Key,pair.Value))return false;
        }
        return any;
    }

    private void Evaluate(Path p,long now,bool urgent)
    {
        bool verified=Matched(p,now);
        if(now>=nextTrialSample)
        {
            nextTrialSample=now+15000;
            void Sample(uint target,Guest? g)
            {
                var q=Quality(p,g,now);
                var snapshot=(g?.Dynamic??ownerPlan).Read(now);
                Event($"sample lane={p.Lane} session={(g?.Routing??hostHints).GetHashCode():X8} ready={p.Peer.LinkReady} confirmed={Reachable(p,target,g)} samples={q.Samples} rtt={(int)q.Rtt} jitter={(int)q.Jitter} loss_bp={(int)(q.Loss*10000)} remote_flags={snapshot?.Get(p.Key).Flags} matched={verified} overlap={settleUntil!=0}");
            }
            if(host)foreach(var pair in guests)Sample(pair.Key,pair.Value);
            else Sample(HostIp,null);
        }
        if(settleUntil!=0)
        {
            if(!verified || now>=settleUntil)
            {
                bool Needed(uint address,Guest? g) => Reachable(p,address,g) &&
                    !paths.Any(other=>other!=p && (other.Enabled || other==draining) && Reachable(other,address,g));
                bool needed=host ? guests.Any(pair=>Needed(pair.Key,pair.Value)) : Needed(HostIp,null);
                bool confirmed=verified && Matched(p,now,committed:true);
                // Never close an old lane that became another member's only viable route
                // during overlap, even when the rest of the room acknowledged the switch.
                bool Depends(uint address,Guest? g)=>draining!=null && Reachable(draining,address,g) &&
                    !paths.Any(other=>other.Enabled && Reachable(other,address,g));
                bool oldNeeded=host ? guests.Any(pair=>Depends(pair.Key,pair.Value)) : Depends(HostIp,null);
                bool rollback=(!confirmed || oldNeeded) && !needed;
                if(oldNeeded && needed && draining!=null)
                {
                    // A new participant can arrive during overlap. Keep both sole
                    // routes and retire a different unused link if one exists.
                    var spare=paths.FirstOrDefault(x=>SafeToPark(x,now));
                    if(spare!=null)
                    {
                        draining.Enabled=true;
                        CloseSlot(spare,now);
                        draining=null;
                    }
                    else
                    {
                        // The seventh connection remains a temporary sole-path
                        // fallback. Block new scans until a safe retirement exists.
                        settleUntil=now+2000;
                        return;
                    }
                }
                if(rollback)
                {
                    if(draining!=null)draining.Enabled=true;
                    CloseSlot(p,now);
                }
                else if(draining!=null)CloseSlot(draining,now);
                Event($"settled lane={p.Lane} rollback={rollback} confirmed={confirmed} sole={needed}");
                trial=draining=null;
                settleUntil=0;
                nextPlan=0;
                nextSwap=now+120000;
            }
            return;
        }
        bool rejected=!host && ownerPlan.Read(now) is {} fresh && fresh.At>trialAt &&
            fresh.Trial!=p.Key && !fresh.Get(p.Key).Has(Live) && fresh.Rescue!=p.Key;
        // Leave time to rendezvous on the already agreed second route while E3 is offline.
        if(now-trialAt>=(urgent?18000:40000) || p.Worker==null || rejected || host && guests.IsEmpty)
        {
            Event($"abandon lane={p.Lane} verified={verified}");
            CloseSlot(p,now);trial=null;nextPlan=0;
            return;
        }
        if(!verified || now-trialAt<3000){betterSince=0;return;}
        var owner=ownerPlan.Read(now);
        if(!host && owner?.Get(p.Key).Has(Live)!=true)return;
        Path? victim=null;
        if(paths.Count(x=>x.Enabled)>=6)
        {
            victim=paths.Where(x=>SafeToPark(x,now))
                .OrderBy(x=>!host && owner?.Get(x.Key).Has(Live)==true?1:0)
                .ThenByDescending(x=>Cost(x,now)).FirstOrDefault();
            if(victim==null || host && !urgent && Cost(victim,now)<Cost(p,now)+20)
            {betterSince=0;return;}
            if(host && !urgent)
            {
                if(contender!=victim || betterSince==0){contender=victim;betterSince=now;}
                if(now-betterSince<15000)return;
            }
        }
        draining=victim;
        if(victim!=null)victim.Enabled=false;
        p.Enabled=true;
        settleUntil=now+10000;
        nextPlan=0;
        Event($"activate lane={p.Lane} parked={victim?.Lane} emergency={urgent}");
    }

    private void TickExpansion(long now,CancellationToken ct)
    {
        try
        {
            foreach(var p in paths)
            {
                Reap(p,now);
                if(p.Enabled && p.Worker==null && now>=p.RetryAfter && paths.Count(x=>x.Worker!=null)+(scan==null?0:1)<7)OpenSlot(p,ct);
            }
            if(scan is {IsCompleted:true} result && scanning is {} tested)
            {
                int ms=result.GetAwaiter().GetResult();
                tested.Estimate=ms>=0?ms:65535;
                tested.RetryAfter=ms<0 ? now+(ms==-2?900000:30000) : 0;
                scan=null;scanning=null;
                nextPlan=0;
                Event($"measured lane={tested.Lane} ms={ms}");
            }
            if(Interlocked.Exchange(ref reloadPending,0)!=0)
            {
                nextPlan=0;
                Event($"resume active={paths.Count(p=>p.Enabled)} trial={trial?.Lane}");
            }
            long epoch=Interlocked.Read(ref networkEpoch);
            if(observedEpoch!=epoch)
            {
                observedEpoch=epoch;
                nextScan=nextSwap=0;
                foreach(var p in paths)if(!p.Enabled && p.Worker==null){p.Estimate=65535;p.RetryAfter=0;}
                Event("network_changed");
            }
            if(host && guests.IsEmpty)
            {
                if(trial!=null || rescue!=0 || nextSwap!=0 || paths.Any(p=>p.Enabled!=(p.Index<InitialLinks)))
                {
                    foreach(var p in paths)
                    {
                        if(p.Index<InitialLinks){p.Enabled=true;p.RetryAfter=0;}
                        else if(p.Enabled || p==trial || p==draining)CloseSlot(p,now);
                    }
                    trial=draining=null;
                    settleUntil=nextSwap=nextScan=nextPlan=0;
                    rescue=second=0;
                    Event("reset_empty_room");
                }
                return;
            }
            int Count(uint target,Guest? g)=>paths.Count(x=>Viable(x,target,g));
            int usable=host?guests.Select(pair=>Count(pair.Key,pair.Value)).DefaultIfEmpty(0).Min():Count(HostIp,null);
            bool urgent=usable<=1;
            bool Weak(int index,Guest? g)=>index>=0 && index<paths.Length &&
                Quality(paths[index],g,now).Degraded;
            bool weak=paths.Any(x=>x.Enabled && x.Peer.RoutingPenalty(now)>0) ||
                (host?guests.Values.Any(g=>Weak(g.Choice.Current,g)):Weak(_guestChoice.Current,null));
            int interval=Interval(usable,weak);
            nextScan=Math.Min(nextScan,now+interval);
            var owner=ownerPlan.Read(now,usable==0 ? RescueLifetime : Lifetime);
            bool Common(Path p)=>!p.Enabled && p.Worker==null && now>=p.RetryAfter &&
                (host ? guests.Values.Any(g=>g.Dynamic.Read(now,RescueLifetime)?.Rows.ContainsKey(p.Key)==true)
                      : owner?.Rows.ContainsKey(p.Key)==true);
            bool StillAvailable(ulong key)=>key!=0 && paths.Any(p=>p.Key==key && Common(p));
            if(host && trial==null && (!StillAvailable(rescue) ||
                (second!=0 ? !StillAvailable(second) : paths.Any(p=>p.Key!=rescue && Common(p)))))
            {
                // Keep the advertised rendezvous stable, but refresh its alternate
                // when membership changes or a probe enters/leaves cooldown.
                var order=paths.Where(Common).OrderByDescending(x=>x.Key==rescue)
                    .ThenByDescending(x=>urgent && x.Key==second)
                    .ThenByDescending(x=>guests.Values.Count(g=>
                        g.Dynamic.Read(now,RescueLifetime)?.Rows.ContainsKey(x.Key)==true))
                    .ThenBy(x=>x.Estimate).Select(x=>x.Key).Take(2).ToArray();
                ulong next=order.FirstOrDefault(),alternate=order.ElementAtOrDefault(1);
                if(next!=rescue || alternate!=second)
                {
                    if(next!=rescue)rescueAt=now;
                    rescue=next;second=alternate;nextPlan=0;
                    Event($"recovery_plan first={paths.FirstOrDefault(x=>x.Key==rescue)?.Lane} second={paths.FirstOrDefault(x=>x.Key==second)?.Lane}");
                }
            }
            if(trial!=null)Evaluate(trial,now,urgent);
            else if(scan==null && paths.Count(p=>p.Worker!=null)<7)
            {
                Path? offer=null;
                if(host)
                {
                    if(urgent && rescue!=0 && now-rescueAt>=2000)
                        offer=paths.FirstOrDefault(p=>p.Key==rescue && Common(p));
                    if(offer==null && (!urgent || rescue==0) && (urgent || now>=nextSwap) &&
                        (paths.Count(p=>p.Enabled)<6 || paths.Any(p=>SafeToPark(p,now))))
                        offer=paths.Where(p=>Common(p) && p.Estimate<65535)
                            .OrderBy(p=>p.Estimate+guests.Values.Select(g=>g.Dynamic.Read(now))
                                .Where(plan=>plan!=null && plan.Rows.ContainsKey(p.Key))
                                .Select(plan=>(int)plan!.Get(p.Key).Cost).DefaultIfEmpty(65535).Min())
                            .FirstOrDefault();
                }
                else if(owner!=null)
                {
                    offer=paths.FirstOrDefault(p=>Common(p) && owner.Get(p.Key).Has(Live));
                    offer??=paths.FirstOrDefault(p=>Common(p) && p.Key==owner.Trial);
                    if(usable==0)
                    {
                        offer??=paths.FirstOrDefault(p=>Common(p) && p.Key==owner.Rescue);
                        offer??=paths.FirstOrDefault(p=>Common(p) && p.Key==owner.Second);
                    }
                }
                if(offer!=null)BeginTrial(offer,now,ct);
                else if(now>=nextScan && usable>0 && !paths.Any(p=>p.Enabled && Busy(p.Index,HostIp)))
                {
                    var candidate=Enumerable.Range(0,paths.Length).Select(i=>paths[(cursor+i)%paths.Length]).FirstOrDefault(Common);
                    if(candidate!=null)
                    {
                        cursor=(candidate.Index+1)%paths.Length;
                        nextScan=now+interval;
                        scanning=candidate;scan=Scan(candidate,ct);
                    }
                }
            }
            if(now<nextPlan)return;
            nextPlan=now+(trial!=null?1000:4000);
            if(host)foreach(var pair in guests)Publish(pair.Key,pair.Value,now);
            else Publish(HostIp,null,now);
        }
        catch(Exception e){Event($"error={e.GetType().Name}");}
    }
}
