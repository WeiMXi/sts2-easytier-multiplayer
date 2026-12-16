using ManagedProof;
using Sts2LanConnect.Scripts;

// Virtual time, one downstream per guest. No ENet, Steam or real sockets.
internal static class LocalStress
{
    internal static void Run(int seed)
    {
        var session = new SessionLifecycle<object>();
        for (int i=0; i<100; i++)
        {
            var owner = new object();
            var next = new object();
            if (!session.Begin(owner) ||
                !session.Move(owner,SessionPhase.Starting) ||
                !session.Move(owner,SessionPhase.Ready) ||
                !session.Move(owner,SessionPhase.Handshake) ||
                !session.Move(owner,SessionPhase.Active) ||
                !session.Move(owner,SessionPhase.Held) ||
                !session.Adopt(owner,next) || session.Stop(owner) ||
                !session.Move(next,SessionPhase.Active) || !session.Stop(next))
                throw new Exception($"Invalid ownership transition in round {i}");
            session.Clear();
            if (session.Owner != null || session.Phase != SessionPhase.Idle)
                throw new Exception("Retained session owner");
        }
        Console.WriteLine("PASS 100 reload ownership cycles");
        Console.WriteLine("seed,players,lossPct,outageMs,policy,sent,missing,repaired,p95ms,p99ms,extraBytes");
        foreach (int players in new[]{2,4,8,16})
        foreach (var (loss,outage) in new[]{(0,0),(1,1000),(3,3000),(5,5000),(10,10000),(20,30000),(30,0)})
        {
            int baseline = Replay(players,loss,outage,seed,false);
            if (Replay(players,loss,outage,seed,true)>baseline)
                throw new Exception("Additional traffic reduced delivery");
        }
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        Console.WriteLine($"PASS stress seed={seed} workingSet={process.WorkingSet64} threads={process.Threads.Count} heap={GC.GetTotalMemory(false)}");
    }

    private static int Replay(int players,int loss,int outage,int seed,bool smart)
    {
        int count=players-1, frames=500+outage/60;
        var random=new Random(seed);
        var pacing=Enumerable.Range(0,count).Select(_=>new PacketPacing()).ToArray();
        var limiter=new ExtraLimiter();
        var quality=new PathQuality(110,40,loss/100d,12);
        var packets=new List<(int Time,int Peer,byte[] Frame)>();
        var expected=new byte[count,frames][];
        int extra=0, recovered=0;
        for(int i=0;i<frames;i++)
        for(int j=0;j<count;j++)
        {
            int peer=(i+j)%count, now=i*60;
            var p=pacing[peer];
            bool offline=peer==0 && now>=6000 && now<6000+outage;
            p.Availability.Observe(!offline,now);
            p.Budget.Update(PacketPolicy.Smart,quality,now,false);
            byte[] data=new byte[random.Next(1,480)];
            random.NextBytes(data);
            var frame=BondTransport.Frame(data,(ulong)i+1);
            expected[peer,i]=frame;
            int copies=smart ? AdaptiveAvailability.TargetCopies(p.Availability.Tier,(ulong)i+1,0) : 1;
            // Always draw both lanes so the baseline sees identical payloads and losses.
            for(int lane=0;lane<2;lane++)
            {
                int delay=random.Next(20,251), roll=random.Next(100);
                bool duplicate=random.Next(10)==0;
                if(lane>=copies || offline) continue;
                var bytes=lane==0 ? frame : p.SmartRepeat(frame,quality,now,false);
                if(lane!=0)
                {
                    if(!limiter.Reserve(p.Budget,bytes.Length,true,now)) continue;
                    extra+=bytes.Length;
                }
                if(roll<loss && i<frames-10) continue;
                packets.Add((now+delay,peer,bytes));
                if(duplicate) packets.Add((now+delay+300,peer,bytes));
            }
        }
        var receivers=Enumerable.Range(0,count).Select(_=>new PacketRepair.Receiver()).ToArray();
        var delays=new List<int>();
        var seen=new bool[count,frames];
        foreach(var (time,peer,packet) in packets.OrderBy(x=>x.Time))
        {
            var result=receivers[peer].Admit(packet,smart,time);
            void Accept(byte[]? bytes)
            {
                if(bytes==null) return;
                int i=checked((int)PacketRepair.Number(bytes)-1);
                if(seen[peer,i] || !expected[peer,i].AsSpan().SequenceEqual(bytes))
                    throw new Exception($"Duplicate or corrupt delivery seed={seed} peer={peer} frame={i}");
                seen[peer,i]=true;
                delays.Add(time-i*60);
            }
            Accept(result.Original);
            Accept(result.Repaired);
            if(result.Repaired!=null) recovered++;
        }
        for(int peer=0;peer<count;peer++)
        for(int i=frames-10;i<frames;i++)
            if(!seen[peer,i]) throw new Exception("Delivery failed after clean recovery");
        delays.Sort();
        int missing=count*frames-delays.Count;
        if(loss==0 && missing!=0) throw new Exception("Loss on clean path");
        int Percentile(int p)=>delays[(delays.Count*p-1)/100];
        Console.WriteLine($"{seed},{players},{loss},{outage},{(smart?"smart":"single")},{count*frames},{missing},{recovered},{Percentile(95)},{Percentile(99)},{extra}");
        return missing;
    }
}
