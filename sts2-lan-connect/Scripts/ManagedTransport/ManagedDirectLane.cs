using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
namespace ManagedProof;

internal sealed class ManagedDirectLane : IAsyncDisposable
{
    private readonly UdpClient _udp;
    private readonly ManagedDirectPath _proof;
    private readonly IPEndPoint[] _peers;
    private long _txBytes,_rxBytes;
    internal PathQuality Quality(long now) => _proof.Quality(now);
    internal long Rtt=>_proof.Rtt(Environment.TickCount64);
    internal long TxBytes=>Interlocked.Read(ref _txBytes);
    internal long RxBytes=>Interlocked.Read(ref _rxBytes);
    internal int Paths=>_peers.Length;
    internal bool UsesIPv6=>_proof.Selected(Environment.TickCount64)?.AddressFamily==AddressFamily.InterNetworkV6;
    private readonly CancellationTokenSource _life;
    private readonly Task _run;
    private readonly Channel<byte[]> _send = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(16)
        { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private long _tx,_rx;
#if STS2_DIRECT_LAB
    private long _iterations;
    internal long Iterations => Interlocked.Read(ref _iterations);
#endif
    internal bool Ready => !_run.IsCompleted && _proof.Ready(Environment.TickCount64);
    internal bool Finished => _run.IsCompleted;
    internal long Tx => Interlocked.Read(ref _tx);
    internal long Rx => Interlocked.Read(ref _rx);

    internal ManagedDirectLane(IPEndPoint[] endpoints,byte[] key,byte[] salt,bool host,
        Func<byte[],CancellationToken,Task<bool>> receive,CancellationToken parent,UdpClient adopted)
    {
        _peers=endpoints;
        _udp=adopted;
        _life=CancellationTokenSource.CreateLinkedTokenSource(parent);
        try { _proof=new ManagedDirectPath(_peers,key,salt,host); }
        catch { _life.Dispose(); throw; }
        _run=Run(receive);
    }
    internal bool Busy => _send.Reader.Count >= 8;
    internal bool TrySend(byte[] payload) => payload.Length<=1212 && Ready && _send.Writer.TryWrite(payload);
    private async Task TryProbe(byte[] probe,IPEndPoint endpoint,CancellationToken ct)
    {
        try { await _udp.SendAsync(probe,ManagedStun.OnSocket(_udp,endpoint),ct); }
        catch(SocketException) {} // One inaccessible family must not cancel the other.
    }
    private async Task Run(Func<byte[],CancellationToken,Task<bool>> receive)
    {
        var token=_life.Token;
        async Task Pump()
        {
            while(!token.IsCancellationRequested)
            {
                UdpReceiveResult datagram;
                try { datagram = await _udp.ReceiveAsync(token); }
                catch (SocketException e) when (e.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionRefused
                    or SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.MessageSize
                    or SocketError.WouldBlock or SocketError.TryAgain or SocketError.Interrupted or SocketError.NoBufferSpaceAvailable)
                {
                    // A delayed ICMP error may belong to a different candidate.
                    await Task.Delay(10, token);
                    continue;
                }
                var (reply,game)=_proof.Receive(datagram.Buffer,ManagedStun.Normalize(datagram.RemoteEndPoint),Environment.TickCount64);
                if(reply is not null)
                {
                    try { await _udp.SendAsync(reply,datagram.RemoteEndPoint,token); }
                    catch(SocketException) {}
                }
                if(game is not null && await receive(game,token)) {Interlocked.Increment(ref _rx);Interlocked.Add(ref _rxBytes,game.Length);}
            }
        }
        async Task Out()
        {
            long lastVerified = Environment.TickCount64;
            // Keep exactly one outstanding channel read and one probe deadline.
            // Neither a busy writer nor an idle connection can starve the other.
            Task<bool>? readable = null;
            Task deadline = Task.CompletedTask;
            while(!token.IsCancellationRequested)
            {
#if STS2_DIRECT_LAB
                Interlocked.Increment(ref _iterations);
#endif
                if (deadline.IsCompleted)
                {
                    long now = Environment.TickCount64;
                    if (_proof.Ready(now)) lastVerified = now;
                    if (now - lastVerified > 8000) return;
                    deadline = Task.Delay(251, token);
                    if (_proof.Probe(now) is { } probe)
                    {
                        var selected = _proof.Selected(now);
                        if (selected is not null) await TryProbe(probe, selected, token);
                        else foreach (var candidate in _peers) await TryProbe(probe, candidate, token);
                    }
                }
                readable ??= _send.Reader.WaitToReadAsync(token).AsTask();
                if (!readable.IsCompleted) await Task.WhenAny(readable, deadline);
                if (!readable.IsCompleted) continue;
                if (!await readable) return;
                readable = null;
                for (int i = 0; i < 16 && _send.Reader.TryRead(out var frame); i++)
                {
                    long now = Environment.TickCount64;
                    if (_proof.Selected(now) is not { } target || _proof.Game(frame, now) is not { } payload) continue;
                    try
                    {
                        await _udp.SendAsync(payload, ManagedStun.OnSocket(_udp, target), token);
                        Interlocked.Increment(ref _tx);
                        Interlocked.Add(ref _txBytes, frame.Length);
                    }
                    catch (SocketException) {}
                }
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
