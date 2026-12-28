using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Threading.Channels;

namespace ManagedProof;

// One endpoint pair scoped to the running ENet service, never a second game session.
// All probe handling is on the game thread; the bounded queue decouples UDP workers.
internal sealed class SteamBackupPipe(ulong remoteSteam, Guid local, Guid remote)
{
    internal const int Header = 45, MaxFrame = 1416, MaxWire = Header + MaxFrame;
    private const uint Magic = 0x31425453, BlockParityMagic = 0x53425435; // STB1 / SBT5
    private const byte Ping = 1, Ack = 2, Game = 3;
    private long lastAck = -100_000, challengeAt = -100_000;
    private long _rx, _tx, _rxBytes, _txBytes;
    internal long Rx => Interlocked.Read(ref _rx);
    internal long Tx => Interlocked.Read(ref _tx);
    internal long RxBytes => Interlocked.Read(ref _rxBytes);
    internal long TxBytes => Interlocked.Read(ref _txBytes);
    private readonly Dictionary<ulong,long> outstanding=new(3);
    private int closed;
    private readonly Channel<(byte[] Frame,long At)> pending = Channel.CreateBounded<(byte[],long)>(
        new BoundedChannelOptions(48) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });

    internal bool Ready(long now) => Volatile.Read(ref closed) == 0 &&
        now - Interlocked.Read(ref lastAck) is >= 0 and < 3_500;
    internal void Close() { Volatile.Write(ref closed,1); pending.Writer.TryComplete(); }
    internal static int Copies(ulong sequence) => sequence != 0 && sequence % 5 == 0 ? 2 : 1;

    internal bool Offer(byte[] frame,long now) => Ready(now) && IsGame(frame) && pending.Writer.TryWrite((frame,now));

    private static bool IsGame(byte[] frame)
    {
        if (frame.Length is <= 12 or > MaxFrame || PacketRepair.Number(frame) == 0) return false;
        uint tag = BinaryPrimitives.ReadUInt32LittleEndian(frame);
        if (tag == PacketRepair.Game) return frame.Length <= 1412;
        return tag == BlockParityMagic && frame.Length >= 17;
    }

    internal byte[]? Probe(long now)
    {
        if (Volatile.Read(ref closed) != 0 || now - challengeAt < 900) return null;
        challengeAt = now;
        foreach(var old in outstanding.Where(p=>now-p.Value>=1_800).ToArray())
            outstanding.Remove(old.Key);
        ulong challenge;
        do { challenge = BinaryPrimitives.ReadUInt64LittleEndian(RandomNumberGenerator.GetBytes(8)); }
        while (challenge == 0 || outstanding.ContainsKey(challenge));
        outstanding[challenge]=now;
        return Write(Ping,challenge,[]);
    }

    internal int Pump(long now, int slots, Func<byte[],bool> send)
    {
        int sent = 0;
        while (sent+2 <= slots && pending.Reader.TryRead(out var item))
        {
            if (!Ready(now) || now - item.At is < 0 or >=300) continue;
            var wire = Write(Game,0,item.Frame);
            if (!send(wire)) break;
            Interlocked.Increment(ref _tx);
            Interlocked.Add(ref _txBytes, wire.Length);
            sent++;
            bool isBlockParity = BinaryPrimitives.ReadUInt32LittleEndian(item.Frame) == BlockParityMagic;
            if (!isBlockParity && Copies(PacketRepair.Number(item.Frame)) == 2)
            {
                if (!send(wire)) break;
                Interlocked.Increment(ref _tx);
                Interlocked.Add(ref _txBytes, wire.Length);
                sent++;
            }
        }
        return sent;
    }

    internal (byte[]? Reply,byte[]? Frame) Receive(ulong sender, byte[] wire,long now)
    {
        if (sender != remoteSteam || Volatile.Read(ref closed) != 0 ||
            wire.Length is <Header or >MaxWire || BinaryPrimitives.ReadUInt32LittleEndian(wire) != Magic ||
            new Guid(wire.AsSpan(5,16)) != remote || new Guid(wire.AsSpan(21,16)) != local) return default;
        byte kind = wire[4];
        ulong nonce = BinaryPrimitives.ReadUInt64LittleEndian(wire.AsSpan(37,8));
        if (wire.Length == Header && nonce != 0)
        {
            if (kind == Ping)
            {
                Interlocked.Increment(ref _rx);
                Interlocked.Add(ref _rxBytes, wire.Length);
                return (Write(Ack,nonce,[]),null);
            }
            if (kind == Ack && outstanding.Remove(nonce,out long sentAt) && now-sentAt is >=0 and <1_800)
            {
                Interlocked.Increment(ref _rx);
                Interlocked.Add(ref _rxBytes, wire.Length);
                Interlocked.Exchange(ref lastAck, now);
            }
            return default;
        }
        if (kind != Game || nonce != 0 || !Ready(now)) return default;
        var frame = wire[Header..];
        if (!IsGame(frame)) return default;
        Interlocked.Increment(ref _rx);
        Interlocked.Add(ref _rxBytes, wire.Length);
        return (null,frame);
    }

    private byte[] Write(byte type,ulong nonce,byte[] payload)
    {
        var packet = new byte[Header+payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(packet,Magic);
        packet[4] = type;
        local.TryWriteBytes(packet.AsSpan(5,16));
        remote.TryWriteBytes(packet.AsSpan(21,16));
        BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(37,8),nonce);
        payload.CopyTo(packet,Header);
        return packet;
    }
}

// Steam is an optional lane. Share each game-thread send budget between the
// currently attached peers without skipping their independent probes.
internal static class SteamBackupSendBudget
{
    internal const int Total = 96, PerPeer = 16;

    internal static void Pump(int count, ref int nextStart, Func<int, int, int> visit,
        Func<bool>? yieldFrame=null)
    {
        if (count <= 0) { nextStart = 0; return; }
        int start = (int)((uint)nextStart % (uint)count);
        nextStart = (start + 1) % count;
        int remaining = Total;
        for (int offset = 0; offset < count; offset++)
        {
            int peer = (start + offset) % count;
            if(offset>0 && yieldFrame?.Invoke()==true)
            {
                nextStart=peer;
                break;
            }
            // Keep visiting with zero slots, because probing is independent
            // of the data budget and must run even for the last peer.
            int allowance = Math.Min(remaining, PerPeer);
            remaining -= visit(peer, allowance);
        }
    }
}

internal sealed class SteamPollCadence
{
    private long nextIdentity, nextRead;
    private bool busy;
    internal void Reset() { nextIdentity=nextRead=0; busy=false; }
    internal bool RefreshIdentity(long now,ulong cached)
    {
        if(cached!=0 && now<nextIdentity)return false;
        nextIdentity=now+250;
        return true;
    }
    // Steamworks.NET requires the array length to match nMaxMessages exactly.
    private readonly IntPtr[] normalBatch=new IntPtr[32], busyBatch=new IntPtr[96];
    internal IntPtr[] ReadBuffer(long now) => now<nextRead ? Array.Empty<IntPtr>() : busy ? busyBatch : normalBatch;
    internal void Read(long now,int count,int limit)
    {
        nextRead=count==0 ? now+12 : now;
        busy=count>=limit;
    }
}
