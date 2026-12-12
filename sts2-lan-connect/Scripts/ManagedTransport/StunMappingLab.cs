#if STS2_DIRECT_LAB
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
namespace ManagedProof;

// RFC 8489 framing, limited to IPv4 loopback and an owned test server.
internal static class StunMappingLab
{
    private const uint Cookie=0x2112a442;
    internal record Result(IPEndPoint? Candidate,int Rejected);
    internal static async Task<Result> Discover(UdpClient udp,IPEndPoint server,CancellationToken life)
    {
        if(!IPAddress.Loopback.Equals(server.Address) || server.Port<1024 ||
           udp.Client.LocalEndPoint is not IPEndPoint local || !IPAddress.Loopback.Equals(local.Address))
            throw new ArgumentException("Only fixture endpoints are allowed");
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
                await udp.SendAsync(request,server,deadline.Token);
                for(int i=0;i<16;i++)
                {
                    var datagram=await udp.ReceiveAsync(deadline.Token);
                    var ep=server.Equals(datagram.RemoteEndPoint)?Decode(datagram.Buffer,request.AsSpan(8)):null;
                    if(ep is not null)return new(ep,rejected);
                    rejected++;
                }
            }
            catch(OperationCanceledException) when(!life.IsCancellationRequested){}
        }
        return new(null,rejected);
    }
    private static IPEndPoint? Decode(ReadOnlySpan<byte> data,ReadOnlySpan<byte> id)
    {
        if(data.Length is <20 or >512 || data[0]!=1 || data[1]!=1 ||
           BinaryPrimitives.ReadUInt32BigEndian(data[4..])!=Cookie ||
           !CryptographicOperations.FixedTimeEquals(data.Slice(8,12),id) ||
           BinaryPrimitives.ReadUInt16BigEndian(data[2..])!=data.Length-20 || (data.Length&3)!=0)return null;
        IPEndPoint? candidate=null;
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
                    if(candidate is not null || len!=8 || attr[4]!=0 || attr[5]!=1)return null;
                    int port=BinaryPrimitives.ReadUInt16BigEndian(attr[6..])^(int)(Cookie>>16);
                    uint addr=BinaryPrimitives.ReadUInt32BigEndian(attr[8..])^Cookie;
                    if(addr!=0x7f000001 || port<1024)return null;
                    candidate=new IPEndPoint(IPAddress.Loopback,port);
                }
                else if(type<0x8000)return null;
                attr=attr[(4+padded)..];
            }
            return candidate;
        }
        return null;
    }
}
#endif
