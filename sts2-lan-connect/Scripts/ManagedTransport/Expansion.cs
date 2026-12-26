using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Endpoint=ManagedProof.RelayDiscovery.Endpoint;

namespace ManagedProof;

// Immutable endpoint bindings. The small lane number is for HUD and E1 quality only.
// E3 control always matches the entire room-local identifier against a local allowlist.
internal sealed class Expansion
{
    internal const byte Tag=0xe3;
    internal const int Header=24, RowSize=11, Lifetime=18000, RescueLifetime=90000;
    internal const byte Live=1, Protected=2, Verified=4, Original=8, Alternate=16;
    internal readonly record struct Row(ulong Id,byte Flags,ushort Cost)
    {
        internal bool Has(byte flag)=>(Flags&flag)!=0;
    }
    internal sealed record Plan(long At,uint Seq,ulong Trial,ulong Rescue,Dictionary<ulong,Row> Rows)
    {
        internal Row Get(ulong key)=>Rows.GetValueOrDefault(key);
        internal ulong Second=>Rows.Values.FirstOrDefault(row=>row.Has(Alternate)).Id;
    }
    private Plan? current;
    private uint sequence;
    internal Plan? Read(long now,int lifetime=Lifetime) =>
        Volatile.Read(ref current) is {} p && now-p.At<lifetime ? p : null;

    internal static ulong Id(string room,string key) => BinaryPrimitives.ReadUInt64LittleEndian(
        SHA256.HashData(Encoding.UTF8.GetBytes("room-expansion-v1/"+room+"/"+key)));

    internal static (int Lane,string Key,Endpoint Endpoint)[] Extend(
        (int Lane,string Key,Endpoint Endpoint)[] initial,string room,string[] roomKeys,
        IEnumerable<Endpoint> local,Func<Uri,string> key)
    {
        var seen=roomKeys.ToHashSet();
        var output=initial.ToList();
        var lanes=initial.Select(p=>p.Lane).ToHashSet();
        foreach(var ep in local)
        {
            if(output.Count>=RoomRouting.MaxRows)break;
            string k=key(ep.Uri);
            if(!seen.Add(k))continue;
            ulong id=Id(room,k);
            int lane=32768+(int)(id%32767);
            if(id!=0 && lanes.Add(lane))output.Add((lane,k,ep));
        }
        return output.ToArray();
    }

    internal byte[] Encode(bool host,ulong trial,ulong rescue,Row[] rows)
    {
        byte[] data=new byte[Header+rows.Length*RowSize];
        data[0]=Tag;data[1]=1;data[2]=(byte)(host?1:0);data[3]=(byte)rows.Length;
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4),unchecked(++sequence));
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(8),trial);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(16),rescue);
        int i=Header;
        foreach(var row in rows)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(i),row.Id);
            data[i+8]=row.Flags;
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(i+9),row.Cost);
            i+=RowSize;
        }
        return data;
    }

    internal bool Accept(ReadOnlySpan<byte> data,bool fromHost,long now)
    {
        if(data.Length<Header || data[0]!=Tag || data[1]!=1 || data[2]!=(fromHost?1:0) ||
            data[3] is 0 or >RoomRouting.MaxRows || data.Length!=Header+RowSize*data[3])return false;
        uint number=BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        ulong trial=BinaryPrimitives.ReadUInt64LittleEndian(data[8..]),rescue=BinaryPrimitives.ReadUInt64LittleEndian(data[16..]);
        if(!fromHost && rescue!=0)return false;
        lock(this)
        {
            // A restarted sender begins at one. Keep the sequence fence for
            // the whole recovery window, including the offline fallback period.
            if(current is {} previous && now-previous.At<RescueLifetime &&
                (now-previous.At<500 || unchecked((int)(number-previous.Seq))<=0))return false;
            var rows=new Dictionary<ulong,Row>();
            bool hasSecond=false;
            for(int i=Header;i<data.Length;i+=RowSize)
            {
                ulong id=BinaryPrimitives.ReadUInt64LittleEndian(data[i..]);
                byte flags=data[i+8];
                if((flags&Alternate)!=0)
                {
                    if(!fromHost || hasSecond || rescue==0 || id==rescue || (flags&Live)!=0)return false;
                    hasSecond=true;
                }
                if(id==0 || flags>31 || !rows.TryAdd(id,new(id,flags,BinaryPrimitives.ReadUInt16LittleEndian(data[(i+9)..]))))return false;
            }
            if(trial!=0 && !rows.ContainsKey(trial) || rescue!=0 && !rows.ContainsKey(rescue))return false;
            Volatile.Write(ref current,new Plan(now,number,trial,rescue,rows));
            return true;
        }
    }

    internal static int Interval(int usable,bool weak) =>
        usable<=1 ? 5000 : usable==2 ? 10000 : weak ? 20000 : usable>=4 ? 120000 : 60000;
}
