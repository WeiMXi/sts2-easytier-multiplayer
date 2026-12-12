using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace ManagedProof;

internal static class Wire
{
    internal static uint Le(ReadOnlySpan<byte> b) => BinaryPrimitives.ReadUInt32LittleEndian(b);
    internal static uint Be(ReadOnlySpan<byte> b) => BinaryPrimitives.ReadUInt32BigEndian(b);
    internal static void Le(Span<byte> b, uint x) => BinaryPrimitives.WriteUInt32LittleEndian(b, x);
    internal static void Be(Span<byte> b, uint x) => BinaryPrimitives.WriteUInt32BigEndian(b, x);
    internal static void Be(Span<byte> b, ushort x) => BinaryPrimitives.WriteUInt16BigEndian(b, x);
    internal static ushort Be16(ReadOnlySpan<byte> b) => BinaryPrimitives.ReadUInt16BigEndian(b);
    internal static ulong Random64() => BinaryPrimitives.ReadUInt64LittleEndian(RandomNumberGenerator.GetBytes(8)) | 1;
    internal static byte[] UTF(string s) => Encoding.UTF8.GetBytes(s);
    internal static byte[] Join(params byte[][] pieces) => pieces.SelectMany(x => x).ToArray();

    // EasyTier's compatibility KDF uses Rust DefaultHasher's SipHash-1-3 with zero keys.
    // This is not a password KDF. Use random provisioned test secrets only.
    private static ulong Sip(ReadOnlySpan<byte> msg)
    {
        ulong a = 0x736f6d6570736575, b = 0x646f72616e646f6d,
              c = 0x6c7967656e657261, d = 0x7465646279746573;
        void Round()
        {
            a += b; b = BitOperations.RotateLeft(b,13) ^ a; a = BitOperations.RotateLeft(a,32);
            c += d; d = BitOperations.RotateLeft(d,16) ^ c;
            a += d; d = BitOperations.RotateLeft(d,21) ^ a;
            c += b; b = BitOperations.RotateLeft(b,17) ^ c; c = BitOperations.RotateLeft(c,32);
        }
        void Add(ulong w) { d ^= w; Round(); a ^= w; }
        int i = 0;
        for (; i + 8 <= msg.Length; i += 8) Add(BinaryPrimitives.ReadUInt64LittleEndian(msg[i..]));
        ulong tail = (ulong)(msg.Length & 255) << 56;
        for (int j = 0; i + j < msg.Length; j++) tail |= (ulong)msg[i+j] << (8*j);
        Add(tail); c ^= 255; Round(); Round(); Round();
        return a ^ b ^ c ^ d;
    }
    internal static byte[] Derive(byte[] seed, int count)
    {
        var result = new byte[count * 8];
        for (int i = 0; i < count; i++)
        {
            BinaryPrimitives.WriteUInt64BigEndian(result.AsSpan(8*i), Sip(seed));
            if (i + 1 < count) seed = Join(seed, result[..(8*(i+1))]);
        }
        return result;
    }

    internal static byte[] V(ulong value)
    {
        var bytes = new List<byte>(10);
        while (value >= 128) { bytes.Add((byte)(value | 128)); value >>= 7; }
        bytes.Add((byte)value);
        return bytes.ToArray();
    }
    internal static byte[] N(int field, ulong value) => Join(V((ulong)field << 3), V(value));
    internal static byte[] B(int field, byte[] value) => Join(V(((ulong)field << 3) | 2), V((ulong)value.Length), value);
    internal static byte[] S(int field, string value) => B(field, UTF(value));

    internal record Field(int Number, int Kind, ulong Scalar, byte[]? Bytes);
    private static ulong TakeVar(ReadOnlySpan<byte> b, ref int p)
    {
        ulong n = 0;
        for (int shift = 0; shift < 64 && p < b.Length; shift += 7)
        {
            byte x = b[p++];
            if (shift == 63 && x > 1) break;
            n |= (ulong)(x & 127) << shift;
            if (x < 128) return n;
        }
        throw new InvalidDataException("Bad protobuf varint");
    }
    internal sealed class Pb(byte[] body)
    {
        internal List<Field> Fields { get; } = Read(body);
        internal ulong Num(int field) => Fields.LastOrDefault(x => x.Number == field && x.Kind == 0)?.Scalar ?? 0;
        internal byte[] Bytes(int field) => Fields.LastOrDefault(x => x.Number == field && x.Kind == 2)?.Bytes ?? [];
        internal IEnumerable<byte[]> Repeated(int field) => Fields.Where(x => x.Number == field && x.Kind == 2).Select(x => x.Bytes!);
        internal string Str(int field) => Encoding.UTF8.GetString(Bytes(field));
        private static List<Field> Read(ReadOnlySpan<byte> data)
        {
            var fields = new List<Field>();
            for (int p = 0; p < data.Length;)
            {
                ulong tag = TakeVar(data,ref p);
                if ((tag >> 3) is 0 or > 536870911 || fields.Count >= 4096) throw new InvalidDataException("Bad field");
                int id = (int)(tag >> 3), kind = (int)(tag & 7);
                if (kind == 0) { fields.Add(new(id, kind, TakeVar(data,ref p), null)); continue; }
                ulong size = kind switch { 1 => 8, 2 => TakeVar(data,ref p), 5 => 4, _ => throw new InvalidDataException("Bad wire type") };
                if (size > (ulong)(data.Length-p)) throw new InvalidDataException("Truncated field");
                if (kind == 2) fields.Add(new(id,kind,0,data.Slice(p,(int)size).ToArray()));
                p += (int)size;
            }
            return fields;
        }
    }

    internal static ushort Checksum(ReadOnlySpan<byte> b)
    {
        uint sum=0;
        int i=0;
        for (;i+1<b.Length;i+=2) sum += Be16(b[i..]);
        if (i<b.Length) sum += (uint)b[i] << 8;
        while (sum>65535) sum = (sum & 65535)+(sum>>16);
        return (ushort)~sum;
    }
    internal static long Random64Signed()
    {
        long value;
        do { value=unchecked((long)Random64()); } while(value==0);
        return value;
    }

    internal static byte[] IpUdp(uint src,uint dst,ushort sport,ushort dport,ReadOnlySpan<byte> payload)
    {
        if (payload.Length > 1416) throw new ArgumentOutOfRangeException(nameof(payload));
        var ip=new byte[28+payload.Length]; ip[0]=0x45; ip[8]=64; ip[9]=17;
        Be(ip.AsSpan(2),(ushort)ip.Length); Be(ip.AsSpan(6),(ushort)0x4000);
        Be(ip.AsSpan(12),src); Be(ip.AsSpan(16),dst); Be(ip.AsSpan(10),Checksum(ip.AsSpan(0,20)));
        Be(ip.AsSpan(20),sport); Be(ip.AsSpan(22),dport); Be(ip.AsSpan(24),(ushort)(ip.Length-20));
        payload.CopyTo(ip.AsSpan(28)); // IPv4 permits zero UDP checksum; overlay has AEAD.
        return ip;
    }
    internal static bool ReadUdp(byte[] ip, uint dst, out uint src, out ushort sport, out ushort dport, out byte[] udp)
    {
        src=0; sport=dport=0; udp=[];
        if (ip.Length<28 || ip[0]!=0x45 || ip[9]!=17 || Be16(ip.AsSpan(2))!=ip.Length ||
            (Be16(ip.AsSpan(6)) & 0x3fff)!=0 || Be(ip.AsSpan(16))!=dst ||
            Checksum(ip.AsSpan(0,20))!=0 || Be16(ip.AsSpan(24))!=ip.Length-20) return false;
        src=Be(ip.AsSpan(12)); sport=Be16(ip.AsSpan(20)); dport=Be16(ip.AsSpan(22)); udp=ip[28..]; return true;
    }
}
