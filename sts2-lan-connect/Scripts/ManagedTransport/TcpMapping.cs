using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Sts2LanConnect.Scripts;

namespace ManagedProof;

// TCP STUN and peer connections have different remote tuples but must use
// the SAME source port. A UDP response is never considered a TCP observation.
internal static class TcpMapping
{
    private static readonly SemaphoreSlim Queries=new(3,3);
    private static readonly SemaphoreSlim Lookup=new(1,1);
    private static long expires;
    private static IPEndPoint[] cached=[];
    private static int cursor;

    private static async Task<IPEndPoint?> Server(CancellationToken token)
    {
        await Lookup.WaitAsync(token);
        try
        {
            if(Environment.TickCount64>=expires)
            {
                var list=new List<IPEndPoint>();
                var entries=await RelayDiscovery.Query("stun-tcp.easytier.cn",16,token);
                foreach(var entry in entries.Take(4).SelectMany(e=>e.Split([',',' ','\n','\r',';'],StringSplitOptions.RemoveEmptyEntries)).Take(6))
                {
                    if(!Uri.TryCreate(entry.Contains("://")?entry:"tcp://"+entry,UriKind.Absolute,out var uri) ||
                        uri.Scheme is not ("tcp" or "stun") || uri.UserInfo.Length>0 ||
                        uri.Query.Length>0 || uri.Fragment.Length>0 || uri.AbsolutePath is not ("" or "/"))continue;
                    int port=uri.Port<0?3478:uri.Port;
                    if(port<1024 && port!=443)continue;
                    try
                    {
                        var addresses=await Dns.GetHostAddressesAsync(uri.IdnHost,AddressFamily.InterNetwork,token);
                        if(addresses.FirstOrDefault(RelayDiscovery.PublicV4) is {} address)
                            list.Add(new(address,port));
                    }
                    catch(SocketException) { }
                    if(list.Count>=2)break;
                }
                cached=list.Distinct().ToArray();
                expires=Environment.TickCount64+(cached.Length==0?30000:300000);
            }
            return cached.Length==0 ? null : cached[(int)((uint)cursor++%(uint)cached.Length)];
        }
        finally { Lookup.Release(); }
    }

#if STS2_DIRECT_LAB
    internal static Task<IPEndPoint?> Discover(int port, CancellationToken lifetime) =>
        Task.FromResult<IPEndPoint?>(null);
#else
    internal static async Task<IPEndPoint?> Discover(int port,CancellationToken lifetime)
    {
        if(!Queries.Wait(0))
        {
            EasyTierDiagnostics.Trace("direct.tcp.skipped reason=busy");
            return null;
        }
        string status="no_server";
        long at=Environment.TickCount64;
        try
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            timeout.CancelAfter(1600);
            var token=timeout.Token;
            var server=await Server(token);
            if(server==null)return null;
            var answer=await Exchange(port,server,token);
            status=answer is null?"invalid":answer.Port==port?"preserved":"translated";
            return answer;
        }
        catch(OperationCanceledException) { status=lifetime.IsCancellationRequested?"cancelled":"timeout";return null; }
        catch(Exception e) { status=e is SocketException se?se.SocketErrorCode.ToString():e.GetType().Name;return null; }
        finally
        {
            Queries.Release();
            EasyTierDiagnostics.Trace($"direct.tcp.discovery result={status} elapsed_ms={Environment.TickCount64-at}");
        }
    }
#endif

    internal static async Task<IPEndPoint?> Exchange(int port,IPEndPoint server,CancellationToken ct)
    {
        using var socket=new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp);
        socket.SetSocketOption(SocketOptionLevel.Socket,SocketOptionName.ReuseAddress,true);
        socket.Bind(new IPEndPoint(IPAddress.Any,port));
        await socket.ConnectAsync(server,ct);
        if(socket.LocalEndPoint is not IPEndPoint local || local.Port!=port)return null;
        using var stream=new NetworkStream(socket);
        byte[] request=new byte[20];
        request[1]=1;
        BinaryPrimitives.WriteUInt32BigEndian(request.AsSpan(4),0x2112A442);
        RandomNumberGenerator.Fill(request.AsSpan(8));
        await stream.WriteAsync(request,ct);
        var packet=new byte[512];
        await stream.ReadExactlyAsync(packet.AsMemory(0,20),ct);
        int length=BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(2));
        if(length is <12 or >492 || length%4!=0)return null;
        await stream.ReadExactlyAsync(packet.AsMemory(20,length),ct);
        var candidate=ManagedStun.Decode(packet.AsSpan(0,20+length),request.AsSpan(8));
        return candidate?.AddressFamily==AddressFamily.InterNetwork ? candidate : null;
    }
}
