using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;

namespace ManagedProof;

// Keep only small consistent per-exit deltas, never persist public addresses.
// Observations from different sockets are not subtracted from one another.
internal sealed class DirectDrift
{
    private readonly Dictionary<IPAddress,(sbyte Step,int Hits,long At)> history=new();
    private readonly Dictionary<IPAddress,ExitRate> rates=new();
    internal sbyte Rate(IPAddress address,long now,long gap,int delta)
    {
        if(!rates.TryGetValue(address,out var fit))
        {
            if(rates.Count>=12) rates.Remove(rates.Keys.First());
            rates[address]=fit=new();
        }
        return fit.Observe(now,gap,delta);
    }
    internal sbyte Learn(IPEndPoint[] samples,long now)
    {
        if (samples.Length==0) return 0;
        var address=samples[0].Address;
        if (!history.TryGetValue(address,out var prior) || now-prior.At>300000) prior=default;
        if (samples.Length<2) return prior.Hits>=2?prior.Step:(sbyte)0;
        int delta=samples[^1].Port-samples[^2].Port;
        if (delta==0 || Math.Abs(delta)>8 ||
            samples.Length>=3 && ManagedStun.EstimatePortStep(samples[^3].Port,samples[^2].Port,samples[^1].Port)==0)
        {
            history.Remove(address);
            return 0;
        }
        if (history.Count>=12 && !history.ContainsKey(address))
            history.Remove(history.MinBy(p=>p.Value.At).Key);
        int hits=prior.Step==delta?Math.Min(3,prior.Hits+1):1;
        history[address]=((sbyte)delta,hits,now);
        return hits>=2?(sbyte)delta:(sbyte)0;
    }
}

// Fixed-size optional offer on the existing reliable channel. Guest then host
// offers are bound to the ECDH transcript before any candidate can be used.
internal sealed record DirectExits(ushort TcpPort, (IPEndPoint Address,sbyte Step)[] Rows)
{
    internal IPAddress? TcpAddress {get;init;}
    internal sbyte[] Rates {get;init;}=[];
    internal ushort[] Ages {get;init;}=[];
    internal bool Timing=>Rates.Length>0 && Rates.Any(rate=>rate!=0);
    internal static bool Modern(byte[] nonce)=>Capable(nonce) && nonce.AsSpan(4,3).SequenceEqual("TM2"u8);
    internal static byte[] Hello(bool capable,bool modern=true)
    {
        byte[] nonce=RandomNumberGenerator.GetBytes(16);
        if (capable) "SLX1"u8.CopyTo(nonce);
        if (capable && modern) "TM2"u8.CopyTo(nonce.AsSpan(4));
        return nonce;
    }
    internal static bool Capable(byte[] nonce) => nonce.Length==16 && nonce.AsSpan().StartsWith("SLX1"u8);

    internal static byte[] Bind(byte[] epoch,bool host,byte[]? local,byte[]? peer)
    {
        if(local is not {Length:64} || peer is not {Length:64})
            throw new InvalidOperationException("Missing direct offer");
        return SHA256.HashData([..epoch,..(host?peer:local),..(host?local:peer)]);
    }

    internal byte[] Encode(bool modern=false)
    {
        var data=new byte[64];
        data[0]=1;
        data[1]=(byte)Rows.Length;
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(2),TcpPort);
        for(int i=0;i<Rows.Length;i++)
        {
            var span=data.AsSpan(4+i*7,7);
            Rows[i].Address.Address.TryWriteBytes(span,out _);
            BinaryPrimitives.WriteUInt16BigEndian(span[4..],(ushort)Rows[i].Address.Port);
            span[6]=unchecked((byte)Rows[i].Step);
        }
        if(modern)
        {
            data[32]=2;
            TcpAddress?.TryWriteBytes(data.AsSpan(33,4),out _);
            for(int i=0;i<Rows.Length && i<Rates.Length && i<Ages.Length;i++)
            {
                data[37+i*3]=unchecked((byte)Rates[i]);
                BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(38+i*3),Ages[i]);
            }
        }
        return data;
    }
    internal static DirectExits? Decode(byte[] data,bool modern=false)
    {
        if(data.Length!=64 || data[0]!=1 || data[1]>4 ||
            data.AsSpan(4+7*data[1],28-7*data[1]).IndexOfAnyExcept((byte)0)>=0) return null;
        ushort port=BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(2));
        if(port is >0 and <1024) return null;
        var rows=new (IPEndPoint Address,sbyte Step)[data[1]];
        var seen=new HashSet<IPAddress>();
        for(int i=0;i<rows.Length;i++)
        {
            var item=data.AsSpan(4+i*7,7);
            var ep=new IPEndPoint(new IPAddress(item[..4]),BinaryPrimitives.ReadUInt16BigEndian(item[4..]));
            var step=unchecked((sbyte)item[6]);
            if(!ManagedStun.ValidCandidate(ep) || step is < -8 or >8 || !seen.Add(ep.Address)) return null;
            rows[i]=(ep,step);
        }
        if(!modern)return data.AsSpan(32).IndexOfAnyExcept((byte)0)>=0?null:new(port,rows);
        if(data[32]!=2 || data.AsSpan(37+rows.Length*3).IndexOfAnyExcept((byte)0)>=0)return null;
        var ip=new IPAddress(data.AsSpan(33,4));
        if(!ip.Equals(IPAddress.Any) && (port==0 || !RelayDiscovery.PublicV4(ip)))return null;
        var rates=new sbyte[rows.Length];
        var ages=new ushort[rows.Length];
        for(int i=0;i<rows.Length;i++)
        {
            rates[i]=unchecked((sbyte)data[37+i*3]);
            ages[i]=BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(38+i*3));
            if(rates[i] is <-32 or >32)return null;
        }
        return new(port,rows){ TcpAddress=ip.Equals(IPAddress.Any)?null:ip,Rates=rates,Ages=ages };
    }

    internal static void AddPredictions(List<IPEndPoint> candidates, (IPEndPoint Address,sbyte Step)[] exits,int budget=12)
    {
        var groups=exits.Where(x=>x.Step!=0)
            .Select(x=>ManagedStun.ExpandPredictedEndpoints(x.Address,x.Step)).ToArray();
        int limit=Math.Min(candidates.Count+Math.Clamp(budget,0,12),ManagedDirectPath.MaxCandidates);
        for(int i=0;i<12;i++)
            foreach(var group in groups)
                if(i<group.Length && candidates.Count<limit && !candidates.Contains(group[i])) candidates.Add(group[i]);
    }
}
