using System.Buffers.Binary;
namespace ManagedProof;

// One experiment per peer. Only natural reconnects with a verified alternate
// can enter a trial. Zero disables framework keepalives, never relay pings.
internal sealed class RelayCircuit
{
    private int baseline, trials, shortRuns;
    private long until;
    internal int Seconds { get; private set; } = 30;
    internal long Remaining(long now) => Math.Max(0, Interlocked.Read(ref until) - now);
    internal void Reset()
    {
        baseline = trials = shortRuns = 0;
        Seconds = 30;
        Interlocked.Exchange(ref until, 0);
    }

    internal long RetryRemaining(long now, bool alternate) => alternate ? Remaining(now) : 0;

    internal void Connected()
    {
        if (Seconds != 30) trials++;
    }

    internal void Interrupted(long now, long uptime, bool prematureWss)
    {
        if (uptime >= 90000) { Reset(); return; }
        if (Seconds == 30 && trials == 0)
            baseline = prematureWss && uptime is >= 28000 and <= 32000 ? baseline + 1 : 0;
        if (uptime >= 60000) { shortRuns = 0; return; }
        shortRuns++;
        if (shortRuns >= 5)
            Interlocked.Exchange(ref until, now + (shortRuns >= 7 ? 900000 : 600000));
    }

    internal int Prepare(bool alternate)
    {
        Seconds = alternate && baseline >= 2 && trials < 3
            ? trials switch { 0 => 15, 1 => 45, _ => 0 }
            : 30;
        return Seconds;
    }
}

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
    // Optional sequenced companion to a v1 host report. Legacy readers skip its tag.
    internal const byte BackupTag=0xe2;
    private sealed record Report(uint Number, long At, Row[] Rows, int Common=-1,
        int Primary=-1, int Backup=-1, bool HasPlan=false);
    internal bool HasPlan(long now) => Volatile.Read(ref current) is {HasPlan:true} r && now-r.At<FreshMs;
    internal bool HostHot(int lane,long now) => Volatile.Read(ref current) is {HasPlan:true} r &&
        now-r.At<FreshMs && (lane==r.Primary || lane==r.Backup);
    internal int Common(long now) => Volatile.Read(ref current) is {} r && now-r.At<FreshMs ? r.Common : -1;
    internal byte[] BackupFrame(int lane,int primary=-1,int backup=-1)
    {
        byte[] frame=[BackupTag,1,0,0,0,0,0,0,0,0,0,0];
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(2),sequence);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(6),unchecked((ushort)lane));
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(8),unchecked((ushort)primary));
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(10),unchecked((ushort)backup));
        return frame;
    }
    internal bool AcceptBackup(ReadOnlySpan<byte> data,long now)
    {
        if(data.Length!=12 || data[0]!=BackupTag || data[1]!=1)return false;
        lock(this)
        {
            if(current is not {} r || r.HasPlan || now-r.At>=FreshMs ||
                BinaryPrimitives.ReadUInt32LittleEndian(data[2..])!=r.Number)return false;
            static int ReadLane(ReadOnlySpan<byte> bytes,Row[] rows)
            {
                int id=BinaryPrimitives.ReadUInt16LittleEndian(bytes);
                if(id==ushort.MaxValue)return -1;
                foreach(var row in rows) if(row.Lane==id && row.Ready)return id;
                return -2;
            }
            int lane=ReadLane(data[6..],r.Rows),primary=ReadLane(data[8..],r.Rows),backup=ReadLane(data[10..],r.Rows);
            if(lane< -1 || primary< -1 || backup< -1 || (primary>=0 && primary==backup))return false;
            Volatile.Write(ref current,r with {Common=lane,Primary=primary,Backup=backup,HasPlan=true});
            return true;
        }
    }
    private Report? current;
    private uint sequence;
    internal long NextSend, NextLog, NextPressureLog;
    private long nextDetail;
    internal bool DetailDue(long now)
    {
        if(now<nextDetail)return false;
        nextDetail=now+60000;
        return true;
    }
    private long earliestSend, earliestLog;
    internal void Sent(long now) { NextSend=now+10000; earliestSend=now+2000; }
    internal void Logged(long now) { NextLog=now+30000; earliestLog=now+2000; }
    internal void RouteChanged()
    {
        // Coalesce repeated changes without losing the final update or bypassing the rate limit.
        NextSend = Math.Min(NextSend, earliestSend);
        NextLog = Math.Min(NextLog, earliestLog);
    }
    internal bool Measured;
    internal int Previous = -2, LastCommon = -1, LastBackup = -1;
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
