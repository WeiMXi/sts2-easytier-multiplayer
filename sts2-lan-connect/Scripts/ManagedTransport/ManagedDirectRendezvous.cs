using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Net;
using System.Net.Sockets;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using Sts2LanConnect.Scripts;

namespace ManagedProof;

internal sealed class ManagedDirectControl : INetMessage
{
    internal byte Kind;
    internal byte[] Guest=new byte[16], Host=new byte[16], Public=new byte[64], Proof=new byte[32];
    internal ushort Port;
    internal uint Address, AlternateAddress, LanAddress;
    internal ushort AlternatePort, V6Port, LanPort;
    internal sbyte PortStep;
    internal byte NatKind;
    internal byte[] V6Address=new byte[16];
    public bool ShouldBroadcast=>false;
    public bool ShouldBuffer=>false;
    public NetTransferMode Mode=>NetTransferMode.Reliable;
    public LogLevel LogLevel=>LogLevel.Debug;
    public void Serialize(PacketWriter w)
    {
        w.WriteByte(Kind,8);
        w.WriteULong(Port,16);
        w.WriteULong(Address,32);
        w.WriteULong(AlternateAddress,32);
        w.WriteULong(AlternatePort,16);
        w.WriteULong(V6Port,16);
        w.WriteByte(unchecked((byte)PortStep),8);
        w.WriteByte(NatKind,8);
        w.WriteULong(LanAddress,32);
        w.WriteULong(LanPort,16);
        foreach(var a in new[]{Guest,Host,Public,Proof,V6Address})
            foreach(byte b in a)w.WriteByte(b,8);
    }
    public void Deserialize(PacketReader r)
    {
        Kind=r.ReadByte(8);
        Port=(ushort)r.ReadULong(16);
        Address=(uint)r.ReadULong(32);
        AlternateAddress=(uint)r.ReadULong(32);
        AlternatePort=(ushort)r.ReadULong(16);
        V6Port=(ushort)r.ReadULong(16);
        PortStep=unchecked((sbyte)r.ReadByte(8));
        NatKind=r.ReadByte(8);
        LanAddress=(uint)r.ReadULong(32);
        LanPort=(ushort)r.ReadULong(16);
        foreach(var a in new[]{Guest,Host,Public,Proof,V6Address})
            for(int i=0;i<a.Length;i++)a[i]=r.ReadByte(8);
    }
}

// Negotiation uses the native session, scoped to its admitted peer.
internal sealed class ManagedDirectRendezvous : IDisposable
{
    private readonly INetGameService service;
    private readonly BondTransport bond;
    private readonly ulong local,other;
    private readonly uint remote;
    private uint advertisedAddress, guestAddress, hostAddress;
    private uint advertisedAlternate, guestAlternate, hostAlternate;
    private ushort advertisedAlternatePort, guestAlternatePort, hostAlternatePort;
    private sbyte advertisedPortStep, guestPortStep, hostPortStep;
    private NatMappingKind advertisedNatKind, guestNatKind, hostNatKind;
    private bool hostGathered;
    internal bool ExperimentalDirect { get; init; }
    private bool Extended => ExperimentalDirect && DirectExits.Capable(g) && DirectExits.Capable(h);
    private byte[]? localOffer,peerOffer;
    private Socket? reservedTcp;
    private Task<IPEndPoint?>? tcpObservation;
    private bool Modern => Extended && DirectExits.Modern(g) && DirectExits.Modern(h);
    private long firstReady,peerOfferAt,preparedAt;
    private bool measuredTcp;
    private int localCount;
    private void SendExits(ManagedStun.Result result)
    {
        if(!Extended)return;
        var mapped=tcpObservation is { IsCompletedSuccessfully:true } t ? t.Result : null;
        measuredTcp=mapped!=null;
        ushort port=(ushort)(mapped?.Port??(reservedTcp?.LocalEndPoint as IPEndPoint)?.Port??0);
        var exits=bond.LocalExits(remote,result,port) with { TcpAddress=mapped?.Address };
        localCount=exits.Rows.Length;
        preparedAt=Environment.TickCount64;
        localOffer=exits.Encode(Modern);
        bond.Negotiation(remote,$"本端出口 {localCount} · TCP {(measuredTcp?"实测映射":port==0?"不可用":"端口保持假设")} · 等待对端");
        // A fast host must wait for the guest's kind 3 before sending kind 7.
        // During parallel gather the guest still rejects non-hello messages.
        if(!host) Send(7,pub:localOffer);
        EasyTierDiagnostics.Trace($"direct.exit_offer pair={GetHashCode():X8} exits={exits.Rows.Length} learned={exits.Rows.Count(r=>r.Step!=0)} tcp={port!=0} measured={measuredTcp} rates={exits.Rates.Count(x=>x!=0)}");
    }
    private uint advertisedLanAddress, guestLanAddress, hostLanAddress;
    private ushort advertisedLanPort, guestLanPort, hostLanPort;
    private IPEndPoint? advertisedV6, guestV6, hostV6;
    private ManagedUpnp.Lease? pendingUpnp;
    private long lastHello;
    private ushort advertised;
    private UdpClient? pendingSocket;
    private Task<ManagedStun.Result>? discovery;
    private readonly CancellationTokenSource discoveryLife=new();
    internal bool MappingFailed {get;private set;}
    internal int MappingRejected {get;private set;}
    internal int MappedPort=>advertised;
    private readonly bool host;
    private long deadline;
    private ECDiffieHellman? ephemeral;
    private byte[] g=new byte[16],h=new byte[16],gPub=new byte[64],hPub=new byte[64];
    private byte[]? key,salt;
    private ushort guestPort, hostPort;
    private enum Phase { Idle, Hello, AwaitHost, AwaitProof, Active, Failed, Revoked, GatherGuest, GatherHost }
    private Phase stage;
    private string? failure;
    internal string Progress => failure ?? (stage switch
    {
        Phase.GatherGuest or Phase.GatherHost => "本机地址发现中",
        Phase.AwaitHost or Phase.AwaitProof => "交换候选地址与验证信息",
        Phase.Active when bond.IsDirectReady(remote) => "直连验证成功",
        Phase.Active when bond.IsDirectFinished(remote) => "直连验证失败或已中断",
        Phase.Active => Extended ? "直连探测中" : "双向 UDP 探测中",
        Phase.Failed when MappingFailed => "未发现可用地址",
        Phase.Failed => "协商未通过",
        Phase.Revoked => "对端终止协商",
        _ => "等待对端协商"
    });
    internal int CandidatesSent {get;private set;}
    internal int Rejected {get;private set;}
    internal bool Negotiated {get;private set;}
    internal int Sent {get;private set;}

    private readonly int priorFailures;
    public ManagedDirectRendezvous(INetGameService service,BondTransport bond,ulong other,uint remote,int priorFailures=0)
    {
        this.priorFailures=priorFailures;
        if(!service.IsConnected || other==0 || other==service.NetId) throw new ArgumentException("Live peer required");
        this.service=service; this.bond=bond;this.other=other;this.remote=remote;
        local=service.NetId;host=service is NetHostGameService;
        deadline = host ? long.MaxValue : Environment.TickCount64 + 14000;
        if(!host && (service is not NetClientGameService client || client.HostNetId!=other))
            throw new ArgumentException("Rendezvous must target the current host");
    }
    private bool Current(ulong sender,bool checkDeadline=true)=>service.IsConnected && service.NetId==local && sender==other &&
        (!checkDeadline || Environment.TickCount64<=deadline) && (service is not NetHostGameService server ||
        server.ConnectedPeers.Any(p=>p.peerId==other && p.readyForBroadcasting));
    private static bool Empty(byte[] bytes)=>bytes.All(x=>x==0);
    private static bool Eq(ReadOnlySpan<byte>a,ReadOnlySpan<byte>b)=>CryptographicOperations.FixedTimeEquals(a,b);
    private static bool HasNoEndpoint(ManagedDirectControl m)=>m.Port==0 && m.Address==0 && m.AlternatePort==0 && m.AlternateAddress==0 && m.V6Port==0 && m.PortStep==0 && m.NatKind==0 && m.LanAddress==0 && m.LanPort==0 && Empty(m.V6Address) && Empty(m.Public);
    private void Send(byte type,ushort port=0,byte[]? pub=null,byte[]? proof=null)
    {
        var v6=type is 3 or 4?advertisedV6:null;
        bool includeLan = type is 3 or 4 && advertisedLanPort != 0 && advertisedLanAddress != 0;
        var message=new ManagedDirectControl {Kind=type,Port=port,Address=port==0?0:advertisedAddress,Guest=g,Host=h,
            Public=pub??new byte[64],Proof=proof??new byte[32],
            AlternateAddress=port==0?0:advertisedAlternate, AlternatePort=port==0?(ushort)0:advertisedAlternatePort,
            V6Port=(ushort)(v6?.Port??0), V6Address=v6?.Address.GetAddressBytes()??new byte[16],
            PortStep=port==0?(sbyte)0:advertisedPortStep,
            NatKind=type is 3 or 4?(byte)advertisedNatKind:(byte)0,
            LanAddress=includeLan?advertisedLanAddress:0, LanPort=includeLan?advertisedLanPort:(ushort)0};
        if(service is NetHostGameService actual)actual.SendMessage(message,other);
        else service.SendMessage(message);
        Sent++;
        if(port!=0 || v6 is not null)CandidatesSent++;
    }
    internal void Begin()
    {
        if(host || stage > Phase.Hello || !Current(other) || !Empty(h) || Environment.TickCount64-lastHello<1000)return;
        if(stage == Phase.Idle)g=DirectExits.Hello(ExperimentalDirect);
        stage = Phase.Hello;lastHello=Environment.TickCount64;Send(1);
    }
    private byte[] NewPub()
    {
        ephemeral=ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var point=ephemeral.ExportParameters(false).Q;
        return [..point.X!,..point.Y!];
    }
    private void Derive(byte[] remotePublic)
    {
        using var peer=ECDiffieHellman.Create(new ECParameters{
            Curve=ECCurve.NamedCurves.nistP256,Q=new ECPoint{X=remotePublic[..32],Y=remotePublic[32..]}
        });
        byte[] secret=ephemeral!.DeriveKeyMaterial(peer.PublicKey);
        Span<byte> binding=stackalloc byte[92];
        binding.Clear();
        BinaryPrimitives.WriteUInt64BigEndian(binding,host?local:other);
        BinaryPrimitives.WriteUInt64BigEndian(binding[8..],host?other:local);
        BinaryPrimitives.WriteUInt16BigEndian(binding[16..],guestPort);
        BinaryPrimitives.WriteUInt16BigEndian(binding[18..],hostPort);
        BinaryPrimitives.WriteUInt32BigEndian(binding[20..],guestAddress);
        BinaryPrimitives.WriteUInt32BigEndian(binding[24..],hostAddress);
        BinaryPrimitives.WriteUInt32BigEndian(binding[28..],guestAlternate);
        BinaryPrimitives.WriteUInt32BigEndian(binding[32..],hostAlternate);
        BinaryPrimitives.WriteUInt16BigEndian(binding[36..],guestAlternatePort);
        BinaryPrimitives.WriteUInt16BigEndian(binding[38..],hostAlternatePort);
        if(guestV6 is not null)
        {
            guestV6.Address.TryWriteBytes(binding[40..56],out _);
            BinaryPrimitives.WriteUInt16BigEndian(binding[56..],(ushort)guestV6.Port);
        }
        if(hostV6 is not null)
        {
            hostV6.Address.TryWriteBytes(binding[58..74],out _);
            BinaryPrimitives.WriteUInt16BigEndian(binding[74..],(ushort)hostV6.Port);
        }
        binding[76]=unchecked((byte)guestPortStep);
        binding[77]=unchecked((byte)hostPortStep);
        BinaryPrimitives.WriteUInt32BigEndian(binding[78..],guestLanAddress);
        BinaryPrimitives.WriteUInt16BigEndian(binding[82..],guestLanPort);
        BinaryPrimitives.WriteUInt32BigEndian(binding[84..],hostLanAddress);
        BinaryPrimitives.WriteUInt16BigEndian(binding[88..],hostLanPort);
        binding[90]=(byte)guestNatKind;
        binding[91]=(byte)hostNatKind;

        try
        {
            salt=SHA256.HashData([..g,..h,..gPub,..hPub,..binding]);
            if(Extended) salt=DirectExits.Bind(salt,host,localOffer,peerOffer);
            key=HKDF.DeriveKey(HashAlgorithmName.SHA256,secret,32,salt,Encoding.ASCII.GetBytes("sts2-managed-direct/rendezvous-v5"));
        }
        finally{CryptographicOperations.ZeroMemory(secret);ephemeral.Dispose();ephemeral=null;}
    }
    private byte[] Proof(bool isHost)=>HMACSHA256.HashData(key!,
        Encoding.ASCII.GetBytes(isHost?"confirm-host-v1":"confirm-guest-v1"));
    private void Gather()
    {
        // Discover enumerates interfaces and may start UPnP synchronously.
        // Keep that work and its continuations off Godot's synchronization context.
        var socket = pendingSocket = ManagedStun.Bind();
        var token = discoveryLife.Token;
        if(Extended)
        {
            reservedTcp=DirectTcp.Reserve(Modern);
            if(reservedTcp==null && Modern)reservedTcp=DirectTcp.Reserve();
            if(Modern && !bond.ProbePressure(remote) && reservedTcp?.LocalEndPoint is IPEndPoint localTcp)
                tcpObservation=Task.Run(()=>TcpMapping.Discover(localTcp.Port,token));
            else if(Modern)
                EasyTierDiagnostics.Trace("direct.tcp.skipped reason="+(reservedTcp==null?"bind":"pressure"));
        }
        int shard = Extended && !bond.ProbePressure(remote) ? g[15] : -1;
        discovery = Task.Run(() => ManagedStun.Discover(socket, token, tryUpnp:true,shard:shard), token);
    }
    private void ReleasePendingUpnp()
    {
        var lease = pendingUpnp;
        pendingUpnp = null;
        if (lease is not null)
            _ = lease.DisposeAsync().AsTask().ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
    }
    internal bool Revoked => stage == Phase.Revoked;
    internal bool Failed => stage == Phase.Failed || (stage == Phase.Active && bond.IsDirectFinished(remote));

    internal void Tick()
    {
        if (stage is Phase.Active or Phase.Failed or Phase.Revoked) return;
        Begin();
        if(Environment.TickCount64>deadline && stage != Phase.Active)
        {
            if(stage != Phase.Failed)
            {
                failure=Progress+"（超时）";
                try { discoveryLife.Cancel(); } catch(ObjectDisposedException) {}
                if(discovery is null)
                {
                    ReleasePendingUpnp();
                    pendingSocket?.Dispose(); pendingSocket=null;
                }
                else
                {
                    // Keep discovery referenced so Dispose() defers disposing pendingSocket and discoveryLife until Discover finishes,
                    // and release any UPnP lease returned after timeout.
                    _=discovery.ContinueWith(t=>{
                        _ = t.Exception;
                        if (t.IsCompletedSuccessfully && t.Result.Upnp is { } leak)
                            _ = leak.DisposeAsync().AsTask().ContinueWith(d => { _ = d.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                    }, TaskContinuationOptions.ExecuteSynchronously);
                }
                stage = Phase.Failed;
            }
            return;
        }
        if(discovery is not {IsCompleted:true} finished)return;
        if(tcpObservation is {IsCompleted:false} && Environment.TickCount64+250<deadline)
        {
            if(firstReady==0) firstReady=Environment.TickCount64;
            if(Environment.TickCount64-firstReady<150)return;
        }
        discovery=null;
        bond.NoteNatHint(remote,finished.IsCompletedSuccessfully?finished.Result.Hint + (finished.Result.V6 is not null?" · IPv6 可探测":""):"地址发现未完成");
        if(!finished.IsCompletedSuccessfully || finished.Result.Candidate is null && finished.Result.V6 is null)
        {
            _=finished.Exception;
            if(finished.IsCompletedSuccessfully)
            {
                MappingRejected=finished.Result.Rejected;
                if (finished.Result.Upnp is { } unused)
                    _ = unused.DisposeAsync().AsTask().ContinueWith(d => { _ = d.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
            }
            MappingFailed=true;stage = Phase.Failed;
            pendingSocket?.Dispose();pendingSocket=null;return;
        }
        MappingRejected=finished.Result.Rejected;
        advertisedV6=finished.Result.V6;
        advertisedPortStep=finished.Result.PortStep;
        advertisedNatKind=finished.Result.NatKind;
        pendingUpnp=finished.Result.Upnp;
        if(finished.Result.Candidate is {} primary)
        {
            advertised=(ushort)primary.Port;
            advertisedAddress=BinaryPrimitives.ReadUInt32BigEndian(primary.Address.GetAddressBytes());
        }
        if(finished.Result.Alternate is {} alt)
        {
            advertisedAlternate=BinaryPrimitives.ReadUInt32BigEndian(alt.Address.GetAddressBytes());
            advertisedAlternatePort=(ushort)alt.Port;
        }
        if(finished.Result.Lan is {} lan && ManagedStun.PrivateV4(lan.Address) && lan.Port is >=1024 and <=65535)
        {
            advertisedLanAddress=BinaryPrimitives.ReadUInt32BigEndian(lan.Address.GetAddressBytes());
            advertisedLanPort=(ushort)lan.Port;
        }
        try
        {
            if(Current(other)) SendExits(finished.Result);
            if(!host && stage == Phase.GatherGuest && Current(other))
            {
                gPub=NewPub();guestPort=advertised;guestAddress=advertisedAddress;guestAlternate=advertisedAlternate;guestAlternatePort=advertisedAlternatePort;guestV6=advertisedV6;guestPortStep=advertisedPortStep;guestNatKind=advertisedNatKind;guestLanAddress=advertisedLanAddress;guestLanPort=advertisedLanPort;
                stage = Phase.AwaitHost;Send(3,advertised,gPub);
            }
            else if(host && stage == Phase.Hello && Current(other))
            {
                // Host finished parallel Gather() before Guest's Kind=3 arrived; hold ready until Kind=3.
                hostGathered=true;
            }
            else if(host && stage == Phase.GatherHost && Current(other))
            {
                CompleteHostOffer();
            }
            else
            {
                stage = Phase.Failed;
                ReleasePendingUpnp();
                pendingSocket?.Dispose(); pendingSocket=null;
            }
        }
        catch(Exception e) when(e is ArgumentException or InvalidOperationException or CryptographicException or SocketException)
        { Rejected++;stage = Phase.Failed;ReleasePendingUpnp();pendingSocket?.Dispose();pendingSocket=null; }
    }
    private void CompleteHostOffer()
    {
        hPub=NewPub();hostPort=advertised;hostAddress=advertisedAddress;hostAlternate=advertisedAlternate;hostAlternatePort=advertisedAlternatePort;hostV6=advertisedV6;hostPortStep=advertisedPortStep;hostNatKind=advertisedNatKind;hostLanAddress=advertisedLanAddress;hostLanPort=advertisedLanPort;
        if(Modern && localOffer!=null)
        {
            long waited=Math.Max(0,Environment.TickCount64-preparedAt);
            for(int i=0;i<localOffer[1];i++)
            {
                var age=localOffer.AsSpan(38+i*3,2);
                BinaryPrimitives.WriteUInt16BigEndian(age,(ushort)Math.Min(ushort.MaxValue,BinaryPrimitives.ReadUInt16BigEndian(age)+waited));
            }
        }
        Derive(gPub);
        if(Extended) Send(7,pub:localOffer);
        stage = Phase.AwaitProof;Send(4,advertised,hPub,Proof(true));
    }
    private static IPEndPoint Endpoint(uint address,int port) =>
        new(new IPAddress(new byte[]{(byte)(address>>24),(byte)(address>>16),(byte)(address>>8),(byte)address}),port);
    private static IPEndPoint? ParseV6(ManagedDirectControl m) =>
        m.V6Port==0?null:new(new IPAddress(m.V6Address),m.V6Port);

    private static bool HasCandidates(ManagedDirectControl m)
    {
        bool primary=ManagedStun.ValidCandidate(Endpoint(m.Address,m.Port));
        bool emptyV4=m.Address==0 && m.Port==0;
        var v6=ParseV6(m);
        bool validV6=v6 is not null && !v6.Address.IsIPv4MappedToIPv6 && ManagedStun.ValidCandidate(v6);
        bool emptyV6=m.V6Port==0 && Empty(m.V6Address);
        if(!primary && !emptyV4 || !validV6 && !emptyV6 || !primary && !validV6)return false;
        if(m.PortStep is < -8 or > 8 || m.PortStep!=0 && !primary) return false;
        if(m.NatKind > (byte)NatMappingKind.MultiExit) return false;
        bool validLan = m.LanAddress==0 && m.LanPort==0 ||
            m.LanPort is >= 1024 and <= 65535 && ManagedStun.PrivateV4(Endpoint(m.LanAddress,m.LanPort).Address);
        if(!validLan) return false;
        return m.AlternateAddress==0 && m.AlternatePort==0 ||
            primary && ManagedStun.ValidCandidate(Endpoint(m.AlternateAddress,m.AlternatePort)) &&
            (m.AlternateAddress!=m.Address || m.AlternatePort!=m.Port);
    }

    private void Activate(int peerPort,uint peerAddress,ushort secondPort,uint secondAddress,IPEndPoint? v6,
        sbyte peerPortStep,NatMappingKind peerNatKind,uint peerLanAddress,ushort peerLanPort)
    {
        Sts2LanConnect.Scripts.EasyTierDiagnostics.Trace($"direct.offers pair={GetHashCode():X8} host={host} local_v4={advertised!=0} local_alt={advertisedAlternatePort!=0} local_v6={advertisedV6!=null} local_step={advertisedPortStep} local_lan={advertisedLanPort!=0} remote_v4={peerPort!=0} remote_alt={secondPort!=0} remote_v6={v6!=null} remote_step={peerPortStep} remote_lan={peerLanPort!=0} upnp={pendingUpnp!=null} local_kind={advertisedNatKind} peer_kind={peerNatKind}");
        if(pendingSocket is null)throw new InvalidOperationException("Mapped socket unavailable");
        var endpoints=new List<IPEndPoint>(ManagedDirectPath.MaxCandidates);
        bool allowPrivateV4 = false;
        // Authenticated room peers may attempt RFC 1918 LAN direct probing
        // (supports same-LAN and multi-exit campus networks, matching EasyTier's room-scoped model).
        if (advertisedLanPort != 0 && peerLanPort != 0 && peerLanAddress != 0)
        {
            var peerLan = Endpoint(peerLanAddress, peerLanPort);
            if (ManagedStun.PrivateV4(peerLan.Address))
            {
                endpoints.Add(peerLan);
                allowPrivateV4 = true;
            }
        }
        if(v6 is not null && advertisedV6 is not null) endpoints.Add(v6);
        if(peerPort!=0 && advertised!=0) endpoints.Add(Endpoint(peerAddress,peerPort));
        if(secondPort!=0 && advertised!=0)
        {
            var alt = Endpoint(secondAddress, secondPort);
            if (!endpoints.Contains(alt)) endpoints.Add(alt);
        }
        var offered=Extended && peerOffer!=null ? DirectExits.Decode(peerOffer,Modern) : null;
        if (offered!=null && advertised!=0 && peerPort!=0)
            foreach(var row in offered.Rows)
                if (!endpoints.Contains(row.Address)) endpoints.Add(row.Address);
        int primaryCount = endpoints.Count;
        DirectTcp.Dial? dial=null;
        if (reservedTcp!=null && offered is {TcpPort:>=1024} &&
            (offered.TcpAddress!=null || peerPort!=0 && RelayDiscovery.PublicV4(Endpoint(peerAddress,peerPort).Address)))
            dial=new(reservedTcp,offered.TcpAddress is {} tcpIp?new IPEndPoint(tcpIp,offered.TcpPort):Endpoint(peerAddress,offered.TcpPort));
        if (dial==null) { reservedTcp?.Dispose(); reservedTcp=null; }
        int shifted=0;
        if (offered!=null && advertised!=0 && peerPort!=0 && (offered.Timing || offered.Rows.Any(r=>r.Step!=0)))
        {
            var rows=offered.Rows;
            if(peerPortStep!=0)
                rows=rows.Select(r=>r.Address.Address.Equals(Endpoint(peerAddress,peerPort).Address)
                    ? (r.Address,peerPortStep) : r).ToArray();
            if(offered.Timing)
            {
                long elapsed=Math.Max(0,Environment.TickCount64-peerOfferAt)+bond.DirectPunchDelayMs(remote);
                for(int i=0;i<rows.Length;i++)
                {
                    var ep=ExitRate.Project(rows[i].Address,offered.Rates[i],elapsed+offered.Ages[i]);
                    if(ep.Equals(rows[i].Address))continue;
                    if(!endpoints.Contains(ep) && endpoints.Count<ManagedDirectPath.MaxCandidates)
                        endpoints.Add(ep);
                    shifted++;
                    rows[i]=(ep,rows[i].Step==0?(sbyte)Math.Sign(offered.Rates[i]):rows[i].Step);
                }
            }
            DirectExits.AddPredictions(endpoints,rows,12-(endpoints.Count-primaryCount));
        }
        else if (peerPortStep != 0 && advertised != 0 && (secondPort != 0 || peerPort != 0))
        {
            var predBase = secondPort != 0 ? Endpoint(secondAddress, secondPort) : Endpoint(peerAddress, peerPort);
            int budget = Math.Min(12, ManagedDirectPath.MaxCandidates - endpoints.Count);
            foreach (var predicted in ManagedStun.ExpandPredictedEndpoints(predBase, peerPortStep, budget))
                if (!endpoints.Contains(predicted) && endpoints.Count < ManagedDirectPath.MaxCandidates)
                    endpoints.Add(predicted);
        }
        if(endpoints.Count==0) throw new InvalidOperationException("No common IP family");
        var upnp = pendingUpnp;
        pendingUpnp = null;
        try
        {
            bond.StartManagedDirect(remote,endpoints.ToArray(),key!,salt!,pendingSocket,
                initialDelayMs: host ? 0 : bond.DirectPunchDelayMs(remote),
                primaryCandidates: primaryCount,
                allowPrivateV4: allowPrivateV4,
                upnpLease: upnp,
                localNat: advertisedNatKind,
                peerNat: peerNatKind,
                peerPortStep: peerPortStep,dial:dial,priorFailures:priorFailures);
            reservedTcp=null;
            string proto=Modern?"联合 v2":Extended?"联合 v1":"旧版 UDP";
            string mapping=dial==null?"未启用":(measuredTcp?"实测":"推定")+"/"+(offered?.TcpAddress!=null?"实测":"推定");
            bond.Negotiation(remote,$"{proto} · 出口 本端 {localCount} / 对端 {offered?.Rows.Length??0} · TCP 映射 {mapping} · 漂移修正 {shifted} 组");
            EasyTierDiagnostics.Trace($"direct.joint timing={Modern} local_tcp_mapped={measuredTcp} shifted={shifted} remote_tcp_mapped={offered?.TcpAddress!=null} pair={GetHashCode():X8} extended={Extended} primary={primaryCount} predicted={endpoints.Count-primaryCount} tcp={dial!=null}");
        }
        catch
        {
            pendingUpnp = upnp;
            ReleasePendingUpnp();
            throw;
        }
        pendingSocket=null;
        Negotiated=true;
        stage = Phase.Active;
        CryptographicOperations.ZeroMemory(key!);key=null;
    }
    internal void Revoke()
    {
        if(stage != Phase.Active || !Current(other,false))return;
        // Deliver consent withdrawal over the existing game session.
        Send(6);
        Disable();
    }
    private void Disable()
    {
        stage = Phase.Revoked;Negotiated=false;
        _=bond.StopManagedDirect(remote).ContinueWith(t=>{_ = t.Exception;},
            TaskContinuationOptions.OnlyOnFaulted|TaskContinuationOptions.ExecuteSynchronously);
    }
    internal void Handle(ManagedDirectControl m,ulong sender)
    {
        if(stage == Phase.Active && m.Kind==6 && Current(sender,false) && Eq(g,m.Guest) && Eq(h,m.Host)
          && HasNoEndpoint(m) && Empty(m.Proof))
        { Disable();return; }
        if(!Current(sender) || stage > Phase.AwaitProof){Rejected++;return;}
        try
        {
            if(host && stage == Phase.Idle && m.Kind==1 && !Empty(m.Guest) && Empty(m.Host) &&
                HasNoEndpoint(m) && Empty(m.Proof))
            {
                deadline = Environment.TickCount64 + 14000;
                g=m.Guest;
                h=DirectExits.Hello(ExperimentalDirect && DirectExits.Capable(g),DirectExits.Modern(g));
                stage = Phase.Hello;Send(2);
                // Parallel gather: start Host STUN/UPnP discovery concurrently with Guest
                // to halve setup latency and eliminate 5-6s NAT port allocation drift.
                Gather();
                return;
            }
            if(host && stage == Phase.Hello && m.Kind==1 && Eq(g,m.Guest) && Empty(m.Host) && HasNoEndpoint(m) && Empty(m.Proof)) {Send(2);return;}
            if(!host && stage == Phase.Hello && m.Kind==2 && Eq(g,m.Guest) && !Empty(m.Host) && !Eq(g,m.Host)
                && HasNoEndpoint(m) && Empty(m.Proof))
            {
                h=m.Host;stage = Phase.GatherGuest;Gather();return;
            }
            if(!Eq(g,m.Guest)||!Eq(h,m.Host)){Rejected++;return;}
            if(m.Kind==7 && Extended && peerOffer==null &&
                (host && stage==Phase.Hello || !host && stage==Phase.AwaitHost)
                && Empty(m.Proof) && DirectExits.Decode(m.Public,Modern)!=null)
            {
                peerOffer=m.Public.ToArray(); peerOfferAt=Environment.TickCount64;
                return;
            }
            if(host && stage == Phase.Hello && m.Kind==3 && HasCandidates(m) && !Empty(m.Public) && Empty(m.Proof))
            {
                gPub=m.Public;guestPort=m.Port;guestAddress=m.Address;guestAlternate=m.AlternateAddress;guestAlternatePort=m.AlternatePort;guestV6=ParseV6(m);guestPortStep=m.PortStep;guestNatKind=(NatMappingKind)m.NatKind;guestLanAddress=m.LanAddress;guestLanPort=m.LanPort;
                if (hostGathered) CompleteHostOffer();
                else stage = Phase.GatherHost;
                return;
            }
            if(!host && stage == Phase.AwaitHost && m.Kind==4 && HasCandidates(m) && !Empty(m.Public))
            {
                hPub=m.Public;hostPort=m.Port;hostAddress=m.Address;hostAlternate=m.AlternateAddress;hostAlternatePort=m.AlternatePort;hostV6=ParseV6(m);hostPortStep=m.PortStep;hostNatKind=(NatMappingKind)m.NatKind;hostLanAddress=m.LanAddress;hostLanPort=m.LanPort;Derive(hPub);
                if(!Eq(Proof(true),m.Proof)){Rejected++;stage = Phase.Failed;ReleasePendingUpnp();pendingSocket?.Dispose();pendingSocket=null;return;}
                Send(5,proof:Proof(false));
                Activate(hostPort,hostAddress,hostAlternatePort,hostAlternate,hostV6,hostPortStep,hostNatKind,hostLanAddress,hostLanPort);return;
            }
            if(host && stage == Phase.AwaitProof && m.Kind==5 && HasNoEndpoint(m) && Eq(Proof(false),m.Proof))
            {
                Activate(guestPort,guestAddress,guestAlternatePort,guestAlternate,guestV6,guestPortStep,guestNatKind,guestLanAddress,guestLanPort);return;
            }
            Rejected++;
        }
        catch(Exception e) when(e is ArgumentException or CryptographicException or InvalidOperationException or System.Net.Sockets.SocketException)
        { Rejected++; stage = Phase.Failed; ReleasePendingUpnp(); pendingSocket?.Dispose();pendingSocket=null; } // keep the relay, do not print candidate details
    }
    private bool disposed;

    public void Dispose()
    {
        if(disposed) return;
        disposed = true;
        reservedTcp?.Dispose(); reservedTcp=null;
        Sts2LanConnect.Scripts.EasyTierDiagnostics.Trace($"direct.end pair={GetHashCode():X8} sent={Sent} candidates_sent={CandidatesSent} rejected={Rejected} negotiated={Negotiated} mapping_failed={MappingFailed} mapping_rejected={MappingRejected}");
        ReleasePendingUpnp();
        if(stage == Phase.Active) _=bond.StopManagedDirect(remote).ContinueWith(t=>{_ = t.Exception;},TaskContinuationOptions.OnlyOnFaulted);
        try { discoveryLife.Cancel(); } catch(ObjectDisposedException) {}
        var socketToDispose = pendingSocket; pendingSocket = null;
        if(discovery is {} task)
        {
            discovery=null;
            _=task.ContinueWith(t=>{
                _ = t.Exception;
                if (t.IsCompletedSuccessfully && t.Result.Upnp is { } leak)
                    _ = leak.DisposeAsync().AsTask().ContinueWith(d => { _ = d.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                socketToDispose?.Dispose();
                discoveryLife.Dispose();
            }, TaskContinuationOptions.ExecuteSynchronously);
        }
        else
        {
            socketToDispose?.Dispose();
            discoveryLife.Dispose();
        }
        ephemeral?.Dispose();ephemeral=null;
        if(key is not null)CryptographicOperations.ZeroMemory(key);
        key=null;stage = Phase.Failed;
    }
}
