using System.Buffers.Binary;

namespace ManagedProof;

// Systematic FEC inside authenticated room transports:
// - Legacy 2+1 XOR parity (SBT4 / 0x53425434) retained for full compatibility.
// - Adaptive small-window GF(256) K+M (K=2..4, M=1..2) systematic block parity
//   (SBT5 / 0x53425435) enabling cross-lane recovery of up to 2 lost frames
//   (including consecutive burst losses) from any K received frames across all lanes.
// Original game frames (SBT3) keep the exact existing wire format with zero delay.
internal static class PacketRepair
{
    internal const uint Game = 0x53425433, Parity = 0x53425434, BlockParity = 0x53425435;
    private const int Header = 12, BlockHeader = 16;
    private const int MaxGameLength = 1412, MaxBlockLength = 1416;
    private static readonly byte[] GfExp = new byte[512];
    private static readonly byte[] GfLog = new byte[256];
    // Vandermonde row 1 coefficients [1, 2, 4, 8] in GF(256) (primitive poly 0x11D).
    // Paired with row 0 [1, 1, 1, 1], every 1x1 and 2x2 submatrix is invertible (MDS).
    private static readonly byte[] Coeff1 = [1, 2, 4, 8];

    static PacketRepair()
    {
        int x = 1;
        for (int i = 0; i < 255; i++)
        {
            GfExp[i] = (byte)x;
            GfExp[i + 255] = (byte)x;
            GfLog[x] = (byte)i;
            x <<= 1;
            if ((x & 0x100) != 0) x ^= 0x11D;
        }
        GfExp[510] = GfExp[0];
        GfExp[511] = GfExp[1];
    }

    private static byte GfMul(byte a, byte b) => (a == 0 || b == 0) ? (byte)0 : GfExp[GfLog[a] + GfLog[b]];
    private static byte GfInv(byte a) => GfExp[255 - GfLog[a]];

    internal static ulong Number(byte[] data) => BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(4));
    internal static bool IsParity(byte[] data)
    {
        if (data.Length < 4) return false;
        uint tag = BinaryPrimitives.ReadUInt32LittleEndian(data);
        return tag is Parity or BlockParity;
    }
    internal static bool IsBlockParity(byte[] data) =>
        data.Length >= BlockHeader && BinaryPrimitives.ReadUInt32LittleEndian(data) == BlockParity;

    private static byte[] Allocate(uint tag, ulong number, int length)
    {
        var result = new byte[length];
        BinaryPrimitives.WriteUInt32LittleEndian(result, tag);
        BinaryPrimitives.WriteUInt64LittleEndian(result.AsSpan(4), number);
        return result;
    }

    internal sealed class Encoder
    {
        private byte[]? first;
        private long started;
        internal void Expire(long now)
        {
            lock (this) if (now - started > 250) first = null;
        }
        internal byte[]? Push(byte[] frame, long now)
        {
            lock (this) return Encode(frame, now);
        }
        private byte[]? Encode(byte[] frame, long now)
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
            if (a == null || Number(a) + 1 != n || now - started > 250) return null;
            var parity = Allocate(Parity, n, Math.Max(a.Length, frame.Length) + 2);
            BinaryPrimitives.WriteUInt16LittleEndian(parity.AsSpan(Header), (ushort)(a.Length ^ frame.Length));
            for (int i = Header; i < a.Length; i++) parity[i + 2] = a[i];
            for (int i = Header; i < frame.Length; i++) parity[i + 2] ^= frame[i];
            return parity;
        }
    }

    // Zero-latency adaptive small-window (K=2..4, M=2) systematic GF(256) encoder.
    // Records each outgoing game frame immediately and synthesizes independent parity
    // frames (parityIndex 0 and 1) on demand to substitute scheduled repeat slots.
    internal sealed class BlockEncoder
    {
        internal const int MaxK = 4;
        private const long WindowMs = 250;
        private readonly byte[]?[] frames = new byte[]?[MaxK];
        private ulong baseSeq;
        private int count;
        private long firstAt;
        private ulong lastEmittedSeq;
        private int emittedForSeq;

        internal void Expire(long now)
        {
            lock (this)
            {
                if (count > 0 && now - firstAt > WindowMs) Reset();
            }
        }

        private void Reset()
        {
            Array.Clear(frames);
            baseSeq = 0;
            count = 0;
            firstAt = 0;
            emittedForSeq = 0;
        }

        internal void Record(byte[] frame, long now)
        {
            if (frame.Length is < Header + 1 or > MaxGameLength ||
                BinaryPrimitives.ReadUInt32LittleEndian(frame) != Game) return;
            ulong n = Number(frame);
            if (n == 0 || n == ulong.MaxValue) return;
            lock (this)
            {
                if (count > 0 && (now - firstAt > WindowMs || baseSeq + (ulong)count != n || count >= MaxK))
                    Reset();
                if (count == 0)
                {
                    baseSeq = n;
                    firstAt = now;
                }
                frames[count++] = frame;
                if (lastEmittedSeq != n)
                {
                    lastEmittedSeq = n;
                    emittedForSeq = 0;
                }
            }
        }

        // Produces the next independent parity frame (parityIndex 0, then 1) for the
        // current burst window [baseSeq .. baseSeq + count - 1], or null if sparse (count < 2)
        // or if the encoded parity would exceed maxWireLength (e.g. direct UDP 1212-byte MTU).
        internal byte[]? TryMakeParity(ulong currentSeq, long now, int maxWireLength = MaxBlockLength)
        {
            lock (this)
            {
                if (count < 2 || now - firstAt > WindowMs || baseSeq + (ulong)(count - 1) != currentSeq)
                    return null;
                if (emittedForSeq >= 2)
                    return null;
                int parityIndex = emittedForSeq;
                int maxLen = 0;
                for (int i = 0; i < count; i++)
                    if (frames[i]!.Length > maxLen) maxLen = frames[i]!.Length;
                int wireLen = BlockHeader + (maxLen - Header);
                if (wireLen > maxWireLength || wireLen > MaxBlockLength)
                    return null;
                emittedForSeq++;
                return EncodeBlock(baseSeq, frames, count, parityIndex, wireLen);
            }
        }

        internal static byte[] EncodeBlock(ulong baseSeq, byte[]?[] blockFrames, int k, int parityIndex, int wireLen)
        {
            var parity = Allocate(BlockParity, baseSeq, wireLen);
            parity[12] = (byte)k;
            parity[13] = (byte)parityIndex;
            byte lenLo = 0, lenHi = 0;
            for (int r = 0; r < k; r++)
            {
                var f = blockFrames[r]!;
                byte c = parityIndex == 0 ? (byte)1 : Coeff1[r];
                ushort flen = (ushort)f.Length;
                byte fLo = (byte)(flen & 0xFF);
                byte fHi = (byte)(flen >> 8);
                if (c == 1)
                {
                    lenLo ^= fLo;
                    lenHi ^= fHi;
                    for (int i = Header; i < f.Length; i++)
                        parity[BlockHeader + (i - Header)] ^= f[i];
                }
                else
                {
                    lenLo ^= GfMul(c, fLo);
                    lenHi ^= GfMul(c, fHi);
                    for (int i = Header; i < f.Length; i++)
                        parity[BlockHeader + (i - Header)] ^= GfMul(c, f[i]);
                }
            }
            parity[14] = lenLo;
            parity[15] = lenHi;
            return parity;
        }
    }

    internal sealed class Decoder
    {
        private readonly (ulong End, long At, byte[]? Data)[] pairs = new (ulong, long, byte[]?)[65];
        // The 128-sequence replay window can straddle 65 pairs. A 32-pair
        // ring let newer traffic evict a still recoverable reordered frame.
        internal void Expire(long now)
        {
            foreach (ref var slot in pairs.AsSpan())
                if (slot.Data != null && now - slot.At > 1200) slot.Data = null;
        }
        // Called under the same lock as sequence admission. A completed pair has
        // a tombstone so delayed parity cannot start another reconstruction.
        internal byte[]? Push(byte[] frame, long now)
        {
            ulong n = Number(frame);
            bool parity = BinaryPrimitives.ReadUInt32LittleEndian(frame) == Parity;
            if (n == 0 || n == ulong.MaxValue || parity && ((n & 1) != 0 || frame.Length is < 15 or > 1414))
                return null;
            ulong end = n + (n & 1);
            ref var slot = ref pairs[(int)((end >> 1) % (ulong)pairs.Length)];
            if (end < slot.End) return null;
            if (end != slot.End)
            {
                slot = (end, now, frame);
                return null;
            }
            var other = slot.Data;
            if (other is null || now - slot.At > 1200 || (parity && BinaryPrimitives.ReadUInt32LittleEndian(other) == Parity)) return null;
            if (!parity && BinaryPrimitives.ReadUInt32LittleEndian(other) != Parity && Number(other) == n) return null;
            slot.Data = null;
            if (!parity && BinaryPrimitives.ReadUInt32LittleEndian(other) != Parity) return null;
            var check = parity ? frame : other;
            var known = parity ? other : frame;
            int len = BinaryPrimitives.ReadUInt16LittleEndian(check.AsSpan(Header)) ^ known.Length;
            if (len is < 13 or > 1412 || Math.Max(known.Length, len) + 2 != check.Length) return null;
            var result = Allocate(Game, Number(known) == end ? end - 1 : end, len);
            for (int i = Header; i < len; i++)
                result[i] = (byte)(check[i + 2] ^ (i < known.Length ? known[i] : 0));
            return result;
        }
    }

    // Unified cross-lane GF(256) decoder for SBT5 block parity frames.
    // Receives data and parity frames aggregated from ALL active lanes (direct, relays, Steam).
    internal sealed class BlockDecoder
    {
        private const long TtlMs = 1200;
        private readonly (ulong Seq, long At, byte[]? Data)[] dataRing = new (ulong, long, byte[]?)[128];
        private struct ParityGroup
        {
            public ulong BaseSeq;
            public byte K;
            public long At;
            public byte[]? P0;
            public byte[]? P1;
        }
        private readonly ParityGroup[] groups = new ParityGroup[48];
        private int groupCursor;

        internal void Expire(long now)
        {
            foreach (ref var d in dataRing.AsSpan())
                if (d.Data != null && now - d.At > TtlMs) d.Data = null;
            foreach (ref var g in groups.AsSpan())
                if ((g.P0 != null || g.P1 != null) && now - g.At > TtlMs) { g.P0 = null; g.P1 = null; }
        }

        internal void StoreData(byte[] frame, long now)
        {
            ulong seq = Number(frame);
            if (seq == 0) return;
            dataRing[(int)(seq & 127)] = (seq, now, frame);
        }

        private byte[]? GetData(ulong seq, long now)
        {
            ref var slot = ref dataRing[(int)(seq & 127)];
            return slot.Data != null && slot.Seq == seq && now - slot.At <= TtlMs ? slot.Data : null;
        }

        private const int MaxCascadeSteps = 96;

        internal void PushParity(byte[] parity, long now, List<byte[]> recovered)
        {
            if (parity.Length is < BlockHeader + 1 or > MaxBlockLength) return;
            ulong baseSeq = Number(parity);
            byte k = parity[12];
            byte pIdx = parity[13];
            if (baseSeq == 0 || k is < 2 or > BlockEncoder.MaxK || pIdx > 1 || baseSeq > ulong.MaxValue - k)
                return;

            int idx = -1;
            for (int i = 0; i < groups.Length; i++)
            {
                if (groups[i].BaseSeq == baseSeq && groups[i].K == k &&
                    (groups[i].P0 != null || groups[i].P1 != null) && now - groups[i].At <= TtlMs)
                {
                    idx = i;
                    break;
                }
            }
            if (idx < 0)
            {
                idx = groupCursor;
                groupCursor = (groupCursor + 1) % groups.Length;
                groups[idx] = new ParityGroup { BaseSeq = baseSeq, K = k, At = now };
            }
            groups[idx].At = now;
            if (pIdx == 0) groups[idx].P0 ??= parity;
            else groups[idx].P1 ??= parity;

            int cursor = recovered.Count;
            TrySolveGroup(ref groups[idx], now, recovered);
            Cascade(cursor, now, recovered);
        }

        internal void OnDataAdded(ulong seq, long now, List<byte[]> recovered)
        {
            int cursor = recovered.Count;
            SolveGroupsContaining(seq, now, recovered);
            Cascade(cursor, now, recovered);
        }

        private void Cascade(int cursor, long now, List<byte[]> recovered)
        {
            int steps = 0;
            while (cursor < recovered.Count && steps < MaxCascadeSteps)
            {
                ulong seq = Number(recovered[cursor++]);
                steps++;
                SolveGroupsContaining(seq, now, recovered);
            }
        }

        private void SolveGroupsContaining(ulong seq, long now, List<byte[]> recovered)
        {
            for (int i = 0; i < groups.Length; i++)
            {
                ref var g = ref groups[i];
                if ((g.P0 == null && g.P1 == null) || now - g.At > TtlMs) continue;
                if (seq >= g.BaseSeq && seq < g.BaseSeq + g.K)
                    TrySolveGroup(ref g, now, recovered);
            }
        }

        private void TrySolveGroup(ref ParityGroup g, long now, List<byte[]> recovered)
        {
            int k = g.K;
            Span<int> missing = stackalloc int[BlockEncoder.MaxK];
            int missingCount = 0;
            byte[]?[] known = new byte[]?[k];
            for (int r = 0; r < k; r++)
            {
                var d = GetData(g.BaseSeq + (ulong)r, now);
                known[r] = d;
                if (d == null) missing[missingCount++] = r;
            }
            if (missingCount == 0)
            {
                g.P0 = null;
                g.P1 = null;
                return;
            }
            if (missingCount == 1)
            {
                int miss = missing[0];
                byte[]? solved = g.P0 != null
                    ? SolveOne(g.BaseSeq, k, miss, g.P0, coeffIsOne: true, known)
                    : null;
                if (solved == null && g.P1 != null)
                    solved = SolveOne(g.BaseSeq, k, miss, g.P1, coeffIsOne: false, known);
                if (solved != null)
                {
                    g.P0 = null;
                    g.P1 = null;
                    StoreData(solved, now);
                    recovered.Add(solved);
                }
                return;
            }
            if (missingCount == 2 && g.P0 != null && g.P1 != null)
            {
                if (SolveTwo(g.BaseSeq, k, missing[0], missing[1], g.P0, g.P1, known, out var first, out var second))
                {
                    g.P0 = null;
                    g.P1 = null;
                    StoreData(first!, now);
                    StoreData(second!, now);
                    recovered.Add(first!);
                    recovered.Add(second!);
                }
            }
        }

        private static byte[]? SolveOne(ulong baseSeq, int k, int miss, byte[] parity, bool coeffIsOne, byte[]?[] known)
        {
            int payloadCap = parity.Length - BlockHeader;
            byte rLo = parity[14], rHi = parity[15];
            for (int r = 0; r < k; r++)
            {
                if (r == miss) continue;
                var f = known[r]!;
                if (f.Length - Header > payloadCap) return null;
                ushort flen = (ushort)f.Length;
                byte c = coeffIsOne ? (byte)1 : Coeff1[r];
                rLo ^= c == 1 ? (byte)(flen & 0xFF) : GfMul(c, (byte)(flen & 0xFF));
                rHi ^= c == 1 ? (byte)(flen >> 8) : GfMul(c, (byte)(flen >> 8));
            }
            byte inv = coeffIsOne ? (byte)1 : GfInv(Coeff1[miss]);
            int len = (inv == 1 ? rLo : GfMul(inv, rLo)) | ((inv == 1 ? rHi : GfMul(inv, rHi)) << 8);
            if (len is < Header + 1 or > MaxGameLength || len - Header > payloadCap) return null;
            int maxDataLen = len;
            for (int r = 0; r < k; r++)
                if (r != miss && known[r]!.Length > maxDataLen) maxDataLen = known[r]!.Length;
            if (maxDataLen - Header != payloadCap) return null;

            var result = Allocate(Game, baseSeq + (ulong)miss, len);
            int payloadLen = len - Header;
            for (int i = 0; i < payloadLen; i++)
            {
                byte acc = parity[BlockHeader + i];
                for (int r = 0; r < k; r++)
                {
                    if (r == miss) continue;
                    var f = known[r]!;
                    if (Header + i >= f.Length) continue;
                    byte c = coeffIsOne ? (byte)1 : Coeff1[r];
                    acc ^= c == 1 ? f[Header + i] : GfMul(c, f[Header + i]);
                }
                result[Header + i] = inv == 1 ? acc : GfMul(inv, acc);
            }
            return result;
        }

        private static bool SolveTwo(ulong baseSeq, int k, int idxA, int idxB, byte[] p0, byte[] p1,
            byte[]?[] known, out byte[]? frameA, out byte[]? frameB)
        {
            frameA = null;
            frameB = null;
            if (p0.Length != p1.Length) return false;
            int payloadCap = p0.Length - BlockHeader;

            byte r0Lo = p0[14], r0Hi = p0[15];
            byte r1Lo = p1[14], r1Hi = p1[15];
            for (int r = 0; r < k; r++)
            {
                if (r == idxA || r == idxB) continue;
                var f = known[r]!;
                if (f.Length - Header > payloadCap) return false;
                ushort flen = (ushort)f.Length;
                byte fLo = (byte)(flen & 0xFF), fHi = (byte)(flen >> 8);
                byte c1 = Coeff1[r];
                r0Lo ^= fLo; r0Hi ^= fHi;
                r1Lo ^= GfMul(c1, fLo); r1Hi ^= GfMul(c1, fHi);
            }
            byte a1 = Coeff1[idxA], b1 = Coeff1[idxB];
            byte invDelta = GfInv((byte)(a1 ^ b1));

            byte bLo = GfMul(invDelta, (byte)(r1Lo ^ GfMul(a1, r0Lo)));
            byte bHi = GfMul(invDelta, (byte)(r1Hi ^ GfMul(a1, r0Hi)));
            byte aLo = (byte)(r0Lo ^ bLo);
            byte aHi = (byte)(r0Hi ^ bHi);
            int lenA = aLo | (aHi << 8);
            int lenB = bLo | (bHi << 8);
            if (lenA is < Header + 1 or > MaxGameLength || lenB is < Header + 1 or > MaxGameLength) return false;
            int maxDataLen = Math.Max(lenA, lenB);
            for (int r = 0; r < k; r++)
                if (r != idxA && r != idxB && known[r]!.Length > maxDataLen) maxDataLen = known[r]!.Length;
            if (maxDataLen - Header != payloadCap) return false;

            var resA = Allocate(Game, baseSeq + (ulong)idxA, lenA);
            var resB = Allocate(Game, baseSeq + (ulong)idxB, lenB);
            int payA = lenA - Header, payB = lenB - Header;
            int limit = Math.Max(payA, payB);
            for (int i = 0; i < limit; i++)
            {
                byte v0 = p0[BlockHeader + i];
                byte v1 = p1[BlockHeader + i];
                for (int r = 0; r < k; r++)
                {
                    if (r == idxA || r == idxB) continue;
                    var f = known[r]!;
                    if (Header + i >= f.Length) continue;
                    byte b = f[Header + i];
                    v0 ^= b;
                    v1 ^= GfMul(Coeff1[r], b);
                }
                byte valB = GfMul(invDelta, (byte)(v1 ^ GfMul(a1, v0)));
                byte valA = (byte)(v0 ^ valB);
                if (i < payA) resA[Header + i] = valA;
                if (i < payB) resB[Header + i] = valB;
            }
            frameA = resA;
            frameB = resB;
            return true;
        }
    }

    internal sealed class Receiver
    {
        private readonly BondTransport.SequenceWindow seen = new();
        private Decoder? decoder;
        private BlockDecoder? blockDecoder;
        internal void Expire(long now)
        {
            lock (this)
            {
                decoder?.Expire(now);
                blockDecoder?.Expire(now);
            }
        }
        internal (byte[]? Original, byte[]? Repaired, bool Duplicate) Admit(byte[] frame, bool fec, long now)
        {
            if (frame.Length is < 13 or > MaxBlockLength) return default;
            uint tag = BinaryPrimitives.ReadUInt32LittleEndian(frame);
            bool legacyParity = tag == Parity;
            bool blockParity = tag == BlockParity;
            if (legacyParity || blockParity ? !fec : frame.Length > MaxGameLength || tag != Game)
                return default;
            lock (this)
            {
                if (!legacyParity && !blockParity && !seen.Accept(Number(frame))) return (null, null, true);
                if (blockParity)
                {
                    var batch = new List<byte[]>(2);
                    (blockDecoder ??= new BlockDecoder()).PushParity(frame, now, batch);
                    byte[]? single = null;
                    foreach (var rec in batch)
                    {
                        if (seen.Accept(Number(rec))) { single = rec; break; }
                    }
                    return (null, single, false);
                }
                if (!legacyParity && fec)
                    (blockDecoder ??= new BlockDecoder()).StoreData(frame, now);
                byte[]? repair = fec ? (decoder ??= new Decoder()).Push(frame, now) : null;
                if (repair != null && !seen.Accept(Number(repair))) repair = null;
                return (legacyParity ? null : frame, repair, false);
            }
        }

        // Cross-lane unified receiver entry point supporting 0, 1, or 2+ recovered frames per packet.
        internal bool AdmitAll(byte[] frame, bool fec, long now, List<byte[]> output, out int recoveredCount)
        {
            recoveredCount = 0;
            if (frame.Length is < 13 or > MaxBlockLength) return false;
            uint tag = BinaryPrimitives.ReadUInt32LittleEndian(frame);
            bool legacyParity = tag == Parity;
            bool blockParity = tag == BlockParity;
            if (legacyParity || blockParity ? !fec : frame.Length > MaxGameLength || tag != Game)
                return false;

            lock (this)
            {
                if (!legacyParity && !blockParity)
                {
                    if (!seen.Accept(Number(frame))) return true; // duplicate
                    output.Add(frame);
                    if (!fec) return false;
                    var bd = blockDecoder ??= new BlockDecoder();
                    bd.StoreData(frame, now);
                    var batch = new List<byte[]>(2);
                    bd.OnDataAdded(Number(frame), now, batch);
                    byte[]? legacyRepair = (decoder ??= new Decoder()).Push(frame, now);
                    if (legacyRepair != null)
                    {
                        bd.StoreData(legacyRepair, now);
                        batch.Add(legacyRepair);
                        bd.OnDataAdded(Number(legacyRepair), now, batch);
                    }
                    AcceptRecovered(batch, output, ref recoveredCount);
                    return false;
                }
                if (legacyParity)
                {
                    byte[]? legacyRepair = (decoder ??= new Decoder()).Push(frame, now);
                    if (legacyRepair != null && seen.Accept(Number(legacyRepair)))
                    {
                        output.Add(legacyRepair);
                        recoveredCount++;
                        var bd = blockDecoder ??= new BlockDecoder();
                        bd.StoreData(legacyRepair, now);
                        var batch = new List<byte[]>(2);
                        bd.OnDataAdded(Number(legacyRepair), now, batch);
                        AcceptRecovered(batch, output, ref recoveredCount);
                    }
                    return false;
                }
                // BlockParity (SBT5)
                var solved = new List<byte[]>(2);
                (blockDecoder ??= new BlockDecoder()).PushParity(frame, now, solved);
                AcceptRecovered(solved, output, ref recoveredCount);
                return false;
            }
        }

        private void AcceptRecovered(List<byte[]> candidates, List<byte[]> output, ref int recoveredCount)
        {
            if (candidates.Count == 0) return;
            foreach (var rec in candidates)
            {
                if (seen.Accept(Number(rec)))
                {
                    output.Add(rec);
                    recoveredCount++;
                }
            }
            if (output.Count > 1)
                output.Sort(static (a, b) => Number(a).CompareTo(Number(b)));
        }
    }
}
