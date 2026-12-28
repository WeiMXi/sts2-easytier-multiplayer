using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace ManagedProof;

// Standard EasyTier foreign networks, one game UDP socket. On-wire
// sequence and path-health payloads are room-private (protected by EasyTier).
internal sealed partial class BondTransport(bool host,int port,string name,string secret,string token,
    (int Lane,string Key,RelayDiscovery.Endpoint Endpoint)[] endpoints, Func<int> allowed,Action<string> report,RoutingMode mode,AdaptiveAvailability? guestAvailability = null)
{
    private const ushort Game=LoopbackTransport.GamePort, ProbePort=33772, GuestPort=44001;
    private const uint HostIp=LoopbackTransport.HostIp;
    private const int Header=12, FreshMs=1800;
    private string[] relayLabels = [];
    internal void SetRelayLabels(string[] labels)
    {
        relayLabels = (string[])labels.Clone();
        _guestChoice.History.SetRelayLabels(relayLabels);
    }

    private sealed record StrategyReport(RoutingMode Mode, PacketPolicy Policy, int Tier, uint Seconds, bool Waiting, long At);

    private static string RouteLabel(RoutingMode value) => value switch
    {
        RoutingMode.PreferDirect => "优先直连",
        RoutingMode.LowLatency => "优先低延迟",
        RoutingMode.Stable => "优先稳定",
        _ => "自动选路",
    };

    private static string DescribeTier(int tier) => tier switch
    {
        4 => "节省流量 · 单路 1.2 倍",
        5 => "主备双发 · 每路 1.2 倍",
        _ => $"高可用 · 每路 {(tier / 4.0).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)} 倍",
    };

    private static string PolicyLabel(PacketPolicy policy, int tier, long seconds, bool waiting)
    {
        if (policy == PacketPolicy.Smart)
        {
            string timing = waiting ? " · 等待恢复" : seconds < 0 ? "" :
                seconds >= 3600 ? $" · 约 {(seconds + 3599) / 3600} 小时后降档" :
                seconds >= 60 ? $" · {(seconds + 59) / 60} 分钟内降档" : $" · {seconds} 秒后降档";
            return "智能加速 → " + DescribeTier(tier) + timing;
        }
        int fixedTier = AdaptiveAvailability.FixedQuarters(policy);
        return fixedTier > 0 ? DescribeTier(fixedTier) : policy switch
        {
            PacketPolicy.Economy120 => DescribeTier(4),
            PacketPolicy.Dual120 => DescribeTier(5),
            PacketPolicy.DualPath => "旧版主备双发",
            PacketPolicy.Extreme => "旧版双发纠错",
            _ => "单发",
        };
    }

    private static long SecondsLeft(long ms) => ms < 0 ? -1 : ms / 1000 + (ms % 1000 == 0 ? 0 : 1);

    internal string PacketStrategy(uint target)
    {
        string route = RouteLabel(mode);
        if (host && target == 0) return route + " · 发包按成员设置";
        Guest? guest = null;
        if (host && !guests.TryGetValue(target, out guest)) return "";
        if (!host && target != 0 && target != HostIp) return "";
        long now = Environment.TickCount64;
        var policy = guest?.Policy ?? localPolicy;
        var state = (guest?.Pacing ?? localPacing).Availability.Snapshot(now);
        bool healthyDirectLight = policy == PacketPolicy.Smart && DirectSelected(target) &&
            _direct.TryGetValue(target, out var directLane) && !directLane.Suspect &&
            DirectHealthyLightCopy(directLane.Quality(now));
        string own = route + " · " + PolicyLabel(policy, state.Tier, SecondsLeft(state.RemainingMs), state.Waiting) +
            (healthyDirectLight ? " · 直连稳定（1.2×）" : "");
        if (!host) return own;
        if (guest!.ReportedStrategy is not { } remote || now - remote.At > 12_000) return "房主发往成员 · " + own;
        long seconds = remote.Seconds == uint.MaxValue ? -1 : Math.Max(0, remote.Seconds - (now-remote.At)/1000);
        return "成员发送 · " + RouteLabel(remote.Mode) + " · " + PolicyLabel(remote.Policy,remote.Tier,seconds,remote.Waiting)
            + "\n房主发往成员 · " + own;
    }

    private byte[] StrategyFrame(long now)
    {
        var s = localPacing.Availability.Snapshot(now);
        byte[] body = [10,(byte)mode,(byte)localPolicy,(byte)s.Tier,(byte)(s.Waiting ? 1 : 0),0,0,0,0];
        long seconds = SecondsLeft(s.RemainingMs);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(5), seconds < 0 ? uint.MaxValue : (uint)Math.Min(seconds, uint.MaxValue-1L));
        return body;
    }

    private static StrategyReport? DecodeStrategy(byte[] data,long now)
    {
        if (data.Length != 9 || data[0] != 10 || data[3] is < 4 or > 12 || data[4] > 1 ||
            !Enum.IsDefined((RoutingMode)data[1]) || !Enum.IsDefined((PacketPolicy)data[2])) return null;
        return new((RoutingMode)data[1],(PacketPolicy)data[2],data[3],
            BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(5)),data[4] != 0,now);
    }
    private long seq, redundant, duplicates;
    private int peakAvailabilityLanes;
    internal int PeakAvailabilityLanes => Volatile.Read(ref peakAvailabilityLanes);
    private readonly TaskCompletionSource ready=new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<uint,Guest> guests=new();
    private Path[] paths=[];
    internal Task Ready=>ready.Task;
    internal Peer[] Peers=>paths.Select(p=>p.Peer).ToArray();
    internal (Uri Uri,Peer Peer)[] Links=>paths.Select(p=>(p.Endpoint.Uri,p.Peer)).ToArray();
    internal long RedundantPackets=>Interlocked.Read(ref redundant);
    internal long DuplicatesBeforeEnet=>Interlocked.Read(ref duplicates);
    internal int ReadyPaths=>paths.Count(p=>p.Enabled && p.Peer.LinkReady && (host ?
        guests.Values.Any(g=>g.Valid(p.Index)) : p.Valid));
    internal sealed record SteamBinding(uint Target, object Endpoint, SteamBackupPipe Pipe);
    private readonly ConcurrentDictionary<uint, SteamBinding> steamBackup = new();
    private object? SteamEndpoint(uint target) => host
        ? guests.GetValueOrDefault(target)
        : target == HostIp && _directGuestSocket is not null ? this : null;
    internal SteamBinding? AddSteamBackup(uint target, SteamBackupPipe pipe)
    {
        if (_directStop.IsCancellationRequested || SteamEndpoint(target) is not { } endpoint) return null;
        var binding = new SteamBinding(target,endpoint,pipe);
        return steamBackup.TryAdd(target,binding) ? binding : null;
    }

    internal bool SteamBindingCurrent(SteamBinding binding) =>
        !_directStop.IsCancellationRequested && ReferenceEquals(steamBackup.GetValueOrDefault(binding.Target),binding) &&
        ReferenceEquals(SteamEndpoint(binding.Target),binding.Endpoint);

    internal void RemoveSteamBackup(SteamBinding binding)
    {
        binding.Pipe.Close();
        steamBackup.TryRemove(new KeyValuePair<uint,SteamBinding>(binding.Target,binding));
    }

    private bool SteamReady(uint target) => steamBackup.TryGetValue(target,out var lane) &&
        SteamBindingCurrent(lane) && lane.Pipe.Ready(Environment.TickCount64);

    internal bool ReceiveSteamBackup(SteamBinding lane,byte[] frame)
    {
        if (!SteamBindingCurrent(lane) || !lane.Pipe.Ready(Environment.TickCount64)) return false;
        int local=host?0:allowed();
        if (!host && (local is <=0 or >65535 || _directGuestSocket is null)) return false;
        var peer=lane.Endpoint as Guest;
        // Deliver() uses exactly the same receive window as all existing overlay paths.
        _=ObserveSteamDelivery(lane,frame,peer,peer?.Socket ?? _directGuestSocket!,local);
        return true;
    }

    private async Task ObserveSteamDelivery(SteamBinding lane,byte[] frame,Guest? peer,UdpClient socket,int local)
    {
        try { if (SteamBindingCurrent(lane)) await Deliver(frame,peer,socket,local,_directStop); }
        catch (Exception e) when (e is SocketException or ObjectDisposedException or OperationCanceledException) { }
    }

    private readonly ConcurrentDictionary<uint,ManagedDirectLane> _direct = new();
    private readonly object _directGate=new();
    private bool _directClosed;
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
    internal static bool DirectHealthyLightCopy(PathQuality quality) =>
        quality.Samples >= 6 && quality.Loss < 0.02 && quality.Jitter < 30;

    internal int DirectPunchDelayMs(uint target)
    {
        Guest? guest = null;
        if (host && !guests.TryGetValue(target, out guest)) return 0;
        if (!host && target != HostIp) return 0;
        long now = Environment.TickCount64;
        int current = (guest?.Choice ?? _guestChoice).Current;
        if (current >= 0 && current < paths.Length)
        {
            var q = Quality(paths[current], guest, now);
            if (q.Samples > 0) return Math.Clamp((int)(q.Rtt / 2), 0, 250);
        }
        double bestRtt = double.PositiveInfinity;
        foreach (var p in paths)
        {
            if (!Viable(p, target, guest)) continue;
            var q = Quality(p, guest, now);
            if (q.Samples > 0 && q.Rtt < bestRtt) bestRtt = q.Rtt;
        }
        return double.IsFinite(bestRtt) ? Math.Clamp((int)(bestRtt / 2), 0, 250) : 0;
    }

    private readonly RoomProbeBudget probeBudget=new();
    private readonly ConcurrentDictionary<uint, DirectPressure> pressureByTarget = new();
    internal bool ProbePressure(uint target) =>
        pressureByTarget.TryGetValue(target, out var state) && state.Active(Environment.TickCount64);
    internal void ObservePressure(uint target, bool high) =>
        pressureByTarget.GetOrAdd(target, static _ => new()).Observe(Environment.TickCount64, high);
    internal void ReduceProbes(uint target) =>
        pressureByTarget.GetOrAdd(target, static _ => new()).Hold(Environment.TickCount64);
    private readonly Dictionary<uint,DirectBudget> budgets = new();
    private readonly Dictionary<uint,DirectDrift> drift=new();
    internal DirectExits LocalExits(uint target,ManagedStun.Result sample,ushort tcpPort)
    {
        lock(_directGate)
        {
            if(!drift.TryGetValue(target,out var memory)) drift[target]=memory=new();
            long now=Environment.TickCount64;
            var groups=sample.Samples.Zip(sample.Times).GroupBy(x=>x.First.Address).Take(4).ToArray();
            var rows=new (IPEndPoint Address,sbyte Step)[groups.Length];
            var rates=new sbyte[groups.Length];
            var ages=new ushort[groups.Length];
            for(int i=0;i<groups.Length;i++)
            {
                var measurements=groups[i].ToArray();
                var last=measurements[^1];
                rows[i]=(last.First,memory.Learn(measurements.Select(p=>p.First).ToArray(),now));
                ages[i]=(ushort)Math.Clamp(now-last.Second,0,ushort.MaxValue);
                rates[i]=memory.Rate(groups[i].Key,now,0,0);
                for(int j=1;j<measurements.Length;j++)
                    rates[i]=memory.Rate(groups[i].Key,now,measurements[j].Second-measurements[j-1].Second,
                        measurements[j].First.Port-measurements[j-1].First.Port);
            }
            return new(tcpPort,rows){ Rates=rates,Ages=ages };
        }
    }


    internal void StartManagedDirect(uint target,IPEndPoint[] endpoints,byte[] key,byte[] salt,UdpClient socket,
        int initialDelayMs=0,int primaryCandidates=0,bool allowPrivateV4=false,ManagedUpnp.Lease? upnpLease=null,
        NatMappingKind localNat=NatMappingKind.Unknown,NatMappingKind peerNat=NatMappingKind.Unknown,sbyte peerPortStep=0,DirectTcp.Dial? dial=null,int priorFailures=0)
    {
        lock(_directGate)
        {
            if(_directClosed || _directStop.IsCancellationRequested || _direct.ContainsKey(target) ||
                host && !guests.ContainsKey(target) ||
                !host && (target!=HostIp || _directGuestSocket is null))
                throw new InvalidOperationException("Direct session is unavailable");
            if (!budgets.TryGetValue(target, out var budget)) budgets[target] = budget = new();
            _direct[target]=new ManagedDirectLane(endpoints,key,salt,host,async(frame,ct)=>{
                if(host)
                    return guests.TryGetValue(target,out var participant) &&
                        await Deliver(frame,participant,participant.Socket,0,ct);
                int local=allowed();
                return local is >0 and <=65535 && await Deliver(frame,null,_directGuestSocket!,local,ct);
            },_directStop,socket,initialDelayMs,primaryCandidates,allowPrivateV4,upnpLease,localNat,peerNat,peerPortStep,
                roomBudget:probeBudget,priorFailures:priorFailures,divisor:budget.Begin(localNat,peerNat),quiet:()=>ProbePressure(target),dial:dial);
        }
    }
    internal async Task StopManagedDirect(uint target)
    {
        ManagedDirectLane? lane;
        lock(_directGate)
        {
            if (_direct.TryRemove(target,out lane) && budgets.TryGetValue(target,out var budget)
                && (lane.Finished || lane.Answered))
                budget.Complete(lane.Answered);
        }
        if(lane is not null) await lane.DisposeAsync();
    }
    private readonly ConcurrentDictionary<uint,string> negotiations=new();
    internal void Negotiation(uint target,string message)=>negotiations[target]=message;
    internal void ObserveDirect(uint target)
    {
        if(_direct.TryGetValue(target,out var lane))lane.ObserveSuccess(Environment.TickCount64);
    }
    private readonly ConcurrentDictionary<uint,string> _natHints=new();
    internal void NoteNatHint(uint target,string value)=>_natHints[target]=value;
    internal string? NatHint(uint target)=>_natHints.GetValueOrDefault(target);
    internal long DirectRtt(uint target)=>_direct.TryGetValue(target,out var lane)?lane.Rtt:-1;
    internal (long Rx, long Tx, long RxBytes, long TxBytes) DirectTraffic(uint target) =>
        _direct.TryGetValue(target, out var lane) ? (lane.Rx, lane.Tx, lane.RxBytes, lane.TxBytes) : default;
    internal (long Rx, long Tx, long RxBytes, long TxBytes) TotalDirectTraffic()
    {
        long rx = 0, tx = 0, rxBytes = 0, txBytes = 0;
        foreach (var lane in _direct.Values)
        {
            rx += lane.Rx;
            tx += lane.Tx;
            rxBytes += lane.RxBytes;
            txBytes += lane.TxBytes;
        }
        return (rx, tx, rxBytes, txBytes);
    }
    internal (long Rx, long Tx, long RxBytes, long TxBytes) SteamTraffic(uint target) =>
        steamBackup.TryGetValue(target, out var lane)
            ? (lane.Pipe.Rx, lane.Pipe.Tx, lane.Pipe.RxBytes, lane.Pipe.TxBytes)
            : default;
    internal (long Rx, long Tx, long RxBytes, long TxBytes) TotalSteamTraffic()
    {
        long rx = 0, tx = 0, rxBytes = 0, txBytes = 0;
        foreach (var lane in steamBackup.Values)
        {
            rx += lane.Pipe.Rx;
            tx += lane.Pipe.Tx;
            rxBytes += lane.Pipe.RxBytes;
            txBytes += lane.Pipe.TxBytes;
        }
        return (rx, tx, rxBytes, txBytes);
    }
    internal string? DirectFamily(uint target)=>_direct.TryGetValue(target,out var lane) && lane.Ready
        ? lane.UsingTcp(Environment.TickCount64) ? "P2P TCP" : lane.UsesIPv6 ? "P2P UDP/IPv6" : "P2P UDP" : null;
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
        if(begin)negotiations.TryRemove(target,out _);
        stages[target]=(label,count,stage,retry);
        if (retry>0) report($"direct.retry connection={label} round={count} delay_ms={Math.Max(0,retry-Environment.TickCount64)}");
        report($"P2P · 连接 {label} · 第 {count} 次 · {stage}"+(retry>0?" · 已安排重试":""));
    }
    internal string? Diagnostic(uint target)
    {
        if (!stages.TryGetValue(target,out var s)) return null;
        long seconds=Math.Max(0,(s.Retry-Environment.TickCount64+999)/1000);
        string info=negotiations.TryGetValue(target,out var summary)?"\n"+summary:"";
        if(_direct.TryGetValue(target,out var lane)) info+="\n"+lane.NegotiationDetail();
        return $"连接 {s.Label} · 第 {s.Attempts} 次 · {s.Stage}"+(seconds>0?$" · {seconds}s 后重试":"")+info;
    }
    internal string? DirectStatus(uint target)=>_direct.TryGetValue(target,out var lane)
        ? lane.Ready
            ? lane.Suspect
                ? $"P2P 直连（探测波动 · 暂用中继） · {lane.Quality(Environment.TickCount64).Describe()} · 收 {lane.Rx} 包/{lane.RxBytes} B · 发 {lane.Tx} 包/{lane.TxBytes} B"
                : $"P2P 直连{(DirectSelected(target) ? "（选用）" : "（备用）")} · {lane.Quality(Environment.TickCount64).Describe()} · 收 {lane.Rx} 包/{lane.RxBytes} B · 发 {lane.Tx} 包/{lane.TxBytes} B"
            : (lane.Finished ? "P2P 验证未通过 · 使用中继" : $"P2P 探测中（{lane.Paths} 个候选） · 使用中继")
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

    internal Dictionary<string,uint> AwardTargets(IEnumerable<string> rosterTokens)
    {
        var wanted = rosterTokens.ToHashSet(StringComparer.Ordinal);
        var found = new Dictionary<string,uint>(StringComparer.Ordinal);
        if (!host || wanted.Count == 0) return found;
        foreach (var lane in paths)
            foreach (var route in lane.Peer.Routes)
                if (route.Name is { } token && wanted.Contains(token) && guests.ContainsKey(route.Ip))
                    // An ambiguous/malicious claim never inherits someone else's numbers.
                    found[token] = found.TryGetValue(token,out uint prior) && prior != route.Ip
                        ? 0 : route.Ip;
        return found;
    }

    internal (object Identity,long Bytes,long Switches,int? Hops,long Interruptions)? TryAwardCounters(uint target)
        => host && guests.TryGetValue(target,out var guest) ? guest.Choice.History.AwardCounters() : null;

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
    private bool Viable(Path p,uint target,Guest? g) =>
        (p.Enabled || p==draining && !paths.Any(other=>other.Enabled && Reachable(other,target,g))) &&
        Reachable(p,target,g);
    private static bool Reachable(Path p,uint target,Guest? g) => p.Peer.LinkReady &&
        (g?.Valid(p.Index)??p.Valid) && p.Peer.Route(target,out var owner) && (g is null || owner == g.Owner);

    private static PathQuality Quality(Path path, Guest? guest, long now) =>
        guest is null ? path.Probes.Quality(now) : Volatile.Read(ref guest.Probes[path.Index])?.Quality(now) ?? default;

    internal static bool ShouldEvictSilentPrimary(int primary, int backup, int relayCount,
        ReadOnlySpan<PathQuality?> candidates, ReadOnlySpan<long> relayAges)
    {
        if (primary < 0 || primary >= relayCount || relayAges[primary] <= 1200)
            return false;
        if (backup >= 0 && backup != primary && backup < candidates.Length &&
            candidates[backup] is { Samples: >= 3, Degraded: false } &&
            (backup == relayCount || relayAges[backup] < 800))
            return true;
        for (int j = 0; j < candidates.Length; j++)
        {
            if (j == primary || j == backup) continue;
            if (candidates[j] is { Samples: >= 3, Degraded: false } &&
                (j == relayCount || relayAges[j] < 800))
                return true;
        }
        return false;
    }

    private int Select(uint target, Guest? guest, Span<PathQuality?> candidates)
    {
        long now = Environment.TickCount64;
        foreach (var p in paths)
            candidates[p.Index] = Viable(p, target, guest) ? Quality(p, guest, now) : null;
        candidates[^1] = _direct.TryGetValue(target, out var lane) && lane.Ready && !lane.Suspect ? lane.Quality(now) : null;
        // De-prioritise a silent primary early only with a fresh, verified alternative.
        var choice=guest?.Choice ?? _guestChoice;
        var prior=choice.Plan;
        Span<long> relayAges = stackalloc long[paths.Length];
        for (int i = 0; i < paths.Length; i++)
            relayAges[i] = now - (guest is null ? Interlocked.Read(ref paths[i].LastConfirm) :
                Interlocked.Read(ref guest.Confirm[i]));
        if (ShouldEvictSilentPrimary(prior.Primary, prior.Backup, paths.Length, candidates, relayAges))
            candidates[prior.Primary]=null;
        var hints=guest?.Routing ?? hostHints;
        if(paths.Length>RoomRouting.MaxRows)return choice.Update(candidates,mode,now);
        Span<int> bias=stackalloc int[paths.Length+1];
        int shared=Shared(now),commonIndex=-1;
        foreach(var path in paths)
        {
            bias[path.Index]=path.Peer.RoutingPenalty(now)+(hints.Find(path.Lane,now)?.Bias ?? 0);
            if(path.Lane==shared)commonIndex=path.Index;
        }
        bias[^1]=0;
        return choice.Update(candidates, mode, now, bias, commonIndex);
    }

    private void RefreshChoice(uint target, Guest? guest)
    {
        Span<PathQuality?> candidates = stackalloc PathQuality?[paths.Length + 1];
        int selected = Select(target, guest, candidates);
        ExchangeQuality(target,guest,selected,candidates);
        var pacing=guest?.Pacing ?? localPacing;
        long now=Environment.TickCount64;
        if ((guest?.Policy ?? localPolicy) == PacketPolicy.Smart)
            pacing.Availability.Observe(selected >= 0, now);
        if(!pacing.FeedbackDue(now)) return;
        // Advisory only. Never feed feedback through ENet or the direct game-frame channel.
        candidates[^1]=null;
        int index;
        do
        {
            index = PathSelection.TakeBest(candidates, mode);
            if (index < 0) return;
        } while (Busy(index, target));
        if (!limiter.Reserve(pacing.Budget, 1, true, now) || !pacing.BeginFeedback(now)) return;
        if (!Enqueue(index,target,host?ProbePort:GuestPort,host?GuestPort:ProbePort,[8],guest,now+100,pacing))
            pacing.FinishFeedback(false, now);
    }

    internal bool DirectSelected(uint target) => IsDirectReady(target) &&
        (host ? guests.TryGetValue(target, out var guest) && guest.Choice.Current == paths.Length
              : target == HostIp && _guestChoice.Current == paths.Length);

    internal bool DirectBackup(uint target) => IsDirectReady(target) &&
        (host ? guests.TryGetValue(target, out var guest) && guest.Choice.Plan.Backup == paths.Length
              : target == HostIp && _guestChoice.Plan.Backup == paths.Length);

    internal record Observation(uint Id, int Lane, bool Ready, bool Selected, PathQuality Quality, bool Backup = false)
    {
        internal long Rtt => Quality.Samples > 0 ? (long)Quality.Rtt : -1;
    }
    internal Observation[] Observe(uint target)
    {
        Guest? guest = null;
        if (host ? !guests.TryGetValue(target, out guest) : target != HostIp) return [];
        var plan = (guest?.Choice ?? _guestChoice).Plan;
        int selected = plan.Primary;
        int backup = plan.Backup;
        long now = Environment.TickCount64;
        var lanes = paths.Where(p=>p.Enabled || p==draining).Select(p => new Observation(p.Peer.RelayId, p.Lane, Viable(p, target, guest),
            p.Index == selected, Quality(p, guest, now), p.Index == backup)).ToArray();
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
            if (best >= 0) lanes[best] = lanes[best] with { Selected = true, Backup = false };
        }
        return lanes;
    }
    internal long Drops=>paths.Sum(p=>Interlocked.Read(ref p.Drops));

    private sealed class Path(int index,int lane,RelayDiscovery.Endpoint ep,Peer peer)
    {
        internal readonly int Index=index, Lane=lane;
        internal volatile bool Enabled=true;
        internal ulong Key;
        internal CancellationTokenSource? RunStop;
        internal Task? Worker;
        internal long RetryAfter;
        internal int Estimate=ushort.MaxValue;
        internal ProbeSchedule Schedule=new();
        internal readonly RelayDiscovery.Endpoint Endpoint=ep;
        internal readonly Peer Peer=peer;
        internal readonly Channel<(uint Destination,ushort From,ushort To,byte[] Bytes,uint Owner,long? Expiry,PacketPacing? Feedback)> Queue=
            Channel.CreateBounded<(uint,ushort,ushort,byte[],uint,long?,PacketPacing?)>(new BoundedChannelOptions(64)
               { SingleReader=true, FullMode=BoundedChannelFullMode.Wait });
        internal long Echo, Drops;
        internal ProbeWindow<Peer.RelayProbe> Probes = new(FreshMs, static (a, b) => a == b);
        internal long LastConfirm=-100000;
        internal bool Valid=>Environment.TickCount64-Interlocked.Read(ref LastConfirm)<=FreshMs;
    }
    private sealed class Guest(UdpClient socket, PacketPolicy policy, int pathCount, uint owner) : IDisposable
    {
        internal readonly uint Owner = owner;
        internal Task Pump = Task.CompletedTask;
        internal readonly UdpClient Socket=socket;
        private int advertisedPolicy = (int)policy;
        internal PacketPolicy Policy => (PacketPolicy)Volatile.Read(ref advertisedPolicy);
        internal void SetFixedPolicy(PacketPolicy next) => Volatile.Write(ref advertisedPolicy, (int)next);
        private StrategyReport? reportedStrategy;
        internal StrategyReport? ReportedStrategy => Volatile.Read(ref reportedStrategy);
        internal void NoteStrategy(StrategyReport report) => Volatile.Write(ref reportedStrategy, report);
        // Each path has a single relay reader. Only allocate windows for common paths.
        internal readonly ProbeWindow<Peer.RelayProbe>?[] Probes = new ProbeWindow<Peer.RelayProbe>?[pathCount];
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
        internal readonly RoomRouting Routing=new();
        internal readonly Expansion Dynamic=new();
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

    internal static bool UsesFec(PacketPolicy policy) => policy != PacketPolicy.Single;

    private async Task<bool> Deliver(byte[] data, Guest? guest, UdpClient socket, int localPort, CancellationToken ct)
    {
        bool fec = UsesFec(guest?.Policy ?? localPolicy);
        var toDeliver = new List<byte[]>(3);
        bool duplicate = (guest?.Seen ?? hostSeen).AdmitAll(data, fec, Environment.TickCount64, toDeliver, out int recCount);
        if (duplicate) Interlocked.Increment(ref duplicates);
        if (recCount > 0)
        {
            Interlocked.Add(ref recovered, recCount);
            if ((guest?.Policy ?? localPolicy) == PacketPolicy.Smart)
                (guest?.Pacing ?? localPacing).Repaired();
        }
        if (toDeliver.Count == 0) return false;
        var history = (guest?.Choice ?? _guestChoice).History;
        async ValueTask<bool> Forward(byte[] frame)
        {
            try
            {
                if (guest != null) await socket.SendAsync(frame.AsMemory(Header), ct);
                else await socket.SendAsync(frame.AsMemory(Header), new IPEndPoint(IPAddress.Loopback, localPort), ct);
            }
            catch (ObjectDisposedException) { return false; }
            catch (SocketException e) when (TransientUdpError(e.SocketErrorCode)) { return false; }
            history.Received(frame.Length - Header);
            return true;
        }
        bool delivered = false;
        foreach (var frame in toDeliver)
            delivered |= await Forward(frame);
        return delivered;
    }

    internal async Task Run(bool sendRedundant,CancellationToken ct,PacketPolicy? policy=null)
    {
        localPolicy=policy ?? (sendRedundant ? PacketPolicy.DualPath : PacketPolicy.Single);
        using var life=CancellationTokenSource.CreateLinkedTokenSource(ct);
        var stop=life.Token;
        using var udp=host?null:new UdpClient(new IPEndPoint(IPAddress.Loopback,port));
        if (udp is not null) ManagedStun.ConfigureSocket(udp.Client);
        lock(_directGate) { _directClosed=false; _directStop=stop; _directGuestSocket=udp; }
#if STS2_DIRECT_LAB
        _labStop=stop;
        _labGuestSocket=udp;
#endif
        var identity=new Peer.PeerIdentity(host?HostIp:0);
        paths=endpoints.Select((e,i)=>new Path(i,e.Lane,e.Endpoint,
            new Peer(name+"-b"+e.Key,secret,identity,token,report){DiagnosticLane=e.Lane})).ToArray();
        var loops=new List<Task>();
        void Start(Task t)=>loops.Add(t);
        foreach(var path in paths)
        {
            path.Peer.Datagram+=(from,sp,dp,bytes)=>Receive(path,from,sp,dp,bytes,udp,stop);
            if(InitialLinks>0)
            {
                path.Key=Expansion.Id(name,endpoints[path.Index].Key);
                path.Enabled=path.Index<InitialLinks;
                if(path.Enabled)OpenSlot(path,stop);
            }
            else Start(path.Peer.RunBondLink(path.Endpoint.Uri, path.Endpoint.Discovered, stop,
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
            foreach(var steamLane in steamBackup.Values) RemoveSteamBackup(steamLane);
            ManagedDirectLane[] activeDirect;
            lock(_directGate)
            {
                _directClosed=true;
                activeDirect=_direct.Values.ToArray();
                _direct.Clear();
            }
            foreach(var directLane in activeDirect) await directLane.DisposeAsync();
#if STS2_DIRECT_LAB
            DirectLaneLab? lane;
            lock(_labGate) { lane=_lab; _lab=null; }
            if(lane is not null) await lane.DisposeAsync();
#endif
            try{await Task.WhenAll(loops);}catch when(stop.IsCancellationRequested){}
            await StopSlots();
            foreach(var g in guests.Values) g.Dispose();
            try { await Task.WhenAll(guests.Values.Select(g => g.Pump)); } catch when (stop.IsCancellationRequested) { }
            foreach(var p in paths)p.Peer.Dispose();
        }
    }

    private bool OtherRelayAvailable(Path failed)
    {
        if (!host) return paths.Any(p => p != failed && Viable(p,HostIp,null));
        if (guests.IsEmpty)
            return paths.Any(p => p != failed && p.Enabled && p.Peer.LinkReady && p.Peer.Advertised.Task.IsCompletedSuccessfully);
        // An advertised relay alone cannot prove that a particular guest can use it.
        foreach (var pair in guests)
            if (!paths.Any(p => p != failed && Viable(p,pair.Key,pair.Value))) return false;
        return true;
    }

    private bool Protected(int index) => index>=0 && (index==paths.Length ?
        _direct.TryGetValue(HostIp,out var direct) && direct.Ready && !direct.Suspect :
        Viable(paths[index],HostIp,null));

    private void Retire(uint address)
    {
        foreach (var path in paths) path.Peer.Forget(address);
        _natHints.TryRemove(address, out _);
        stages.TryRemove(address,out _);
        negotiations.TryRemove(address,out _);
        lock (_directGate) { pressureByTarget.TryRemove(address, out _); budgets.Remove(address); drift.Remove(address); }
        if (steamBackup.TryRemove(address, out var steam)) steam.Pipe.Close();
        if (!guests.TryRemove(address, out var guest)) return;
        guest.Dispose();
        _ = guest.Pump.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
    }

    internal static bool ProbeFreshForCadence(bool valid, long now, long lastConfirm) =>
        valid && now - lastConfirm <= 1100;

    private async Task Watch(Peer.PeerIdentity identity, CancellationToken ct)
    {
        long nextSweep = 0, nextStrategy = 0, nextCommon=0, startupEnd=0;
        int tick = 0;
        while(!ct.IsCancellationRequested)
        {
            var (primary, backup, reserve) = _guestChoice.Plan;
            tick++;
            long stamp=Environment.TickCount64;
            bool protectedPair=!host && Protected(primary) && Protected(backup);
            foreach (var p in paths)
            {
                if (!p.Enabled && p!=trial && p!=draining) continue;
                p.Peer.ObserveRelay(stamp);
                if (!p.Peer.LinkReady) continue;
                if(host)
                {
                    if(p.Peer.Advertised.Task.IsCompletedSuccessfully) ready.TrySetResult();
                }
                else if (p.Peer.VirtualIp != 0 && p.Peer.Route(HostIp, out _))
                {
                    if(startupEnd==0)startupEnd=stamp+4000;
                    bool hot=p==trial || p==draining || p.Index==primary || p.Index==backup || p.Lane==Shared(stamp) ||
                        hostHints.HostHot(p.Lane,stamp);
                    bool warm=!hostHints.HasPlan(stamp) || p.Index==reserve || p.Probes.Quality(stamp) is { Rtt:>150 } or { Jitter:>40 };
                    if(!p.Schedule.Due(stamp,tick,p.Index,ProbeFreshForCadence(p.Valid, stamp, Interlocked.Read(ref p.LastConfirm)),protectedPair,hot,warm,Busy(p.Index,HostIp)))continue;
                    byte[] probe=new byte[17];
                    int fixedQuarters = AdaptiveAvailability.FixedQuarters(localPolicy);
                    probe[0]=(byte)(fixedQuarters > 0 ? PacketPolicy.Stable : localPolicy switch
                    {
                        PacketPolicy.Dual120 => PacketPolicy.DualPath,
                        PacketPolicy.Economy120 => PacketPolicy.Single,
                        _ => localPolicy,
                    });
                    byte feature = localPolicy switch
                    {
                        PacketPolicy.Dual120 => 13,
                        PacketPolicy.Economy120 => 14,
                        _ => localPolicy == PacketPolicy.Stable ? (byte)0 : (byte)fixedQuarters,
                    };
                    if (p.Valid && feature != 0 && !Busy(p.Index,HostIp))
                        p.Queue.Writer.TryWrite((HostIp,GuestPort,ProbePort,[9,feature],0,null,null));
                    long challenge=Wire.Random64Signed();
                    // Initial route discovery is not a loss sample. The host may still
                    // be waiting for the guest advertisement on this particular relay.
                    p.Probes.Issue(new(challenge, p.Peer.Activity), Environment.TickCount64, Interlocked.Read(ref p.LastConfirm) >= 0);
                    BinaryPrimitives.WriteInt64LittleEndian(probe.AsSpan(1),challenge);
                    BinaryPrimitives.WriteInt64LittleEndian(probe.AsSpan(9),Interlocked.Read(ref p.Echo));
                    p.Queue.Writer.TryWrite((HostIp,GuestPort,ProbePort,probe,0,null,null));
                    if(p.Enabled && p.Valid) ready.TrySetResult();
                }
            }
            if (host)
            {
                long now = Environment.TickCount64;
                if (now >= nextSweep)
                {
                    lock (_directGate)
                        identity.Sweep(now, address => _direct.ContainsKey(address) || SteamReady(address), Retire);
                    nextSweep = now + 5000;
                }
                if(now>=nextCommon)
                {
                    nextCommon=now+2000;
                    Volatile.Write(ref sharedLane,ChooseShared(now));
                }
                foreach (var pair in guests)
                {
                    var guest=pair.Value;
                    if (UsesFec(guest.Policy))
                    {
                        guest.Seen.Expire(now);
                        Volatile.Read(ref guest.Pacing.Encoder)?.Expire(now);
                        Volatile.Read(ref guest.Pacing.BlockEncoder)?.Expire(now);
                    }
                    RefreshChoice(pair.Key,guest);
                }
            }
            else
            {
                long now = Environment.TickCount64;
                if (now >= nextStrategy)
                {
                    int route = paths.FirstOrDefault(p => Viable(p,HostIp,null) && !Busy(p.Index,HostIp))?.Index ?? -1;
                    if (route >= 0 && Enqueue(route,HostIp,GuestPort,ProbePort,StrategyFrame(now),null,now+500))
                        nextStrategy = now + 4_000;
                }
                if (UsesFec(localPolicy))
                {
                    hostSeen.Expire(now);
                    Volatile.Read(ref localPacing.Encoder)?.Expire(now);
                    Volatile.Read(ref localPacing.BlockEncoder)?.Expire(now);
                }
                RefreshChoice(HostIp,null);
            }
            if(InitialLinks>0 && !ct.IsCancellationRequested) TickExpansion(Environment.TickCount64,ct);
            await Task.Delay(stamp<startupEnd?250:500,ct);
        }
    }

    // Probe messages also have deadlines. Only redundant game frames count as extra game traffic.
    private static bool IsGameExtra(ushort from, ushort to, long? expiry) =>
        expiry.HasValue && (from == Game || to == Game);

    private async Task Writer(Path p,CancellationToken ct)
    {
        await foreach(var datagram in p.Queue.Reader.ReadAllAsync(ct))
        {
            bool sent = false;
            bool extra = IsGameExtra(datagram.From, datagram.To, datagram.Expiry);
            try
            {
                if (datagram.Expiry is long until && Environment.TickCount64 > until)
                {
                    if (extra) Interlocked.Increment(ref expired);
                    continue;
                }
                sent = await p.Peer.SendUdp(datagram.Destination,datagram.From,datagram.To,datagram.Bytes,ct,datagram.Owner);
            }
            finally
            {
                datagram.Feedback?.FinishFeedback(sent, Environment.TickCount64);
            }
            if (extra && sent)
            {
                Interlocked.Increment(ref relayExtras);
                Interlocked.Add(ref relayCost,datagram.Bytes.Length+ExtraLimiter.Envelope);
            }
        }
    }
    private bool Enqueue(int index, uint dest, ushort from, ushort to, byte[] frame, Guest? guest, long? expiry=null, PacketPacing? feedback=null, bool isExtra=false)
    {
        if (index < 0) return false;
        if (index == paths.Length)
            return _direct.TryGetValue(dest, out var lane) && lane.TrySend(frame, isExtra);
        var path = paths[index];
        if (!Viable(path, dest, guest)) return false;
        if (path.Queue.Writer.TryWrite((dest, from, to, frame, guest?.Owner ?? 0,expiry,feedback))) return true;
        Interlocked.Increment(ref path.Drops);
        return false;
    }

    private void Send(uint dest,ushort from,ushort to,byte[] bytes,Guest? g)
    {
        if(bytes.Length>1400 || paths.Length==0) return;
        ulong number = (ulong)(g is null?Interlocked.Increment(ref seq):Interlocked.Increment(ref g.TxSequence));
        var frame=Frame(bytes,number);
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
        bool steam = steamBackup.TryGetValue(dest,out var steamLane) && SteamBindingCurrent(steamLane) &&
            steamLane.Pipe.Offer(frame,Environment.TickCount64);
        int used = FirstAvailable(dest, from, to, frame, g, primary, backup);
        if (used < 0 && !steam) return;
        choice.History.Sent(bytes.Length);
        if (used < 0 || policy == PacketPolicy.Single) return;
        var pacing = g?.Pacing ?? localPacing;
        long now = Environment.TickCount64;
        ManagedDirectLane? direct = null;
        var quality = used < paths.Length ? Quality(paths[used],g,now) :
            _direct.TryGetValue(dest,out direct) ? direct.Quality(now) : default;
        int tier = policy == PacketPolicy.Smart ? pacing.Availability.Tier : policy switch
        {
            PacketPolicy.Economy120 => 4,
            PacketPolicy.Dual120 => 5,
            _ => AdaptiveAvailability.FixedQuarters(policy),
        };
        if (policy == PacketPolicy.Smart && used == paths.Length && direct is { Suspect: false } &&
            DirectHealthyLightCopy(quality))
            tier = Math.Min(tier, 4);
        if (tier > 0)
        {
            bool busy = Busy(used,dest);
            pacing.Budget.Update(policy,quality,now,busy);
            if (!busy)
                SendAvailability(dest, from, to, frame, g, used, backup, reserve, tier, number, now, pacing, quality);
            return;
        }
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

    private void SendAvailability(uint dest, ushort from, ushort to, byte[] frame, Guest? guest,
        int used, int backup, int reserve, int tier, ulong number, long now, PacketPacing pacing, PathQuality quality)
    {
        Span<int> lanes = stackalloc int[3];
        lanes[0] = used;
        int count = 1;
        bool Usable(int lane) => lane >= 0 && lane != used &&
            (lane == paths.Length ? IsDirectReady(dest) : Viable(paths[lane], dest, guest)) &&
            !Busy(lane,dest);
        int laneLimit = tier >= 6 ? 3 : tier == 5 ? 2 : 1;
        if (count < laneLimit && Usable(backup)) lanes[count++] = backup;
        if (count < laneLimit && reserve != backup && Usable(reserve)) lanes[count++] = reserve;
        if (count < laneLimit)
        {
            for (int i=0; i<=paths.Length && count<laneLimit; i++)
                if (Usable(i) && !lanes[..count].Contains(i)) lanes[count++] = i;
        }
        // Give each additional lane its first copy before spending capacity
        // on repeats. Reuse existing expiry checks and queues.
        int admitted = 1;
        for (int i=1; i<count; i++)
            if (Extra(new Repeat(now,dest,from,to,frame,guest,lanes[i]),lanes[i])) admitted++;
        int peak;
        do { peak = PeakAvailabilityLanes; }
        while (admitted > peak && Interlocked.CompareExchange(ref peakAvailabilityLanes,admitted,peak) != peak);
        pacing.RecordOutgoingFrame(frame, now);
        for (int i=0; i<count; i++)
        {
            int copies = tier >= 6 ? AdaptiveAvailability.TargetCopies(tier,number,i)
                : AdaptiveAvailability.LightCopies(number,i);
            bool directLane = lanes[i] == paths.Length;
            var repeat = new Repeat(now,dest,from,to,frame,guest,lanes[i]);
            if (copies >= 2)
            {
                // Substitute scheduled repeat slots across lanes with independent GF(256)
                // block parities (p=0, then p=1) without changing tier/rate budgets or delaying originals.
                var extra = repeat with { Frame = pacing.BlockRepeat(frame, number, now, directLane) };
                if (!early.Writer.TryWrite(extra)) Interlocked.Increment(ref suppressed);
            }
            if (copies >= 3)
            {
                var lateCopy = repeat with { Frame = pacing.BlockRepeat(frame, number, now, directLane) };
                if (!late.Writer.TryWrite(lateCopy)) Interlocked.Increment(ref suppressed);
            }
        }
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
    private readonly PacketPacing localPacing = new(guestAvailability);
    private readonly ExtraLimiter limiter = new(applyAggregate: !host);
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
        if (!Enqueue(index,item.Dest,item.From,item.To,item.Frame,item.Guest,item.At+100,isExtra:true))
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

    internal static bool TransientUdpError(SocketError error) => error is
        SocketError.ConnectionReset or SocketError.ConnectionRefused or SocketError.MessageSize or
        SocketError.WouldBlock or SocketError.TryAgain or SocketError.Interrupted or
        SocketError.NoBufferSpaceAvailable or SocketError.HostUnreachable or SocketError.NetworkUnreachable;

    private async Task ReceiveLocal(UdpClient listener,CancellationToken ct)
    {
        while(!ct.IsCancellationRequested)
        {
            UdpReceiveResult packet;
            try { packet=await listener.ReceiveAsync(ct); }
            catch(ObjectDisposedException) { return; }
            catch(SocketException e) when(TransientUdpError(e.SocketErrorCode)) { continue; }
            if(packet.RemoteEndPoint.Port==allowed()) Send(HostIp,GuestPort,Game,packet.Buffer,null);
        }
    }

    private async Task Receive(Path path,uint source,ushort sp,ushort dp,byte[] data,
        UdpClient? udp,CancellationToken ct)
    {
        if(!host)
        {
            if(source!=HostIp || dp!=GuestPort)return;
            if(sp==ProbePort && data is [Expansion.Tag,..])
            {
                if(InitialLinks>0 && Reachable(path,HostIp,null))
                    ownerPlan.Accept(data,true,Environment.TickCount64);
                return;
            }
            if(sp==ProbePort && data is [RoomRouting.BackupTag,..] && path.Valid)
            {
                hostHints.AcceptBackup(data,Environment.TickCount64);
                return;
            }
            if(sp==ProbePort && data is [RoomRouting.Tag,..] && path.Valid)
            {
                hostHints.Receive(data,true,Environment.TickCount64);
                return;
            }
            if(sp==ProbePort && data is [8] && path.Valid && localPolicy==PacketPolicy.Smart)
                localPacing.Benefit(Environment.TickCount64);
            else if(sp==ProbePort && data.Length==17 && data[0]==3)
            {
                long now = Environment.TickCount64;
                long response = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(1));
                if (!path.Peer.Activity.Confirm(path.Probes, response, now)) return;
                long echo=BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(9));
                Interlocked.Exchange(ref path.Echo,echo);
                Interlocked.Exchange(ref path.LastConfirm,now);
                var ack=new byte[17]; ack[0]=4;
                BinaryPrimitives.WriteInt64LittleEndian(ack.AsSpan(9),echo);
                path.Queue.Writer.TryWrite((HostIp,GuestPort,ProbePort,ack,0,null,null));
            }
            else if(sp==Game && allowed() is int destination && destination is >0 and <=65535)
                await Deliver(data,null,udp!,destination,ct);
            return;
        }
        if(sp!=GuestPort || source<0x0a000040 || source>0x0a0000f7) return;
        if(dp==ProbePort && data is [Expansion.Tag,..])
        {
            if(InitialLinks>0 && guests.TryGetValue(source,out var member) && Reachable(path,source,member))
                member.Dynamic.Accept(data,false,Environment.TickCount64);
            return;
        }
        if(dp==ProbePort && data is [RoomRouting.Tag,..])
        {
            if(guests.TryGetValue(source,out var senderGuest) && senderGuest.Valid(path.Index) &&
                path.Peer.Route(source,out var ownerId) && ownerId==senderGuest.Owner)
                senderGuest.Routing.Receive(data,false,Environment.TickCount64);
            return;
        }
        if(dp==ProbePort && data.Length==9 && data[0]==10 &&
            guests.TryGetValue(source,out var strategyGuest) && strategyGuest.Valid(path.Index) &&
            path.Peer.Route(source,out var strategyOwner) && strategyOwner==strategyGuest.Owner)
        {
            if (DecodeStrategy(data,Environment.TickCount64) is {} strategy)
                strategyGuest.NoteStrategy(strategy);
        }
        else if(dp==ProbePort && data is [9, >= 6 and <= 14] &&
            guests.TryGetValue(source,out var fixedGuest) && fixedGuest.Valid(path.Index))
        {
            if (data[1] <= 12 && AdaptiveAvailability.FixedQuarters(fixedGuest.Policy) > 0)
                fixedGuest.SetFixedPolicy((PacketPolicy)((int)PacketPolicy.Stable150 + data[1] - 6));
            else if(data[1] == 13 && fixedGuest.Policy is PacketPolicy.DualPath or PacketPolicy.Dual120)
                fixedGuest.SetFixedPolicy(PacketPolicy.Dual120);
            else if(data[1] == 14 && fixedGuest.Policy is PacketPolicy.Single or PacketPolicy.Economy120)
                fixedGuest.SetFixedPolicy(PacketPolicy.Economy120);
        }
        else if(dp==ProbePort && data is [8] && guests.TryGetValue(source,out var sender) &&
            sender.Policy==PacketPolicy.Smart && sender.Valid(path.Index))
            sender.Pacing.Benefit(Environment.TickCount64);
        else if(dp==ProbePort && data.Length==17 && data[0]==4 && guests.TryGetValue(source,out var acked))
        {
            long echo=BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(9));
            int ix=path.Index;
            long now = Environment.TickCount64;
            if (Volatile.Read(ref acked.Probes[ix]) is { } pending && path.Peer.Activity.Confirm(pending, echo, now))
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
                    ManagedStun.ConfigureSocket(outgoing.Client);
                    outgoing.Connect(IPAddress.Loopback,port);
                    if (!path.Peer.Route(source, out var owner)) { outgoing.Dispose(); return; }
                    guests[source]=g=new Guest(outgoing,(PacketPolicy)data[0],paths.Length,owner);
                    g.Choice.History.SetRelayLabels(relayLabels);
                    g.Pump = ReceiveHost(g,source,ct);
                }
            }
            long echo=BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(9));
            long challenge=Wire.Random64Signed();
            int i=path.Index;
            long now = Environment.TickCount64;
            // A piggybacked echo proves reachability but includes the guest's wait until its next probe.
            var probes = Volatile.Read(ref g.Probes[i]);
            if (probes is null)
            {
                var created = new ProbeWindow<Peer.RelayProbe>(FreshMs, static (a, b) => a == b);
                probes = Interlocked.CompareExchange(ref g.Probes[i], created, null) ?? created;
            }
            var link = path.Peer.Activity;
            if (link.Confirm(probes, echo, now, measure: false))
                Interlocked.Exchange(ref g.Confirm[i], now);
            probes.Issue(new(challenge, link), now, countTimeout: Interlocked.Read(ref g.Confirm[i]) >= 0);
            var response=(byte[])data.Clone();response[0]=3;
            BinaryPrimitives.WriteInt64LittleEndian(response.AsSpan(9),challenge);
            path.Queue.Writer.TryWrite((source,ProbePort,GuestPort,response,g.Owner,null,null));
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
            catch(SocketException e) when(TransientUdpError(e.SocketErrorCode)) {}
        }
    }
}
