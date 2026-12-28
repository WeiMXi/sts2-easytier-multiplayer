using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
namespace ManagedProof;

internal sealed class ManagedDirectLane : IAsyncDisposable
{
    internal readonly record struct PunchPlan(int AuxSocketCount, int SprayTargetCount);

    internal static PunchPlan PlanPunch(NatMappingKind local, NatMappingKind peer, bool hasPublicV4)
    {
        if (!hasPublicV4) return new(0, 0);
        static bool IsSym(NatMappingKind k) => k is NatMappingKind.SymmetricLinear or NatMappingKind.SymmetricRandom or NatMappingKind.MultiExit;
        bool localSym = IsSym(local);
        bool peerSym = IsSym(peer);
        if (local == NatMappingKind.Cone && peer == NatMappingKind.Cone)
            return new(0, 0);
        if (local == NatMappingKind.SymmetricLinear && peer == NatMappingKind.SymmetricLinear)
            return new(24, 160);
        if (localSym && peer == NatMappingKind.Cone)
            return new(48, 0);
        if (local == NatMappingKind.Cone && peerSym)
            return new(0, peer == NatMappingKind.SymmetricLinear ? 160 : 384);
        if (localSym && peerSym)
            return new(64, 384);
        if (localSym) // peer Unknown
            return new(32, 96);
        if (peerSym) // local Unknown
            return new(32, peer == NatMappingKind.SymmetricLinear ? 160 : 384);
        // Both Unknown (e.g., single STUN response or test harness without NAT classification):
        // stay single-socket, apply light comb/drift spray on primary socket.
        return new(0, 64);
    }

    private readonly UdpClient _udp;
    private readonly object _winnerGate = new();
    private UdpClient? _wonSocket;
    private Task? _disposeTask;
    private readonly ManagedDirectPath _proof;
    private readonly IPEndPoint[] _peers;
    private readonly IPEndPoint[] _sprayTargets;
    private readonly PunchPlan _plan;
    private readonly RoomProbeBudget _roomBudget;
    private readonly int _divisor;
    private int limitedProbes;
    private bool OptionalProbe()
    {
        if (_roomBudget.Take(Environment.TickCount64)) return true;
        Interlocked.Increment(ref limitedProbes);
        return false;
    }
    private long _txBytes,_rxBytes;
    private readonly DirectTcp? tcp;
    private readonly DirectChoice choice;
    private readonly int learningKey;
    private readonly DirectPreference preference;
    private bool learned, candidateTcp;
    private long healthySince;
    // Sampled from the game thread. No per-packet storage or seat identifiers.
    internal void ObserveSuccess(long now)
    {
        if(learned)return;
        if(!Ready || Suspect) { healthySince=0; return; }
        bool stream=UsingTcp(now);
        var q=stream?tcp!.Quality(now):_proof.Quality(now);
        if(q.Samples<4 || q.Degraded)
        {
            healthySince=0;
            return;
        }
        if(healthySince==0 || candidateTcp!=stream)
        {
            healthySince=now;
            candidateTcp=stream;
            return;
        }
        if(now-healthySince<3000)return;
        learned=true;
        if (tcp is not null) DirectLearning.Local.Record(learningKey,DateTimeOffset.UtcNow.ToUnixTimeSeconds(),stream);
        Sts2LanConnect.Scripts.EasyTierDiagnostics.Trace($"direct.stable proto={(stream?"tcp":"udp")} samples={q.Samples} rtt_ms={(int)q.Rtt} prior={preference}");
    }

    internal string NegotiationDetail()
    {
        long now=Environment.TickCount64;
        string udp=_run.IsCompleted?"已结束":_proof.Ready(now)?_proof.Quality(now).Describe():"验证中";
        string stream=tcp==null?"未协商":tcp.Ready(now)?tcp.Quality(now).Describe():tcp.State;
        string hint=preference switch {DirectPreference.Tcp=>"TCP",DirectPreference.Udp=>"UDP",_=>"暂无偏好"};
        string selected=!Ready || Suspect?"待验证":Volatile.Read(ref selectedTcp)?"TCP":"UDP";
        return $"UDP {udp} · TCP {stream}\n直连候选 {selected} · 历史 {hint} · 探测预算 1/{_divisor} · 限流 {Volatile.Read(ref limitedProbes)} 次";
    }
    private bool selectedTcp;
    internal bool UsingTcp(long now)
    {
        if (tcp is null || tcp.Finished && !Volatile.Read(ref selectedTcp)) return false;
        lock(choice)
        {
            bool selected=choice.Choose(now,!_run.IsCompleted && _proof.Ready(now) && !_proof.Suspect(now),
                _proof.Quality(now),tcp.Ready(now),tcp.Quality(now));
            if(selected!=selectedTcp)
            {
                selectedTcp=selected;
                Sts2LanConnect.Scripts.EasyTierDiagnostics.Trace($"direct.transport direct_link={GetHashCode():X8} tcp={selected} udp_samples={_proof.Quality(now).Samples} tcp_samples={tcp.Quality(now).Samples}");
            }
            return selected;
        }
    }
    internal PathQuality Quality(long now) => UsingTcp(now)?tcp!.Quality(now):_proof.Quality(now);
    internal long Rtt=>UsingTcp(Environment.TickCount64)?(long)tcp!.Quality(Environment.TickCount64).Rtt:_proof.Rtt(Environment.TickCount64);
    internal long TxBytes=>Interlocked.Read(ref _txBytes)+(tcp?.TxBytes??0);
    internal long RxBytes=>Interlocked.Read(ref _rxBytes)+(tcp?.RxBytes??0);
    internal int Paths=>_peers.Length + _sprayTargets.Length;
    internal bool UsesIPv6=>_proof.Selected(Environment.TickCount64)?.AddressFamily==AddressFamily.InterNetworkV6;
    private const int QueueCapacity = 64;
    private const int BusyThreshold = QueueCapacity / 2;
    private const long DestroyTimeoutMs = 25_000;
    internal const long BirthdayWindowMs = 10_000;
    // Preserve the initial simultaneous burst and the full discovery window.
    internal static int AuxiliaryDelayMs(long elapsedMs) =>
        elapsedMs < 1500 ? 60 : elapsedMs < 4500 ? 180 : 360;
    private const int SpeculativeBatchSize = 3;
    private const int SprayBatchSize = 10;
    private const int MaxReverseProbeEndpoints = 4;
    private const long ReverseProbeCooldownMs = 250;
    private readonly object _reverseGate = new();
    private readonly (IPEndPoint? Endpoint, long LastAt)[] _reverseProbes = new (IPEndPoint?, long)[MaxReverseProbeEndpoints];
    private int _reverseCursor;
    private readonly int _initialDelayMs;
    private readonly int _primaryCount;
    private readonly ManagedUpnp.Lease? _upnpLease;
    private int _speculativeCursor;
    private int _sprayCursor;
    private readonly CancellationTokenSource _life;
    private readonly CancellationTokenSource _punchLife;
    private readonly Task _run;
    private readonly Channel<byte[]> _send = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(QueueCapacity)
        { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private long _tx,_rx;
#if STS2_DIRECT_LAB
    private long _iterations;
    internal long Iterations => Interlocked.Read(ref _iterations);
#endif
    internal bool Ready => !_run.IsCompleted && _proof.Ready(Environment.TickCount64) || tcp?.Ready(Environment.TickCount64)==true;
    internal bool Suspect => tcp?.Ready(Environment.TickCount64)!=true && !_run.IsCompleted && _proof.Suspect(Environment.TickCount64);
    private static readonly SemaphoreSlim BurstSlots=new(4,4);
    private readonly Func<bool>? _quiet;
    private int answered, quietTicks;
    internal string ProbeState => $"direct_link={GetHashCode():X8} direct_probe_ok={Volatile.Read(ref probeOk)} direct_divisor={_divisor}";
    internal bool Answered => Volatile.Read(ref answered)!=0;
    internal bool Finished => _run.IsCompleted && (tcp?.Finished??true);
    internal long Tx => Interlocked.Read(ref _tx)+(tcp?.Tx??0);
    internal long Rx => Interlocked.Read(ref _rx)+(tcp?.Rx??0);

    internal ManagedDirectLane(IPEndPoint[] endpoints,byte[] key,byte[] salt,bool host,
        Func<byte[],CancellationToken,Task<bool>> receive,CancellationToken parent,UdpClient adopted,
        int initialDelayMs=0,int primaryCandidates=0,bool allowPrivateV4=false,ManagedUpnp.Lease? upnpLease=null,
        NatMappingKind localNat=NatMappingKind.Unknown,NatMappingKind peerNat=NatMappingKind.Unknown,sbyte peerPortStep=0,
        int? auxSocketOverride=null,RoomProbeBudget? roomBudget=null,int priorFailures=0,int divisor=0,Func<bool>? quiet=null,DirectTcp.Dial? dial=null)
    {
        _peers=endpoints;
        _udp=adopted;
        _initialDelayMs=Math.Clamp(initialDelayMs,0,250);
        _primaryCount=primaryCandidates > 0 ? Math.Min(primaryCandidates, endpoints.Length) : endpoints.Length;
        _upnpLease=upnpLease;
        ManagedStun.ConfigureSocket(_udp.Client);
        var publicV4Bases = _peers.Take(_primaryCount)
            .Where(ep => ep.Address.AddressFamily == AddressFamily.InterNetwork && RelayDiscovery.PublicV4(ep.Address))
            .ToArray();
        learningKey=DirectLearning.Key(localNat,peerNat);
        preference = dial is null ? DirectPreference.Neutral : DirectLearning.Local.Preference(learningKey,DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        choice=new(preference);
        _roomBudget=roomBudget ?? new();
        _quiet=quiet;
        _divisor=divisor is 1 or 2 ? divisor : DirectRetry.Divisor(priorFailures);
        var plan = PlanPunch(localNat, peerNat, publicV4Bases.Length > 0);
        _plan = new(plan.AuxSocketCount/_divisor,plan.SprayTargetCount/_divisor);
        if (auxSocketOverride is int forcedAux)
            _plan = _plan with { AuxSocketCount = Math.Clamp(forcedAux, 0, 64) };
        int spraySeed = salt.Length >= 4
            ? BitConverter.ToInt32(salt, 0) ^ (host ? 0x51a39c1 : 0x29f4b7e)
            : (host ? 1 : 2);
        _sprayTargets = _plan.SprayTargetCount > 0
            ? ManagedStun.BuildSprayTargets(publicV4Bases, peerPortStep, _plan.SprayTargetCount, spraySeed)
            : [];
        _life=CancellationTokenSource.CreateLinkedTokenSource(parent);
        _punchLife=CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        try { _proof=new ManagedDirectPath(_peers,key,salt,host,allowPrivateV4); }
        catch { _punchLife.Dispose(); _life.Dispose(); throw; }
        if (dial!=null)
        {
            try { tcp=new DirectTcp(dial,key,salt,host,receive,parent,_initialDelayMs); }
            catch(Exception) { dial.Socket.Dispose(); }
        }
        _run=Run(receive);
    }
    internal bool Busy => UsingTcp(Environment.TickCount64)?tcp!.Busy:_send.Reader.Count >= BusyThreshold;
    internal bool TrySend(byte[] payload, bool isExtra = false)
    {
        if (payload.Length>1212 || isExtra && Busy) return false;
        long now=Environment.TickCount64;
        if (UsingTcp(now) && tcp!.Send(payload)) return true;
        if (!_run.IsCompleted && _proof.Ready(now) && _send.Writer.TryWrite(payload)) return true;
        return tcp?.Send(payload)==true;
    }
    private int probeOk,probeErr,sendCode,recvErr,recvCode,echoOk,echoErr,echoCode,v6Sent,received;

    internal bool TryAcquireReverseProbe(IPEndPoint endpoint, long now)
    {
        lock (_reverseGate)
        {
            int freeIdx = -1;
            int expiredIdx = -1;
            for (int offset = 0; offset < _reverseProbes.Length; offset++)
            {
                int i = (_reverseCursor + offset) % _reverseProbes.Length;
                var entry = _reverseProbes[i];
                if (entry.Endpoint is null)
                {
                    if (freeIdx < 0) freeIdx = i;
                    continue;
                }
                if (entry.Endpoint.Equals(endpoint))
                {
                    if (now - entry.LastAt < ReverseProbeCooldownMs)
                        return false;
                    _reverseProbes[i] = (endpoint, now);
                    return true;
                }
                if (expiredIdx < 0 && now - entry.LastAt >= ReverseProbeCooldownMs)
                    expiredIdx = i;
            }
            int target = freeIdx >= 0 ? freeIdx : expiredIdx;
            if (target < 0) return false;
            _reverseProbes[target] = (endpoint, now);
            _reverseCursor = (target + 1) % _reverseProbes.Length;
            return true;
        }
    }

    internal (UdpClient Socket, IPEndPoint? Selected) SnapshotTarget(long now)
    {
        lock (_winnerGate)
            return (_wonSocket ?? _udp, _proof.Selected(now));
    }

    internal bool ProcessDatagram(UdpClient socket, byte[] buffer, IPEndPoint normalized, long now,
        out byte[]? reply, out byte[]? game, out bool shouldReverseProbe, out bool claimedWinner)
    {
        reply = null;
        game = null;
        shouldReverseProbe = false;
        claimedWinner = false;
        lock (_winnerGate)
        {
            var winner = _wonSocket;
            if (winner is not null && !ReferenceEquals(winner, socket))
                return false;
            (reply, game) = _proof.Receive(buffer, normalized, now);
            if (_wonSocket is null && _proof.Ready(now))
            {
                Volatile.Write(ref _wonSocket, socket);
                claimedWinner = true;
            }
            shouldReverseProbe = reply is not null && _wonSocket is null && !_proof.Ready(now);
            return true;
        }
    }

    private async Task TryProbe(UdpClient socket, byte[] probe, IPEndPoint endpoint, CancellationToken ct)
    {
        try
        {
            await socket.SendAsync(probe, ManagedStun.OnSocket(socket, endpoint), ct);
            Interlocked.Increment(ref probeOk);
            if(endpoint.AddressFamily==AddressFamily.InterNetworkV6)Interlocked.Increment(ref v6Sent);
            Interlocked.Increment(ref _tx);
            Interlocked.Add(ref _txBytes, probe.Length);
        }
        catch (SocketException e) {Interlocked.Increment(ref probeErr);sendCode=(int)e.SocketErrorCode;}
        catch (ObjectDisposedException) { }
    }
    private async Task Run(Func<byte[],CancellationToken,Task<bool>> receive)
    {
        long started=Environment.TickCount64;
        var token=_life.Token;
        var punchToken=_punchLife.Token;

        async Task PumpSocket(UdpClient socket, bool isPrimary)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    var winner = Volatile.Read(ref _wonSocket);
                    bool isWinner = ReferenceEquals(winner, socket);
                    if (winner is not null && !isWinner)
                    {
                        if (isPrimary)
                            await Task.Delay(Timeout.Infinite, token);
                        return;
                    }
                    if (!isPrimary && !isWinner && punchToken.IsCancellationRequested)
                        return;
                    var readToken = isWinner || (isPrimary && punchToken.IsCancellationRequested) ? token : punchToken;
                    UdpReceiveResult datagram;
                    try { datagram = await socket.ReceiveAsync(readToken); }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested && punchToken.IsCancellationRequested)
                    {
                        continue;
                    }
                    catch (SocketException e) when (e.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionRefused
                        or SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.MessageSize
                        or SocketError.WouldBlock or SocketError.TryAgain or SocketError.Interrupted or SocketError.NoBufferSpaceAvailable)
                    {
                        Interlocked.Increment(ref recvErr);recvCode=(int)e.SocketErrorCode;
                        // A delayed ICMP error may belong to a different candidate.
                        try { await Task.Delay(10, readToken); }
                        catch (OperationCanceledException) when (!token.IsCancellationRequested && punchToken.IsCancellationRequested) { }
                        continue;
                    }
                    long now = Environment.TickCount64;
                    Interlocked.Increment(ref received);
                    var normalized = ManagedStun.Normalize(datagram.RemoteEndPoint);
                    if (!ProcessDatagram(socket, datagram.Buffer, normalized, now,
                        out var reply, out var game, out bool shouldReverseProbe, out bool claimedWinner))
                    {
                        if (isPrimary)
                            await Task.Delay(Timeout.Infinite, token);
                        return;
                    }
                    if (claimedWinner || reply is not null || game is not null)
                        Volatile.Write(ref answered,1);
                    if (claimedWinner)
                    {
                        try { _punchLife.Cancel(); } catch (ObjectDisposedException) { }
                    }
                    if (reply is not null || game is not null)
                    {
                        Interlocked.Increment(ref _rx);
                        Interlocked.Add(ref _rxBytes, datagram.Buffer.Length);
                    }
                    if (reply is not null)
                    {
                        var sendToken = ReferenceEquals(Volatile.Read(ref _wonSocket), socket) ? token : readToken;
                        try
                        {
                            await socket.SendAsync(reply, datagram.RemoteEndPoint, sendToken);
                            Interlocked.Increment(ref _tx);
                            Interlocked.Increment(ref echoOk);
                            Interlocked.Add(ref _txBytes, reply.Length);
                        }
                        catch (OperationCanceledException) when (!token.IsCancellationRequested && punchToken.IsCancellationRequested)
                        {
                            continue;
                        }
                        catch (SocketException e) { Interlocked.Increment(ref echoErr); echoCode=(int)e.SocketErrorCode; }
                        catch (ObjectDisposedException) { }
                        // Immediately probe back the authenticated sender endpoint on this exact socket
                        // so NAT1/NAT2/UPnP <-> NAT4 completes bidirectional handshake in 1 RTT,
                        // bounded per endpoint and distinct peers so birthday waves cannot overflow ProbeWindow.
                        if (shouldReverseProbe && Volatile.Read(ref _wonSocket) is null && TryAcquireReverseProbe(normalized, now))
                        {
                            if (_proof.ProbeImmediate(now) is { } reverseProbe)
                            {
                                try { await TryProbe(socket, reverseProbe, normalized, sendToken); }
                                catch (OperationCanceledException) when (!token.IsCancellationRequested && punchToken.IsCancellationRequested)
                                {
                                    continue;
                                }
                            }
                        }
                    }
                    if (game is not null) await receive(game, token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested || (!isPrimary && !ReferenceEquals(Volatile.Read(ref _wonSocket), socket) && punchToken.IsCancellationRequested)) { }
            catch (ObjectDisposedException) { }
            catch (SocketException) when (!isPrimary) { }
            finally
            {
                if (!isPrimary)
                {
                    if (ReferenceEquals(Volatile.Read(ref _wonSocket), socket) && !token.IsCancellationRequested)
                    {
                        try { _life.Cancel(); } catch (ObjectDisposedException) { }
                    }
                    try { socket.Dispose(); } catch { }
                }
            }
        }

        async Task RunBirthdayPool()
        {
            if (_plan.AuxSocketCount <= 0 || _quiet?.Invoke()==true) return;
            if (_initialDelayMs > 0) await Task.Delay(_initialDelayMs, punchToken);
            if (_proof.Ready(Environment.TickCount64) || punchToken.IsCancellationRequested) return;

            var auxSockets = new List<UdpClient>(_plan.AuxSocketCount);
            var pumpTasks = new List<Task>(_plan.AuxSocketCount);
            var primaryV4 = _peers.Take(_primaryCount)
                .Where(ep => ep.Address.AddressFamily == AddressFamily.InterNetwork)
                .ToArray();
            if (primaryV4.Length == 0 && _sprayTargets.Length == 0) return;
            if(!BurstSlots.Wait(0))
            {
                Sts2LanConnect.Scripts.EasyTierDiagnostics.Trace("direct.aux_skipped reason=busy");
                return;
            }

            try
            {
                for (int i = 0; i < _plan.AuxSocketCount && !punchToken.IsCancellationRequested; i++)
                {
                    UdpClient? aux = null;
                    try
                    {
                        aux = new UdpClient(AddressFamily.InterNetwork);
                        ManagedStun.ConfigureSocket(aux.Client);
                        aux.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
                        auxSockets.Add(aux);
                        pumpTasks.Add(PumpSocket(aux, isPrimary: false));
                    }
                    catch (SocketException)
                    {
                        aux?.Dispose();
                        break;
                    }
                }
                if (auxSockets.Count == 0) return;

                long started = Environment.TickCount64;
                int wave = 0;
                while (!punchToken.IsCancellationRequested &&
                       !_proof.Ready(Environment.TickCount64) &&
                       Environment.TickCount64 - started < BirthdayWindowMs)
                {
                    long now = Environment.TickCount64;
                    if (_quiet?.Invoke()==true || tcp?.Ready(now)==true)
                    {
                        await Task.Delay(250,punchToken);
                        continue;
                    }
                    if (_proof.ProbeImmediate(now) is not { } waveProbe) break;
                    var observed = _proof.ObservedPeers();
                    for (int s = 0; s < auxSockets.Count && !punchToken.IsCancellationRequested; s++)
                    {
                        var sock = auxSockets[s];
                        // Always try observed authenticated peer first if any, plus primary V4 target(s).
                        if (!OptionalProbe()) break;
                        if (observed.Length > 0 && observed[0].Address.AddressFamily == AddressFamily.InterNetwork)
                        {
                            await TryProbe(sock, waveProbe, observed[0], punchToken);
                            if (!OptionalProbe()) break;
                        }
                        if (_sprayTargets.Length > 0)
                        {
                            // Birthday/comb spray: each auxiliary socket punches 2 rotating target ports per wave.
                            int idx1 = (wave * auxSockets.Count * 2 + s * 2) % _sprayTargets.Length;
                            int idx2 = (idx1 + 1) % _sprayTargets.Length;
                            await TryProbe(sock, waveProbe, _sprayTargets[idx1], punchToken);
                            if (idx2 != idx1 && OptionalProbe())
                                await TryProbe(sock, waveProbe, _sprayTargets[idx2], punchToken);
                        }
                        else
                        {
                            for (int i=0; i<primaryV4.Length; i++)
                            {
                                if (i>0 && !OptionalProbe()) break;
                                await TryProbe(sock, waveProbe, primaryV4[i], punchToken);
                            }
                        }
                    }
                    wave++;
                    await Task.Delay(AuxiliaryDelayMs(now - started), punchToken);
                }
            }
            catch (OperationCanceledException) when (punchToken.IsCancellationRequested || token.IsCancellationRequested) { }
            finally
            {
                BurstSlots.Release();
                try { _punchLife.Cancel(); } catch (ObjectDisposedException) { }
                try { await Task.WhenAll(pumpTasks); }
                catch (OperationCanceledException) { }
                catch (SocketException) { }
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
                        var (activeUdp, selected) = SnapshotTarget(now);
                        if (selected is not null) await TryProbe(activeUdp, probe, selected, token);
                        else
                        {
                            foreach (var obs in _proof.ObservedPeers())
                                await TryProbe(activeUdp, probe, obs, token);
                            for (int i = 0; i < _primaryCount; i++)
                                await TryProbe(activeUdp, probe, _peers[i], token);
                            bool quiet = _quiet?.Invoke()==true || (tcp?.Ready(now)==true && now-lastVerified>2500);
                            if (quiet) quietTicks++;
                            int speculative = quiet ? 0 : _peers.Length - _primaryCount;
                            if (speculative > 0)
                            {
                                int count = Math.Min(Math.Max(1,SpeculativeBatchSize/_divisor), speculative);
                                for (int k = 0; k < count && OptionalProbe(); k++)
                                {
                                    int idx = _primaryCount + _speculativeCursor;
                                    await TryProbe(activeUdp, probe, _peers[idx], token);
                                    _speculativeCursor = (_speculativeCursor + 1) % speculative;
                                }
                            }
                            if (!quiet && _sprayTargets.Length > 0)
                            {
                                int count = Math.Min(Math.Max(1,SprayBatchSize/_divisor), _sprayTargets.Length);
                                for (int k = 0; k < count && OptionalProbe(); k++)
                                {
                                    int idx = _sprayCursor;
                                    await TryProbe(activeUdp, probe, _sprayTargets[idx], token);
                                    _sprayCursor = (_sprayCursor + 1) % _sprayTargets.Length;
                                }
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
                    var (activeUdp, target) = SnapshotTarget(now);
                    if (target is null || _proof.Game(frame, now) is not { } payload) continue;
                    try
                    {
                        await activeUdp.SendAsync(payload, ManagedStun.OnSocket(activeUdp, target), token);
                        Interlocked.Increment(ref _tx);
                        Interlocked.Add(ref _txBytes, payload.Length);
                    }
                    catch (SocketException) {}
                    catch (ObjectDisposedException) {}
                }
            }
        }
        var a=PumpSocket(_udp, isPrimary: true);
        var b=Out();
        var c=RunBirthdayPool();
        try { await await Task.WhenAny(a,b); }
        catch(OperationCanceledException) when(token.IsCancellationRequested){}
        catch(SocketException) {}  // fixture link failure never tears down the game
        finally
        {
            try { await _life.CancelAsync(); } catch (ObjectDisposedException) { }
            try{await Task.WhenAll(a,b,c);}catch(OperationCanceledException) when(token.IsCancellationRequested){}
            catch(SocketException){}
            finally
            {
                Sts2LanConnect.Scripts.EasyTierDiagnostics.Trace($"direct.summary candidates={Paths} primary={_primaryCount} upnp={_upnpLease!=null} probe_ok={probeOk} probe_err={probeErr} send_code={sendCode} recv_err={recvErr} recv_code={recvCode} echo_ok={echoOk} echo_err={echoErr} echo_code={echoCode} v6_sent={v6Sent} received={received} {_proof.Summary} divisor={_divisor} limited={limitedProbes} aux={_plan.AuxSocketCount} quiet_ticks={quietTicks} answered={Answered} direct_link={GetHashCode():X8} elapsed_ms={Environment.TickCount64-started}");
            }
        }
    }
    public ValueTask DisposeAsync()
    {
        Task task;
        lock (_winnerGate)
            task = _disposeTask ??= DisposeCoreAsync();
        return new ValueTask(task);
    }
    private async Task DisposeCoreAsync()
    {
        try { await _life.CancelAsync(); } catch (ObjectDisposedException) { }
        if (tcp!=null) await tcp.DisposeAsync();
        try { await _run; }
        catch (OperationCanceledException) { }
        finally
        {
            try { _udp.Dispose(); } catch (ObjectDisposedException) { }
            _proof.Dispose();
            try { _punchLife.Dispose(); } catch (ObjectDisposedException) { }
            try { _life.Dispose(); } catch (ObjectDisposedException) { }
            if (_upnpLease is not null) await _upnpLease.DisposeAsync();
        }
    }
}
