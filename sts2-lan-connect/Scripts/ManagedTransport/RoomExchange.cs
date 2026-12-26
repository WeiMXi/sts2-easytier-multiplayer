namespace ManagedProof;

internal sealed partial class BondTransport
{
    private readonly RoomRouting hostHints=new();

    // Watch is the single writer. Relay readers publish immutable reports.
    // Analytics and the advisory channel must never interrupt the game pump.
    private void ExchangeQuality(uint target, Guest? guest, int selected, ReadOnlySpan<PathQuality?> candidates)
    {
        try
        {
            long now=Environment.TickCount64;
            var remote=guest?.Routing ?? hostHints;
            var plan=(guest?.Choice ?? _guestChoice).Plan;
            bool changed=selected!=remote.Previous;
            if(changed)remote.Previous=selected;
            bool log=now>=remote.NextLog || (changed && now>=remote.NextLog-28000);
            bool send=paths.Length is >0 and <=RoomRouting.MaxRows && (!host || remote.Fresh(now))
                && (now>=remote.NextSend || (changed && now>=remote.NextSend-8000));
            if(!log && !send)return;
            if(log)
            {
                remote.NextLog=now+30000;
                report($"route.sample session={remote.GetHashCode():X8} host={host} primary={selected} backup={plan.Backup} reserve={plan.Reserve} direct_index={paths.Length} changed={changed} p2p_ready={IsDirectReady(target)} p2p_selected={DirectSelected(target)} p2p_backup={DirectBackup(target)} drops={Drops} duplicate={DuplicatesBeforeEnet} extra={RelayExtras} expired={Expired} limited={Limited} suppressed={Suppressed} recovered={Recovered} policy={guest?.Policy??localPolicy} mode={mode} synced={remote.Fresh(now)}");
            }
            Span<RoomRouting.Row> rows=stackalloc RoomRouting.Row[Math.Min(paths.Length,RoomRouting.MaxRows)];
            int best=-1,via=-1;
            double min=double.PositiveInfinity;
            foreach(var p in paths)
            {
                var peer=p.Peer;
                var q=Quality(p,guest,now);
                bool ready=candidates[p.Index].HasValue;
                int penalty=peer.Health.Penalty(now);
                var hint=remote.Find(p.Lane,now);
                if(log) report($"route.lane session={remote.GetHashCode():X8} index={p.Index} lane={p.Lane} link={peer.GetHashCode():X8} ready={peer.LinkReady} viable={ready} rtt={(int)q.Rtt} jitter={(int)q.Jitter} probe_loss_bp={(int)(10000*q.Loss)} samples={q.Samples} pong_rtt={peer.LastRttMs} hs_ms={peer.HandshakeRttMs} rx={peer.RelayRx} tx={peer.RelayTx} drops={p.Drops} rejects={peer.Rejected} reconnects={peer.Reconnects} penalty={penalty} remote_bias={hint?.Bias} votes={hint?.Votes}/{hint?.Seen}");
                if(!send)continue;
                if(ready)
                {
                    if((via<0 || p.Index==selected) && !Busy(p.Index,target))via=p.Index;
                    double score=q.Score(mode,false)+penalty;
                    if(q.Samples>=3 && score<min){best=p.Index;min=score;}
                }
                int votes=0,seen=0;
                if(host)
                    foreach(var member in guests)
                        if(member.Value.Routing.Find(p.Lane,now) is {} row)
                        {seen++;if(row.Preferred)votes++;}
                rows[p.Index]=new((ushort)p.Lane,ready,false,(int)q.Rtt,(int)q.Jitter,
                    (int)(10000*q.Loss),penalty,votes,seen);
            }
            if(!send)return;
            remote.NextSend=now+1000;
            if(via<0)return;
            if(best>=0)rows[best]=rows[best] with {Preferred=true};
            if(Enqueue(via,target,host?ProbePort:GuestPort,host?GuestPort:ProbePort,
                remote.Encode(rows,host),guest,now+500))remote.NextSend=now+10000;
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
        return seen==0?"":$" · 成员偏好 {votes}/{seen}";
    }
}
