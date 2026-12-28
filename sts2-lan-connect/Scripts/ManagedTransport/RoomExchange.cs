namespace ManagedProof;

internal sealed partial class BondTransport
{
    private readonly RoomRouting hostHints=new();
    private int sharedLane=-1;
    private int Shared(long now) => host ? Volatile.Read(ref sharedLane) : hostHints.Common(now);

    // Evaluate a single roster snapshot. Old members need no reports: their
    // existing challenge/ack measurements still have to verify the same lane.
    private int ChooseShared(long now)
    {
        if (guests.Count<2 || paths.Length<2 || paths.Length>RoomRouting.MaxRows) return -1;
        var members=guests.ToArray();
        if(members.Length<2)return -1;
        int best=-1;
        double min=double.PositiveInfinity;
        foreach(var path in paths)
        {
            double worst=0,total=0;
            int votes=0,primaries=0;
            bool usable=true;
            foreach(var pair in members)
            {
                var g=pair.Value;
                var q=Quality(path,g,now);
                var row=g.Routing.Find(path.Lane,now);
                if(!Viable(path,pair.Key,g) || q.Samples<3 || q.Degraded ||
                    row is {Ready:false} or {LossBp:>=2500} or {Rtt:>=650} or {Jitter:>=250})
                { usable=false;break; }
                double cost=q.Score(mode,false)+(row?.Bias??0);
                worst=Math.Max(worst,cost);
                total+=cost;
                if(row?.Preferred==true)votes++;
                if(g.Choice.Current==path.Index)primaries++;
            }
            if(!usable || primaries==members.Length)continue;
            double score=0.7*worst+0.3*total/members.Length+path.Peer.RoutingPenalty(now)
                +(20.0*primaries-8.0*votes)/members.Length-(sharedLane==path.Lane?10:0);
            if(score<min){min=score;best=path.Lane;}
        }
        return best;
    }

    // Watch is the single writer. Relay readers publish immutable reports.
    // Analytics and the advisory channel must never interrupt the game pump.
    private void ExchangeQuality(uint target, Guest? guest, int selected, ReadOnlySpan<PathQuality?> candidates)
    {
        try
        {
            long now=Environment.TickCount64;
            var remote=guest?.Routing ?? hostHints;
            var plan=(guest?.Choice ?? _guestChoice).Plan;
            int shared=Shared(now);
            bool changed=selected!=remote.Previous || shared!=remote.LastCommon || host && plan.Backup!=remote.LastBackup;
            remote.LastBackup=plan.Backup;
            // The first discovery report often has no measurements. Send a measured
            // ranking as soon as possible without bypassing the send rate limit.
            if(!remote.Measured && selected>=0 && selected<paths.Length &&
                candidates[selected] is { Samples: >=3 })
            {
                remote.Measured=true;
                changed=true;
            }
            remote.LastCommon=shared;
            if(changed)
            {
                remote.Previous=selected;
                remote.RouteChanged();
            }
            bool pressure=ProbePressure(target) && now>=remote.NextPressureLog;
            if (pressure) remote.NextPressureLog=now+15000;
            bool log=pressure || now>=remote.NextLog;
            bool send=paths.Length is >0 and <=RoomRouting.MaxRows && (!host || remote.Fresh(now))
                && now>=remote.NextSend;
            if(!log && !send)return;
            bool detail=log && remote.DetailDue(now);
            if(log)
            {
                remote.Logged(now);
                string directState=_direct.TryGetValue(target,out var activeDirect)
                    ? activeDirect.ProbeState : "direct_link=none";
                report($"route.sample session={remote.GetHashCode():X8} host={host} primary={selected} common_lane={shared} dynamic_trial={trial?.Lane} active_slots={paths.Count(p=>p.Enabled)} has_host_plan={hostHints.HasPlan(now)} backup={plan.Backup} reserve={plan.Reserve} direct_index={paths.Length} changed={changed} p2p_ready={IsDirectReady(target)} p2p_selected={DirectSelected(target)} p2p_backup={DirectBackup(target)} drops={Drops} duplicate={DuplicatesBeforeEnet} extra={RelayExtras} expired={Expired} limited={Limited} suppressed={Suppressed} recovered={Recovered} policy={guest?.Policy??localPolicy} mode={mode} synced={remote.Fresh(now)} reduced_probes={ProbePressure(target)} {directState}");
            }
            if(!detail && !send)return;
            Span<RoomRouting.Row> rows=stackalloc RoomRouting.Row[Math.Min(paths.Length,RoomRouting.MaxRows)];
            int best=-1,via=-1,count=0;
            double min=double.PositiveInfinity;
            foreach(var p in paths)
            {
                if(!p.Enabled && p!=draining)continue;
                var peer=p.Peer;
                var q=Quality(p,guest,now);
                bool ready=candidates[p.Index].HasValue;
                int penalty=peer.RoutingPenalty(now);
                var hint=remote.Find(p.Lane,now);
                if(detail) report($"route.lane session={remote.GetHashCode():X8} index={p.Index} lane={p.Lane} link={peer.GetHashCode():X8} ready={peer.LinkReady} viable={ready} rtt={(int)q.Rtt} jitter={(int)q.Jitter} probe_loss_bp={(int)(10000*q.Loss)} samples={q.Samples} pong_rtt={peer.LastRttMs} hs_ms={peer.HandshakeRttMs} rx={peer.RelayRx} tx={peer.RelayTx} drops={p.Drops} rejects={peer.Rejected} reconnects={peer.Reconnects} penalty={penalty} history={peer.HistoryPenalty(now)} tier={(host?"responder":p.Schedule.Tier.ToString())} remote_bias={hint?.Bias} votes={hint?.Votes}/{hint?.Seen}");
                if(!send)continue;
                if(ready)
                {
                    if((via<0 || p.Index==selected) && !Busy(p.Index,target))via=p.Index;
                    double score=q.Score(mode,false)+penalty;
                    if(q.Samples>=3 && score<min){best=count;min=score;}
                }
                int votes=0,seen=0;
                if(host)
                    foreach(var member in guests)
                        if(member.Value.Routing.Find(p.Lane,now) is {} row)
                        {seen++;if(row.Preferred)votes++;}
                rows[count++]=new((ushort)p.Lane,ready,false,(int)q.Rtt,(int)q.Jitter,
                    (int)(10000*q.Loss),penalty,votes,seen);
            }
            if(!send)return;
            remote.NextSend=now+1000;
            if(via<0)return;
            rows=rows[..count];
            if(best>=0)rows[best]=rows[best] with {Preferred=true};
            if(Enqueue(via,target,host?ProbePort:GuestPort,host?GuestPort:ProbePort,
                remote.Encode(rows,host),guest,now+500))
            {
                remote.Sent(now);
                if(host && !Busy(via,target))
                {
                    int Relay(int index)=>index>=0 && index<paths.Length ? paths[index].Lane : -1;
                    int common=-1;
                    foreach(var row in rows) if(row.Lane==shared && row.Ready)common=shared;
                    Enqueue(via,target,ProbePort,GuestPort,
                        remote.BackupFrame(common,Relay(selected),Relay(plan.Backup)),guest,now+500);
                }
            }
        }
        catch(Exception){ /* Optional diagnostics/control frames have no effect on game delivery. */ }
    }

    internal string RoomHint(int lane,long now)
    {
        int votes=0,seen=0;
        if(host)
        {
            foreach(var pair in guests)
                if(pair.Value.Routing.Find(lane,now) is {} r){seen++;if(r.Preferred)votes++;}
        }
        else if(hostHints.Find(lane,now) is {} hint){votes=hint.Votes;seen=hint.Seen;}
        return (seen==0?"":$" · 成员偏好 {votes}/{seen}") + (Shared(now)==lane?" · 公共备选":"");
    }
}
