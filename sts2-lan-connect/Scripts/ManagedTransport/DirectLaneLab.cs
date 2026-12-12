#if STS2_DIRECT_LAB
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
namespace ManagedProof;

// Explicitly compile-time lab-only. Caller provisions a trusted peer and
// candidate pair; no STUN/public socket, no real discovery or address sharing.
internal sealed class DirectLaneLab : IAsyncDisposable
{
    private readonly UdpClient _udp;
    private readonly DirectPath _proof;
    private readonly IPEndPoint _peer;
    private readonly CancellationTokenSource _life;
    private readonly Task _run;
    private readonly Channel<byte[]> _send=Channel.CreateBounded<byte[]>(16);
    private long _tx,_rx;
    internal bool Ready => !_run.IsCompleted && _proof.Ready(Environment.TickCount64);
    internal long Tx => Interlocked.Read(ref _tx);
    internal long Rx => Interlocked.Read(ref _rx);

    internal DirectLaneLab(int port,int remotePort,byte[] key,byte[] salt,bool host,
        Func<byte[],CancellationToken,Task<bool>> receive,CancellationToken parent,UdpClient? adopted=null)
    {
        _peer=new(IPAddress.Loopback,remotePort);
        _udp=adopted??new UdpClient(new IPEndPoint(IPAddress.Loopback,port));
        _proof=new DirectPath(_peer,key,salt,host);
        _life=CancellationTokenSource.CreateLinkedTokenSource(parent);
        _run=Run(receive);
    }
    internal bool TrySend(byte[] payload) => payload.Length<=1212 && Ready && _send.Writer.TryWrite(payload);
    private async Task Run(Func<byte[],CancellationToken,Task<bool>> receive)
    {
        var token=_life.Token;
        async Task Pump()
        {
            while(!token.IsCancellationRequested)
            {
                var datagram=await _udp.ReceiveAsync(token);
                var (reply,game)=_proof.Receive(datagram.Buffer,datagram.RemoteEndPoint,Environment.TickCount64);
                if(reply is not null)await _udp.SendAsync(reply,_peer,token);
                if(game is not null && await receive(game,token)) Interlocked.Increment(ref _rx);
            }
        }
        async Task Out()
        {
            while(!token.IsCancellationRequested)
            {
                long now=Environment.TickCount64;
                if(_proof.Probe(now) is {} probe)await _udp.SendAsync(probe,_peer,token);
                for(int i=0;i<16 && _send.Reader.TryRead(out var frame);i++)
                    if(_proof.Game(frame,Environment.TickCount64) is {} payload)
                    {
                        await _udp.SendAsync(payload,_peer,token);
                        Interlocked.Increment(ref _tx);
                    }
                await Task.Delay(5,token);
            }
        }
        var a=Pump();var b=Out();
        try { await await Task.WhenAny(a,b); }
        catch(OperationCanceledException) when(token.IsCancellationRequested){}
        catch(SocketException) {}  // fixture link failure never tears down the game
        finally
        {
            await _life.CancelAsync();
            try{await Task.WhenAll(a,b);}catch(OperationCanceledException) when(token.IsCancellationRequested){}
            catch(SocketException){}
        }
    }
    public async ValueTask DisposeAsync()
    {
        await _life.CancelAsync();
        try{await _run;}
        finally{_udp.Dispose(); _proof.Dispose(); _life.Dispose();}
    }
}
#endif
