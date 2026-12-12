#if STS2_DIRECT_LAB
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

// Development build only. The candidate is IPv4 loopback and is represented
// solely by a bounded port. No address book, public address discovery or listener.
internal sealed class DirectControlLab : INetMessage
{
    internal byte Kind;
    internal byte[] Guest=new byte[16], Host=new byte[16], Public=new byte[64], Proof=new byte[32];
    internal ushort Port;
    public bool ShouldBroadcast=>false;
    public bool ShouldBuffer=>false;
    public NetTransferMode Mode=>NetTransferMode.Reliable;
    public LogLevel LogLevel=>LogLevel.Debug;
    public void Serialize(PacketWriter w)
    {
        w.WriteByte(Kind,8);
        w.WriteULong(Port,16);
        foreach(var a in new[]{Guest,Host,Public,Proof})
            foreach(byte b in a)w.WriteByte(b,8);
    }
    public void Deserialize(PacketReader r)
    {
        Kind=r.ReadByte(8);
        Port=(ushort)r.ReadULong(16);
        foreach(var a in new[]{Guest,Host,Public,Proof})
            for(int i=0;i<a.Length;i++)a[i]=r.ReadByte(8);
    }
}

// The existing game session supplies the sender identity. This verifies
// the exact live test seat, not a Steam identity or a new trust root.
internal sealed class DirectRendezvousLab : IDisposable
{
    private readonly INetGameService service;
    private readonly BondTransport bond;
    private readonly ulong local,other;
    private readonly uint remote;
    private readonly int localPort;
    private readonly int discoveryPort;
    private ushort advertised;
    private UdpClient? pendingSocket;
    private Task<StunMappingLab.Result>? discovery;
    private readonly CancellationTokenSource discoveryLife=new();
    internal bool MappingFailed {get;private set;}
    internal int MappingRejected {get;private set;}
    internal int MappedPort=>advertised;
    private readonly bool host,enabled;
    private readonly long deadline=Environment.TickCount64+10000;
    private readonly MessageHandlerDelegate<DirectControlLab> handler;
    private ECDiffieHellman? ephemeral;
    private byte[] g=new byte[16],h=new byte[16],gPub=new byte[64],hPub=new byte[64];
    private byte[]? key,salt;
    private ushort guestPort, hostPort;
    private int stage;
    internal int CandidatesSent {get;private set;}
    internal int Rejected {get;private set;}
    internal bool Negotiated {get;private set;}
    internal int Sent {get;private set;}

    public DirectRendezvousLab(INetGameService service,BondTransport bond,ulong other,uint remote,
        int localPort,int discoveryPort,bool enable)
    {
        if(!service.IsConnected || other==0 || other==service.NetId ||
           localPort is <1024 or >65535 || discoveryPort is <1024 or >65535)
            throw new ArgumentException("Current fixture endpoints and session required");
        this.service=service; this.bond=bond;this.other=other;this.remote=remote;
        this.localPort=localPort;this.discoveryPort=discoveryPort;local=service.NetId;
        host=service is NetHostGameService;enabled=enable;
        if(!host && (service is not NetClientGameService client || client.HostNetId!=other))
            throw new ArgumentException("Rendezvous must target the current host");
        handler=Handle;
        service.RegisterMessageHandler(handler);
    }
    private bool Current(ulong sender,bool checkDeadline=true)=>service.IsConnected && service.NetId==local && sender==other &&
        (!checkDeadline || Environment.TickCount64<=deadline) && (service is not NetHostGameService server ||
        server.ConnectedPeers.Any(p=>p.peerId==other));
    private static bool Empty(byte[] bytes)=>bytes.All(x=>x==0);
    private static bool Eq(ReadOnlySpan<byte>a,ReadOnlySpan<byte>b)=>CryptographicOperations.FixedTimeEquals(a,b);
    private static bool HasNoEndpoint(DirectControlLab m)=>m.Port==0 && Empty(m.Public);
    private void Send(byte type,ushort port=0,byte[]? pub=null,byte[]? proof=null)
    {
        var message=new DirectControlLab {Kind=type,Port=port,Guest=g,Host=h,
            Public=pub??new byte[64],Proof=proof??new byte[32]};
        if(service is NetHostGameService actual)actual.SendMessage(message,other);
        else service.SendMessage(message);
        Sent++;
        if(port!=0)CandidatesSent++;
    }
    internal void Begin()
    {
        if(!enabled || host || stage!=0 || !Current(other))return;
        g=RandomNumberGenerator.GetBytes(16);
        stage=1;
        Send(1);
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
        Span<byte> binding=stackalloc byte[20];
        BinaryPrimitives.WriteUInt64BigEndian(binding,host?local:other);
        BinaryPrimitives.WriteUInt64BigEndian(binding[8..],host?other:local);
        BinaryPrimitives.WriteUInt16BigEndian(binding[16..],guestPort);
        BinaryPrimitives.WriteUInt16BigEndian(binding[18..],hostPort);
        try
        {
            salt=SHA256.HashData([..g,..h,..gPub,..hPub,..binding]);
            key=HKDF.DeriveKey(HashAlgorithmName.SHA256,secret,32,salt,Encoding.ASCII.GetBytes("sts2-direct-lab/rendezvous-v1"));
        }
        finally{CryptographicOperations.ZeroMemory(secret);ephemeral.Dispose();ephemeral=null;}
    }
    private byte[] Proof(bool isHost)=>HMACSHA256.HashData(key!,
        Encoding.ASCII.GetBytes(isHost?"confirm-host-v1":"confirm-guest-v1"));
    private void Gather()
    {
        pendingSocket=new UdpClient(new IPEndPoint(IPAddress.Loopback,localPort));
        discovery=StunMappingLab.Discover(pendingSocket,new IPEndPoint(IPAddress.Loopback,discoveryPort),discoveryLife.Token);
    }
    internal void Tick()
    {
        if(discovery is not {IsCompleted:true} finished)return;
        discovery=null;
        if(!finished.IsCompletedSuccessfully || finished.Result.Candidate is null)
        {
            _=finished.Exception;
            if(finished.IsCompletedSuccessfully)MappingRejected=finished.Result.Rejected;
            MappingFailed=true;stage=5;
            pendingSocket?.Dispose();pendingSocket=null;return;
        }
        MappingRejected=finished.Result.Rejected;
        advertised=(ushort)finished.Result.Candidate.Port;
        try
        {
            if(!host && stage==7 && Current(other))
            {
                gPub=NewPub();guestPort=advertised;
                stage=2;Send(3,advertised,gPub);
            }
            else if(host && stage==8 && Current(other))
            {
                hPub=NewPub();hostPort=advertised;
                Derive(gPub);
                stage=3;Send(4,advertised,hPub,Proof(true));
            }
        }
        catch(Exception e) when(e is ArgumentException or InvalidOperationException or CryptographicException)
        { Rejected++;stage=5;pendingSocket?.Dispose();pendingSocket=null; }
    }
    private void Activate(int peerPort)
    {
        if(pendingSocket is null)throw new InvalidOperationException("Mapped socket unavailable");
        bond.StartAuthorizedDirectLab(remote,localPort,peerPort,key!,salt!,pendingSocket);
        pendingSocket=null;
        Negotiated=true;
        stage=4;
        CryptographicOperations.ZeroMemory(key!);key=null;
    }
    internal void Revoke()
    {
        if(stage!=4 || !Current(other,false))return;
        // Deliver consent withdrawal over the existing game session.
        Send(6);
        Disable();
    }
    private void Disable()
    {
        stage=6;Negotiated=false;
        _=bond.StopAuthorizedDirectLab().ContinueWith(t=>{_ = t.Exception;},
            TaskContinuationOptions.OnlyOnFaulted|TaskContinuationOptions.ExecuteSynchronously);
    }
    private void Handle(DirectControlLab m,ulong sender)
    {
        if(enabled && stage==4 && m.Kind==6 && Current(sender,false) && Eq(g,m.Guest) && Eq(h,m.Host)
          && HasNoEndpoint(m) && Empty(m.Proof))
        { Disable();return; }
        if(!enabled || !Current(sender) || stage is >3){Rejected++;return;}
        try
        {
            if(host && stage==0 && m.Kind==1 && !Empty(m.Guest) && Empty(m.Host) &&
                HasNoEndpoint(m) && Empty(m.Proof))
            {
                g=m.Guest;
                h=RandomNumberGenerator.GetBytes(16);
                stage=1;Send(2);return;
            }
            if(!host && stage==1 && m.Kind==2 && Eq(g,m.Guest) && !Empty(m.Host) && !Eq(g,m.Host)
                && HasNoEndpoint(m) && Empty(m.Proof))
            {
                h=m.Host;stage=7;Gather();return;
            }
            if(!Eq(g,m.Guest)||!Eq(h,m.Host)){Rejected++;return;}
            if(host && stage==1 && m.Kind==3 && m.Port>=1024 && !Empty(m.Public) && Empty(m.Proof))
            {
                gPub=m.Public;guestPort=m.Port;stage=8;Gather();return;
            }
            if(!host && stage==2 && m.Kind==4 && m.Port>=1024 && !Empty(m.Public))
            {
                hPub=m.Public;hostPort=m.Port;Derive(hPub);
                if(!Eq(Proof(true),m.Proof)){Rejected++;stage=5;return;}
                Send(5,proof:Proof(false));
                Activate(hostPort);return;
            }
            if(host && stage==3 && m.Kind==5 && HasNoEndpoint(m) && Eq(Proof(false),m.Proof))
            {
                Activate(guestPort);return;
            }
            Rejected++;
        }
        catch(Exception e) when(e is ArgumentException or CryptographicException or InvalidOperationException or System.Net.Sockets.SocketException)
        { Rejected++; stage=5; } // keep the relay, do not print candidate details
    }
    public void Dispose()
    {
        service.UnregisterMessageHandler(handler);
        discoveryLife.Cancel();
        pendingSocket?.Dispose();pendingSocket=null;
        if(discovery is {} task) _=task.ContinueWith(t=>{_ = t.Exception;},TaskContinuationOptions.OnlyOnFaulted);
        discoveryLife.Dispose();
        ephemeral?.Dispose();ephemeral=null;
        if(key is not null)CryptographicOperations.ZeroMemory(key);
        key=null;stage=5;
    }
}
#endif
