using System.Buffers.Binary;

namespace ManagedProof;

// Two consecutive game frames plus one XOR repair. Only used inside authenticated
// room transports. Original game frames keep the existing wire format.
internal static class PacketRepair
{
    internal const uint Game = 0x53425433, Parity = 0x53425434;
    private const int Header = 12;
    internal static ulong Number(byte[] data) => BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(4));
    internal static bool IsParity(byte[] data) => BinaryPrimitives.ReadUInt32LittleEndian(data) == Parity;
    private static byte[] Allocate(uint tag,ulong number,int length)
    {
        var result = new byte[length];
        BinaryPrimitives.WriteUInt32LittleEndian(result,tag);
        BinaryPrimitives.WriteUInt64LittleEndian(result.AsSpan(4),number);
        return result;
    }

    internal sealed class Encoder
    {
        private byte[]? first;
        private long started;
        internal void Expire(long now)
        {
            lock(this) if (now-started>250) first=null;
        }
        internal byte[]? Push(byte[] frame,long now)
        {
            lock(this) return Encode(frame,now);
        }
        private byte[]? Encode(byte[] frame,long now)
        {
            ulong n = Number(frame);
            if ((n & 1) != 0)
            {
                first = frame;
                started = now;
                return null;
            }
            var a = first;
            first = null;
            if (a == null || Number(a)+1 != n || now-started > 250) return null;
            var parity = Allocate(Parity,n,Math.Max(a.Length,frame.Length)+2);
            BinaryPrimitives.WriteUInt16LittleEndian(parity.AsSpan(Header),(ushort)(a.Length ^ frame.Length));
            for (int i=Header; i<a.Length; i++) parity[i+2] = a[i];
            for (int i=Header; i<frame.Length; i++) parity[i+2] ^= frame[i];
            return parity;
        }
    }

    internal sealed class Decoder
    {
        private readonly (ulong End,long At,byte[]? Data)[] pairs = new (ulong,long,byte[]?)[65];
        // The 128-sequence replay window can straddle 65 pairs. A 32-pair
        // ring let newer traffic evict a still recoverable reordered frame.
        internal void Expire(long now)
        {
            foreach (ref var slot in pairs.AsSpan())
                if (slot.Data!=null && now-slot.At>1200) slot.Data=null;
        }
        // Called under the same lock as sequence admission. A completed pair has
        // a tombstone so delayed parity cannot start another reconstruction.
        internal byte[]? Push(byte[] frame,long now)
        {
            ulong n = Number(frame);
            bool parity = IsParity(frame);
            if (n==0 || n==ulong.MaxValue || parity && ((n & 1)!=0 || frame.Length is <15 or >1414))
                return null;
            ulong end = n+(n&1);
            ref var slot = ref pairs[(int)((end>>1)%(ulong)pairs.Length)];
            if (end < slot.End) return null;
            if (end != slot.End)
            {
                slot=(end,now,frame);
                return null;
            }
            var other=slot.Data;
            if (other is null || now-slot.At>1200 || (parity && IsParity(other))) return null;
            if (!parity && !IsParity(other) && Number(other)==n) return null;
            slot.Data=null;
            if (!parity && !IsParity(other)) return null;
            var check = parity ? frame : other;
            var known = parity ? other : frame;
            int len = BinaryPrimitives.ReadUInt16LittleEndian(check.AsSpan(Header)) ^ known.Length;
            if (len is <13 or >1412 || Math.Max(known.Length,len)+2 != check.Length) return null;
            var result=Allocate(Game,Number(known)==end ? end-1 : end,len);
            for (int i=Header;i<len;i++)
                result[i]=(byte)(check[i+2] ^ (i<known.Length ? known[i] : 0));
            return result;
        }
    }
    internal sealed class Receiver
    {
        private readonly BondTransport.SequenceWindow seen = new();
        private Decoder? decoder;
        internal void Expire(long now)
        {
            lock(this) decoder?.Expire(now);
        }
        internal (byte[]? Original,byte[]? Repaired,bool Duplicate) Admit(byte[] frame,bool fec,long now)
        {
            if (frame.Length is <13 or >1414) return default;
            bool parity=IsParity(frame);
            if (parity ? !fec : frame.Length>1412 || BinaryPrimitives.ReadUInt32LittleEndian(frame)!=Game)
                return default;
            lock(this)
            {
                if (!parity && !seen.Accept(Number(frame))) return (null,null,true);
                byte[]? repair = fec ? (decoder ??= new Decoder()).Push(frame,now) : null;
                if (repair!=null && !seen.Accept(Number(repair))) repair=null;
                return (parity ? null : frame,repair,false);
            }
        }
    }
}
