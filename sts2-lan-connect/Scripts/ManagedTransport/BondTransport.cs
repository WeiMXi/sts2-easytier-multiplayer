using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace ManagedProof;

// Standard EasyTier foreign networks, one game UDP socket. On-wire
// sequence and path-health payloads are room-private (protected by EasyTier).
internal sealed class BondTransport(bool host,int port,string name,string secret,string token,
    (int Lane,string Key,RelayDiscovery.Endpoint Endpoint)[] endpoints, Func<int> allowed,Action<string> report,RoutingMode mode)
{
    private const ushort Game=LoopbackTransport.GamePort, ProbePort=33772, GuestPort=44001;
    private const uint HostIp=LoopbackTransport.HostIp;
    private const int Header=12, FreshMs=1800;
    private long seq, redundant, duplicates;
    private readonly TaskCompletionSource ready=new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<uint,Guest> guests=new();
    private Path[] paths=[];
    internal Task Ready=>ready.Task;
    internal Peer[] Peers=>paths.Select(p=>p.Peer).ToArray();
    internal (Uri Uri,Peer Peer)[] Links=>paths.Select(p=>(p.Endpoint.Uri,p.Peer)).ToArray();
    internal long RedundantPackets=>Interlocked.Read(ref redundant);
    internal long DuplicatesBeforeEnet=>Interlocked.Read(ref duplicates);
    internal int ReadyPaths=>paths.Count(p=>p.Peer.LinkReady && (host ?
        guests.Values.Any(g=>g.Valid(p.Index)) : p.Valid));
    private readonly ConcurrentDictionary<uint,ManagedDirectLane> _direct = new();
    private readonly object _directGate=new();
    private UdpClient? _directGuestSocket;
    private CancellationToken _directStop;
    internal uint ResolveDirectTarget(string? token)
    {
        if (token is null) return 0;
        var found=paths.SelectMany(p=>p.Peer.Routes).Where(p=>p.Name==token)
            .Select(p=>p.Ip).Distinct().Take(2).ToArray();
        if(found.Length!=1)return 0;
        uint target=found[0];
        return (host ? guests.TryGetValue(target,out var guest) && paths.Any(p=>Viable(p,target,guest)) :
            target==HostIp && paths.Any(p=>Viable(p,target,null))) ? target : 0;
    }
    internal void StartManagedDirect(uint target,IPEndPoint[] endpoints,byte[] key,byte[] salt,UdpClient socket)
    {
        lock(_directGate)
        {
            if(_directStop.IsCancellationRequested || _direct.ContainsKey(target) ||
                host && !guests.ContainsKey(target) ||
                !host && (target!=HostIp || _directGuestSocket is null))
                throw new InvalidOperationException("Direct session is unavailable");
            _direct[target]=new ManagedDirectLane(endpoints,key,salt,host,async(frame,ct)=>{
                if(host)
                    return guests.TryGetValue(target,out var participant) &&
                        await Deliver(frame,participant,participant.Socket,0,ct);
                int local=allowed();
                return local is >0 and <=65535 && await Deliver(frame,null,_directGuestSocket!,local,ct);
            },_directStop,socket);
        }
    }
    internal async Task StopManagedDirect(uint target)
    {
        ManagedDirectLane? lane;
        lock(_directGate) _direct.TryRemove(target,out lane);
        if(lane is not null) await lane.DisposeAsync();
    }
    private readonly ConcurrentDictionary<uint,string> _natHints=new();
    internal void NoteNatHint(uint target,string value)=>_natHints[target]=value;
    internal string? NatHint(uint target)=>_natHints.GetValueOrDefault(target);
    internal long DirectRtt(uint target)=>_direct.TryGetValue(target,out var lane)?lane.Rtt:-1;
    internal string? DirectFamily(uint target)=>_direct.TryGetValue(target,out var lane) && lane.Ready
        ? lane.UsesIPv6 ? "P2P UDP/IPv6" : "P2P UDP" : null;
    internal bool IsDirectReady(uint target)=>_direct.TryGetValue(target,out var lane) && lane.Ready;
    internal bool IsDirectFinished(uint target)=>_direct.TryGetValue(target,out var lane) && lane.Finished;
    private int nextLabel;
    private readonly ConcurrentDictionary<uint,(int Label,int Attempts,string Stage,long Retry)> stages=new();
    internal void NoteStage(uint target,string stage,long retry=0,bool begin=false)
    {
        stages.TryGetValue(target,out var old);
        if (!begin && stage==old.Stage && retry==old.Retry) return;
        int count=old.Attempts+(begin?1:0);
        int label=old.Label==0?Interlocked.Increment(ref nextLabel):old.Label;
        stages[target]=(label,count,stage,retry);
        report($"P2P · 连接 {label} · 第 {count} 次 · {stage}"+(retry>0?" · 已安排重试":""));
    }
    internal string? Diagnostic(uint target)
    {
        if (!stages.TryGetValue(target,out var s)) return null;
        long seconds=Math.Max(0,(s.Retry-Environment.TickCount64+999)/1000);
        return $"连接 {s.Label} · 第 {s.Attempts} 次 · {s.Stage}"+(seconds>0?$" · {seconds}s 后重试":"");
    }
    internal string? DirectStatus(uint target)=>_direct.TryGetValue(target,out var lane)
        ? lane.Ready ? $"P2P 直连{(DirectSelected(target) ? "（选用）" : "（备用）")} · {lane.Quality(Environment.TickCount64).Describe()} · 收 {lane.Rx} 包/{lane.RxBytes} B · 发 {lane.Tx} 包/{lane.TxBytes} B" : (lane.Finished ? "P2P 验证未通过 · 使用中继" : $"P2P 探测中（{lane.Paths} 个候选） · 使用中继")
        : null;
#if STS2_DIRECT_LAB
    internal long DirectIterations(uint target) => _direct.TryGetValue(target, out var lane) ? lane.Iterations : -1;
    private readonly object _labGate=new();
    private DirectLaneLab? _lab;
    private uint _labRemote;
    private UdpClient? _labGuestSocket;
    private CancellationToken _labStop;
    internal bool LabDirectReady=>Volatile.Read(ref _lab)?.Ready==true;
    internal long LabDirectTx=>Volatile.Read(ref _lab)?.Tx??0;
    internal long LabDirectRx=>Volatile.Read(ref _lab)?.Rx??0;
    private long _labRelayFallback;
    internal long LabRelayFallback=>Interlocked.Read(ref _labRelayFallback);
    internal void StartAuthorizedDirectLab(uint remote,int localPort,int remotePort,byte[] key,byte[] salt,UdpClient? adopted=null)
    {
        if(adopted is not null && adopted.Client.LocalEndPoint is not IPEndPoint ep ||
           adopted is not null && !new IPEndPoint(IPAddress.Loopback,localPort).Equals(adopted.Client.LocalEndPoint))
            throw new ArgumentException("Fixture socket identity mismatch");
        if(localPort is <1024 or >65535 || remotePort is <1024 or >65535 || key.Length!=32 || salt.Length!=32)
            throw new ArgumentException("Validated fixture endpoints and ephemeral keys required");
        lock(_labGate)
        {
            if(_lab is not null || _labStop.IsCancellationRequested)
                throw new InvalidOperationException("Direct fixture already configured or room stopped");
            if(host && !guests.ContainsKey(remote) || !host && (remote!=HostIp || _labGuestSocket is null))
                throw new InvalidOperationException("Existing room seat required");
            _labRemote=remote;
            _lab=new DirectLaneLab(localPort,remotePort,key,salt,host,async(frame,ct)=>{
                if(host)
                    return guests.TryGetValue(remote,out var participant) &&
                        await Deliver(frame,participant,participant.Socket,0,ct);
                int local=allowed();
                return local is >0 and <=65535 && await Deliver(frame,null,_labGuestSocket!,local,ct);
            },_labStop,adopted);
        }
    }
    internal async Task StopAuthorizedDirectLab()
    {
        DirectLaneLab? drop;
        lock(_labGate) { drop=_lab; _lab=null; }
        if(drop is not null)await drop.DisposeAsync();
    }
#endif
    private readonly PathSelection _guestChoice = new();
    private int RelayLane(int index) => index >= 0 && index < paths.Length ? paths[index].Lane : -1;
    internal RouteHistory.Snapshot? Inspect(uint id)
    {
        if (host)
            return guests.Values.FirstOrDefault(g => g.Owner == id)?.Choice.History.Read(Environment.TickCount64);
        return paths.Any(p => p.Peer.Route(HostIp, out var owner) && owner == id)
            ? _guestChoice.History.Read(Environment.TickCount64) : null;
    }

    internal IEnumerable<RouteHistory.Snapshot> Histories() => host
        ? guests.Values.Select(g => g.Choice.History.Read(Environment.TickCount64))
        : [_guestChoice.History.Read(Environment.TickCount64)];

    internal int ActivePath => RelayLane(host
        ? guests.OrderBy(g => g.Key).Select(g => g.Value.Choice.Current).FirstOrDefault(i => i >= 0, -1)
        : _guestChoice.Current);
    internal Peer? Best
    {
        get
        {
            int active = ActivePath;
            return paths.FirstOrDefault(p => p.Lane == active)?.Peer ??
                paths.FirstOrDefault(p => p.Peer.LinkReady)?.Peer ?? paths.FirstOrDefault()?.Peer;
        }
    }
    private bool Viable(Path p,uint target,Guest? g) => p.Peer.LinkReady &&
        (g?.Valid(p.Index)??p.Valid) && p.Peer.Route(target,out _);

    private static PathQuality Quality(Path path, Guest? guest, long now) =>
        guest is null ? path.Probes.Quality(now) : guest.Probes[path.Index]?.Quality(now) ?? default;

    private int Select(uint target, Guest? guest, Span<PathQuality?> candidates)
    {
        long now = Environment.TickCount64;
        foreach (var p in paths)
            candidates[p.Index] = Viable(p, target, guest) ? Quality(p, guest, now) : null;
        candidates[^1] = _direct.TryGetValue(target, out var lane) && lane.Ready ? lane.Quality(now) : null;
        // De-prioritise a silent primary early only with a fresh, verified alternative.
        var choice=guest?.Choice ?? _guestChoice;
        var prior=choice.Plan;
        long Age(int i)=>now-(guest is null ? Interlocked.Read(ref paths[i].LastConfirm) :
            Interlocked.Read(ref guest.Confirm[i]));
        if(prior.Primary>=0 && prior.Primary<paths.Length && Age(prior.Primary)>1200 &&
            prior.Backup>=0 && candidates[prior.Backup] is { Samples: >=3, Degraded:false } &&
            (prior.Backup==paths.Length || Age(prior.Backup)<800))
            candidates[prior.Primary]=null;
        return choice.Update(candidates, mode, now);
    }

    private void RefreshChoice(uint target, Guest? guest)
    {
        Span<PathQuality?> candidates = stackalloc PathQuality?[paths.Length + 1];
        Select(target, guest, candidates);
        var pacing=guest?.Pacing ?? localPacing;
        long now=Environment.TickCount64;
        if(!pacing.FeedbackDue(now)) return;
        // Advisory only. Never feed feedback through ENet or the direct game-frame channel.
        candidates[^1]=null;
        int index=PathSelection.TakeBest(candidates,mode);
        if(index<0 || Busy(index,target) || !limiter.Reserve(pacing.Budget,1,true,now)) return;
        Enqueue(index,target,host?ProbePort:GuestPort,host?GuestPort:ProbePort,[8],guest,now+100);
    }

    internal bool DirectSelected(uint target) => IsDirectReady(target) &&
        (host ? guests.TryGetValue(target, out var guest) && guest.Choice.Current == paths.Length
              : target == HostIp && _guestChoice.Current == paths.Length);

    internal record Observation(uint Id, int Lane, bool Ready, bool Selected, PathQuality Quality)
    {
        internal long Rtt => Quality.Samples > 0 ? (long)Quality.Rtt : -1;
    }
    internal Observation[] Observe(uint target)
    {
        Guest? guest = null;
        if (host ? !guests.TryGetValue(target, out guest) : target != HostIp) return [];
        int selected = (guest?.Choice ?? _guestChoice).Current;
        long now = Environment.TickCount64;
        var lanes = paths.Select(p => new Observation(p.Peer.RelayId, p.Lane, Viable(p, target, guest),
            p.Index == selected, Quality(p, guest, now))).ToArray();
        // Expiry can precede the next send/watch tick. Preview the same fallback without
        // changing the hold timer just because the user opened the HUD.
        if (!DirectSelected(target) && !lanes.Any(x => x.Ready && x.Selected))
        {
            int best = -1;
            for (int i = 0; i < lanes.Length; i++)
            {
                if (!lanes[i].Ready) continue;
                if (best < 0 || lanes[i].Quality.Score(mode, false) < lanes[best].Quality.Score(mode, false))
                    best = i;
            }
            if (best >= 0) lanes[best] = lanes[best] with { Selected = true };
        }
        return lanes;
    }
    internal long Drops=>paths.Sum(p=>Interlocked.Read(ref p.Drops));

    private sealed class Path(int index,int lane,RelayDiscovery.Endpoint ep,Peer peer)
    {
        internal readonly int Index=index, Lane=lane;
        internal readonly RelayDiscovery.Endpoint Endpoint=ep;
        internal readonly Peer Peer=peer;
        internal readonly Channel<(uint Destination,ushort From,ushort To,byte[] Bytes,uint Owner,long? Expiry)> Queue=
            Channel.CreateBounded<(uint,ushort,ushort,byte[],uint,long?)>(new BoundedChannelOptions(64)
               { SingleReader=true, FullMode=BoundedChannelFullMode.Wait });
        internal long Echo, Drops;
        internal readonly ProbeWindow<long> Probes = new(FreshMs, static (a, b) => a == b);
        internal long LastConfirm=-100000;
        internal bool Valid=>Environment.TickCount64-Interlocked.Read(ref LastConfirm)<=FreshMs;
    }
    private sealed class Guest(UdpClient socket, PacketPolicy policy, int pathCount, uint owner) : IDisposable
    {
        internal readonly uint Owner = owner;
        internal Task Pump = Task.CompletedTask;
        internal readonly UdpClient Socket=socket;
        internal readonly PacketPolicy Policy=policy;
        // Each path has a single relay reader. Only allocate windows for common paths.
        internal readonly ProbeWindow<long>?[] Probes = new ProbeWindow<long>?[pathCount];
        internal readonly long[] Confirm=Unconfirmed(pathCount);
        private static long[] Unconfirmed(int count)
        {
            var values = new long[count];
            Array.Fill(values, -100000L);
            return values;
        }
        internal readonly PacketRepair.Receiver Seen=new();
        internal readonly PacketPacing Pacing = new();
        internal long TxSequence;
        internal readonly PathSelection Choice=new();
        internal bool Valid(int index)=>Environment.TickCount64-Interlocked.Read(ref Confirm[index])<=FreshMs;
        public void Dispose()=>Socket.Dispose();
    }

    // Exact duplicate rejection, allowing ordinary cross-link reordering.
    internal sealed class SequenceWindow
    {
        private ulong most;
        private UInt128 window;
        internal bool Accept(ulong value)
        {
            if(value==0) return false;
            lock(this)
            {
                if(value>most)
                {
                    ulong gap=value-most;
                    window=gap>=128?1:(window<<(int)gap)|1;
                    most=value; return true;
                }
                ulong behind=most-value;
                if(behind>=128 || (window & ((UInt128)1<<(int)behind))!=0) return false;
                window|=(UInt128)1<<(int)behind;return true;
            }
        }
    }
    private PacketPolicy localPolicy;
    private readonly PacketRepair.Receiver hostSeen=new();
    internal static byte[] Frame(byte[] payload, ulong number)
    {
        var frame=new byte[payload.Length+Header];
        BinaryPrimitives.WriteUInt32LittleEndian(frame,PacketRepair.Game);
        BinaryPrimitives.WriteUInt64LittleEndian(frame.AsSpan(4),number);
        payload.CopyTo(frame,Header);
        return frame;
    }
    private long paritySent,recovered;
    internal long ParitySent => Interlocked.Read(ref paritySent);
    internal long Recovered => Interlocked.Read(ref recovered);

    private async Task<bool> Deliver(byte[] data, Guest? guest, UdpClient socket, int localPort, CancellationToken ct)
    {
        bool fec = (guest?.Policy ?? localPolicy) is PacketPolicy.Extreme or PacketPolicy.Smart;
        var (first,second,duplicate) = (guest?.Seen ?? hostSeen).Admit(data,fec,Environment.TickCount64);
        if (duplicate) Interlocked.Increment(ref duplicates);
        if (second != null)
        {
            Interlocked.Increment(ref recovered);
            if((guest?.Policy ?? localPolicy)==PacketPolicy.Smart)
                (guest?.Pacing ?? localPacing).Repaired();
            if (first == null || PacketRepair.Number(second) < PacketRepair.Number(first))
                (first,second) = (second,first);
        }
        if (first == null) return false;
        var history = (guest?.Choice ?? _guestChoice).History;
        async ValueTask Forward(byte[] frame)
        {
            if (guest != null) await socket.SendAsync(frame.AsMemory(Header),ct);
            else await socket.SendAsync(frame.AsMemory(Header),new IPEndPoint(IPAddress.Loopback,localPort),ct);
            history.Received(frame.Length - Header);
        }
        await Forward(first);
        if (second != null) await Forward(second);
        return true;
    }

    internal async Task Run(bool sendRedundant,CancellationToken ct,PacketPolicy? policy=null)
    {
        localPolicy=policy ?? (sendRedundant ? PacketPolicy.DualPath : PacketPolicy.Single);
        using var life=CancellationTokenSource.CreateLinkedTokenSource(ct);
        var stop=life.Token;
        using var udp=host?null:new UdpClient(new IPEndPoint(IPAddress.Loopback,port));
        _directStop=stop;_directGuestSocket=udp;
#if STS2_DIRECT_LAB
        _labStop=stop;
        _labGuestSocket=udp;
#endif
        var identity=new Peer.PeerIdentity(host?HostIp:0);
        paths=endpoints.Select((e,i)=>new Path(i,e.Lane,e.Endpoint,
            new Peer(name+"-b"+e.Key,secret,identity,token,report))).ToArray();
        var loops=new List<Task>();
        void Start(Task t)=>loops.Add(t);
        foreach(var path in paths)
        {
            path.Peer.Datagram+=(from,sp,dp,bytes)=>Receive(path,from,sp,dp,bytes,udp,stop);
            Start(path.Peer.RunBondLink(path.Endpoint.Uri, path.Endpoint.Discovered, stop,
                () => OtherRelayAvailable(path)));
            Start(Writer(path,stop));
        }
        Start(RepeatAfter(early,20,stop));
        Start(RepeatAfter(late,40,stop));
        if (!host) Start(ReceiveLocal(udp!,stop));
        var critical=loops.ToArray();
        var watchdog=Watch(identity,stop);
        loops.Add(watchdog);
        try
        {
            await await Task.WhenAny(critical.Append(watchdog));
        }
        finally
        {
            await life.CancelAsync();
            foreach(uint target in _direct.Keys) await StopManagedDirect(target);
#if STS2_DIRECT_LAB
            DirectLaneLab? lane;
            lock(_labGate) { lane=_lab; _lab=null; }
            if(lane is not null) await lane.DisposeAsync();
#endif
            try{await Task.WhenAll(loops);}catch when(stop.IsCancellationRequested){}
            foreach(var g in guests.Values) g.Dispose();
            try { await Task.WhenAll(guests.Values.Select(g => g.Pump)); } catch when (stop.IsCancellationRequested) { }
            foreach(var p in paths)p.Peer.Dispose();
        }
    }

    private bool OtherRelayAvailable(Path failed)
    {
        foreach (var path in paths)
        {
            if (path == failed || !path.Peer.LinkReady) continue;
            if (host ? path.Peer.Advertised.Task.IsCompletedSuccessfully : Viable(path, HostIp, null))
                return true;
        }
        return false;
    }

    // Keep every relay discoverable. Sample verified reserve links at 1 Hz,
    // staggered across ticks. New, stale and selected links stay at 2 Hz.
    internal static bool ShouldProbe(int count, int index, int tick, bool valid, int primary, int backup, int reserve=-1) =>
        count <= 2 || !valid || primary < 0 || backup < 0 || index == primary || index == backup ||
        // The third path stays hot at the existing 1 Hz. With a healthy
        // trio, other verified paths also stay at 1 Hz, never broadcast game data.
        (index==reserve ? (tick & 1)==0 : ((tick + index) & 1)==0);

    private void Retire(uint address)
    {
        foreach (var path in paths) path.Peer.Forget(address);
        _natHints.TryRemove(address, out _);
        stages.TryRemove(address,out _);
        if (!guests.TryRemove(address, out var guest)) return;
        guest.Dispose();
        _ = guest.Pump.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
    }

    private async Task Watch(Peer.PeerIdentity identity, CancellationToken ct)
    {
        long nextSweep = 0;
        int tick = 0;
        while(!ct.IsCancellationRequested)
        {
            var (primary, backup, reserve) = _guestChoice.Plan;
            tick++;
            foreach (var p in paths)
            {
                if (!p.Peer.LinkReady) continue;
                if(host)
                {
                    if(p.Peer.Advertised.Task.IsCompletedSuccessfully) ready.TrySetResult();
                }
                else if (p.Peer.VirtualIp != 0 && p.Peer.Route(HostIp, out _))
                {
                    if (!ShouldProbe(paths.Length, p.Index, tick, p.Valid, primary, backup, reserve)) continue;
                    byte[] probe=new byte[17];
                    probe[0]=(byte)localPolicy;
                    long challenge=Wire.Random64Signed();
                    // Initial route discovery is not a loss sample. The host may still
                    // be waiting for the guest advertisement on this particular relay.
                    p.Probes.Issue(challenge, Environment.TickCount64, Interlocked.Read(ref p.LastConfirm) >= 0);
                    BinaryPrimitives.WriteInt64LittleEndian(probe.AsSpan(1),challenge);
                    BinaryPrimitives.WriteInt64LittleEndian(probe.AsSpan(9),Interlocked.Read(ref p.Echo));
                    p.Queue.Writer.TryWrite((HostIp,GuestPort,ProbePort,probe,0,null));
                    if(p.Valid) ready.TrySetResult();
                }
            }
            if (host)
            {
                long now = Environment.TickCount64;
                if (now >= nextSweep)
                {
                    lock (_directGate)
                        identity.Sweep(now, address => _direct.ContainsKey(address), Retire);
                    nextSweep = now + 5000;
                }
                foreach (var pair in guests)
                {
                    var guest=pair.Value;
                    if (guest.Policy is PacketPolicy.Extreme or PacketPolicy.Smart)
                    {
                        guest.Seen.Expire(now);
                        Volatile.Read(ref guest.Pacing.Encoder)?.Expire(now);
                    }
                    RefreshChoice(pair.Key,guest);
                }
            }
            else
            {
                if (localPolicy is PacketPolicy.Extreme or PacketPolicy.Smart)
                {
                    hostSeen.Expire(Environment.TickCount64);
                    Volatile.Read(ref localPacing.Encoder)?.Expire(Environment.TickCount64);
                }
                RefreshChoice(HostIp,null);
            }
            await Task.Delay(500,ct);
        }
    }

    private async Task Writer(Path p,CancellationToken ct)
    {
        await foreach(var datagram in p.Queue.Reader.ReadAllAsync(ct))
        {
            if (datagram.Expiry is long until && Environment.TickCount64 > until)
            {
                Interlocked.Increment(ref expired);
                continue;
            }
            bool sent = await p.Peer.SendUdp(datagram.Destination,datagram.From,datagram.To,datagram.Bytes,ct,datagram.Owner);
            if (datagram.Expiry.HasValue && sent)
            {
                Interlocked.Increment(ref relayExtras);
                Interlocked.Add(ref relayCost,datagram.Bytes.Length+ExtraLimiter.Envelope);
            }
        }
    }
    private bool Enqueue(int index, uint dest, ushort from, ushort to, byte[] frame, Guest? guest, long? expiry=null)
    {
        if (index < 0) return false;
        if (index == paths.Length)
            return _direct.TryGetValue(dest, out var lane) && lane.TrySend(frame);
        var path = paths[index];
        if (!Viable(path, dest, guest)) return false;
        if (path.Queue.Writer.TryWrite((dest, from, to, frame, guest?.Owner ?? 0,expiry))) return true;
        Interlocked.Increment(ref path.Drops);
        return false;
    }

    private void Send(uint dest,ushort from,ushort to,byte[] bytes,Guest? g)
    {
        if(bytes.Length>1400 || paths.Length==0) return;
        var frame=Frame(bytes,(ulong)(g is null?Interlocked.Increment(ref seq):Interlocked.Increment(ref g.TxSequence)));
#if STS2_DIRECT_LAB
        if(dest==_labRemote && Volatile.Read(ref _lab) is {} labLane)
        {
            if(labLane.TrySend(frame))return;
            Interlocked.Increment(ref _labRelayFallback);
        }
#endif
        var choice = g?.Choice ?? _guestChoice;
        var (primary, backup, reserve) = choice.Plan;
        var policy = g?.Policy ?? localPolicy;
        int used = FirstAvailable(dest, from, to, frame, g, primary, backup);
        if (used < 0) return;
        choice.History.Sent(bytes.Length);
        if (policy == PacketPolicy.Single) return;
        var pacing = g?.Pacing ?? localPacing;
        long now = Environment.TickCount64;
        var quality = used < paths.Length ? Quality(paths[used],g,now) :
            _direct.TryGetValue(dest,out var direct) ? direct.Quality(now) : default;
        int copies = pacing.Copies(policy,quality,now,Busy(used,dest));
        if (copies < 2) return;
        // A second proof may arrive between watchdog updates. Refresh on demand
        // instead of falling back to one copy until the next 500 ms tick.
        int alternate = used == primary ? backup : primary;
        if (paths.Length > 1 || _direct.ContainsKey(dest))
        {
            if (alternate < 0 || alternate == used ||
                (alternate < paths.Length ? !Viable(paths[alternate],dest,g) : !IsDirectReady(dest)))
            {
                Span<PathQuality?> live = stackalloc PathQuality?[paths.Length + 1];
                Select(dest,g,live);
                live[used] = null;
                alternate = PathSelection.TakeBest(live,mode);
            }
        }
        var item = new Repeat(Environment.TickCount64, dest, from, to, frame, g, used);
        bool doubled = alternate >= 0 && alternate != used && Extra(item,alternate);
        if (!doubled && policy != PacketPolicy.DualPath && !early.Writer.TryWrite(item))
            Interlocked.Increment(ref suppressed);
        // Never count a fallback copy on the same lane as a third path.
        int third = reserve >= 0 && reserve != used && reserve != alternate &&
            (reserve==paths.Length ? IsDirectReady(dest) : Viable(paths[reserve],dest,g))
            && !Busy(reserve,dest) ? reserve : -1;
        if (copies==2 && pacing.UseParity(policy,quality,now) &&
            (pacing.Encoder ??= new PacketRepair.Encoder()).Push(frame,now) is { } parity)
        {
            // A full-size direct frame leaves no space for two length bytes.
            // Keep the MTU and use a verified relay for parity when available.
            int lane = third>=0 && (third!=paths.Length || parity.Length<=1212) ? third :
                used == paths.Length && parity.Length > 1212 ? alternate : used;
            if (lane < 0 || !late.Writer.TryWrite(item with { Frame=parity, Lane=lane }))
                Interlocked.Increment(ref suppressed);
        }
        if (copies >= 3 && !late.Writer.TryWrite(third>=0 ? item with { Lane=third } : item)) Interlocked.Increment(ref suppressed);
    }

    private int FirstAvailable(uint dest, ushort from, ushort to, byte[] frame, Guest? g, int primary, int backup)
    {
        if (Enqueue(primary,dest,from,to,frame,g)) return primary;
        if (Enqueue(backup,dest,from,to,frame,g)) return backup;
        Span<PathQuality?> candidates = stackalloc PathQuality?[paths.Length + 1];
        Select(dest, g, candidates);
        if (primary >= 0) candidates[primary] = null;
        if (backup >= 0) candidates[backup] = null;
        while (true)
        {
            int index = PathSelection.TakeBest(candidates, mode);
            if (index < 0 || Enqueue(index,dest,from,to,frame,g)) return index;
        }
    }

    private readonly record struct Repeat(long At,uint Dest,ushort From,ushort To,byte[] Frame,Guest? Guest,int Lane);
    private static Channel<Repeat> RepeatQueue() => Channel.CreateBounded<Repeat>(
        new BoundedChannelOptions(128) { SingleReader=true, FullMode=BoundedChannelFullMode.Wait });
    private readonly Channel<Repeat> early = RepeatQueue();

    private readonly Channel<Repeat> late = RepeatQueue();
    private readonly PacketPacing localPacing = new();
    private readonly ExtraLimiter limiter = new();
    private long relayExtras, relayCost, expired, limited;
    internal long RelayExtras => Interlocked.Read(ref relayExtras);
    internal long RelayCost => Interlocked.Read(ref relayCost);
    internal long Expired => Interlocked.Read(ref expired);
    internal long Limited => Interlocked.Read(ref limited);
    private long extraBytes, suppressed;
    internal long ExtraBytes => Interlocked.Read(ref extraBytes);
    internal long Suppressed => Interlocked.Read(ref suppressed);
    private bool Busy(int index,uint dest) => index == paths.Length
        ? !_direct.TryGetValue(dest,out var lane) || lane.Busy
        : paths[index].Queue.Reader.Count >= 32;

    private bool Extra(Repeat item,int index)
    {
        long now = Environment.TickCount64;
        int bytes = item.Frame.Length;
        bool relayed = index < paths.Length;
        if (Busy(index,item.Dest) || (relayed && !Viable(paths[index],item.Dest,item.Guest)))
        {
            Interlocked.Increment(ref suppressed);
            return false;
        }
        if (!limiter.Reserve((item.Guest?.Pacing ?? localPacing).Budget,bytes,relayed,now))
        {
            Interlocked.Increment(ref limited);
            return false;
        }
        if (!Enqueue(index,item.Dest,item.From,item.To,item.Frame,item.Guest,item.At+100))
        {
            Interlocked.Increment(ref suppressed);
            return false;
        }
        Interlocked.Add(ref extraBytes,bytes);
        if (PacketRepair.IsParity(item.Frame)) Interlocked.Increment(ref paritySent);
        else Interlocked.Increment(ref redundant);
        return true;
    }

    private async Task RepeatAfter(Channel<Repeat> queue,int delay,CancellationToken ct)
    {
        await foreach (var item in queue.Reader.ReadAllAsync(ct))
        {
            long left = item.At + delay - Environment.TickCount64;
            if (left > 0) await Task.Delay((int)left,ct);
            if (ct.IsCancellationRequested) return;
            if (Environment.TickCount64 - item.At > delay + 60 ||
                host && (!guests.TryGetValue(item.Dest,out var current) || current != item.Guest))
            {
                Interlocked.Increment(ref expired);
                continue;
            }
            Extra(item,item.Lane);
        }
    }

    private async Task ReceiveLocal(UdpClient listener,CancellationToken ct)
    {
        while(!ct.IsCancellationRequested)
        {
            var packet=await listener.ReceiveAsync(ct);
            if(packet.RemoteEndPoint.Port==allowed()) Send(HostIp,GuestPort,Game,packet.Buffer,null);
        }
    }

    private async Task Receive(Path path,uint source,ushort sp,ushort dp,byte[] data,
        UdpClient? udp,CancellationToken ct)
    {
        if(!host)
        {
            if(source!=HostIp || dp!=GuestPort)return;
            if(sp==ProbePort && data is [8] && path.Valid && localPolicy==PacketPolicy.Smart)
                localPacing.Benefit(Environment.TickCount64);
            else if(sp==ProbePort && data.Length==17 && data[0]==3)
            {
                long now = Environment.TickCount64;
                long response = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(1));
                if (!path.Probes.Consume(response, now, out _)) return;
                long echo=BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(9));
                Interlocked.Exchange(ref path.Echo,echo);
                Interlocked.Exchange(ref path.LastConfirm,now);
                var ack=new byte[17]; ack[0]=4;
                BinaryPrimitives.WriteInt64LittleEndian(ack.AsSpan(9),echo);
                path.Queue.Writer.TryWrite((HostIp,GuestPort,ProbePort,ack,0,null));
            }
            else if(sp==Game && allowed() is int destination && destination is >0 and <=65535)
                await Deliver(data,null,udp!,destination,ct);
            return;
        }
        if(sp!=GuestPort || source<0x0a000040 || source>0x0a0000f7) return;
        if(dp==ProbePort && data is [8] && guests.TryGetValue(source,out var sender) &&
            sender.Policy==PacketPolicy.Smart && sender.Valid(path.Index))
            sender.Pacing.Benefit(Environment.TickCount64);
        else if(dp==ProbePort && data.Length==17 && data[0]==4 && guests.TryGetValue(source,out var acked))
        {
            long echo=BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(9));
            int ix=path.Index;
            long now = Environment.TickCount64;
            if (acked.Probes[ix]?.Consume(echo, now, out _) == true)
            {
                Interlocked.Exchange(ref acked.Confirm[ix], now);
            }
        }
        else if(dp==ProbePort && data.Length==17 && Enum.IsDefined((PacketPolicy)data[0]))
        {
            Guest g;
            lock(guests)
            {
                if(!guests.TryGetValue(source,out g!))
                {
                    if(guests.Count>=184) return;
                    var outgoing=new UdpClient(new IPEndPoint(IPAddress.Loopback,0));
                    outgoing.Connect(IPAddress.Loopback,port);
                    if (!path.Peer.Route(source, out var owner)) { outgoing.Dispose(); return; }
                    guests[source]=g=new Guest(outgoing,(PacketPolicy)data[0],paths.Length,owner);
                    g.Pump = ReceiveHost(g,source,ct);
                }
            }
            long echo=BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(9));
            long challenge=Wire.Random64Signed();
            int i=path.Index;
            long now = Environment.TickCount64;
            // A piggybacked echo proves reachability but includes the guest's wait until its next probe.
            var probes = g.Probes[i] ??= new ProbeWindow<long>(FreshMs, static (a, b) => a == b);
            if (probes.Consume(echo, now, out _, measure: false))
                Interlocked.Exchange(ref g.Confirm[i], now);
            probes.Issue(challenge, now);
            var response=(byte[])data.Clone();response[0]=3;
            BinaryPrimitives.WriteInt64LittleEndian(response.AsSpan(9),challenge);
            path.Queue.Writer.TryWrite((source,ProbePort,GuestPort,response,g.Owner,null));
        }
        else if(dp==Game && guests.TryGetValue(source,out var peer))
            await Deliver(data,peer,peer.Socket,0,ct);
    }
    private async Task ReceiveHost(Guest g,uint who,CancellationToken ct)
    {
        while(!ct.IsCancellationRequested)
        {
            try
            {
                var received=await g.Socket.ReceiveAsync(ct);
                Send(who,Game,GuestPort,received.Buffer,g);
            }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) when (!guests.TryGetValue(who, out var current) || current != g) { return; }
            catch(SocketException e) when(e.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionRefused) {}
        }
    }
}
