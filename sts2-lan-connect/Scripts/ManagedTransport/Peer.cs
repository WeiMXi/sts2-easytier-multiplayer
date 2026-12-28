using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using static ManagedProof.Wire;

namespace ManagedProof;

// Managed single-uplink endpoint. A physical link may be re-opened without changing node identity. Only authenticated data to a configured UDP
// port is used. Sync on a shared relay is unauthenticated metadata, not identity.
internal sealed class Peer(string name, string secret, Peer.PeerIdentity identity, string nodeToken, Action<string>? report) : IDisposable
{
    internal Peer(string name,string secret,uint initialIp,string nodeToken,Action<string>? report)
        : this(name,secret,new PeerIdentity(initialIp),nodeToken,report) {}
    internal sealed class PeerIdentity(uint initialIp)
    {
        internal readonly uint Id = (uint)RandomNumberGenerator.GetInt32(1,int.MaxValue);
        internal uint Ip=initialIp;
        internal readonly uint InitialIp=initialIp;
        internal const long IdleMs = 120_000;
        private sealed class LeaseState(uint address, long now)
        {
            internal readonly uint Address = address;
            internal long Last = now;
        }
        private readonly Dictionary<uint, LeaseState> leases = new();
        private readonly Dictionary<uint, uint> owners = new();
        internal uint Lease(uint remote, long now)
        {
            lock (leases)
            {
                if (leases.TryGetValue(remote, out var have))
                {
                    have.Last = now;
                    return have.Address;
                }
                for (uint ip = 0x0a000040; ip <= 0x0a0000f7; ip++)
                {
                    if (!owners.TryAdd(ip, remote)) continue;
                    leases.Add(remote, new(ip, now));
                    return ip;
                }
                return 0;
            }
        }

        internal bool Owns(uint remote, uint address, long? receivedAt = null)
        {
            lock (leases)
            {
                if (!leases.TryGetValue(remote, out var lease) || lease.Address != address) return false;
                if (receivedAt.HasValue) lease.Last = receivedAt.Value;
                return true;
            }
        }

        // Remove the old forwarding state before making the address available again.
        internal void Sweep(long now, Func<uint, bool> retain, Action<uint> retire)
        {
            lock (leases)
            {
                foreach (var (remote, lease) in leases)
                {
                    if (now - lease.Last < IdleMs) continue;
                    if (retain(lease.Address)) { lease.Last = now; continue; }
                    retire(lease.Address);
                    owners.Remove(lease.Address);
                    leases.Remove(remote);
                }
            }
        }
    }
    private bool hostLeaseServer => identity.InitialIp == 0x0a000001;
    private bool requestLease => identity.InitialIp == 0;
    private readonly byte[] leaseNonce = RandomNumberGenerator.GetBytes(24);
    private uint leaseHost;
    private const uint HostAddress=0x0a000001;
    private const byte LeasePortVersion=1;
    internal uint VirtualIp => Volatile.Read(ref identity.Ip);
    internal uint RelayId => relay;
    internal record SeenPeer(uint Id,uint Ip,string? Name,long Rx,long Tx,long RxBytes,long TxBytes,long SeenAt)
    { internal long AdvertisedAt { get; init; } internal long PacketAt { get; init; } }
    private readonly ConcurrentDictionary<uint,SeenPeer> records = new();
    internal SeenPeer[] Routes => records.Values.Where(x=>Environment.TickCount64-x.SeenAt<45000).ToArray();
    internal long RelayRx => Interlocked.Read(ref relayRx);
    internal long RelayTx => Interlocked.Read(ref relayTx);
    internal long RelayRxBytes => Interlocked.Read(ref relayRxBytes);
    internal long RelayTxBytes => Interlocked.Read(ref relayTxBytes);
    private long relayRx, relayTx, relayRxBytes, relayTxBytes, rxBytes, txBytes;
    internal long RxBytes => Interlocked.Read(ref rxBytes);
    internal long TxBytes => Interlocked.Read(ref txBytes);
    private void ReceivedRelay(int bytes) { Interlocked.Increment(ref relayRx); Interlocked.Add(ref relayRxBytes,bytes); }
    private long lastRttMs = -1;
    internal long LastRttMs => Interlocked.Read(ref lastRttMs);
    private long pingSentAt;
    private uint pingSequence;
    private readonly uint id = identity.Id;
    private readonly ulong session = Random64();
    private readonly byte[] uuid = Join(N(1,(uint)Random64()),N(2,(uint)Random64()),N(3,(uint)Random64()),N(4,(uint)Random64()));
    private readonly AesGcm txCipher = new(Derive(UTF(secret),2),16);
    private readonly AesGcm rxCipher = new(Derive(UTF(secret),2),16);
    private TcpClient? tcp;
    private int linkReady, allowReconnect;
    private long reconnects;
    internal bool LinkReady => Volatile.Read(ref linkReady) != 0;
    internal long Reconnects => Interlocked.Read(ref reconnects);
    internal void EnableReconnect() => Volatile.Write(ref allowReconnect, 1);
    private static bool Transient(Exception e) =>
        e is IOException or SocketException or WebSocketException or OperationCanceledException or TimeoutException;
    private readonly SemaphoreSlim sendGate = new(1);
    private readonly ConcurrentDictionary<uint,(uint Id,long Last)> routes = new();
    private readonly Dictionary<(uint,uint,ulong,byte),Pieces> fragments = new();
    private sealed record Pieces(byte[]?[] Chunks,long Born) { public byte[] Descriptor=[]; public int Size; }
    private uint relay;
    private bool shared;
    private NetworkStream? stream;
    private ClientWebSocket? web;
    private UdpRelay? udp;
    private ulong lastSyncTransaction;
    // A relay can forward bidirectional traffic even while its own pongs are
    // missing. Only a response to a live challenge on this exact connection
    // can substitute. Neither the nonce format nor the game payload changes.
    internal readonly record struct RelayProbe(long Nonce, LinkActivity Link);
    internal sealed class LinkActivity(long opened)
    {
        private long last = opened, lastPong = opened;
        internal long LastConfirmed => Interlocked.Read(ref last);
        internal long LastPong => Interlocked.Read(ref lastPong);
        internal void Pong(long now)
        {
            Interlocked.Exchange(ref lastPong, now);
            Interlocked.Exchange(ref last, now);
        }

        internal bool Confirm(ProbeWindow<RelayProbe> probes, long echo, long now, bool measure = true)
        {
            if (!probes.Consume(new(echo, this), now, out _, measure)) return false;
            Interlocked.Exchange(ref last, now);
            return true;
        }
    }
    private LinkActivity activity = new(0);
    internal LinkActivity Activity => Volatile.Read(ref activity);
    private int dataRx, dataTx, rejects;
    internal int Rx => Volatile.Read(ref dataRx);
    internal int Tx => Volatile.Read(ref dataTx);
    internal int Rejected => Volatile.Read(ref rejects);
    internal uint Id => id;
    internal TaskCompletionSource Advertised { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Action? BeforeLease;
    internal event Func<uint,ushort,ushort,byte[],Task>? Datagram;

    private async Task<bool> Send(byte type,uint to,byte[] body,bool encrypt,CancellationToken stop,bool pong=false)
    {
        if (body.Length>1956) throw new InvalidDataException("Oversize packet");
        var bytes=new byte[20+body.Length+(encrypt?28:0)];
        Le(bytes,(uint)bytes.Length-4); Le(bytes.AsSpan(4),pong?to:id); Le(bytes.AsSpan(8),pong?id:to);
        bytes[12]=type; bytes[13]=encrypt?(byte)1:(byte)0; bytes[14]=1;
        Le(bytes.AsSpan(16),(uint)body.Length);
        await sendGate.WaitAsync(stop);
        try
        {
            if (type != 2 && !LinkReady) return false;
            using var write=CancellationTokenSource.CreateLinkedTokenSource(stop);
            write.CancelAfter(TimeSpan.FromSeconds(3));
            if (encrypt)
            {
                RandomNumberGenerator.Fill(bytes.AsSpan(36+body.Length,12));
                txCipher.Encrypt(bytes.AsSpan(36+body.Length,12),body,bytes.AsSpan(20,body.Length),
                    bytes.AsSpan(20+body.Length,16));
            }
            else body.CopyTo(bytes,20);
            if (web is not null) await web.SendAsync(bytes.AsMemory(4),WebSocketMessageType.Binary,true,write.Token);
            else if(udp is not null) await udp.Write(bytes.AsMemory(4),write.Token);
            else await stream!.WriteAsync(bytes,write.Token);
            Interlocked.Increment(ref relayTx); Interlocked.Add(ref relayTxBytes,udp is not null?bytes.Length+4:web is null?bytes.Length:bytes.Length-4);
            return true;
        }
        catch (Exception e) when (Transient(e) && !stop.IsCancellationRequested)
        {
            Trace($"relay.local_abort link={GetHashCode():X8} message_type={type} {Cause(e)} ping_age_ms={Environment.TickCount64-pingSentAt} pong_age_ms={Environment.TickCount64-Activity.LastPong}");
            // A timed out partial TCP write cannot safely be followed by another frame.
            Volatile.Write(ref linkReady,0);
            web?.Abort();
            udp?.Dispose();
            stream?.Close();
            tcp?.Close();
            if (type!=1) throw;
            return false;
        }
        finally { sendGate.Release(); }
    }

    private async Task<byte[]> Receive(CancellationToken ct)
    {
        if (web is not null)
        {
            byte[] block = new byte[2000];
            int total=0;
            while (true)
            {
                if (total==block.Length) throw new InvalidDataException("Oversize WebSocket frame");
                var part=await web.ReceiveAsync(block.AsMemory(total),ct);
                if (part.MessageType==WebSocketMessageType.Close) throw new EndOfStreamException("WebSocket closed");
                if (part.MessageType!=WebSocketMessageType.Binary) throw new InvalidDataException("Binary WebSocket frame required");
                total+=part.Count;
                if (part.EndOfMessage)
                {
                    if (total<16) throw new InvalidDataException("Incomplete WebSocket frame");
                    ReceivedRelay(total); return block[..total];
                }
            }
        }
        if(udp is not null)
        {
            var packet=await udp.Read(ct);
            ReceivedRelay(packet.Length+8);
            return packet;
        }
        byte[] prefix=new byte[4]; await stream!.ReadExactlyAsync(prefix,ct);
        uint length=Le(prefix);
        if (length is <16 or >2000) throw new InvalidDataException($"TCP tunnel frame length {length}");
        byte[] bytes=new byte[length]; await stream.ReadExactlyAsync(bytes,ct);
        ReceivedRelay(bytes.Length+4); return bytes;
    }

    private long handshakeRttMs = -1;
    internal long HandshakeRttMs => Volatile.Read(ref handshakeRttMs);

    internal static Task<long> ProbeRelayRttAsync(Uri url, CancellationToken ct, bool discovered = false) =>
        ProbePool(url,ct,discovered,null);

    internal static async Task<long> ProbePool(Uri url, CancellationToken ct, bool discovered, Action<string>? trace)
    {
        string tag = Convert.ToHexString(RandomNumberGenerator.GetBytes(6));
        // Peer also emits raw progress for the runtime UI. Only classified transport
        // events are eligible for the diagnostic archive.
        void Classified(string line)
        {
            if(line.StartsWith("relay.connect.",StringComparison.Ordinal))trace?.Invoke(line);
        }
        using var probe = new Peer("sts2-probe-" + tag, tag, new PeerIdentity(0), "probe-" + tag,
            trace is null ? null : Classified) { DiagnosticLane=-1 };
        await probe.Connect(url, ct, discovered).ConfigureAwait(false);
        return probe.HandshakeRttMs;
    }

    internal async Task Connect(Uri url,CancellationToken ct,bool discovered=false)
    {
        if(url.Scheme!="udp")
        {
            await ConnectOnce(url,ct,discovered);
            return;
        }
        for(int attempt=0;;attempt++)
        {
            using var timer=CancellationTokenSource.CreateLinkedTokenSource(ct);
            timer.CancelAfter(TimeSpan.FromSeconds(2));
            try { await ConnectOnce(url,timer.Token,discovered); return; }
            catch(Exception e) when(attempt<2 && !ct.IsCancellationRequested &&
                (Transient(e) || e is InvalidDataException))
            {
                await CloseLink(ct);
            }
        }
    }

    internal RelayHealth Health {get;}=new();
    private string? memoryKey;
    private int prior;
    private long started, nextSample, nextFault;
    internal int HistoryPenalty(long now) =>
        (int)(Volatile.Read(ref prior)*Math.Clamp(60000-(now-started),0,60000)/60000);
    internal int RoutingPenalty(long now) => Math.Min(120,Health.Penalty(now)+HistoryPenalty(now)+(circuit.Remaining(now)>0?120:0));

    // Do not reward links just before the observed 30-second disconnect boundary.
    internal void ObserveRelay(long now)
    {
        if (memoryKey is not {} key || !LinkReady || now<nextSample ||
            now-Interlocked.Read(ref connectedAt)<60000 || LastRttMs<0) return;
        nextSample=now+30000;
        RelayLearning.Local.Record(key,DateTimeOffset.UtcNow.ToUnixTimeSeconds(),false,(int)LastRttMs);
    }
    internal int DiagnosticLane {get;init;}
    private string phase="";
    private int connections;
    private readonly RelayCircuit circuit = new();
    private int resetCircuit;
    private void ApplyNetworkReset()
    {
        if (Interlocked.Exchange(ref resetCircuit, 0) != 0) circuit.Reset();
    }
    private long connectedAt;
    private void Trace(string value)
    {
        try { report?.Invoke(value); } catch(Exception) { }
    }
    private static string Cause(Exception e)
    {
        var root=e.GetBaseException();
        return $"error={e.GetType().Name} hr={e.HResult:X8} inner={e.InnerException?.GetType().Name} root={root.GetType().Name} root_hr={root.HResult:X8} ws_error={(e as WebSocketException)?.WebSocketErrorCode} socket={(root as SocketException)?.SocketErrorCode}";
    }
    private async Task ConnectOnce(Uri url,CancellationToken ct,bool discovered)
    {
        long start=Environment.TickCount64;
        // Stable diagnostic alias, distinct from the room's relay key. Never log URI or headers.
        var alias=Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("trace-v3/"+url.Authority)).AsSpan(0,6));
        string label=$"link={GetHashCode():X8} proto={url.Scheme} lane={DiagnosticLane} node={alias} seq={++connections}";
        phase="transport";
        Trace($"relay.connect.begin {label}");
        try
        {
            await OpenLink(url,ct,discovered);
            Interlocked.Exchange(ref connectedAt,Environment.TickCount64);
            Health.Connected(connectedAt);
            Trace($"relay.connect.ok {label} ms={connectedAt-start} phase={phase} keepalive_s={web?.Options.KeepAliveInterval.TotalSeconds}");
        }
        catch(Exception e)
        {
            int status=(int?)web?.HttpStatusCode??0;
            long now=Environment.TickCount64;
            Health.Failure(now,status);
            Trace($"relay.connect.fail {label} phase={phase} ms={now-start} http={status} keepalive_s={web?.Options.KeepAliveInterval.TotalSeconds} {Cause(e)} cancelled={ct.IsCancellationRequested}");
            throw;
        }
    }

    private async Task OpenLink(Uri url,CancellationToken ct,bool discovered)
    {
        if (!RelayDiscovery.Direct(url, configured: !discovered) || url.UserInfo.Length!=0 || url.Query.Length!=0 || url.Fragment.Length!=0)
            throw new ArgumentException("Invalid configured relay URL");
        if (url.Scheme=="tcp")
        {
            if(discovered) stream=new NetworkStream(await RelayDiscovery.OpenPublic(url.IdnHost,url.Port,ct),ownsSocket:true);
            else
            {
                tcp = new() { NoDelay = true };
                await tcp.ConnectAsync(url.IdnHost,url.Port,ct);
                stream=tcp.GetStream();
            }
        }
        else if(url.Scheme=="udp") udp=await UdpRelay.Open(url,discovered,ct);
        else if (url.Scheme=="wss" || (url.Scheme=="ws" && url.IsLoopback))
        {
            web=new ClientWebSocket();
            phase="websocket_connect";
            web.Options.CollectHttpResponseDetails=true;
            web.Options.KeepAliveInterval=TimeSpan.FromSeconds(url.Scheme=="wss"?circuit.Seconds:15);
            // Do not bypass OS certificate or name validation.
            if(discovered) await web.ConnectAsync(url,RelayDiscovery.PublicWeb,ct);
            else await web.ConnectAsync(url,ct);
        }
        else throw new ArgumentException("Unsupported relay transport");
        phase="relay_send";
        var handshakeWatch = System.Diagnostics.Stopwatch.StartNew();
        var digest=Derive(Join(UTF(name),UTF(secret)),4);
        await Send(2,0,Join(N(1,0xd1e1a5e1),N(2,id),N(3,1),S(5,name),B(6,digest)),false,ct);
        phase="relay_receive";
        byte[] f=await Receive(ct);
        // UDP can reorder a relay keepalive ahead of its handshake response.
        // Do not adopt a relay id until an actual validated type-2 response arrives.
        if(udp is not null)
            for(int i=0;i<16 && f[8]!=2 && f[9]==0 && f[8] is 4 or 5 && f.Length==20;i++)
                f=await Receive(ct);
        phase="relay_validate";
        if (f[8]!=2 || f[9]!=0 || Le(f.AsSpan(12))!=f.Length-16) throw new InvalidDataException($"Expected legacy relay handshake, got type {f[8]}");
        var answer=new Pb(f[16..]);
        ulong rawRelay=answer.Num(2);
        if (rawRelay==0 || rawRelay>uint.MaxValue)
            throw new InvalidDataException("Relay handshake identity out of range");
        uint parsedRelay=(uint)rawRelay;
        shared=answer.Str(5)!=name;
        var gotDigest=answer.Bytes(6);
        if (parsedRelay==id || Le(f)!=parsedRelay || answer.Num(1)!=0xd1e1a5e1 || answer.Num(3)!=1 ||
            gotDigest.Length!=32 || (shared ? gotDigest.Any(x=>x!=0) : !CryptographicOperations.FixedTimeEquals(gotDigest,digest)))
            throw new InvalidDataException("Relay handshake identity/digest mismatch");
        handshakeWatch.Stop();
        Volatile.Write(ref handshakeRttMs, Math.Max(1, handshakeWatch.ElapsedMilliseconds));
        relay=parsedRelay;
        Volatile.Write(ref activity, new LinkActivity(Environment.TickCount64));
        Volatile.Write(ref linkReady,1);
        report?.Invoke($"handshake relay={relay} shared={shared}");
    }

    // Keep logical peer id, address allocation, and the game sockets live. Retry
    // only the original relay. Do not reroute to a different endpoint mid-room.
    internal static int RetryDelay(int failures, bool hasBackup) =>
        !hasBackup || failures < 2 ? 1000 : 1000 << Math.Min(failures - 1, 3);

    // Debounced OS notifications are hints. Keep good links and all session identities.
    private long networkChangedAt = -10000;
    private long retryWakeAt = -10000;
    internal void NetworkChanged(long changed)
    {
        Interlocked.Exchange(ref resetCircuit,1);
        Health.Reset();
        Volatile.Write(ref prior,0);
        Trace($"relay.network_changed link={GetHashCode():X8}");
        Interlocked.Exchange(ref networkChangedAt, changed);
        Interlocked.Exchange(ref retryWakeAt, Environment.TickCount64);
    }

    internal static bool KeepaliveExpired(long now, long confirmed, long changed) =>
        now - confirmed > (changed > confirmed ? 3500 : 6500);

    internal static int RemainingRetry(long elapsed, int failures, bool backup, bool changed) =>
        changed ? 0 : Math.Max(0, RetryDelay(failures, backup) - (int)Math.Min(elapsed, 8000));

    private async Task WaitForRetry(int failures, Func<bool>? hasBackup, CancellationToken ct)
    {
        long stamp=Environment.TickCount64;
        if (!ct.IsCancellationRequested && memoryKey is {} key && stamp>=nextFault)
        {
            nextFault=stamp+10000;
            RelayLearning.Local.Record(key,DateTimeOffset.UtcNow.ToUnixTimeSeconds(),true,0);
        }
        long start = Environment.TickCount64;
        // Re-check the alternate while waiting. A second failure must not leave us
        // on the old eight-second backoff. Only disconnected links run this loop.
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            bool backup=hasBackup?.Invoke()==true;
            long elapsed=Environment.TickCount64-start;
            ApplyNetworkReset();
            long left=Math.Max(Health.Delay(backup), RetryDelay(failures,backup))-elapsed;
            left=Math.Max(left,circuit.RetryRemaining(Environment.TickCount64,backup));
            if(left<=0 || Interlocked.Read(ref retryWakeAt)>start)
            {
                Trace($"relay.backoff link={GetHashCode():X8} prior_failures={failures} waited_ms={elapsed} alternate={backup}");
                return;
            }
            await Task.Delay((int)Math.Min(left, 250), ct);
        }
    }

    internal async Task Run(Uri endpoint, CancellationToken ct, bool discovered=false, Func<bool>? hasBackup=null)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await RunLink(ct); throw new IOException("Relay transport ended"); }
            catch (Exception e) when (Volatile.Read(ref allowReconnect)!=0 && !ct.IsCancellationRequested &&
                (Transient(e) || e is ObjectDisposedException or InvalidDataException))
            {
                long now=Environment.TickCount64;
                Health.Failure(now);
                ApplyNetworkReset();
                circuit.Interrupted(now, now-connectedAt, endpoint.Scheme=="wss" &&
                    e is WebSocketException { WebSocketErrorCode: WebSocketError.ConnectionClosedPrematurely });
                Trace($"relay.circuit link={GetHashCode():X8} lane={DiagnosticLane} proto={endpoint.Scheme} keepalive_s={web?.Options.KeepAliveInterval.TotalSeconds} up_ms={now-connectedAt} isolation_ms={circuit.Remaining(now)} alternate={hasBackup?.Invoke()==true}");
                var link = Activity;
                string cause = e is KeepaliveTimeout ? "keepalive" : "transport";
                Trace($"managed.relay.interrupted link={GetHashCode():X8} lane={DiagnosticLane} proto={endpoint.Scheme} {Cause(e)} up_ms={now-connectedAt} pong_age_ms={now-link.LastPong} rtt_ms={LastRttMs} rx={RelayRx} tx={RelayTx} pong_timeout={e is KeepaliveTimeout} close={(int?)web?.CloseStatus} ws_close={e.Message=="WebSocket closed"} cause={cause} unconfirmed_ms={now-link.LastConfirmed}");
                await CloseLink(ct);
                int failures = 0;
                while (!ct.IsCancellationRequested)
                {
                    await WaitForRetry(failures++, hasBackup, ct);
                    ApplyNetworkReset();
                    if (endpoint.Scheme=="wss")
                    {
                        bool alternate=hasBackup?.Invoke()==true;
                        int seconds=circuit.Prepare(alternate);
                        Trace($"relay.wss_trial link={GetHashCode():X8} lane={DiagnosticLane} keepalive_s={seconds} alternate={alternate} business_ping=True");
                    }
                    using var attempt=CancellationTokenSource.CreateLinkedTokenSource(ct);
                    attempt.CancelAfter(TimeSpan.FromSeconds(3));
                    try
                    {
                        await Connect(endpoint,attempt.Token,discovered);
                        circuit.Connected();
                        Interlocked.Increment(ref reconnects);
                        Trace($"managed.relay.reopened link={GetHashCode():X8} lane={DiagnosticLane} proto={endpoint.Scheme} attempts={failures} outage_ms={Environment.TickCount64-now}");
                        break;
                    }
                    catch (Exception retry) when (!ct.IsCancellationRequested &&
                        (Transient(retry) || retry is ObjectDisposedException or InvalidDataException))
                    { await CloseLink(ct); }
                }
            }
        }
    }

    internal async Task RunBondLink(Uri endpoint,bool discovered,CancellationToken ct,Func<bool> hasBackup)
    {
        started=Environment.TickCount64;
        memoryKey=RelayLearning.Key(endpoint);
        prior=RelayLearning.Local.Prior(memoryKey,DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        Trace($"relay.history lane={DiagnosticLane} initial_penalty={prior}");
        int failures = 0;
        while(!ct.IsCancellationRequested)
        {
            try
            {
                using(var timer=CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    timer.CancelAfter(TimeSpan.FromSeconds(3));
                    await Connect(endpoint,timer.Token,discovered);
                }
                EnableReconnect();
                failures = 0;
                await Run(endpoint,ct,discovered,hasBackup);
            }
            catch(Exception e) when(!ct.IsCancellationRequested &&
                (Transient(e) || e is ObjectDisposedException or InvalidDataException))
            { await CloseLink(ct); await WaitForRetry(failures++, hasBackup, ct); }
        }
    }

    private async Task RunLink(CancellationToken ct)
    {
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task a=ReadLoop(linked.Token), b=Maintain(linked.Token);
        try { await await Task.WhenAny(a,b); }
        finally
        {
            Volatile.Write(ref linkReady,0);
            await linked.CancelAsync();
            try { await Task.WhenAll(a,b); } catch when (linked.IsCancellationRequested) {}
        }
    }

    internal async Task Park()
    {
        await CloseLink(CancellationToken.None);
        routes.Clear();
        records.Clear();
    }

    private async Task CloseLink(CancellationToken ct)
    {
        Volatile.Write(ref linkReady,0);
        await sendGate.WaitAsync(ct);
        try
        {
            web?.Dispose(); web=null;
            udp?.Dispose(); udp=null;
            stream?.Dispose(); stream=null;
            tcp?.Dispose(); tcp=null;
            Interlocked.Exchange(ref lastRttMs,-1);
            fragments.Clear();
        }
        finally { sendGate.Release(); }
    }

    private sealed class KeepaliveTimeout() : IOException("Relay stopped replying to keepalive");

    private async Task Maintain(CancellationToken ct)
    {
        uint count=1;
        uint? advertisedIp = null;
        byte[] syncBody = [];
        byte[] descriptor = Join(S(1,name),S(2,"OspfRouteRpc"),S(3,"OspfRouteRpc"),N(4,1));
        byte[] seq = new byte[4];
        while (!ct.IsCancellationRequested)
        {
            if (KeepaliveExpired(Environment.TickCount64, Activity.LastConfirmed, Interlocked.Read(ref networkChangedAt)))
                throw new KeepaliveTimeout();
            uint currentPing=count++;
            Volatile.Write(ref pingSequence,currentPing);
            Le(seq,currentPing);
            Interlocked.Exchange(ref pingSentAt,Environment.TickCount64);
            await Send(4,relay,seq,false,ct);
            uint addr=VirtualIp;
            // Identity and relay are constant for this link. Rebuild only after a lease.
            if (advertisedIp != addr)
            {
                advertisedIp = addr;
                byte[] self=Join(N(1,id),B(2,uuid),addr==0?[]:B(4,N(1,addr)),S(6,nodeToken),
                    N(9,addr==0?1UL:2UL),S(10,"2.6.4"),B(11,[]),N(12,session),N(13,24));
                byte[] row=Join(B(1,Join(N(1,id),N(2,1))),B(2,V(relay)));
                byte[] req=Join(N(1,id),N(2,session),N(3,1),B(4,B(1,self)),B(7,B(1,row)));
                syncBody = Join(B(2,req),N(3,3000));
            }
            ulong syncTx=Random64();
            Interlocked.Exchange(ref lastSyncTransaction,syncTx);
            await Rpc(8,relay,syncTx,descriptor,syncBody,!shared,ct);
            if (VirtualIp==0 && Route(HostAddress,out var host))
            {
                Volatile.Write(ref leaseHost,host);
                report?.Invoke("address request, host route found");
                await SendLease(8,host,leaseNonce,0,ct);
            }
            await Task.Delay(VirtualIp==0?500:1400,ct);
        }
    }

    private Task Rpc(byte type,uint to,ulong tx,byte[] desc,byte[] content,bool encrypt,CancellationToken ct) =>
        Send(type,to,Join(N(1,id),N(2,to),N(3,tx),desc.Length>0?B(4,desc):[],
            B(5,content),N(6,type==8?1UL:0UL),N(7,1),B(10,Join(N(1,1),N(2,1)))),encrypt,ct);

    private async Task ReadLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var f=await Receive(ct);
            try { await Handle(f,ct); }
            catch (Exception e) when (e is InvalidDataException or CryptographicException or OverflowException)
            { Interlocked.Increment(ref rejects); }
        }
    }
    private async Task Handle(byte[] f,CancellationToken ct)
    {
        uint from=Le(f), to=Le(f.AsSpan(4)), len=Le(f.AsSpan(12));
        byte type=f[8], flags=f[9];
        bool encrypted=(flags&1)!=0;
        if ((flags&0x10)!=0 || len>1984 || f.Length!=16+len+(encrypted?28:0))
            throw new InvalidDataException("Bad peer frame length or unsupported compression");
        if (type==5 && from==id && to==relay && flags==0 && len==4)
        {
            var now=Environment.TickCount64;
            Activity.Pong(now);
            if (Le(f.AsSpan(16))==Volatile.Read(ref pingSequence)) Interlocked.Exchange(ref lastRttMs,now-Interlocked.Read(ref pingSentAt));
            return;
        }
        if (type==4 && from==relay && to==id && flags==0 && len==4)
        { await Send(5,relay,f[16..],false,ct,pong:true); return; }
        if (to!=id || from==0 || from==id) return;
        byte[] payload;
        if (encrypted)
        {
            payload=new byte[len];
            rxCipher.Decrypt(f.AsSpan((int)len+32,12),f.AsSpan(16,(int)len),f.AsSpan((int)len+16,16),payload);
        }
        else payload=f[16..];
        if (type==1)
        {
            if (!encrypted || !ReadUdp(payload,VirtualIp,out var src,out var sp,out var dp,out var bytes) ||
                !Route(src,out var known) || known!=from || bytes.Length>1416 ||
                (hostLeaseServer && !identity.Owns(from,src,Environment.TickCount64)))
                throw new InvalidDataException("UDP not from a known authenticated room route");
            if (Datagram is not null) await Datagram(src,sp,dp,bytes);
            if (sp!=33771 && dp!=33771) return;
            Interlocked.Increment(ref dataRx); Interlocked.Add(ref rxBytes,bytes.Length);
            if (records.TryGetValue(src,out var row) && row.Id==from)
                records.AddOrUpdate(src,row,(key,latest)=>latest.Id==from
                    ? latest with{Rx=latest.Rx+1,RxBytes=latest.RxBytes+bytes.Length,SeenAt=Environment.TickCount64,PacketAt=Environment.TickCount64}:latest);
        }
        else if (type is 8 or 9)
        {
            if (from!=relay)
            {
                if (encrypted) await HandleLease(type,from,payload,ct);
                return;
            }
            if (!shared && !encrypted) return;
            await HandleRpc(type,from,payload,ct);
        }
    }

    private Task SendLease(byte type,uint other,byte[] nonce,uint ip,CancellationToken ct)
    {
        CheckLeaseAddress(ip);
        byte[] desc=Join(S(1,name),S(2,"Sts2RoomLease"),S(3,"Sts2RoomLease"),N(4,LeasePortVersion));
        return Rpc(type,other,Random64(),desc,Join(B(1,nonce),N(2,ip)),true,ct);
    }

    private static void CheckLeaseAddress(uint ip)
    {
        if (ip!=0 && (ip<0x0a000040 || ip>0x0a0000f7)) throw new InvalidDataException("Invalid test lease range");
    }

    private async Task HandleLease(byte type,uint from,byte[] data,CancellationToken ct)
    {
        var packet=new Pb(data);
        if (packet.Num(1)!=from || packet.Num(2)!=id || packet.Num(7)!=1 ||
            (packet.Num(6)!=0)!=(type==8)) return;
        var descriptor=new Pb(packet.Bytes(4));
        if (descriptor.Str(1)!=name || descriptor.Str(2)!="Sts2RoomLease" ||
            descriptor.Str(3)!="Sts2RoomLease" || descriptor.Num(4)!=LeasePortVersion) return;
        var body=new Pb(packet.Bytes(5));
        byte[] nonce=body.Bytes(1);
        if (nonce.Length!=leaseNonce.Length) return;
        uint requested=checked((uint)body.Num(2));
        if (hostLeaseServer && type==8 && requested==0)
        {
            BeforeLease?.Invoke();
            var ip=identity.Lease(from,Environment.TickCount64);
            if(ip==0) return;
            report?.Invoke("address lease granted");
            await SendLease(9,from,nonce,ip,ct);
        }
        else if (requestLease && VirtualIp==0 && from==Volatile.Read(ref leaseHost) && type==9 &&
                 requested!=0 && CryptographicOperations.FixedTimeEquals(nonce,leaseNonce))
        {
            CheckLeaseAddress(requested);
            Interlocked.CompareExchange(ref identity.Ip,requested,0);
            report?.Invoke("managed IPv4 assigned");
        }
    }

    private async Task HandleRpc(byte type,uint from,byte[] payload,CancellationToken ct)
    {
        var rpc=new Pb(payload);
        if (rpc.Num(1)!=from || rpc.Num(2)!=id || (rpc.Num(6)!=0)!=(type==8)) return;
        var compression=new Pb(rpc.Bytes(10));
        if (compression.Num(1)>1) throw new InvalidDataException("Compressed RPC not supported");
        var total=rpc.Num(7); var index=rpc.Num(8);
        var content=rpc.Bytes(5); var descriptor=rpc.Bytes(4);
        if (total>1)
        {
            var now=Environment.TickCount64;
            foreach (var k in fragments.Where(kv=>now-kv.Value.Born>5000).Select(kv=>kv.Key).ToArray()) fragments.Remove(k);
            if (total>32 || index>=total) throw new InvalidDataException("Bad fragment count");
            var key=(from,id,rpc.Num(3),type);
            if (!fragments.TryGetValue(key,out var state))
            {
                if (fragments.Count>=8) return;
                fragments[key]=state=new(new byte[total][],now);
            }
            if ((ulong)state.Chunks.Length!=total || state.Chunks[index] is not null) return;
            state.Chunks[index]=content; state.Size+=content.Length;
            if (state.Size>48000) { fragments.Remove(key); return; }
            if (index==0) state.Descriptor=descriptor;
            if (state.Chunks.Any(x=>x is null)) return;
            fragments.Remove(key); descriptor=state.Descriptor; content=Join(state.Chunks.Select(x=>x!).ToArray());
        }
        var wrapper=new Pb(content);
        if (type==9)
        {
            if (rpc.Num(3)==Interlocked.Read(ref lastSyncTransaction))
            {
                var result=new Pb(wrapper.Bytes(1));
                if (wrapper.Fields.Any(x=>x.Number==2) || result.Fields.Any(x=>x.Number==3))
                    report?.Invoke("sync refused by relay");
                else if (result.Num(2)!=0) Advertised.TrySetResult();
            }
            return;
        }
        var desc=new Pb(descriptor);
        if (desc.Str(1)!=name || desc.Str(2)!="OspfRouteRpc" || desc.Str(3)!="OspfRouteRpc" || desc.Num(4)!=1)
            return;
        var request=new Pb(wrapper.Bytes(2));
        if (request.Num(1)!=from) return;
        foreach (byte[] info in new Pb(request.Bytes(4)).Repeated(1))
        {
            var p=new Pb(info);
            uint addr=checked((uint)new Pb(p.Bytes(4)).Num(1)), peer=checked((uint)p.Num(1));
            if (addr==VirtualIp || (addr&0xffffff00)!=(HostAddress&0xffffff00) || (addr&255) is 0 or 255 ||
                peer==0 || peer==id || peer==relay ||
                (hostLeaseServer && !identity.Owns(peer, addr))) continue;
            var now=Environment.TickCount64;
            if (routes.TryGetValue(addr,out var old) && old.Id==peer)
            {
                if(records.TryGetValue(addr,out var known) && known.Id==peer)
                    records.TryUpdate(addr,known with {AdvertisedAt=now,SeenAt=now},known);
                continue;
            }
            if (routes.Count<254)
            {
                routes[addr]=(peer,now);
                string nick=p.Str(6);
                records[addr]=new(peer,addr,nick.Length is >0 and <=64?nick:null,0,0,0,0,now) {AdvertisedAt=now};
                report?.Invoke($"route {new IPAddress(new byte[]{(byte)(addr>>24),(byte)(addr>>16),(byte)(addr>>8),(byte)addr})} peer={peer}");
            }
        }
        await Rpc(9,from,rpc.Num(3),[],B(1,Join(N(1,1),N(2,session))),!shared,ct);
    }

    internal void Forget(uint address)
    {
        routes.TryRemove(address, out _);
        records.TryRemove(address, out _);
    }

    internal bool Route(uint dst,out uint dest)
    {
        if (routes.TryGetValue(dst,out var route)) { dest=route.Id; return true; }
        dest=0; return false;
    }
    internal async Task<bool> SendUdp(uint dst,ushort sport,ushort dport,byte[] payload,CancellationToken ct,uint expectedPeer = 0)
    {
        if (!LinkReady || !Route(dst,out var target) || (expectedPeer != 0 && expectedPeer != target) ||
            (hostLeaseServer && !identity.Owns(target, dst))) return false;
        if (!await Send(1,target,IpUdp(VirtualIp,dst,sport,dport,payload),true,ct)) return false;
        if (sport!=33771 && dport!=33771) return true;
        Interlocked.Increment(ref dataTx); Interlocked.Add(ref txBytes,payload.Length);
        if (records.TryGetValue(dst,out var row) && row.Id==target)
            records.AddOrUpdate(dst,row,(key,latest)=>latest.Id==target
                ? latest with{Tx=latest.Tx+1,TxBytes=latest.TxBytes+payload.Length,SeenAt=Environment.TickCount64}:latest);
        return true;
    }
    public void Dispose() { web?.Dispose(); udp?.Dispose(); stream?.Dispose(); tcp?.Dispose(); txCipher.Dispose(); rxCipher.Dispose(); sendGate.Dispose(); }
}
