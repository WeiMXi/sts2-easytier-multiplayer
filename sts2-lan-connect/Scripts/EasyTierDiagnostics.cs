using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Sts2LanConnect.Scripts;

// Only classified events and numeric counters reach disk. Never store raw child output,
// Godot messages, room credentials, endpoints, peer identifiers or packet contents.
internal static class EasyTierDiagnostics
{
    private readonly record struct Entry(DateTime Utc, long Elapsed, int Number, bool Host, long Age, object Stage)
    {
        internal void Render(System.Text.StringBuilder batch)
        {
            batch.Append($"{Utc:O} t_ms={Elapsed} ");
            if (Number == 0) batch.Append("attempt=- role=game ");
            else batch.Append($"attempt={Number} role={(Host ? "host" : "guest")} age_ms={Age} ");
            batch.Append(Stage is FormattableString message ? FormattableString.Invariant(message) : (string)Stage);
        }
    }

    private static readonly DiagnosticQueue<Entry> Pending = new();
    private static Task work = Task.CompletedTask;
    private static bool exporting;
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static int _run;
    private static Attempt? _active;
    private static NetworkDigest? _lastDigest;
    internal static string Summary() =>
        (Volatile.Read(ref _active)?.Digest ?? Volatile.Read(ref _lastDigest))?.Report() ?? "尚无联机记录";
    private static long _nextFlush;

    private static string? retry;
    private static readonly Queue<string> recent = new();
    private static int recentBytes;
    private const int RecentLimit = 16 * 1024;
    internal const string ReportName = "network-report.txt";

    // Tick and UI enter on the Godot context. Serialize both across awaits.
    // Workers only consume immutable event data or a detached page snapshot.
    internal static async Task SaveReportAsync(string redacted)
    {
        if (string.IsNullOrWhiteSpace(redacted)) throw new IOException("Empty report");
        if (exporting) throw new IOException("Report already in progress");
        exporting = true;
        try
        {
            await work;
            await FlushBatchAsync();
            await archive.FlushAsync(Clock.ElapsedMilliseconds, force:true);
            var snapshot = redacted + "\n--- Recent Mod events (UTC) ---\n" + string.Join("\n", recent);
            WorkshopStorage.Write(ReportName, snapshot, 64 * 1024);
        }
        finally { exporting = false; }
    }

    internal static Task CurrentWork => work;

    internal static void Tick()
    {
        if (exporting || !work.IsCompleted) return;
        long now = Clock.ElapsedMilliseconds;
        if (now < _nextFlush)
        {
            work = archive.FlushAsync(now);
            return;
        }
        _nextFlush = now + 2000;
        ManagedProof.RelayLearning.Local.Tick(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), now);
        ManagedProof.DirectLearning.Local.Tick(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), now);
        work = FlushBatchAsync();
    }

    private static string BuildBatch(long dropped)
    {
        var batch = new System.Text.StringBuilder();
        if (dropped > 0) batch.Append(DiagnosticQueue<Entry>.Summary(dropped));
        while (batch.Length < 4096 && Pending.Reader.TryRead(out var entry))
        {
            if (batch.Length > 0) batch.AppendLine();
            entry.Render(batch);
        }
        return batch.ToString();
    }

    private static async Task FlushBatchAsync()
    {
        if (retry is null)
        {
            var dropped = Pending.TakeDropped();
            if (dropped == 0 && !Pending.Reader.TryPeek(out _)) return;
            retry = await Task.Run(() => BuildBatch(dropped));
            recent.Enqueue(retry);
            recentBytes += System.Text.Encoding.UTF8.GetByteCount(retry) + 1;
            while (recentBytes > RecentLimit)
                recentBytes -= System.Text.Encoding.UTF8.GetByteCount(recent.Dequeue()) + 1;
        }
        try
        {
            WorkshopStorage.Data.WriteLog(retry);
            var saved=retry;
            retry=null;
            bool stop=saved.Contains("easy.stop",StringComparison.Ordinal);
            if(Volatile.Read(ref _run)>0) archive.Append(saved);
            if(stop) await archive.FlushAsync(Clock.ElapsedMilliseconds,force:true);
            if (stop)
            {
                ManagedProof.RelayLearning.Local.Tick(DateTimeOffset.UtcNow.ToUnixTimeSeconds(),Clock.ElapsedMilliseconds,true);
                ManagedProof.DirectLearning.Local.Tick(DateTimeOffset.UtcNow.ToUnixTimeSeconds(),Clock.ElapsedMilliseconds,true);
            }
        }
        catch (Exception) { /* Retry this batch before consuming any more events. */ }
    }

    // Rotate six bounded session slots. Use only ModStorage on the game thread.
    // Keep the ordinary game log readable. Each archive page is an independent
    // gzip stream. The absolute page number survives wrapping the physical slot.
    private static readonly TraceArchive archive=new();
    internal static string PageName(int slot,long page) => $"trace-{slot}-{page%64:D2}.txt.gz";

    internal static byte[] PackPage(string generation,long page,string text)
    {
        using var buffer=new MemoryStream();
        using (var gzip=new System.IO.Compression.GZipStream(buffer,System.IO.Compression.CompressionLevel.Fastest,true))
        using (var writer=new StreamWriter(gzip,new System.Text.UTF8Encoding(false)))
        {
            writer.Write($"trace.v4 generation={generation} page={page}\n");
            writer.Write(text);
        }
        return buffer.ToArray();
    }

    internal sealed class TraceArchive
    {
        internal const int PageBytes=192*1024;
        private readonly string generation=DateTime.UtcNow.Ticks.ToString();
        private readonly List<string> pending=new();
        private int slot=-1, bytes;
        private long page, due, retryAt;
        private bool dirty;

        internal void Append(string batch)
        {
            pending.Add(batch);
            bytes+=System.Text.Encoding.UTF8.GetByteCount(batch)+1;
            dirty=true;
            if(bytes>=PageBytes)due=0;
            // Preserve a bounded working set during a prolonged disk failure.
            if(bytes>=PageBytes+32*1024)
            {
                pending.Clear();
                bytes=0;
                page++;
                pending.Add("diagnostic.archive_overflow");
                bytes=pending[0].Length+1;
            }
        }

        internal async Task FlushAsync(long now,bool force=false)
        {
            if(!dirty || (!force && (now<due || now<retryAt)))return;
            retryAt=now+10000;
            try
            {
                if(slot<0)
                {
                    int.TryParse(WorkshopStorage.Read("trace-index.txt",32),out int previous);
                    int next=previous is >=0 and <6?(previous+1)%6:0;
                    if(!WorkshopStorage.Data.WriteText("trace-index.txt",next.ToString()))return;
                    slot=next;
                }
                var snapshot = pending.ToArray();
                long sequence = page;
                var packed = await Task.Run(() => PackPage(generation, sequence, string.Join("\n", snapshot) + "\n"));
                if(!WorkshopStorage.Data.WriteBytes(PageName(slot,sequence),packed))return;
                dirty=false;
                retryAt=0;
                due=now+30000;
                if(bytes>=PageBytes){page++;pending.Clear();bytes=0;}
            }
            catch(Exception) { /* Retry the archive only, never replay WriteLog. */ }
        }
    }

    internal static void Trace(string stage)
    {
        if(Volatile.Read(ref _run)>0)Note(Volatile.Read(ref _active),stage);
    }

    internal sealed class Attempt(bool host)
    {
        internal int Number { get; } = Interlocked.Increment(ref _run);
        internal bool Host { get; } = host;
        internal Stopwatch Age { get; } = Stopwatch.StartNew();
        internal ConcurrentDictionary<string, int> Counts { get; } = new();
        internal EasyTierHudEndpoint? Endpoint;
        internal int SnapshotRunning;
        internal long Generated, Responses, Lost, Packets;
        internal string Traffic() =>
            $"hb_hooks={Volatile.Read(ref HeartbeatHooks)} hb_generated={Interlocked.Read(ref Generated)} hb_response_calls={Interlocked.Read(ref Responses)} hb_marked_lost={Interlocked.Read(ref Lost)} app_receive_calls={Interlocked.Read(ref Packets)}";
        internal int SnapshotCount;
        internal long LastSnapshot = -3000;
        internal readonly QualityWindow Quality = new();
        internal readonly NetworkDigest Digest = new();
        internal long LastQualityRouteSnapshot = -30_000;
        internal int LastRelayCount = -1;
        internal int LastHostHops = -1;
        internal int CombatRound = -1;
        internal LastQualitySample? RecentQuality;
        // Accessed only by the serialized snapshot worker; never log keys/next-hop IDs.
        internal readonly Dictionary<uint, (uint Next, int Hops, string Link)> ObservedRoutes = new();
    }

    internal static int HeartbeatHooks=0;
    internal static void HeartbeatCall(string method)
    {
        if (Volatile.Read(ref _active) is not { } a) return;
        switch (method)
        {
            case "GenerateHeartbeat": Interlocked.Increment(ref a.Generated); break;
            case "OnHeartbeatReceived": Interlocked.Increment(ref a.Responses); break;
            case "OnPacketLost": Interlocked.Increment(ref a.Lost); break;
        }
    }

    internal static void PacketCall()
    {
        if (Volatile.Read(ref _active) is { } a) Interlocked.Increment(ref a.Packets);
    }

    internal sealed record LastQualitySample(long At, int Players, int Rtt, int LossBp);

    internal static bool HasConnectedRelay(Attempt? attempt) =>
        attempt is not null && Volatile.Read(ref attempt.LastRelayCount) > 0;

    internal static void Disconnected(Attempt? attempt, string reason, bool selfInitiated)
    {
        if (attempt is null) return;
        var last = Volatile.Read(ref attempt.RecentQuality);
        Deferred(attempt, $"game.service.disconnected reason={reason} self={selfInitiated} combat_round={Volatile.Read(ref attempt.CombatRound)} last_relays={Volatile.Read(ref attempt.LastRelayCount)} last_host_hops={Volatile.Read(ref attempt.LastHostHops)} sample_age_ms={(last is null ? -1 : attempt.Age.ElapsedMilliseconds - last.At)} sampled_players={last?.Players ?? -1} sampled_max_rtt_ms={last?.Rtt ?? -1} sampled_max_loss_bp={last?.LossBp ?? -1}");
    }

    internal static void CombatPhase(string label, int round)
    {
        if (Volatile.Read(ref _active) is not { } attempt) return;
        // A boundary provides context for later action cancellation/disconnect without including models, IDs or game text.
        if (Interlocked.Exchange(ref attempt.CombatRound, round) != round)
            Deferred(attempt, $"game.combat.{label} round={round}");
    }

    internal static int CombatCancellationIndex(string message)
    {
        if (!message.StartsWith("GameAction PlayCardAction ", StringComparison.Ordinal)
            || !message.Contains(" finished execution, but was in state Canceled!", StringComparison.Ordinal))
            return -1;
        const string marker = " index: ";
        int at = message.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0) return -1;
        var rest = message.AsSpan(at + marker.Length);
        int len = rest.IndexOf(' ');
        return len is > 0 and <= 9 && int.TryParse(rest[..len], out int n) && n >= 0 ? n : -1;
    }

    internal static void NativeCombatAction(string message, int frame)
    {
        if (Volatile.Read(ref _active) is not { } attempt) return;
        int sequence = CombatCancellationIndex(message);
        if (sequence >= 0)
        {
            var quality=Volatile.Read(ref attempt.RecentQuality);
            Deferred(attempt, $"game.combat.action_cancelled type=play_card sequence={sequence} frame={frame} round={Volatile.Read(ref attempt.CombatRound)} sample_age_ms={(quality is null?-1:attempt.Age.ElapsedMilliseconds-quality.At)} sampled_loss_bp={quality?.LossBp??-1}");
        }
    }

    internal static Attempt Begin(bool host)
    {
        var attempt = new Attempt(host);
        Note(attempt, "easy.start");
        return attempt;
    }

    internal static void Attach(Attempt a, EasyTierHudEndpoint endpoint)
    {
        a.Endpoint = endpoint;
        Volatile.Write(ref _lastDigest, a.Digest);
        Volatile.Write(ref _active, a);
        Deferred(a, $"easy.config peer_count={endpoint.ConfiguredPeerCount} enabled_sources={endpoint.EnabledSourceCount} resolved_relays={endpoint.ResolvedRelayCount} room_relays={endpoint.RoomRelayCount}");
    }

    internal static void End(Attempt a, int exitCode)
    {
        Interlocked.CompareExchange(ref _active, null, a);
        Deferred(a, $"easy.stop exit={exitCode} game.digest {a.Digest.Report().Replace('\n', ' ')}");
    }

    internal static void Native(string context, string message)
    {
        string? stage = ClassifyNative(context, message);
        if (stage is null) return;
        Attempt? attempt = Volatile.Read(ref _active);
        Note(attempt, stage);
        if (attempt != null && stage is "game.enet.host_request_received" or
            "game.enet.guest_request_sent" or "game.version.received" or "game.join.failed" or
            "game.enet.host_disconnected")
            Snapshot(attempt);
    }

    internal static void FrameCost(bool gap, int ms, bool network, bool chat, long totalUs,
        string phase, long longestUs, int collections)
    {
        if (Volatile.Read(ref _active) is { } attempt)
            Deferred(attempt, $"ui.{(gap ? "frame_gap" : "slow_tick")} ms={ms} network={network} chat={chat} monitored_us={totalUs} peak={phase} peak_us={longestUs} gc0={collections}");
    }

    internal static void Boundary(string stage)
    {
        var attempt = Volatile.Read(ref _active);
        Note(attempt, stage);
        if (attempt != null) Snapshot(attempt);
    }

    internal static string? ClassifyNative(string context, string message)
    {
        if (context=="NetMessageBus" && message.Contains("MapDrawingMessage:",StringComparison.Ordinal)
            && message.Contains("not currently in a drawing mode",StringComparison.Ordinal))
            return "game.map.invalid_drawing_mode";
        if (context is not ("ENetClient" or "ENetHost" or "HandshakeManager" or "JoinFlow")) return null;
        bool Has(string value) => message.Contains(value, StringComparison.OrdinalIgnoreCase);
        return context switch
        {
            "ENetClient" when Has("Sending handshake with net ID") => "game.enet.guest_request_sent",
            "ENetClient" when Has("Timed out waiting for handshake ack") => "game.enet.guest_ack_timeout",
            "ENetClient" when Has("Received non-success code during handshake") || Has("did not match ours") => "game.enet.guest_ack_rejected",
            "ENetClient" when Has("Received disconnection packet") => "game.enet.guest_disconnected",
            "ENetHost" when Has("Received handshake packet") => "game.enet.host_request_received",
            "ENetHost" when Has("Acknowledging handshake") => "game.enet.host_ack_attempt",
            "ENetHost" when Has("Timed out waiting for handshake") => "game.enet.host_request_timeout",
            "ENetHost" when Has("Disconnecting client") => Has("HandshakeTimeout") ? "game.enet.host_handshake_timeout" : "game.enet.host_disconnect_requested",
            "ENetHost" when Has("disconnected, reason") => "game.enet.host_disconnected",
            "HandshakeManager" when Has("Got handshake from sender") => "game.version.received",
            "HandshakeManager" when Has("did not send a readable handshake") => "game.version.unreadable",
            "HandshakeManager" when Has("Mismatch in gameplay-relevant mods") => "game.version.mod_mismatch",
            "HandshakeManager" when Has("Version mismatch") => "game.version.game_mismatch",
            "JoinFlow" when Has("Beginning join") => "game.join.begin",
            "JoinFlow" when Has("CancelledJoin") => "game.join.cancelled",
            "JoinFlow" when Has("Failed to connect to the host") || Has("disconnected from host while joining") => "game.join.failed",
            _ => null
        };
    }

    internal static string? ClassifyCore(string line)
    {
        bool Has(string value) => line.Contains(value, StringComparison.OrdinalIgnoreCase);
        if (Has("get_redirected_url: https://")) return "core.https.discovery";
        if (Has("get txt record")) return "core.txt.answer";
        if (Has("srv_lookup response")) return "core.srv.answer";
        if (Has("resolve txt record failed") || Has("txt_lookup failed") || Has("no valid url found"))
            return "core.txt.failed";
        if (Has("no srv record found") || Has("failed to choose a srv record"))
            return "core.srv.no_candidate";
        if (Has("address already in use") || Has("os error 10048")) return "core.bind.in_use";
        if (Has("permission denied") || Has("os error 10013")) return "core.permission_denied";
        if (Has("connection refused")) return "core.connect.refused";
        if (Has("timed out") || Has("timeout")) return "core.timeout";
        if (Has("network is unreachable") || Has("no route to host")) return "core.route.unreachable";
        if (Has("connect error") || Has("connect failed") || Has("failed to connect")) return "core.connect.failed";
        if (Has("new peer conn") || Has("tunnel connected") || Has("connect success")) return "core.peer.connected";
        if (Has(" WARN ") || Has(" ERROR ") || Has("panicked at")) return "core.warning_or_error";
        return null;
    }

    internal static void CoreLine(Attempt a, string? line)
    {
        if (line is null) return;
        try
        {
            if (ClassifyCore(line) is not { } stage) return;
            int count = a.Counts.AddOrUpdate(stage, 1, (_, n) => n + 1);
            if (count <= 3 || count is 10 or 30 or 100)
                Deferred(a, $"{stage} count={count}");
        }
        catch { /* A diagnostic must never stop output draining or the game. */ }
    }

    // Invoked on the game thread from the HUD's existing heartbeat view, even while
    // collapsed. We do not send a probe or collect peer addresses or IDs.
    internal static bool UnderPressure(double? rtt, double? loss) =>
        rtt is >= 250 and <= 60000 || loss is >= 0.10 and <= 1;

    internal static void ObserveGameQuality(EasyTierHudEndpoint endpoint, int players, double? rtt, double? loss,
        long heartbeatAge=-1, long packetAge=-1, int missing=0)
    {
        if (Volatile.Read(ref _active) is not { } a || !ReferenceEquals(a.Endpoint, endpoint))
            return;
        var now = a.Age.ElapsedMilliseconds;
        if (players > 0)
        {
            int recentRtt = rtt is double ms && double.IsFinite(ms) && ms > 0 && ms <= 60000
                ? (int)Math.Round(ms) : -1;
            int recentLoss = loss is double fraction && double.IsFinite(fraction) && fraction >= 0 && fraction <= 1
                ? (int)Math.Round(fraction * 10000) : -1;
            if (recentRtt >= 0 || recentLoss >= 0)
                Volatile.Write(ref a.RecentQuality, new LastQualitySample(now, players, recentRtt, recentLoss));
        }
        if (players > 0 && UnderPressure(rtt,loss) && now - a.LastQualityRouteSnapshot >= 15000)
        {
            a.LastQualityRouteSnapshot = now;
            Deferred(a,$"game.quality_alert players={players} missing_loss={missing} max_rtt_ms={a.RecentQuality?.Rtt} max_loss_bp={a.RecentQuality?.LossBp} loss_peer_heartbeat_age_ms={heartbeatAge} loss_peer_packet_age_ms={packetAge} {a.Traffic()}");
            Snapshot(a);
        }
        if (a.Quality.Add(now, players, rtt, loss) is not { } row) return;
        a.Digest.Quality(row);
        Deferred(a, $"game.quality players={row.Players} observations={row.Observations} min_rtt_ms={row.MinRtt} max_rtt_ms={row.MaxRtt} max_loss_bp={row.MaxLossBp} loss_samples={row.LossCount} mean_sample_max_loss_bp={row.MeanLossBp} high_loss_samples={row.HighLoss} {a.Traffic()}");
    }

    internal readonly record struct QualityRecord(int Players, int Observations, int MinRtt, int MaxRtt, int MaxLossBp, int LossCount, int MeanLossBp, int HighLoss);

    internal sealed class QualityWindow
    {
        private long _start = -1;
        private int _lossCount, _highLoss;
        private long _sum;
        private int _observations, _min = -1, _max = -1, _loss = -1;

        internal QualityRecord? Add(long now, int players, double? rtt, double? loss)
        {
            if (players <= 0) { Reset(); return null; }
            if (_start < 0) _start = now;
            bool valid = false;
            if (rtt is double ms && double.IsFinite(ms) && ms > 0 && ms <= 60000)
            {
                int sample = (int)Math.Round(ms);
                _min = _min < 0 ? sample : Math.Min(_min, sample);
                _max = Math.Max(_max, sample);
                valid = true;
            }
            if (loss is double fraction && double.IsFinite(fraction) && fraction >= 0 && fraction <= 1)
            {
                int bp = (int)Math.Round(fraction * 10000);
                _loss = Math.Max(_loss, bp);
                _sum += bp;
                _lossCount++;
                if (UnderPressure(null, fraction)) _highLoss++;
                valid = true;
            }
            if (valid) _observations++;
            if (now - _start < 10_000) return null;

            QualityRecord? row = _observations > 0 ? new(players, _observations, _min, _max, _loss, _lossCount, _lossCount==0?-1:(int)(_sum/_lossCount), _highLoss) : null;
            Reset();
            return row;
        }

        private void Reset()
        {
            _start = -1;
            _lossCount = _highLoss = _observations = 0;
            _sum = 0;
            _min = _max = _loss = -1;
        }
    }

    internal static void RecoveryEvent(EasyTierHudEndpoint endpoint, string safeEvent)
    {
        if (Volatile.Read(ref _active) is { } attempt && ReferenceEquals(attempt.Endpoint, endpoint))
            Note(attempt, "game.recovery." + safeEvent + " " + attempt.Traffic());
    }

    internal static bool RecoverySnapshot(EasyTierHudEndpoint endpoint) =>
        Volatile.Read(ref _active) is { } attempt && ReferenceEquals(attempt.Endpoint, endpoint)
        && QueueSnapshot(attempt, duringRecovery: true);

    // Additional relays can become ready after the first successful advertisement.
    internal static void ObserveHostBootstrap(Attempt? a)
    {
        if (a is null) return;
        _ = Task.Run(async () =>
        {
            for (int i = 0; i < 4; i++)
            {
                await Task.Delay(5000).ConfigureAwait(false);
                if (!ReferenceEquals(Volatile.Read(ref _active), a)) return;
                Snapshot(a);
            }
        });
    }

    internal static void Snapshot(Attempt a) => QueueSnapshot(a, duringRecovery: false);

    private static bool QueueSnapshot(Attempt a, bool duringRecovery)
    {
        if (a.Endpoint is not { } endpoint ||
            (!duringRecovery && Volatile.Read(ref a.SnapshotCount) >= 24) ||
            a.Age.ElapsedMilliseconds - Interlocked.Read(ref a.LastSnapshot) < 1500 ||
            Interlocked.CompareExchange(ref a.SnapshotRunning, 1, 0) != 0) return false;
        Interlocked.Exchange(ref a.LastSnapshot, a.Age.ElapsedMilliseconds);
        if (!duringRecovery) Interlocked.Increment(ref a.SnapshotCount);
        _ = Task.Run(async () =>
        {
            try
            {
                if (!ReferenceEquals(Volatile.Read(ref _active), a)) return;
                var snapshot = await EasyTierHudReader.ReadAsync(endpoint).ConfigureAwait(false);
                var links = snapshot.Peers.Where(p => !p.Local && p.Hops == 1).ToArray();
                var target = snapshot.Peers.FirstOrDefault(p => !p.Local && p.Ip == EasyTierRoom.HostIp);
                if (!ReferenceEquals(Volatile.Read(ref _active), a)) return;
                foreach (var p in snapshot.Peers.Where(p => !p.Local && !p.Public && (p.Hops > 0 || p.ManagedFirstHop && p.NextHop != 0) &&
                    (p.Ip == EasyTierRoom.HostIp || p.Token is not null)))
                {
                    var via = p.Hops == 1 ? p : links.FirstOrDefault(hop => hop.Id == p.NextHop);
                    var route = (Next: p.Hops == 1 ? p.Id : p.NextHop, Hops: p.Hops, Link: Protocol(via?.Tunnel));
                    if (route.Next == 0) continue; // Partial CLI result: don't infer a change.
                    if (a.ObservedRoutes.TryGetValue(p.Id, out var previous) &&
                        (previous.Next != route.Next || previous.Hops != route.Hops ||
                         (previous.Link != "unknown" && route.Link != "unknown" && route.Link != previous.Link)))
                        Deferred(a, $"easy.route_change_observed target={(p.Ip == EasyTierRoom.HostIp ? "host" : "member")} hops_before={previous.Hops} hops_after={route.Hops} link_before={previous.Link} link_after={route.Link}");
                    if (a.ObservedRoutes.Count < 96 || a.ObservedRoutes.ContainsKey(p.Id))
                        a.ObservedRoutes[p.Id] = route;
                }
                int publicCount = links.Count(p => p.Public);
                Volatile.Write(ref a.LastRelayCount, publicCount);
                Volatile.Write(ref a.LastHostHops, target?.Hops ?? -1);
                string kinds = string.Join(",", links.Select(p => Protocol(p.Tunnel)).Distinct().Order());
                int directPlayers = snapshot.Peers.Count(p => !p.Local && p.Token is not null && p.Hops == 1);
                int relayedPlayers = snapshot.Peers.Count(p => !p.Local && p.Token is not null && (p.Hops > 1 || p.ManagedFirstHop && p.NextHop != 0));
                ulong rx = links.Aggregate(0UL, (sum, p) => sum + (p.RxPackets ?? 0));
                ulong tx = links.Aggregate(0UL, (sum, p) => sum + (p.TxPackets ?? 0));
                int rtt = target?.LinkMs is double ms && ms >= 0 && ms <= 60000 ? (int)Math.Round(ms) : -1;
                Deferred(a, $"easy.snapshot peers={snapshot.Peers.Count} relays={snapshot.Peers.Count(p => p.Public)} direct_links={links.Length} links={kinds} direct_players={directPlayers} relayed_players={relayedPlayers} host_hops={target?.Hops ?? -1} host_link_rtt_ms={rtt} link_rx_packets={rx} link_tx_packets={tx} overview={snapshot.OverviewIssue} detail={snapshot.DetailIssue}");
            }
            catch (EasyTierHudReadException e)
            {
                if (ReferenceEquals(Volatile.Read(ref _active), a))
                    Deferred(a, $"easy.snapshot.unavailable overview={e.Overview} detail={e.Detail}");
            }
            catch
            {
                if (ReferenceEquals(Volatile.Read(ref _active), a)) Note(a, "easy.snapshot.unavailable");
            }
            finally { Interlocked.Exchange(ref a.SnapshotRunning, 0); }
        });
        return true;
    }

    private static string Protocol(string? raw)
    {
        if (raw == "P2P TCP") return "p2p-tcp";
        if (raw == "P2P UDP") return "p2p-udp";
        if (raw == "P2P UDP/IPv6") return "p2p-udp6";
        if (raw is null || raw.Length > 32) return "unknown";
        string[] parts = raw.Split('-');
        return parts.All(p => p is "tcp" or "udp" or "ws" or "wss" or "quic" or "wg" or "faketcp" or "txt" or "srv" or "https" or "ring")
            ? raw : "other";
    }

    // Called only with fixed event names, primitive numeric/boolean data, or enum names.
    internal static void Note(Attempt? a, string stage)
    {
        a?.Digest.Observe(stage);
        Capture(a, stage, stage.StartsWith("route.", StringComparison.Ordinal));
    }
    private static void Deferred(Attempt? a, FormattableString stage) => Capture(a, stage);

    private static void Capture(Attempt? a, object stage, bool bulk = false) =>
        Pending.Note(new Entry(DateTime.UtcNow, Clock.ElapsedMilliseconds, a?.Number ?? 0,
            a?.Host ?? false, a?.Age.ElapsedMilliseconds ?? 0, stage), bulk);
}
