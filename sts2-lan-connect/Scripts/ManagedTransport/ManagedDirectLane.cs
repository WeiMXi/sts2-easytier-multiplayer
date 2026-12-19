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
    private const int QueueCapacity = 64;
    private const int BusyThreshold = QueueCapacity / 2;
    private const long DestroyTimeoutMs = 25_000;
    private const int SpeculativeBatchSize = 3;
    private readonly int _initialDelayMs;
    private readonly int _primaryCount;
    private readonly ManagedUpnp.Lease? _upnpLease;
    private int _speculativeCursor;
    private readonly CancellationTokenSource _life;
    private readonly Task _run;
    private readonly Channel<byte[]> _send = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(QueueCapacity)
        { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private long _tx,_rx;
#if STS2_DIRECT_LAB
    private long _iterations;
    internal long Iterations => Interlocked.Read(ref _iterations);
#endif
    internal bool Ready => !_run.IsCompleted && _proof.Ready(Environment.TickCount64);
    internal bool Suspect => !_run.IsCompleted && _proof.Suspect(Environment.TickCount64);
    internal bool Finished => _run.IsCompleted;
    internal long Tx => Interlocked.Read(ref _tx);
    internal long Rx => Interlocked.Read(ref _rx);

    internal ManagedDirectLane(IPEndPoint[] endpoints,byte[] key,byte[] salt,bool host,
        Func<byte[],CancellationToken,Task<bool>> receive,CancellationToken parent,UdpClient adopted,
        int initialDelayMs=0,int primaryCandidates=0,bool allowPrivateV4=false,ManagedUpnp.Lease? upnpLease=null)
    {
        _peers=endpoints;
        _udp=adopted;
        _initialDelayMs=Math.Clamp(initialDelayMs,0,250);
        _primaryCount=primaryCandidates > 0 ? Math.Min(primaryCandidates, endpoints.Length) : endpoints.Length;
        _upnpLease=upnpLease;
        ManagedStun.ConfigureSocket(_udp.Client);
        _life=CancellationTokenSource.CreateLinkedTokenSource(parent);
        try { _proof=new ManagedDirectPath(_peers,key,salt,host,allowPrivateV4); }
        catch { _life.Dispose(); throw; }
        _run=Run(receive);
    }
    internal bool Busy => _send.Reader.Count >= BusyThreshold;
    internal bool TrySend(byte[] payload, bool isExtra = false) =>
        payload.Length<=1212 && Ready && (!isExtra || !Busy) && _send.Writer.TryWrite(payload);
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
            if (_initialDelayMs > 0) await Task.Delay(_initialDelayMs, token);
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
                    if (now - lastVerified > DestroyTimeoutMs) return;
                    if (_proof.Probe(now) is { } probe)
                    {
                        var selected = _proof.Selected(now);
                        if (selected is not null) await TryProbe(probe, selected, token);
                        else
                        {
                            for (int i = 0; i < _primaryCount; i++)
                                await TryProbe(probe, _peers[i], token);
                            int speculative = _peers.Length - _primaryCount;
                            if (speculative > 0)
                            {
                                int count = Math.Min(SpeculativeBatchSize, speculative);
                                for (int k = 0; k < count; k++)
                                {
                                    int idx = _primaryCount + ((_speculativeCursor + k) % speculative);
                                    await TryProbe(probe, _peers[idx], token);
                                }
                                _speculativeCursor = (_speculativeCursor + count) % speculative;
                            }
                        }
                    }
                    deadline = Task.Delay(_proof.NextProbeDelayMs(now), token);
                }
                readable ??= _send.Reader.WaitToReadAsync(token).AsTask();
                if (!readable.IsCompleted) await Task.WhenAny(readable, deadline);
                if (!readable.IsCompleted) continue;
                if (!await readable) return;
                readable = null;
                for (int i = 0; i < 32 && _send.Reader.TryRead(out var frame); i++)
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
        finally
        {
            _udp.Dispose();
            _proof.Dispose();
            _life.Dispose();
            if (_upnpLease is not null) await _upnpLease.DisposeAsync();
        }
    }
}
