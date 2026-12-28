using System.Net;
using ManagedProof;

namespace Sts2LanConnect.Scripts;

internal sealed class TransportSession(EasyTierRoom room, bool host, uint ip, ushort port, (int Lane,string Key,RelayDiscovery.Endpoint Endpoint)[] links,bool bond,bool redundant,RoutingMode mode,Action<string> linkEvent,bool directEnabled = true, PacketPolicy? packets = null, AdaptiveAvailability? guestAvailability = null)
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _run;
    private int _allowed;
    private Peer? _solo;
    internal BondTransport? Bond { get; private set; }
    internal bool DirectEnabled => directEnabled;
    internal Peer? Peer => Bond?.Best ?? _solo;
    private static readonly Dictionary<string,string> CatalogTitles=EasyTierPeerCatalog.Public
        .ToDictionary(n=>EasyTierPeerCatalog.Key(n.Endpoint),n=>n.Label);
    internal static string RelayTitle(Uri uri,int lane)
    {
        var key=EasyTierPeerCatalog.Key(uri.AbsoluteUri);
        if (!CatalogTitles.TryGetValue(key,out var label)) return $"自定义中继 {lane+1}";
        var parts=label.Split('·',StringSplitOptions.TrimEntries);
        return parts[0] switch
        {
            "此前随包的公共入口（附加备选）" => "EasyTier 公共中继",
            "社区备选" => "社区中继" + (parts.Length > 1 ? " · " + parts[1] : ""),
            _ => parts[0] + "中继" + (parts.Length > 1 ? " · " + parts[1] : ""),
        };
    }

    // These names are public display labels only. The relay source need not be in
    // the same city as its discovered endpoints, so never infer endpoint geography
    // or append any endpoint authority here.
    internal static string RelayDisplayTitle(RelayDiscovery.Endpoint endpoint, int lane)
    {
        string actual = RelayTitle(endpoint.Uri, lane>=32768?0:lane);
        if (endpoint.Source is null || CatalogTitles.ContainsKey(EasyTierPeerCatalog.Key(endpoint.Uri.AbsoluteUri)))
            return actual;
        var source = endpoint.Source;
        var key = EasyTierPeerCatalog.Key(source.AbsoluteUri);
        return CatalogTitles.TryGetValue(key,out var label)
            ? $"发现中继 {lane+1} · 来源 {label.Split('·',StringSplitOptions.TrimEntries)[0]}"
            : actual;
    }

    private string[]? _relayDisplayLabels;
    private string[] RelayDisplayLabels => _relayDisplayLabels ??= BuildRelayDisplayLabels();

    private string[] BuildRelayDisplayLabels()
    {
        string[] names = links.Select((link,i) => (link.Lane>=32768?"动态 · ":"")+RelayDisplayTitle(link.Endpoint,link.Lane>=32768?i:link.Lane)).ToArray();
        var duplicateTitles = names.GroupBy(name => name,StringComparer.Ordinal)
                                   .Where(group => group.Count() > 1).Select(group => group.Key)
                                   .ToHashSet(StringComparer.Ordinal);
        for (int i = 0; i < names.Length; ++i)
            if (duplicateTitles.Contains(names[i])) names[i] += $" · 线路 {(links[i].Lane>=32768?i:links[i].Lane)+1}";
        return names;
    }

    internal bool ExperimentalDirect { get; init; }
    internal int InitialLinks {get;init;}
    internal Uri Relay => links[0].Endpoint.Uri;
    internal string Token { get; } = EasyTierHudIdentity.NewToken();
    private readonly object _lifeGate = new();
    private bool _stopped;


    internal bool HasExited { get { lock (_lifeGate) return _run?.IsCompleted ?? _stopped; } }
    internal int SourcePort { set => Volatile.Write(ref _allowed, value); }
    internal Task Completion { get { lock (_lifeGate) return _run ?? Task.CompletedTask; } }

    internal async Task Start(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_lifeGate)
        {
            if (_stopped) throw new OperationCanceledException("远程联机已停止。");
            if (_run is not null) throw new InvalidOperationException("远程联机已启动。");
            EasyTierDiagnostics.Trace($"transport.config host={host} bond={bond} redundant={redundant} mode={mode} direct={directEnabled}");
            _run = Task.Run(RunAsync);
        }
        // Observe exceptional completion even after the game stops the lease.
        _ = _run.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted |
          TaskContinuationOptions.ExecuteSynchronously);
        try
        {
            await _ready.Task.WaitAsync(TimeSpan.FromSeconds(host ? 12 : 24), token);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException &&
            !token.IsCancellationRequested && !_lifetime.IsCancellationRequested)
        {
            bool linked = Bond?.Peers.Any(p => p.LinkReady) ?? _solo?.LinkReady == true;
            string message = !linked ? "连接中继超时，请检查网络或更换节点后重试。"
                : host ? "中继已连接，但房间通告超时，请更换节点后重试。"
                : "中继已连接，但未能及时确认房主，请核对房间码和双方节点。";
            throw new TimeoutException(message, ex);
        }
    }

    private async Task RunAsync()
    {
        try
        {
            if(bond)
            {
                Bond=new BondTransport(host,port,room.Name,room.Secret,Token,links,()=>Volatile.Read(ref _allowed),linkEvent,mode,guestAvailability);
                Bond.InitialLinks=InitialLinks;
                Bond.SetRelayLabels(RelayDisplayLabels);
                var work=Bond.Run(redundant,_lifetime.Token,packets);
                if(await Task.WhenAny(Bond.Ready,work)==work) {await work;return;}
                _ready.TrySetResult();
                await work;
                return;
            }
            await LoopbackTransport.RunAsync(room.Name, room.Secret, ip, port, Relay,
                linkEvent, peer => { _solo = peer; _ready.TrySetResult(); }, _lifetime.Token,
                host ? null : () => Volatile.Read(ref _allowed), verifyRoute: true, nodeToken: Token, discovered: links[0].Endpoint.Discovered);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception e) { _ready.TrySetException(e); throw; }
        finally { _ready.TrySetCanceled(); }
    }

    internal EasyTierHudSnapshot Snapshot(EasyTierHudEndpoint endpoint)
    {
        var peer=Peer;
        if (peer is null || HasExited) return new([]) { OverviewIssue=EasyTierHudIssue.RpcFailed, DetailIssue=EasyTierHudIssue.RpcFailed };
        string Ip(uint n)=>new IPAddress(new[] {(byte)(n>>24),(byte)(n>>16),(byte)(n>>8),(byte)n}).ToString();
        var physical=Bond?.Links ?? [(Relay,peer)];
        var active=physical.Where(x=>x.Peer.LinkReady && x.Peer.RelayId!=0).ToArray();
        string Title(Uri uri)
        {
            int index=Array.FindIndex(links, link => link.Endpoint.Uri == uri);
            return index >= 0 ? RelayDisplayLabels[index] : "未知中继";
        }
        string LaneTitle(int lane)
        {
            int index=Array.FindIndex(links, link => link.Lane == lane);
            return index >= 0 ? RelayDisplayLabels[index] : $"未知中继 {lane+1}";
        }
        var names=active.GroupBy(x=>x.Peer.RelayId).ToDictionary(g=>g.Key,g=>Title(g.First().Uri));
        var totalDirect = Bond?.TotalDirectTraffic() ?? default;
        var totalSteam = Bond?.TotalSteamTraffic() ?? default;
        var rows = new List<EasyTierHudPeer>
        {
            new(peer.Id,endpoint.Hostname,endpoint.SteamId,0,endpoint.Token,Ip(peer.VirtualIp),true,false,0,0,null,
                (ulong)(physical.Sum(x=>x.Peer.RelayRx)+totalDirect.Rx+totalSteam.Rx),
                (ulong)(physical.Sum(x=>x.Peer.RelayTx)+totalDirect.Tx+totalSteam.Tx),
                (ulong)(physical.Sum(x=>x.Peer.RelayRxBytes)+totalDirect.RxBytes+totalSteam.RxBytes),
                (ulong)(physical.Sum(x=>x.Peer.RelayTxBytes)+totalDirect.TxBytes+totalSteam.TxBytes))
            { ManagedDetail=Bond is null?null:$"额外副本 {Bond.RedundantPackets} · 去重 {Bond.DuplicatesBeforeEnet} · 本地队列丢弃 {Bond.Drops}",
              PacketStrategy=Bond?.PacketStrategy(0) }
        };
        foreach(var (uri,link) in active.DistinctBy(x=>x.Peer.RelayId))
            rows.Add(new(link.RelayId,names[link.RelayId],0,0,null,null,false,true,link.RelayId,1,
                link.LastRttMs<0?null:link.LastRttMs,(ulong)link.RelayRx,(ulong)link.RelayTx,
                (ulong)link.RelayRxBytes,(ulong)link.RelayTxBytes) {Tunnel=uri.Scheme,ManagedDetail=$"地址 {uri.Authority} · 重拨 {link.Reconnects} · 拒收 {link.Rejected}"});
        foreach(var paths in active.OrderByDescending(x=>ReferenceEquals(x.Peer,peer))
            .SelectMany(x=>x.Peer.Routes.Select(route=>(x.Peer.RelayId,Route:route))).GroupBy(x=>x.Route.Id))
        {
            var (via,route)=paths.First();
            string ip=Ip(route.Ip);
            string display=EasyTierHudIdentity.Clean(route.Name??"",55);
            string? token=EasyTierHudIdentity.IsToken(display)?display:null;
            var lanes=Bond?.Observe(route.Ip)??[];
            bool directSelected=Bond?.DirectSelected(route.Ip)==true;
            bool directBackup=Bond?.DirectBackup(route.Ip)==true;
            uint backupHop=directBackup?route.Id:(lanes.FirstOrDefault(l => l.Backup && l.Ready)?.Id ?? 0);
            string? details=lanes.Length==0?null:string.Join("；",lanes.Select(l=>
            {
                var seen = paths.FirstOrDefault(p => p.RelayId == l.Id).Route;
                string state = !l.Ready ? "未验证" : (l.Selected ? "主用 " : l.Backup ? "备用 " : "就绪 ") + l.Quality.Describe();
                long now=Environment.TickCount64;
                string traffic = seen is null ? "" : $" · 通告 {Math.Max(0,now-seen.AdvertisedAt)/1000}s 前 · 收 {seen.Rx} 包/{seen.RxBytes} B · 发 {seen.Tx} 包/{seen.TxBytes} B"
                    +(seen.PacketAt>0?$" · 最近收包 {Math.Max(0,now-seen.PacketAt)/1000}s 前":"");

                return LaneTitle(l.Lane) + " · " + state + traffic + (Bond?.RoomHint(l.Lane,now)??"");
            }));
            int verified=lanes.Count(x=>x.Ready)+(Bond?.IsDirectReady(route.Ip)==true?1:0);
            if(Bond is not null) details=$"可用线路 {verified} · "+details;
            long directRtt=directSelected?Bond!.DirectRtt(route.Ip):-1;
            if(Bond?.DirectStatus(route.Ip) is {} direct) details = details is null ? direct : direct+"；"+details;
            var directTraffic = Bond?.DirectTraffic(route.Ip) ?? default;
            var steamTraffic = Bond?.SteamTraffic(route.Ip) ?? default;
            if (steamTraffic.Rx > 0 || steamTraffic.Tx > 0)
            {
                string steamText = $"Steam 备用 · 收 {steamTraffic.Rx} 包/{steamTraffic.RxBytes} B · 发 {steamTraffic.Tx} 包/{steamTraffic.TxBytes} B";
                details = details is null ? steamText : details + "；" + steamText;
            }
            if(Bond?.Diagnostic(route.Ip) is {} stage) details=stage+"；"+details;
            rows.Add(new(route.Id,token is not null || display.Length==0?ip:display,0,0,token,ip,false,false,
                directSelected?route.Id:Bond is null?via:(lanes.FirstOrDefault(l => l.Selected && l.Ready)?.Id ?? 0),directSelected?1:-1,
                directRtt>=0?directRtt:null,
                (ulong)(paths.Sum(x=>x.Route.Rx)+directTraffic.Rx+steamTraffic.Rx),
                (ulong)(paths.Sum(x=>x.Route.Tx)+directTraffic.Tx+steamTraffic.Tx),
                (ulong)(paths.Sum(x=>x.Route.RxBytes)+directTraffic.RxBytes+steamTraffic.RxBytes),
                (ulong)(paths.Sum(x=>x.Route.TxBytes)+directTraffic.TxBytes+steamTraffic.TxBytes))
                {ManagedFirstHop=!directSelected,BackupHop=backupHop,ManagedDetail=details,PacketStrategy=Bond?.PacketStrategy(route.Ip),Nat=Bond?.NatHint(route.Ip) is {} nat?"本机 UDP：" + nat:null,Tunnel=directSelected?Bond?.DirectFamily(route.Ip):null});
        }
        // Local identity wins a collision, followed by the verified relay.
        return new(rows.DistinctBy(row => row.Id).ToArray());
    }

    internal void Stop()
    {
        Task completion;
        lock (_lifeGate)
        {
            if (_stopped) return;
            _stopped = true;
            completion = _run ?? Task.CompletedTask;
        }
        var cancelled = _lifetime.CancelAsync();
        _ = Task.WhenAll(cancelled, completion).ContinueWith(t => { _ = t.Exception; _lifetime.Dispose(); },
            TaskContinuationOptions.ExecuteSynchronously);
    }
}
