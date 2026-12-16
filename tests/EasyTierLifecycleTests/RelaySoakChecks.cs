using ManagedProof;

// Deterministic clock-based coverage of reordering, budget contention and
// repeated decoder use. No game sockets or public relays are involved.
internal static class RelaySoakChecks
{
    internal static void Run()
    {
        var enc = new PacketRepair.Encoder();
        var rx = new PacketRepair.Receiver();
        var odd = BondTransport.Frame([1,2,3],1);
        var even = BondTransport.Frame([9,8,7,6],2);
        enc.Push(odd,0);
        byte[] parity = enc.Push(even,1)!;
        rx.Admit(odd,true,1);
        rx.Admit(BondTransport.Frame([4],65),true,2);
        if (rx.Admit(parity,true,3).Repaired?.SequenceEqual(even)!=true ||
            !rx.Admit(even,true,4).Duplicate) throw new Exception("still-valid pair evicted");
        Console.WriteLine("PASS FEC pair 1/2 recovers after sequence 65 and rejects late original");
        var stale = new PacketRepair.Receiver();
        stale.Admit(odd,true,10);
        stale.Expire(1211);
        if (stale.Admit(parity,true,1212).Repaired!=null) throw new Exception("expired FEC pair");
        enc.Push(odd,0);
        enc.Expire(251);
        if (enc.Push(even,252)!=null) throw new Exception("expired sender pair");
        var q = new PathQuality(90,10,.20,12);
        var peer = new PacketPacing();
        peer.Copies(PacketPolicy.Smart,q,100,false);
        if (!peer.Budget.Recovering(599) || peer.Budget.Recovering(600)) throw new Exception("expiry");
        peer.Copies(PacketPolicy.Extreme,q,700,true);
        if (peer.Budget.Recovering(700)) throw new Exception("busy relay received higher allowance");
        peer.Copies(PacketPolicy.Extreme,q with { Loss=.6 },800,false);
        if (peer.Budget.Recovering(800)) throw new Exception("severe loss");
        Console.WriteLine("PASS expired parity, stale loss, congestion and outage checks");
        var cap = new ExtraLimiter();
        var seats = Enumerable.Range(0,15).Select(_=>new PacketPacing()).ToArray();
        int accepted = 0;
        Parallel.For(0,1500,i=>{
            if(cap.Reserve(seats[i%15].Budget,48,true,0)) Interlocked.Increment(ref accepted);
        });
        if (accepted!=200) throw new Exception("simultaneous short packet cap");
        var largeCap = new ExtraLimiter();
        int large=0;
        for (int i=0;i<150;i++)
            if(largeCap.Reserve(seats[i%15].Budget,1414,true,0)) large++;
        if(large!=82) throw new Exception("encoded byte cap");
        Console.WriteLine("PASS 15 peers share one relay budget across workers and packet sizes");
        if(Environment.GetEnvironmentVariable("LAN_SOAK_HOURS")=="24") LongRun();
    }

    private static void LongRun()
    {
        const int Seconds = 86400;
        var cap = new ExtraLimiter();
        var senders = Enumerable.Range(0,15).Select(_=>new PacketRepair.Encoder()).ToArray();
        var receivers = Enumerable.Range(0,15).Select(_=>new PacketRepair.Receiver()).ToArray();
        var pacing = Enumerable.Range(0,15).Select(_=>new PacketPacing()).ToArray();
        long recovered=0, admitted=0, cost=0, attempts=0, originals=0;
        for (int group=0;group<Seconds*2;group++)
        {
            long now=group*500L;
            for(int j=0;j<15;j++)
            {
                int k=(group+j)%15;
                var tx=senders[k];
                var rx=receivers[k];
                var peer=pacing[k];
                ulong n=(ulong)group*2+1;
                var a=BondTransport.Frame(BitConverter.GetBytes(n),n);
                var b=BondTransport.Frame(BitConverter.GetBytes(n+1),n+1);
                tx.Push(a,now);
                var parity=tx.Push(b,now+50)!;
                double loss=(group/120)%3==0 ? .25 : 0;
                peer.Copies(PacketPolicy.Extreme,new PathQuality(80,5,loss,12),now,false);
                bool extra(byte[] f,long at)
                {
                    attempts++;
                    if (!cap.Reserve(peer.Budget,f.Length,true,at)) return false;
                    admitted++; cost+=f.Length+ExtraLimiter.Envelope;
                    return true;
                }
                bool copyA=extra(a,now), copyB=extra(b,now);
                bool repair=extra(parity,now);
                bool missing=(group+k)%5==0 && repair;
                if (!missing && rx.Admit(a,true,now).Original==null) throw new Exception("first lost");
                if (rx.Admit(b,true,now+50).Original==null) throw new Exception("second lost");
                if (repair)
                {
                    var repaired=rx.Admit(parity,true,now+80).Repaired;
                    if (missing ? repaired?.SequenceEqual(a)!=true : repaired!=null) throw new Exception("repair mismatch");
                    if (missing) recovered++;
                }
                if ((copyA && !rx.Admit(a,true,now+90).Duplicate) ||
                    (copyB && !rx.Admit(b,true,now+90).Duplicate)) throw new Exception("replay");
                originals+=2;
                if (group%4==0) rx.Expire(now+100);
            }
            if(admitted>200+800*(now/1000d) || cost>122880+491520*(now/1000d)) throw new Exception("budget");
        }
        if(recovered==0 || admitted!=attempts) throw new Exception("soak branch not exercised");
        Console.WriteLine($"PASS virtual 24h guests=15 frames={originals} extraAttempts={attempts} admitted={admitted} recovered={recovered} chargedBytes={cost}");
    }
}
