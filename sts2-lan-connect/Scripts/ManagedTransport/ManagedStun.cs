using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
namespace ManagedProof;

internal enum NatMappingKind : byte
{
    Unknown = 0,
    Cone = 1,
    SymmetricLinear = 2,
    SymmetricRandom = 3,
    MultiExit = 4,
}

// RFC 8489 binding. Only a configured discovery service can nominate our candidate.
internal static class ManagedStun
{
#if STS2_DIRECT_LAB
    internal static IPEndPoint? FixtureServer { get; set; }
    internal static IPEndPoint? FixtureAlternate { get; set; }
    internal static IPEndPoint? FixtureThird { get; set; }
    internal static IPEndPoint? FixtureV6 { get; set; }
#endif
    internal static bool PrivateV4(IPAddress address)
    {
        if(address.AddressFamily!=AddressFamily.InterNetwork) return false;
        var a=address.GetAddressBytes();
        return a[0]==10 || (a[0]==172 && a[1] is >=16 and <=31) || (a[0]==192 && a[1]==168);
    }
    internal static IPEndPoint? LocalLanEndpoint(UdpClient udp)
    {
        if (udp.Client.LocalEndPoint is not IPEndPoint local || local.Port is < 1024 or > 65535)
            return null;
        var lan = ManagedUpnp.FindLocalLanV4();
        return lan is null ? null : new IPEndPoint(lan, local.Port);
    }
    internal static IPEndPoint? LocalGlobalV6Endpoint(UdpClient udp)
    {
        if (udp.Client.AddressFamily != AddressFamily.InterNetworkV6 ||
            udp.Client.LocalEndPoint is not IPEndPoint local || local.Port is < 1024 or > 65535)
            return null;
        try
        {
            using var probe = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
            probe.Connect(IPAddress.Parse("2400:3200::1"), 53);
            if (probe.LocalEndPoint is IPEndPoint ep)
            {
                var candidate = new IPEndPoint(ep.Address, local.Port);
                if (ValidCandidate(candidate)) return candidate;
            }
        }
        catch (SocketException) { }
        catch (PlatformNotSupportedException) { }

        try
        {
            foreach (var iface in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (iface.OperationalStatus != OperationalStatus.Up ||
                    iface.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;
                IPInterfaceProperties props;
                try { props = iface.GetIPProperties(); }
                catch (NetworkInformationException) { continue; }
                catch (PlatformNotSupportedException) { continue; }
                foreach (var uni in props.UnicastAddresses)
                {
                    if (uni.Address.AddressFamily != AddressFamily.InterNetworkV6) continue;
                    var candidate = new IPEndPoint(uni.Address, local.Port);
                    if (ValidCandidate(candidate)) return candidate;
                }
            }
        }
        catch (NetworkInformationException) { }
        catch (PlatformNotSupportedException) { }
        return null;
    }
    internal static IPEndPoint Normalize(IPEndPoint endpoint) =>
        endpoint.Address.IsIPv4MappedToIPv6?new(endpoint.Address.MapToIPv4(),endpoint.Port):endpoint;
    internal static IPEndPoint OnSocket(UdpClient udp,IPEndPoint ep) =>
        udp.Client.AddressFamily==AddressFamily.InterNetworkV6 && ep.Address.AddressFamily==AddressFamily.InterNetwork
            ? new(ep.Address.MapToIPv6(),ep.Port):ep;
    internal static bool ValidCandidate(IPEndPoint candidate, bool allowPrivateV4 = false)
    {
        if(candidate.Port is <1024 or >65535) return false;
        var address=Normalize(candidate).Address;
        if(RelayDiscovery.PublicV4(address)) return true;
        if(allowPrivateV4 && PrivateV4(address)) return true;
#if STS2_DIRECT_LAB
        if(FixtureServer is not null && IPAddress.IsLoopback(address)) return true;
#endif
        if(address.AddressFamily!=AddressFamily.InterNetworkV6 || address.ScopeId!=0)return false;
        var b=address.GetAddressBytes();
        // Global unicast only; don't initiate connections to scoped or transition addresses.
        return (b[0]&0xe0)==0x20 && !(b[0]==0x20 && b[1]==0x02) &&
            !(b[0]==0x20 && b[1]==0x01 && b[2]==0x0d && b[3]==0xb8) &&
            !(b[0]==0x3f && b[1]==0xff && (b[2]&0xf0)==0);
    }
    private const int SocketBufferBytes = 2 * 1024 * 1024;
    private const int SioUdpConnReset = unchecked((int)0x9800000C);

    internal static void ConfigureSocket(Socket socket)
    {
        try { socket.ReceiveBufferSize = SocketBufferBytes; } catch (SocketException) { }
        try { socket.SendBufferSize = SocketBufferBytes; } catch (SocketException) { }
        if (OperatingSystem.IsWindows())
        {
            try { socket.IOControl(SioUdpConnReset, new byte[4], null); }
            catch (SocketException) { }
            catch (PlatformNotSupportedException) { }
        }
    }

    internal static UdpClient Bind()
    {
        if(Socket.OSSupportsIPv6)
        {
            UdpClient? dual=null;
            try
            {
                dual=new UdpClient(AddressFamily.InterNetworkV6);
                dual.Client.DualMode=true;
                ConfigureSocket(dual.Client);
                dual.Client.Bind(new IPEndPoint(IPAddress.IPv6Any,0));
                return dual;
            }
            catch(SocketException){dual?.Dispose();}
            catch(PlatformNotSupportedException){dual?.Dispose();}
        }
        var v4 = new UdpClient(AddressFamily.InterNetwork);
        ConfigureSocket(v4.Client);
        v4.Client.Bind(new IPEndPoint(IPAddress.Any,0));
        return v4;
    }
    internal static sbyte EstimatePortStep(int p1, int p2, int p3)
    {
        int d1 = p2 - p1;
        int d2 = p3 - p2;
        if (d1 == 0 || d2 == 0) return 0;
        if ((d1 > 0) != (d2 > 0)) return 0;
        if (Math.Abs(d1) > 8 || Math.Abs(d2) > 8 || Math.Abs(d1 - d2) > 2) return 0;
        return (sbyte)d2;
    }

    internal static IPEndPoint[] ExpandPredictedEndpoints(IPEndPoint baseEndpoint, sbyte step, int maxCount = 12)
    {
        if (step == 0 || Math.Abs((int)step) > 8 || maxCount <= 0 || !ValidCandidate(baseEndpoint))
            return [];
        var list = new List<IPEndPoint>(maxCount);
        var seen = new HashSet<int> { baseEndpoint.Port };
        void TryAdd(int port)
        {
            if (list.Count >= maxCount || port is < 1024 or > 65535 || !seen.Add(port)) return;
            list.Add(new IPEndPoint(baseEndpoint.Address, port));
        }
        for (int k = 1; k <= 6 && list.Count < maxCount; k++)
        {
            int predicted = baseEndpoint.Port + k * step;
            TryAdd(predicted);
            if (Math.Abs((int)step) > 1)
            {
                TryAdd(predicted + (step > 0 ? 1 : -1));
                TryAdd(predicted - (step > 0 ? 1 : -1));
            }
        }
        return list.ToArray();
    }

    // Generates comb-strided (around predicted/drifted ports) + birthday-paradox random targets
    // across one or more peer public IPv4 addresses (including multi-exit CGNAT pools).
    internal static IPEndPoint[] BuildSprayTargets(IPEndPoint[] publicBases, sbyte portStep, int maxTargets, int seed)
    {
        if (publicBases.Length == 0 || maxTargets <= 0) return [];
        var validBases = publicBases.Where(ep => ep.Address.AddressFamily == AddressFamily.InterNetwork && ValidCandidate(ep)).ToArray();
        if (validBases.Length == 0) return [];
        var list = new List<IPEndPoint>(maxTargets);
        var seen = new HashSet<(IPAddress, int)>();
        void TryAdd(IPAddress ip, int port)
        {
            if (list.Count >= maxTargets || port is < 1024 or > 65535) return;
            if (seen.Add((ip, port))) list.Add(new IPEndPoint(ip, port));
        }

        // Phase 1: comb-like sweep around each base port (handles linear NAT4 + background port drift).
        int step = portStep != 0 ? portStep : 1;
        int absStep = Math.Abs(step);
        int combBudget = Math.Min(maxTargets / 2, 128);
        for (int k = 1; k <= 48 && list.Count < combBudget; k++)
        {
            foreach (var b in validBases)
            {
                TryAdd(b.Address, b.Port + k * step);
                if (absStep == 1)
                {
                    TryAdd(b.Address, b.Port - k);
                }
                else
                {
                    TryAdd(b.Address, b.Port + k * step + 1);
                    TryAdd(b.Address, b.Port + k * step - 1);
                }
            }
        }

        // Phase 2: uniform pseudo-random port spray for Birthday Paradox collision against random NAT4.
        var rng = new Random(seed);
        int attempts = 0;
        int maxAttempts = maxTargets * 4;
        while (list.Count < maxTargets && attempts++ < maxAttempts)
        {
            var b = validBases[attempts % validBases.Length];
            int port = rng.Next(1024, 65536);
            TryAdd(b.Address, port);
        }
        return list.ToArray();
    }

    private const int TotalDiscoverBudgetMs = 5600;
    private const int V4DiscoverBudgetMs = 3800;

    internal static Task<Result> Discover(UdpClient udp,CancellationToken ct,bool tryUpnp=false,int shard=-1)
    {
#if STS2_DIRECT_LAB
        if(FixtureServer is {} fixture)
            return DiscoverFixture(udp, fixture, ct);
#endif
        // Domestic low-latency STUN servers first, with global RFC 8489 fallbacks.
        (string Host, int Port)[] servers =
        [
            ("stun.miwifi.com", 3478),
            ("stun.chat.bilibili.com", 3478),
            ("stun.cloudflare.com", 3478),
            ("stun.hitv.com", 3478),
            ("stun.qq.com", 3478),
            ("stun.l.google.com", 19302),
        ];
        return DiscoverCore(
            udp,
            ct,
            tryUpnp,
            TotalDiscoverBudgetMs,
            V4DiscoverBudgetMs,
            resolveV4: async token =>
            {
                var resolutions = servers.Select(s => Resolve(s.Host, s.Port, token)).ToArray();
                await Task.WhenAll(resolutions);
                return resolutions.Select(t => t.Result).OfType<IPEndPoint>().Distinct().ToArray();
            },
            resolveV6: token => udp.Client.AddressFamily == AddressFamily.InterNetworkV6
                ? ResolveV6(token) : Task.FromResult<IPEndPoint?>(null),
            probeServer: (server, token) => Discover(udp, server, token),
            localV6Fallback: () => LocalGlobalV6Endpoint(udp),
            startUpnp: (port, token) => ManagedUpnp.TryMapUdpAsync(port, token),shard:shard);
    }

#if STS2_DIRECT_LAB
    private static async Task<Result> DiscoverFixture(UdpClient udp, IPEndPoint fixture, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TotalDiscoverBudgetMs);
        Result first = new(null,0), second = new(null,0), third = new(null,0), v6 = new(null,0);
        // Lab peers share a machine. A real LAN candidate would bypass the simulated NAT outage.
        try
        {
            first=await Discover(udp,fixture,budget.Token);
            if(FixtureAlternate is {} fallback && !fallback.Equals(fixture))
                second=await Discover(udp,fallback,budget.Token);
            if(FixtureThird is {} thirdFixture &&
               first.Candidate is {} f1 && second.Candidate is {} f2 &&
               !f1.Equals(f2))
                third=await Discover(udp,thirdFixture,budget.Token);
            if(FixtureV6 is {} v6Fixture && udp.Client.AddressFamily==AddressFamily.InterNetworkV6)
                v6=await Discover(udp,v6Fixture,budget.Token);
        }
        catch(OperationCanceledException) when(!ct.IsCancellationRequested){}
        return Merge(first,second,third,v6,null,null);
    }
#endif

    internal static async Task<Result> DiscoverCore(
        UdpClient udp,
        CancellationToken ct,
        bool tryUpnp,
        int totalBudgetMs,
        int v4BudgetMs,
        Func<CancellationToken, Task<IPEndPoint[]>> resolveV4,
        Func<CancellationToken, Task<IPEndPoint?>> resolveV6,
        Func<IPEndPoint, CancellationToken, Task<Result>> probeServer,
        Func<IPEndPoint?> localV6Fallback,
        Func<int, CancellationToken, Task<ManagedUpnp.Lease?>> startUpnp,int shard=-1)
    {
        using var budget=CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(totalBudgetMs);
        Result first = new(null,0), second = new(null,0), third = new(null,0), v6 = new(null,0);
        Result fourth=new(null,0);
        ManagedUpnp.Lease? upnp = null;
        Task<ManagedUpnp.Lease?>? upnpTask = null;
        IPEndPoint? lan = LocalLanEndpoint(udp);
        try
        {
            if (tryUpnp && udp.Client.LocalEndPoint is IPEndPoint localEp && localEp.Port is >= 1024 and <= 65535)
                upnpTask = startUpnp(localEp.Port, budget.Token);
            var v6Lookup = resolveV6(budget.Token);
            using (var v4Budget = CancellationTokenSource.CreateLinkedTokenSource(budget.Token))
            {
                v4Budget.CancelAfter(v4BudgetMs);
                try
                {
                    var addresses = await resolveV4(v4Budget.Token);
                    int nextIdx = 0;
                    while (nextIdx < addresses.Length && first.Candidate is null)
                        first = await probeServer(addresses[nextIdx++], v4Budget.Token);
                    while (nextIdx < addresses.Length && second.Candidate is null)
                        second = await probeServer(addresses[nextIdx++], v4Budget.Token);
                    if (shard >= 0 && first.Candidate is { } p1 && second.Candidate is { } p2 &&
                        !p1.Address.Equals(p2.Address))
                    {
                        // Two more independent views of the same socket, inside the
                        // original IPv4 deadline. Preserve A/B on a slow shard.
                        int left=addresses.Length-nextIdx;
                        for(int i=0;i<Math.Min(2,left);i++)
                        {
                            int slot=nextIdx+((shard & 255)+i)%left;
                            using var extra=CancellationTokenSource.CreateLinkedTokenSource(v4Budget.Token);
                            extra.CancelAfter(275);
                            try
                            {
                                var sample=await probeServer(addresses[slot],extra.Token);
                                if(i==0) third=sample;
                                else fourth=sample;
                            }
                            catch(OperationCanceledException) when(!budget.IsCancellationRequested) { }
                        }
                    }
                    else if(first.Candidate is {} a && second.Candidate is {} b && a.Address.Equals(b.Address) && a.Port!=b.Port)
                    {
                        while (nextIdx < addresses.Length && third.Candidate is null)
                            third = await probeServer(addresses[nextIdx++], v4Budget.Token);
                        if (third.Candidate is null && addresses.Length > 0)
                            third = await probeServer(new IPEndPoint(addresses[0].Address, 3479), v4Budget.Token);
                    }
                }
                catch (OperationCanceledException) when (!budget.IsCancellationRequested) { }
            }
            if (await v6Lookup is { } ipv6) v6 = await probeServer(ipv6, budget.Token);
            if (upnpTask is not null) upnp = await upnpTask;
        }
        catch(OperationCanceledException) when(!ct.IsCancellationRequested){}
        finally
        {
            if (v6.Candidate is null && !ct.IsCancellationRequested && localV6Fallback() is { } localV6)
                v6 = new Result(localV6, v6.Rejected);
            if (upnp is null && upnpTask is not null)
            {
                if (upnpTask.IsCompletedSuccessfully)
                    upnp = upnpTask.Result;
                else
                {
                    // An in-flight UPnP AddPortMapping completing after exit would otherwise leak the router mapping.
                    _ = upnpTask.ContinueWith(static t =>
                    {
                        if (t.IsFaulted) { _ = t.Exception; return; }
                        if (t.IsCompletedSuccessfully && t.Result is { } lateLease)
                            _ = lateLease.DisposeAsync().AsTask().ContinueWith(
                                static d => { _ = d.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                    }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
                }
            }
            if (upnp is not null && ct.IsCancellationRequested)
            {
                _ = upnp.DisposeAsync().AsTask().ContinueWith(static t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                upnp = null;
            }
        }
        return Merge(first,second,third,v6,lan,upnp,fourth);
    }
    private static async Task<IPEndPoint?> Resolve(string name, int port, CancellationToken ct)
    {
        try
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(1200);
            var address=(await Dns.GetHostAddressesAsync(name,AddressFamily.InterNetwork,timeout.Token))
                .FirstOrDefault(RelayDiscovery.PublicV4);
            return address is null ? null : new(address, port);
        }
        catch(SocketException){return null;}
        catch(OperationCanceledException) when(!ct.IsCancellationRequested){return null;}
    }
    private static async Task<IPEndPoint?> ResolveV6(CancellationToken ct)
    {
        using var lookup=CancellationTokenSource.CreateLinkedTokenSource(ct);
        lookup.CancelAfter(1300);
        try
        {
            var entries=await RelayDiscovery.Query("stun-v6.easytier.cn",16,lookup.Token);
            foreach(var token in entries.Take(4).SelectMany(x=>x.Split(new[]{',',' ','\n','\r',';'},StringSplitOptions.RemoveEmptyEntries)).Take(6))
            {
                var candidate=token.Contains("://",StringComparison.Ordinal)?token:"udp://"+token;
                if(!Uri.TryCreate(candidate,UriKind.Absolute,out var uri) ||
                    uri.Scheme is not ("udp" or "stun") || uri.UserInfo.Length!=0 ||
                    uri.AbsolutePath is not ("" or "/") || uri.Query.Length!=0 || uri.Fragment.Length!=0) continue;
                int port=uri.Port<0?3478:uri.Port;
                IPAddress[] addresses;
                try { addresses=await Dns.GetHostAddressesAsync(uri.IdnHost.Trim('[',']'),AddressFamily.InterNetworkV6,lookup.Token); }
                catch(Exception e) when(e is SocketException or ArgumentException or UriFormatException) { continue; }
                var endpoint=addresses.Select(a=>new IPEndPoint(a,port)).FirstOrDefault(ep=>ValidCandidate(ep));
                if(endpoint is not null)return endpoint;
            }
        }
        catch(Exception e) when(e is SocketException or IOException or ArgumentException or System.Net.NetworkInformation.NetworkInformationException ||
            e is OperationCanceledException && !ct.IsCancellationRequested) {}
        return null;
    }
    private static Result Merge(Result a,Result b,Result c,Result ipv6,IPEndPoint? lan,ManagedUpnp.Lease? upnp,Result? fourth=null)
    {
        var x=a.Candidate;var y=b.Candidate;var z=c.Candidate;
        Sts2LanConnect.Scripts.EasyTierDiagnostics.Trace($"direct.stun v4_a={x!=null} v4_b={y!=null} v4_c={z!=null} ipv6={ipv6.Candidate!=null} lan={lan!=null} upnp={upnp!=null} rejected={a.Rejected+b.Rejected+c.Rejected+ipv6.Rejected} same_ip_ab={(x==null||y==null?-1:x.Address.Equals(y.Address)?1:0)} same_port_ab={(x==null||y==null?-1:x.Port==y.Port?1:0)} same_ip_bc={(y==null||z==null?-1:y.Address.Equals(z.Address)?1:0)} same_port_bc={(y==null||z==null?-1:y.Port==z.Port?1:0)}");
        var stunPrimary = a.Candidate ?? b.Candidate;
        var stunAlternate = a.Candidate is not null && b.Candidate is not null && !a.Candidate.Equals(b.Candidate) ? b.Candidate : null;
        sbyte step = 0;
        if (a.Candidate is {} p1 && b.Candidate is {} p2 && c.Candidate is {} p3 &&
            p1.Address.Equals(p2.Address) && p2.Address.Equals(p3.Address))
        {
            step = EstimatePortStep(p1.Port, p2.Port, p3.Port);
            if (step != 0) stunAlternate = p3;
        }
        var primary = upnp?.External ?? stunPrimary;
        var alternate = upnp is not null
            ? (stunPrimary is not null && !stunPrimary.Equals(upnp.External) ? stunPrimary : stunAlternate)
            : stunAlternate;
        if (upnp is not null) step = 0;
        NatMappingKind natKind = upnp is not null
            ? NatMappingKind.Cone
            : primary is null ? NatMappingKind.Unknown
            : a.Candidate is null || b.Candidate is null ? NatMappingKind.Unknown
            : stunAlternate is null ? NatMappingKind.Cone
            : !a.Candidate.Address.Equals(b.Candidate.Address) ? NatMappingKind.MultiExit
            : step != 0 ? NatMappingKind.SymmetricLinear
            : NatMappingKind.SymmetricRandom;
        string hint = upnp is not null
            ? "UPnP 已映射固定端口"
            : primary is null ? "未测到 UDP 映射"
            : a.Candidate is null || b.Candidate is null ? "仅一个地址发现点有结果"
            : stunAlternate is null ? "锥形 NAT（映射一致）"
            : natKind == NatMappingKind.MultiExit ? "多出口 CGNAT（IP 随目标变化）"
            : step != 0 ? $"对称 NAT（线性步长 {(step > 0 ? "+" : "")}{step}）"
            : "对称 NAT（随机端口）";
        Sts2LanConnect.Scripts.EasyTierDiagnostics.Trace($"direct.discovery {hint} kind={natKind} ipv6={ipv6.Candidate!=null}");
        var measurements=new[]{a,b,c,fourth}.OfType<Result>().Where(r=>r.Candidate!=null && ValidCandidate(r.Candidate)).ToArray();
        var samples=measurements.Select(r=>r.Candidate!).ToArray();
        int exits=samples.Select(ep=>ep.Address).Distinct().Count();
        if(exits>1 && upnp is null) natKind=NatMappingKind.MultiExit;
        Sts2LanConnect.Scripts.EasyTierDiagnostics.Trace($"direct.shards samples={samples.Length} exits={exits} fourth={fourth?.Candidate!=null}");
        return new(primary,a.Rejected+b.Rejected+c.Rejected+ipv6.Rejected+(fourth?.Rejected??0),alternate,hint,ipv6.Candidate,step,lan,upnp,natKind) { Samples=samples, Times=measurements.Select(r=>r.At).ToArray() };
    }
    private const uint Cookie=0x2112a442;
    internal record Result(IPEndPoint? Candidate,int Rejected,IPEndPoint? Alternate=null,string Hint="未测到",IPEndPoint? V6=null,sbyte PortStep=0,IPEndPoint? Lan=null,ManagedUpnp.Lease? Upnp=null,NatMappingKind NatKind=NatMappingKind.Unknown)
    {
        internal long At {get;}=Environment.TickCount64;
        internal long[] Times {get;init;}=[];
        internal IPEndPoint[] Samples {get;init;}=[];
    }
    internal static async Task<Result> Discover(UdpClient udp,IPEndPoint server,CancellationToken life)
    {
        life.ThrowIfCancellationRequested();
        if(!ValidCandidate(server)) return new(null,0);
        byte[] request=new byte[20]; request[1]=1;
        BinaryPrimitives.WriteUInt32BigEndian(request.AsSpan(4),Cookie);
        RandomNumberGenerator.Fill(request.AsSpan(8));
        int rejected=0;
        for(int attempt=0;attempt<2;attempt++)
        {
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(life);
            deadline.CancelAfter(500*(attempt+1));
            try
            {
                await udp.SendAsync(request,OnSocket(udp,server),deadline.Token);
                for(int i=0;i<16;i++)
                {
                    var datagram=await udp.ReceiveAsync(deadline.Token);
                    var ep=server.Equals(Normalize(datagram.RemoteEndPoint))?Decode(datagram.Buffer,request.AsSpan(8)):null;
                    if(ep?.Address.AddressFamily!=server.Address.AddressFamily)ep=null;
                    if(ep is not null)return new(ep,rejected);
                    rejected++;
                }
            }
            catch(OperationCanceledException) when(!life.IsCancellationRequested){}
            catch(SocketException)
            {
                // One unreachable server or address family must not erase an earlier result.
                life.ThrowIfCancellationRequested();
                break;
            }
        }
        return new(null,rejected);
    }
    internal static IPEndPoint? Decode(ReadOnlySpan<byte> data,ReadOnlySpan<byte> id)
    {
        if(id.Length != 12 || data.Length is <20 or >512 || data[0]!=1 || data[1]!=1 ||
           BinaryPrimitives.ReadUInt32BigEndian(data[4..])!=Cookie ||
           !CryptographicOperations.FixedTimeEquals(data.Slice(8,12),id) ||
           BinaryPrimitives.ReadUInt16BigEndian(data[2..])!=data.Length-20 || (data.Length&3)!=0)return null;
        IPEndPoint? candidate=null;
        Span<byte> mixed=stackalloc byte[16];
        while(data.Length>=20)
        {
            // Subsequent iterations use a remaining span positioned at the same
            // logical 20-byte header offset, so read every attribute once.
            var remaining=data[20..];
            if(remaining.IsEmpty)return candidate;
            ReadOnlySpan<byte> attr=remaining;
            while(!attr.IsEmpty)
            {
                if(attr.Length<4)return null;
                int type=BinaryPrimitives.ReadUInt16BigEndian(attr);
                int len=BinaryPrimitives.ReadUInt16BigEndian(attr[2..]);
                int padded=(len+3)&~3;
                if(attr.Length<4+padded)return null;
                if(type==0x0020)
                {
                    if(candidate is not null || len<8 || attr[4]!=0)return null;
                    var family=attr[5];
                    int count=family==1 && len==8?4:family==2 && len==20?16:0;
                    if(count==0)return null;
                    int port=BinaryPrimitives.ReadUInt16BigEndian(attr[6..])^(int)(Cookie>>16);
                    BinaryPrimitives.WriteUInt32BigEndian(mixed,Cookie);
                    id.CopyTo(mixed[4..]);
                    for(int i=0;i<count;i++)mixed[i]^=attr[8+i];
                    var ip=new IPAddress(mixed[..count]);
                    var mapped = new IPEndPoint(ip,port);
                    if(!ValidCandidate(mapped))return null;
                    candidate=mapped;
                }
                else if (type < 0x8000)
                {
                    // Legacy address metadata may accompany XOR-MAPPED-ADDRESS.
                    // Validate its framing but never nominate a candidate from it.
                    bool metadata = type switch
                    {
                        0x0001 or 0x0004 or 0x0005 =>
                            len is 8 or 20 && attr[4] == 0 && attr[5] == (len == 8 ? 1 : 2),
                        0x0026 => true,
                        0x0027 => len == 4,
                        _ => false
                    };
                    if (!metadata) return null;
                }
                attr=attr[(4+padded)..];
            }
            return candidate;
        }
        return null;
    }
}
