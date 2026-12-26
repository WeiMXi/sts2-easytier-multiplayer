using System.Buffers.Binary;
namespace ManagedProof;

// Local failure history survives rapid reconnects. Never hold back the last usable path.
internal sealed class RelayHealth
{
    private int failures;
    private long connected, failed;
    private bool denied;
    internal void Connected(long now) => connected = now;
    internal void Reset() { failures = 0; denied = false; }
    internal void Failure(long now, int status = 0)
    {
        if (connected != 0 && now - connected >= 60000) Reset();
        connected = 0;
        failed = now;
        denied = status is 401 or 403 or 404 or 410;
        failures = Math.Min(32, failures + 1);
    }
    internal int Penalty(long now) => now-failed >= 60000 ? 0 : Math.Min(120, failures * 12);
    internal int Delay(bool alternative)
    {
        if (!alternative) return 1000;
        if (denied) return 900000;
        return failures switch { >= 8 => 180000, >= 5 => 60000, >= 3 => 15000, _ => 1000 };
    }
}

// Separate advisory channel on the existing room probe ports. Never sends addresses.
// V1 length is 8 + 12*n, distinct from the legacy 17-byte lease/probe frames.
internal sealed class RoomRouting
{
    internal const byte Tag=0xe1;
    internal const int MaxRows=64, FreshMs=35000;
    internal readonly record struct Row(ushort Lane, bool Ready, bool Preferred, int Rtt,
        int Jitter, int LossBp, int Penalty, int Votes, int Seen)
    {
        internal int Bias => Ready ? Math.Clamp((Rtt + 2*Jitter)/8 + LossBp/25 +
            Penalty/2 - (Preferred?12:0), 0, 95) : 95;
    }
    private sealed record Report(uint Number, long At, Row[] Rows);
    private Report? current;
    private uint sequence;
    internal long NextSend, NextLog;
    private long earliestSend, earliestLog;
    internal void Sent(long now) { NextSend=now+10000; earliestSend=now+2000; }
    internal void Logged(long now) { NextLog=now+30000; earliestLog=now+2000; }
    internal void RouteChanged()
    {
        // Coalesce repeated changes without losing the final update or bypassing the rate limit.
        NextSend = Math.Min(NextSend, earliestSend);
        NextLog = Math.Min(NextLog, earliestLog);
    }
    internal int Previous = -2;
    internal bool Fresh(long now) => Volatile.Read(ref current) is {} r && now-r.At < FreshMs;
    internal Row? Find(int lane,long now)
    {
        var r=Volatile.Read(ref current);
        if(r!=null && now-r.At < FreshMs)
            foreach(var item in r.Rows) if(item.Lane==lane)return item;
        return null;
    }
    internal byte[] Encode(ReadOnlySpan<Row> rows, bool host)
    {
        if(rows.Length is 0 or > MaxRows) throw new ArgumentOutOfRangeException(nameof(rows));
        var frame=new byte[8+12*rows.Length];
        frame[0]=Tag;frame[1]=1;frame[2]=(byte)(host?1:0);frame[3]=(byte)rows.Length;
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(4),unchecked(++sequence));
        int offset=8;
        foreach(var row in rows)
        {
            var d=frame.AsSpan(offset,12);
            BinaryPrimitives.WriteUInt16LittleEndian(d,row.Lane);
            d[2]=(byte)((row.Ready?1:0)|(row.Preferred?2:0));
            d[3]=(byte)Math.Clamp(row.Penalty,0,120);
            BinaryPrimitives.WriteUInt16LittleEndian(d[4..],(ushort)Math.Clamp(row.Rtt,0,60000));
            BinaryPrimitives.WriteUInt16LittleEndian(d[6..],(ushort)Math.Clamp(row.Jitter,0,60000));
            BinaryPrimitives.WriteUInt16LittleEndian(d[8..],(ushort)Math.Clamp(row.LossBp,0,10000));
            if(host){d[10]=(byte)Math.Min(16,row.Votes);d[11]=(byte)Math.Min(16,row.Seen);}
            offset+=12;
        }
        return frame;
    }
    internal bool Receive(ReadOnlySpan<byte> frame,bool fromHost,long now)
    {
        if(frame.Length<8 || frame[0]!=Tag || frame[1]!=1 || frame[2]!=(fromHost?1:0) ||
            frame[3] is 0 or > MaxRows || frame.Length!=8+frame[3]*12)return false;
        uint seq=BinaryPrimitives.ReadUInt32LittleEndian(frame[4..]);
        lock(this)
        {
            if(current is {} prior && now-prior.At<FreshMs &&
                (now-prior.At<750 || unchecked((int)(seq-prior.Number))<=0))return false;
            var rows=new Row[frame[3]];
            bool preferred=false;
            for(int i=0;i<rows.Length;i++)
            {
                var d=frame.Slice(8+i*12,12);
                ushort lane=BinaryPrimitives.ReadUInt16LittleEndian(d);
                int loss=BinaryPrimitives.ReadUInt16LittleEndian(d[8..]);
                if(d[2] is 2 or >3 || d[3]>120 || loss>10000 || d[10]>d[11] || d[11]>16 ||
                    (!fromHost && d[11]!=0) || (preferred && d[2]==3))return false;
                for(int j=0;j<i;j++)if(rows[j].Lane==lane)return false;
                preferred |= d[2]==3;
                rows[i]=new(lane,d[2]!=0,d[2]==3,BinaryPrimitives.ReadUInt16LittleEndian(d[4..]),
                    BinaryPrimitives.ReadUInt16LittleEndian(d[6..]),loss,d[3],d[10],d[11]);
            }
            Volatile.Write(ref current,new Report(seq,now,rows));
            return true;
        }
    }
}
