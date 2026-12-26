using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using static ManagedProof.Expansion;
using Endpoint=ManagedProof.RelayDiscovery.Endpoint;

namespace ManagedProof;

internal sealed partial class BondTransport
{
    internal static async Task CheckExpansion(Action<bool,string> check)
    {
        var a=new Expansion();
        var b=new Expansion();
        Row[] rows=[new(42,Live,17),new(65,0,12)];
        var frame=a.Encode(true,65,65,rows);
        check(!b.Accept(frame,false,1) && !b.Accept(frame.AsSpan(0,frame.Length-1),true,1) &&
            !b.Accept(a.Encode(true,123,0,rows),true,1) && !b.Accept(a.Encode(true,0,0,[rows[0],rows[0]]),true,1),
            "dynamic rejects reversed, truncated, unknown and duplicate keys");
        check(b.Accept(frame,true,1000) && !b.Accept(frame,true,1900) &&
            !b.Accept(a.Encode(true,0,0,rows),true,1020) && b.Read(19000)==null &&
            b.Read(19000,RescueLifetime)?.Rescue==65 && b.Read(91000,RescueLifetime)==null,
            "dynamic reports throttle, reject replay and retain a bounded emergency plan");
        check(!b.Accept(a.Encode(false,0,65,rows),false,2000),"guest cannot assign rescue key");
        var restarted=new Expansion().Encode(true,0,0,rows);
        check(!b.Accept(restarted,true,90999) && b.Accept(restarted,true,91000) &&
            b.Read(91000)?.Rescue==0 && !b.Accept(restarted,true,92000),
            "sender restart accepts a fresh sequence only after recovery history expires");
        check(Interval(0,false)==5000 && Interval(2,false)==10000 && Interval(3,true)==20000 &&
            Interval(3,false)==60000 && Interval(4,false)==120000,"adaptive scanning intervals");
        Endpoint Ep(int i)=>new(new Uri($"tcp://127.0.0.1:{13000+i}"),false);
        string Key(Uri u)=>u.Port.ToString("X16");
        var local=Enumerable.Range(0,8).Select(Ep).ToArray();
        var baseLinks=local.Take(6).Select((e,i)=>(i,Key(e.Uri),e)).ToArray();
        string[] keys=baseLinks.Select(k=>k.Item2).ToArray();
        var links=Extend(baseLinks,"abc",keys,local,Key);
        var reverse=Extend(baseLinks,"abc",keys,local.Reverse(),Key);
        check(links.Length==8 && links[6].Lane==reverse[7].Lane && links.Take(6).SequenceEqual(baseLinks)
            && links[6].Lane>=32768 && Id("abc",links[6].Key)!=Id("def",links[6].Key),
            "stable dynamic identities are local-order independent, room scoped and preserve legacy lanes");
        check(Extend(baseLinks,"abc",keys,local.Take(6),Key).Length==6,
            "absent or disabled candidate cannot be invented by a wire message");
        const uint address=0x0a000040;
        const uint owner=811;
        var room=new BondTransport(true,0,"abc","secret","test",links,()=>0,_=>{},RoutingMode.Automatic){InitialLinks=6};
        using var guest=new Guest(new UdpClient(new IPEndPoint(IPAddress.Loopback,0)),PacketPolicy.Single,8,owner);
        room.guests[address]=guest;
        var fakeWork=new TaskCompletionSource();
        room.paths=links.Select((e,i)=>new Path(i,e.Lane,e.Endpoint,new Peer("net","key",HostIp,"test",null))
        {Key=Id("abc",e.Key),Enabled=i<6,Worker=i<7?fakeWork.Task:null}).ToArray();
        var t=room.paths[6];
        var remote=new Expansion();
        var clock=Environment.TickCount64;
        void Measure(Path p,long at,int latency)
        {
            const BindingFlags f=BindingFlags.NonPublic|BindingFlags.Instance;
            typeof(Peer).GetField("linkReady",f)!.SetValue(p.Peer,1);
            var routes=(ConcurrentDictionary<uint,(uint,long)>)typeof(Peer).GetField("routes",f)!.GetValue(p.Peer)!;
            routes[address]=(owner,at);
            guest.Confirm[p.Index]=Environment.TickCount64;
            var q=guest.Probes[p.Index]=new ProbeWindow<Peer.RelayProbe>(FreshMs,static(x,y)=>x==y);
            var link=p.Peer.Activity;
            for(int i=0;i<7;i++){q.Issue(new(i,link),at-latency);link.Confirm(q,i,at);}
        }
        void Sample(long at)
        {
            foreach(var p in room.paths.Take(7))Measure(p,at,p==t?10:40+p.Index*25);
            var values=room.paths.Select(p=>new Row(p.Key,(byte)(Expansion.Verified|(p.Enabled?Live:0)),10)).ToArray();
            if(!guest.Dynamic.Accept(remote.Encode(false,t.Key,0,values),false,at))throw new Exception("mock report");
        }
        try
        {
            Sample(clock);
            room.trial=t;room.trialAt=clock-4000;
            check(!room.Viable(t,address,guest) && room.Matched(t,clock),"verified probation cannot carry game traffic before commit");
            check(!room.SafeToPark(room.paths[0],clock) && !room.SafeToPark(room.paths[1],clock),
                "two base entry points always protected");
            using(var old=new Guest(new UdpClient(new IPEndPoint(IPAddress.Loopback,0)),PacketPolicy.Single,8,912))
            {
                room.guests[address+1]=old;
                check(!room.SafeToPark(room.paths[5],clock),"legacy member pins original lanes");
                room.guests.TryRemove(address+1,out _);
            }
            room.Evaluate(t,clock,false);
            check(!t.Enabled && room.draining==null,"healthy swap waits for sustained gain");
            Sample(clock+15100);
            room.Evaluate(t,clock+15100,false);
            check(t.Enabled && room.draining==room.paths[5] && room.paths.Count(p=>p.Enabled)==6 &&
                room.draining.Worker!=null,"make before break retains old worker with six active relays");
            guest.Confirm[6]=-100000;
            room.Evaluate(t,clock+15600,false);
            check(!t.Enabled && room.paths[5].Enabled && room.trial==null,"failed overlap restores old lane");
            Sample(clock+20000);
            room.trial=t;room.trialAt=clock+16000;
            room.Evaluate(t,clock+20000,true);
            Sample(clock+31000);
            room.Evaluate(t,clock+31000,true);
            check(t.Enabled && !room.paths[5].Enabled && room.trial==null && room.paths.Count(p=>p.Enabled)==6,
                "successful ten second overlap retains verified replacement");
            room.nextPlan=long.MaxValue;
            room.ResumeExpansion();
            room.TickExpansion(clock+31100,default);
            check(room.nextPlan<clock+36000 && t.Enabled && !room.paths[5].Enabled,"SL republishes existing dynamic assignment without replacing the bond");
            room.draining=room.paths[5];room.trial=t;room.settleUntil=clock+60000;
            foreach(var p in room.paths.Take(6))guest.Confirm[p.Index]=-100000;
            room.Evaluate(t,clock+51000,true);
            check(t.Enabled && room.trial==null,"stale control report cannot remove sole recovered path");
            Sample(clock+62000);
            room.draining=room.paths[5];room.trial=t;room.settleUntil=clock+64000;
            var noCommit=room.paths.Select(p=>new Row(p.Key,Expansion.Verified,30)).ToArray();
            guest.Dynamic.Accept(remote.Encode(false,t.Key,0,noCommit),false,clock+64000);
            room.Evaluate(t,clock+64000,false);
            check(!t.Enabled && room.paths[5].Enabled,"a missing activation acknowledgement rolls back before retiring the old link");
            room.paths[5].Enabled=false;t.Enabled=true;
            room.guests.Clear();
            room.TickExpansion(clock+65000,default);
            check(room.paths.Take(6).All(p=>p.Enabled) && !t.Enabled,"empty room restores original join slots");
            room.rescue=room.paths[7].Key;
            room.nextSwap=clock+180000;
            room.TickExpansion(clock+66000,default);
            check(room.rescue==0 && room.nextSwap==0,
                "empty room clears recovery and cooldown even with only original slots active");
        }
        finally {foreach(var p in room.paths)p.Peer.Dispose();}
        await EmergencyPair(check);
        // Exercise real link lifetime and cancellation without any public relays.
        using var listener=new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        var ep=new Endpoint(new Uri($"tcp://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}"),false);
        using var stop=new CancellationTokenSource(5000);
        using var socketPeer=new Peer("test","secret",HostIp,"test",null);
        var slot=new Path(0,0,ep,socketPeer);
        room.paths=[slot];
        for(int i=0;i<2;i++)
        {
            room.OpenSlot(slot,stop.Token);
            using var connection=await listener.AcceptTcpClientAsync(stop.Token);
            room.CloseSlot(slot,clock);
            await slot.Worker!.WaitAsync(stop.Token);
            room.Reap(slot,clock);
            check(!socketPeer.LinkReady && slot.Worker==null && !slot.Valid,$"loopback worker shutdown and state reset {i}");
        }
    }

    // Feed real queue frames into the opposite receive dispatcher. The established
    // base links are synthetic. The two rescue dials go to an actual local listener.
    private static async Task EmergencyPair(Action<bool,string> check)
    {
        const uint address=0x0a000040;
        using var listener=new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        using var stop=new CancellationTokenSource(6000);
        var ep=new Endpoint(new Uri($"tcp://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}"),false);
        var links=Enumerable.Range(0,8).Select(i=>(i,i.ToString("X16"),ep)).ToArray();
        var wait=new TaskCompletionSource();
        BondTransport Side(bool server)
        {
            var result=new BondTransport(server,0,"r","s","t",links,()=>0,_=>{},RoutingMode.Automatic){InitialLinks=6};
            var identity=new Peer.PeerIdentity(server?HostIp:address);
            result.paths=Enumerable.Range(0,8).Select(i=>new Path(i,i,ep,new Peer("room","s",identity,"t",null))
            {Key=(ulong)(100+i),Worker=i<6?wait.Task:null,Enabled=i<6}).ToArray();
            result.nextScan=long.MaxValue;
            return result;
        }
        var h=Side(true);var c=Side(false);
        using var g=new Guest(new UdpClient(new IPEndPoint(IPAddress.Loopback,0)),PacketPolicy.Single,8,c.paths[0].Peer.Id);
        h.guests[address]=g;
        long now=Environment.TickCount64;
        void Attach(Path p,uint dest,uint id)
        {
            const BindingFlags flags=BindingFlags.NonPublic|BindingFlags.Instance;
            typeof(Peer).GetField("linkReady",flags)!.SetValue(p.Peer,1);
            var routes=(ConcurrentDictionary<uint,(uint,long)>)typeof(Peer).GetField("routes",flags)!.GetValue(p.Peer)!;
            routes[dest]=(id,now);
            p.LastConfirm=now;
        }
        for(int i=0;i<6;i++)
        {
            Attach(h.paths[i],address,g.Owner);
            Attach(c.paths[i],HostIp,h.paths[i].Peer.Id);
            g.Confirm[i]=now;
        }
        try
        {
            c.Publish(HostIp,null,now);
            check(c.paths.All(p=>p.Queue.Reader.Count==0),"no E3 proposal to a host without quality exchange");
            c.hostHints.Receive(new RoomRouting().Encode([new(0,true,true,30,3,0,0,0,0)],true),true,now);
            c.Publish(HostIp,null,now);
            check(c.paths[0].Queue.Reader.TryRead(out var packet),"member sends approved identifiers after E1");
            await h.Receive(h.paths[0],address,packet.From,packet.To,packet.Bytes,null,stop.Token);
            h.TickExpansion(now,stop.Token);
            check(h.paths[0].Queue.Reader.TryRead(out var answer) && h.rescue==106,"host prearranges shared rescue lane");
            await c.Receive(c.paths[0],HostIp,answer.From,answer.To,answer.Bytes,null,stop.Token);
            check(c.ownerPlan.Read(now) is { Rescue:106, Second:107 },"guest receives the same ordered recovery pair");
            h.paths[7].RetryAfter=now+1200;
            h.TickExpansion(now+500,stop.Token);
            check(h.rescue==106 && h.second==0,"unavailable alternate is withdrawn without changing the first rescue");
            h.TickExpansion(now+1500,stop.Token);
            check(h.rescue==106 && h.second==107 && h.rescueAt==now,
                "recovered alternate is republished without postponing emergency rendezvous");
            for(int i=0;i<6;i++){g.Confirm[i]=-100000;c.paths[i].LastConfirm=-100000;}
            h.TickExpansion(now+3000,stop.Token);
            c.TickExpansion(now+3000,stop.Token);
            check(h.trial?.Key==106 && c.trial?.Key==106 && h.paths.Count(p=>p.Worker!=null)==7 &&
                c.paths.Count(p=>p.Worker!=null)==7,"both sides independently open the negotiated seventh slot during outage");
            using var one=await listener.AcceptTcpClientAsync(stop.Token);
            using var two=await listener.AcceptTcpClientAsync(stop.Token);
            h.BeginTrial(h.paths[7],now+4000,stop.Token);
            check(h.paths[7].Worker==null && h.paths.Count(p=>p.Enabled)==6,"concurrent offer cannot open an eighth connection");
            h.TickExpansion(now+22000,stop.Token);
            c.TickExpansion(now+22000,stop.Token);
            await Task.WhenAll(h.paths[6].Worker!,c.paths[6].Worker!).WaitAsync(stop.Token);
            h.TickExpansion(now+23000,stop.Token);
            c.TickExpansion(now+23000,stop.Token);
            h.TickExpansion(now+26000,stop.Token);
            check(h.trial?.Key==107 && c.trial?.Key==107 && h.paths[6].Worker==null &&
                c.paths[6].Worker==null,"failed rescue drains and both peers try the second agreed route without live messages");
        }
        finally
        {
            stop.Cancel();wait.SetResult();
            await Task.WhenAll(h.StopSlots(),c.StopSlots());
            foreach(var p in h.paths.Concat(c.paths))p.Peer.Dispose();
        }
    }
}
