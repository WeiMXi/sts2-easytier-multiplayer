using ManagedProof;

// In-memory one-route test. Feed the shipping policy, encoder, decoder and replay
// window with the same original losses in every run. No ENet retransmits modeled.
internal static class WeakLinkChecks
{
    internal static void Run()
    {
        foreach (var (pattern,loss) in new[]{("clean",0),("random10",10),("random25",25),("burst",10)})
        {
            int baseline=0;
            foreach (var policy in new[]{PacketPolicy.Single,PacketPolicy.Smart,PacketPolicy.Stable,PacketPolicy.Extreme})
            {
                var result = Replay(policy,loss,pattern=="burst");
                if (policy==PacketPolicy.Single) baseline=result.Missing;
                if (loss==0 && result.Missing!=0 || result.Missing>baseline ||
                    loss>0 && policy!=PacketPolicy.Single && result.Missing>=baseline ||
                    pattern=="random10" && policy==PacketPolicy.Smart && result.Repaired==0 ||
                    pattern=="random25" && policy==PacketPolicy.Extreme && result.Repaired==0)
                    throw new Exception($"Unexpected delivery for {pattern} {policy}");
                Console.WriteLine($"PASS weak pattern={pattern} policy={policy} sent=2000 missing={result.Missing} repaired={result.Repaired} baseBytes={result.Base} extraBytes={result.Extra}");
            }
        }
    }

    private static (int Missing,int Repaired,int Base,int Extra) Replay(PacketPolicy policy,int loss,bool burst)
    {
        var random = new Random(2601);
        var pacing = new PacketPacing();
        var limiter = new ExtraLimiter();
        var encoder = new PacketRepair.Encoder();
        var receiver = new PacketRepair.Receiver();
        var expected = new Dictionary<ulong,byte[]>();
        var packets = new List<(long At,byte[] Data)>();
        int original=0, extra=0, repaired=0;
        for (int i=0;i<2000;i++)
        {
            long now = i*60;
            byte[] data = new byte[random.Next(40,480)];
            random.NextBytes(data);
            byte[] frame = BondTransport.Frame(data,(ulong)i+1);
            expected.Add((ulong)i+1,frame);
            var quality = new PathQuality(110,12,loss/100d,12);
            bool smart = policy == PacketPolicy.Smart;
            pacing.Availability.Observe(true, now);
            pacing.Budget.Update(policy, quality, now, false);
            int copies = smart
                ? AdaptiveAvailability.TargetCopies(pacing.Availability.Tier,(ulong)i+1,0)
                : pacing.Copies(policy,quality,now,false);
            var repeat = smart && copies >= 2 ? pacing.SmartRepeat(frame,quality,now,false) : frame;
            var parity = policy == PacketPolicy.Extreme ? encoder.Push(frame,now) : null;
            for (int lane=0;lane<3;lane++)
            {
                long at = now+lane*20;
                bool drop = burst ? at%1000<100 : random.Next(100)<loss;
                int lag=random.Next(30,151);
                byte[]? message = lane==0 ? frame : lane==1 && copies>=2 ? repeat : lane==2 ? parity : null;
                if (message==null) continue;
                if (lane==0) original+=message.Length;
                else if (limiter.Reserve(pacing.Budget,message.Length,true,at)) extra+=message.Length;
                else continue;
                if (!drop) packets.Add((at+lag,message));
            }
        }
        void Accept(byte[]? data)
        {
            if (data==null) return;
            if (!expected.Remove(PacketRepair.Number(data),out var sent) || !sent.SequenceEqual(data))
                throw new Exception("Duplicate or incorrect game payload");
        }
        foreach(var packet in packets.OrderBy(p=>p.At))
        {
            var output=receiver.Admit(packet.Data,policy is PacketPolicy.Extreme or PacketPolicy.Smart,packet.At);
            Accept(output.Original);
            Accept(output.Repaired);
            if (output.Repaired!=null) repaired++;
        }
        return (expected.Count,repaired,original,extra);
    }
}
