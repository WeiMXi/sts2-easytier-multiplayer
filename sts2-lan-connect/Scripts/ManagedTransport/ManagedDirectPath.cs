using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;

namespace ManagedProof;

internal sealed class ManagedDirectPath : IDisposable
{
    private const int Header=9, Tag=16, GameMax=1212, ChallengeSize=16;
    internal const int MaxCandidates=24;
    internal const long ProbeTimeoutMs=1100;
    internal const long SuspectMs=1500;
    internal const long HealthyMs=4000;
    private const long MaxPassiveHoldMs=8000;
    private const long WarmupWindowMs=1500;
    private const long WarmupProbeIntervalMs=50;
    private const long SteadyProbeIntervalMs=250;
    private const long SuspectProbeIntervalMs=600;
    public enum Kind:byte { Probe=1, Echo=2, Game=3 }
    private readonly AesGcm tx, rx;
    private readonly IPEndPoint[] others;
    private readonly bool allowPrivateV4;
    private readonly List<IPEndPoint> observed = new(4);
    private IPEndPoint? selected;
    internal PathQuality Quality(long now) => challenges.Quality(now);
    internal IPEndPoint? Selected(long now) { lock(gate)return now<=validUntil?selected:null; }
    internal IPEndPoint[] ObservedPeers() { lock(gate) return observed.ToArray(); }
    internal long Rtt(long now)
    {
        lock(gate)
        {
            if(now>validUntil) return -1;
            var q=Quality(now);
            return q.Samples>0?(long)q.Rtt:-1;
        }
    }
    private readonly object gate=new();
    private bool disposed;
    private ulong sent, high, seen;
    private readonly ProbeWindow<byte[]> challenges = new(ProbeTimeoutMs,
        static (a, b) => CryptographicOperations.FixedTimeEquals(a, b));
    private long lastProbe=-10_000, validUntil=-10_000, lastEcho=-10_000, lastInboundAuth=-10_000, firstProbeAt=-1;
    private int ignored;
    public int Rejected=>Volatile.Read(ref ignored);
    public bool Ready(long now){ lock(gate)return now<=validUntil; }
    public bool Suspect(long now)
    {
        lock(gate)
        {
            if(selected is null || now>validUntil) return false;
            long lastActivity = Math.Max(lastEcho, lastInboundAuth);
            return now - lastActivity > SuspectMs || now - lastEcho > HealthyMs;
        }
    }
    internal int NextProbeDelayMs(long now)
    {
        lock(gate)
        {
            if(selected is null && (firstProbeAt < 0 || now - firstProbeAt < WarmupWindowMs))
                return (int)WarmupProbeIntervalMs;
            if(now > validUntil)
                return (int)SuspectProbeIntervalMs;
            long lastActivity = Math.Max(lastEcho, lastInboundAuth);
            if(now - lastActivity > SuspectMs || now - lastEcho > HealthyMs)
                return (int)SuspectProbeIntervalMs;
            return (int)SteadyProbeIntervalMs + 1;
        }
    }

    public ManagedDirectPath(IPEndPoint[] remotes, byte[] pairKey, byte[] epoch, bool host, bool allowPrivateV4 = false)
    {
        if(remotes.Length is <1 or >MaxCandidates || remotes.Any(ep=>!ManagedStun.ValidCandidate(ep, allowPrivateV4)) || pairKey.Length!=32 || epoch.Length!=32)
            throw new ArgumentException("Private fixture endpoints and fresh 256-bit material required");
        others=remotes;
        this.allowPrivateV4=allowPrivateV4;
        tx=Derive(pairKey,epoch,host?"host-to-guest":"guest-to-host");
        rx=Derive(pairKey,epoch,host?"guest-to-host":"host-to-guest");
    }
    private static AesGcm Derive(byte[] key,byte[] epoch,string direction)
    {
        byte[] output=HKDF.DeriveKey(HashAlgorithmName.SHA256,key,32,epoch,
            System.Text.Encoding.ASCII.GetBytes("sts2-direct-peer-v1/"+direction));
        try { return new AesGcm(output,Tag); }
        finally { CryptographicOperations.ZeroMemory(output); }
    }
    private static void WriteNonce(ulong seq, Span<byte> nonce)
    {
        nonce.Clear();
        BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], seq);
    }
    private byte[] Protect(Kind type,ReadOnlySpan<byte> data)
    {
        var packet=new byte[Header+data.Length+Tag];
        if(sent==ulong.MaxValue)throw new InvalidOperationException("Rotate direct-path keys");
        packet[0]=(byte)type;
        ulong n=++sent;
        BinaryPrimitives.WriteUInt64BigEndian(packet.AsSpan(1),n);
        Span<byte> nonce=stackalloc byte[12];
        WriteNonce(n,nonce);
        tx.Encrypt(nonce,data,packet.AsSpan(Header,data.Length),packet.AsSpan(Header+data.Length),packet.AsSpan(0,Header));
        return packet;
    }
    public byte[]? Probe(long now)
    {
        lock(gate)
        {
            if(disposed) return null;
            if(firstProbeAt < 0) firstProbeAt = now;
            long minInterval = selected is null && now - firstProbeAt < WarmupWindowMs
                ? WarmupProbeIntervalMs
                : SteadyProbeIntervalMs;
            if(now-lastProbe<minInterval)return null;
            lastProbe=now;
            var challenge = RandomNumberGenerator.GetBytes(ChallengeSize);
            challenges.Issue(challenge, now, countTimeout: selected is not null);
            return Protect(Kind.Probe,challenge);
        }
    }
    internal byte[]? ProbeImmediate(long now)
    {
        lock(gate)
        {
            if(disposed) return null;
            if(firstProbeAt < 0) firstProbeAt = now;
            var challenge = RandomNumberGenerator.GetBytes(ChallengeSize);
            challenges.Issue(challenge, now, countTimeout: false);
            return Protect(Kind.Probe, challenge);
        }
    }
    public byte[]? Game(byte[] data,long now)
    {
        lock(gate)return !disposed && now<=validUntil && data.Length is >0 and <=GameMax?Protect(Kind.Game,data):null;
    }
    private bool AcceptCounter(ulong n)
    {
        if(n==0)return false;
        if(n>high)
        {
            ulong delta=n-high; seen=delta>=64?1:(seen<<(int)delta)|1;
            high=n;return true;
        }
        ulong behind=high-n;
        if(behind>=64 || (seen&(1UL<<(int)behind))!=0)return false;
        seen|=1UL<<(int)behind;return true;
    }
    private readonly int[] rejectedByReason=new int[6];
    internal int ValidProbe,ValidEcho;
    internal string Summary => $"source_or_size={rejectedByReason[0]} frame={rejectedByReason[1]} auth={rejectedByReason[2]} game_state={rejectedByReason[3]} counter={rejectedByReason[4]} challenge={rejectedByReason[5]} valid_probe={ValidProbe} valid_echo={ValidEcho}";
    private (byte[]?,byte[]?) Ignore(int reason)
    {
        Interlocked.Increment(ref ignored);
        Interlocked.Increment(ref rejectedByReason[reason]);
        return (null,null);
    }
    private void RememberObserved(IPEndPoint sender)
    {
        for (int i = 0; i < observed.Count; i++)
        {
            if (observed[i].Equals(sender))
            {
                if (i > 0) { observed.RemoveAt(i); observed.Insert(0, sender); }
                return;
            }
        }
        if (observed.Count >= 4) observed.RemoveAt(observed.Count - 1);
        observed.Insert(0, sender);
    }

    public (byte[]? Reply, byte[]? Game) Receive(byte[] packet,IPEndPoint sender,long now)
    {
        // Enforce routable candidate policy before decrypt, but do NOT filter by
        // STUN-reported IP so authenticated peers behind multi-exit CGNAT or
        // IPv6 privacy addresses can complete the 256-bit AES-GCM handshake.
        if(!ManagedStun.ValidCandidate(sender, allowPrivateV4) || packet.Length<Header+Tag+1 || packet.Length>Header+Tag+GameMax)
            return Ignore(0);
        var type=(Kind)packet[0];
        int n=packet.Length-Header-Tag;
        if(type is not (Kind.Game or Kind.Probe or Kind.Echo) ||
           type!=Kind.Game && n!=ChallengeSize) return Ignore(1);
        var counter=BinaryPrimitives.ReadUInt64BigEndian(packet.AsSpan(1));
        var plaintext=new byte[n];
        lock(gate)
        {
            if(disposed) return (null, null);
            try
            {
                Span<byte> nonce=stackalloc byte[12];
                WriteNonce(counter,nonce);
                rx.Decrypt(nonce,packet.AsSpan(Header,n),packet.AsSpan(Header+n),
                    plaintext,packet.AsSpan(0,Header));
            }
            catch(CryptographicException){return Ignore(2);}
            if(type==Kind.Game && (!sender.Equals(selected) || now>validUntil))return Ignore(3);
            if(!AcceptCounter(counter))return Ignore(4);
            if(type==Kind.Probe)
            {
                RememberObserved(sender);
                ValidProbe++;
                return (Protect(Kind.Echo,plaintext),null);
            }
            if(type==Kind.Echo)
            {
                if (!challenges.Consume(plaintext, now, out _)) return Ignore(5);
                ValidEcho++;
                selected = sender;
                RememberObserved(sender);
                lastEcho = now;
                validUntil = Math.Max(validUntil, now + HealthyMs);
            }
            if(type==Kind.Game && now<=validUntil)
            {
                lastInboundAuth = now;
                long passiveCap = lastEcho + MaxPassiveHoldMs;
                validUntil = Math.Max(validUntil, Math.Min(now + HealthyMs, passiveCap));
                return (null,plaintext);
            }
            return (null,null);
        }
    }
    public void Dispose()
    {
        lock(gate)
        {
            if(disposed) return;
            disposed = true;
            tx.Dispose();
            rx.Dispose();
        }
    }
}
