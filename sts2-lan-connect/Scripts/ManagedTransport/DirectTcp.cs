using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Channels;
using Sts2LanConnect.Scripts;

namespace ManagedProof;

internal sealed class DirectChoice(DirectPreference preference=DirectPreference.Neutral)
{
    private long since;
    private bool tcp;
    internal bool Choose(long now,bool udpReady,PathQuality udp,bool tcpReady,PathQuality stream)
    {
        if (!tcpReady || !udpReady) { since=0; return tcp=tcpReady; }
        double diff=udp.Score(RoutingMode.Automatic,false)-stream.Score(RoutingMode.Automatic,false);
        // Prefer UDP at similar cost. Don't flap on a single heartbeat spike.
        int bias=preference switch { DirectPreference.Tcp=>6, DirectPreference.Udp=>-6, _=>0 };
        if (udp.Samples<3 || stream.Samples<3 || !(tcp ? diff<4-bias : diff>20-bias))
            since=0;
        else if(since==0) since=now;
        else if(now-since>=1500) { tcp=!tcp; since=0; }
        return tcp;
    }
}

internal sealed class DirectTcp : IAsyncDisposable
{
    internal sealed record Dial(Socket Socket,IPEndPoint Remote);
    internal static Socket? Reserve(bool shared=false)
    {
#if STS2_DIRECT_LAB
        return null;
#else
        Socket? socket=null;
        try
        {
            socket=new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp);
            if(shared)socket.SetSocketOption(SocketOptionLevel.Socket,SocketOptionName.ReuseAddress,true);
            socket.Bind(new IPEndPoint(IPAddress.Any,0));
            return socket;
        }
        catch(Exception) { socket?.Dispose(); return null; }
#endif
    }

    private static readonly SemaphoreSlim Opens=new(4,4);
    private readonly CancellationTokenSource stop;
    private readonly Task run;
    private readonly ManagedDirectPath proof;
    private readonly Channel<byte[]> frames=Channel.CreateBounded<byte[]>(32);
    private long rx,tx,rxBytes,txBytes;
    internal long Rx=>Interlocked.Read(ref rx);
    internal long Tx=>Interlocked.Read(ref tx);
    internal long RxBytes=>Interlocked.Read(ref rxBytes);
    internal long TxBytes=>Interlocked.Read(ref txBytes);
    internal bool Busy=>frames.Reader.Count>=16;
    internal volatile string State="建连中";
    internal bool Finished=>run.IsCompleted;
    internal bool Ready(long now)=>!Finished && proof.Ready(now) && !proof.Suspect(now);
    internal PathQuality Quality(long now)=>proof.Quality(now);
    internal bool Send(byte[] payload)
    {
        var now=Environment.TickCount64;
        return Ready(now) && proof.Game(payload,now) is {} packet && frames.Writer.TryWrite(packet);
    }

    internal DirectTcp(Dial dial,byte[] key,byte[] epoch,bool host,
        Func<byte[],CancellationToken,Task<bool>> receive,CancellationToken parent,int delayMs=0)
    {
        // Distinct epoch: UDP and TCP have independent counters.
        proof=new ManagedDirectPath([dial.Remote],key,SHA256.HashData([..epoch,.."spire-tcp-v1"u8]),host);
        stop=CancellationTokenSource.CreateLinkedTokenSource(parent);
        run=Task.Run(()=>Run(dial,receive,delayMs));
    }

    private async Task Run(Dial dial,Func<byte[],CancellationToken,Task<bool>> receive,int delayMs)
    {
        using var socket=dial.Socket;
        var token=stop.Token;
        string phase="open",reason="cancel";
        long started=Environment.TickCount64;
        try
        {
            // Simultaneous active open, exactly one pre-agreed peer, no listener.
            if (!socket.Connected)
            {
                using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(4500);
                if (!Opens.Wait(0)) { reason="busy"; return; }
                try
                {
                    await Task.Delay(Math.Clamp(delayMs,0,250),timeout.Token);
                    await socket.ConnectAsync(dial.Remote,timeout.Token).ConfigureAwait(false);
                }
                finally { Opens.Release(); }
            }
            socket.NoDelay=true;
            using var stream=new NetworkStream(socket);
            phase="verify"; State="验证中";
            async Task Read()
            {
                byte[] header=new byte[2];
                while(!token.IsCancellationRequested)
                {
                    await stream.ReadExactlyAsync(header,token);
                    int size=BinaryPrimitives.ReadUInt16BigEndian(header);
                    if(size is <26 or >1237) throw new InvalidDataException();
                    byte[] packet=new byte[size];
                    await stream.ReadExactlyAsync(packet,token);
                    var (reply,game)=proof.Receive(packet,dial.Remote,Environment.TickCount64);
                    if(proof.Rejected>4) throw new InvalidDataException();
                    Interlocked.Increment(ref rx);
                    Interlocked.Add(ref rxBytes,size+2);
                    if (reply!=null && !frames.Writer.TryWrite(reply)) throw new IOException();
                    if (game!=null) await receive(game,token);
                }
            }
            async Task Write()
            {
                await foreach(var packet in frames.Reader.ReadAllAsync(token))
                {
                    var wire=new byte[packet.Length+2];
                    BinaryPrimitives.WriteUInt16BigEndian(wire,(ushort)packet.Length);
                    packet.CopyTo(wire,2);
                    await stream.WriteAsync(wire,token);
                    Interlocked.Increment(ref tx);
                    Interlocked.Add(ref txBytes,wire.Length);
                }
            }
            async Task Beat()
            {
                long last=Environment.TickCount64;
                while(!token.IsCancellationRequested)
                {
                    long now=Environment.TickCount64;
                    if (proof.Ready(now))
                    {
                        last=now;
                        if (phase=="verify")
                        {
                            phase="active"; State="已验证";
                            EasyTierDiagnostics.Trace($"direct.tcp.ready ms={now-started}");
                        }
                    }
                    if(now-last>6000) throw new TimeoutException();
                    if(proof.Probe(now) is {} probe && !frames.Writer.TryWrite(probe)) throw new IOException();
                    await Task.Delay(proof.NextProbeDelayMs(now),token);
                }
            }
            Task[] loops=[Read(),Write(),Beat()];
            var first=await Task.WhenAny(loops);
            if(first.Exception?.GetBaseException() is {} fault) reason=fault.GetType().Name;
            await stop.CancelAsync();
            socket.Dispose();
            await Task.WhenAll(loops);
        }
        catch(Exception e) when(reason=="cancel")
        {
            reason=e is SocketException se?se.SocketErrorCode.ToString():e.GetType().Name;
        }
        catch(Exception) { /* Preserve the first stream failure across cancellation. */ }
        finally { State=phase=="active"?"已结束":"未连通"; EasyTierDiagnostics.Trace($"direct.tcp.end phase={phase} reason={reason} ms={Environment.TickCount64-started} rx={Rx} tx={Tx} {proof.Summary}"); }
    }
    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        await run;
        proof.Dispose();
        stop.Dispose();
    }
}
