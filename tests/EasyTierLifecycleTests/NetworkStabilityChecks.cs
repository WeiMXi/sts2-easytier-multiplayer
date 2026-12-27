using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using ManagedProof;

internal static class NetworkStabilityChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        CheckPathSelection(check);
        CheckProbeWindow(check);
        await CheckDirectLaneAsync(check);
        await CheckBondTransportAsync(check);
        CheckPacketRepairCascading(check);
        await CheckStunAndRelayDiscoveryAsync(check);
    }

    private static void CheckPathSelection(Action<bool, string> check)
    {
        var unmeasured = default(PathQuality);
        var relayFast = new PathQuality(40, 2, 0, 10);
        var relayMid = new PathQuality(80, 2, 0, 10);
        var relaySlow = new PathQuality(150, 2, 0, 10);
        var healthy220 = new PathQuality(220, 0, 0, 10);
        var degradedLowRtt = new PathQuality(20, 0, 0.25, 10);
        var degradedWorse = new PathQuality(100, 10, 0.40, 10);

        // 1a. PreferDirect: unmeasured/stale (Samples == 0) direct never scores -1 and loses to measured relays.
        check(unmeasured.Score(RoutingMode.PreferDirect, direct: true) == 100_000,
            "PreferDirect unmeasured direct scores 100_000 instead of -1");
        var prefInit = new PathSelection();
        check(prefInit.Update([relayMid, unmeasured], RoutingMode.PreferDirect, 0) == 0,
            "PreferDirect initial selection picks measured relay over unmeasured direct");
        var prefPlan = new PathSelection();
        prefPlan.Update([relayFast, relayMid, relaySlow, unmeasured], RoutingMode.PreferDirect, 0);
        check(prefPlan.Plan == (0, 1, 2),
            "PreferDirect backup and reserve rank measured relays ahead of unmeasured direct");
        PathQuality?[] takeSpan = [relayMid, unmeasured];
        check(PathSelection.TakeBest(takeSpan, RoutingMode.PreferDirect) == 0 &&
              PathSelection.TakeBest(takeSpan, RoutingMode.PreferDirect) == 1,
            "TakeBest ranks measured relay ahead of unmeasured direct in PreferDirect");

        // 1b. Degradation tier penalty (+10_000): healthy measured lanes always beat degraded lanes while preserving degraded ordering.
        double degScore = degradedLowRtt.Score(RoutingMode.LowLatency, direct: false);
        double worseDegScore = degradedWorse.Score(RoutingMode.LowLatency, direct: false);
        double healthyScore = healthy220.Score(RoutingMode.LowLatency, direct: false);
        check(degScore > 10_000 && healthyScore < degScore && degScore < worseDegScore,
            "LowLatency degraded 25% loss lane scores above healthy 220ms relay and preserves degraded ordering");

        // Degraded incumbent switches immediately to healthy relay, bypassing minGain=18 and hold timers.
        var degSel = new PathSelection();
        check(degSel.Update([degradedLowRtt, null], RoutingMode.LowLatency, 0) == 0 &&
              degSel.Update([degradedLowRtt, healthy220], RoutingMode.LowLatency, 500) == 1,
            "LowLatency degraded incumbent switches immediately to healthy relay bypassing minGain and hold");

        // Degraded incumbent does NOT flap to another degraded lane.
        var bothDeg = new PathSelection();
        check(bothDeg.Update([degradedWorse, null], RoutingMode.LowLatency, 0) == 0 &&
              bothDeg.Update([degradedWorse, degradedLowRtt], RoutingMode.LowLatency, 500) == 0 &&
              bothDeg.Update([degradedWorse, degradedLowRtt], RoutingMode.LowLatency, 20_000) == 0,
            "degraded incumbent does not flap to another degraded lane");

        // 1c. Stale/unmeasured (Samples == 0) incumbent switches immediately to measured healthy lane.
        var staleSel = new PathSelection();
        check(staleSel.Update([relayFast, relayMid], RoutingMode.Automatic, 0) == 0 &&
              staleSel.Update([unmeasured, relayMid], RoutingMode.Automatic, 500) == 1,
            "stale Samples==0 incumbent switches immediately without waiting 10s hold");
        var staleNoAlt = new PathSelection();
        check(staleNoAlt.Update([relayFast, null], RoutingMode.Automatic, 0) == 0 &&
              staleNoAlt.Update([unmeasured, relayMid with { Samples = 2 }], RoutingMode.Automatic, 500) == 0,
            "stale incumbent stays put when no other lane has at least 3 samples");

        // 1d. Automatic -15 direct bias works below 15ms (no Math.Max(0, ...) clamp).
        var lanRelay4 = new PathQuality(4, 0, 0, 10);
        var lanDirect1 = new PathQuality(1, 0, 0, 10);
        var lanRelay1 = new PathQuality(1, 0, 0, 10);
        var lanDirect10 = new PathQuality(10, 0, 0, 10);
        var lanDirect12 = new PathQuality(12, 0, 0, 10);
        check(lanDirect1.Score(RoutingMode.Automatic, direct: true) == -14,
            "Automatic direct -15 bias is unclamped below 15 ms");
        var lanChoice = new PathSelection();
        check(lanChoice.Update([lanRelay4, null], RoutingMode.Automatic, 0) == 0 &&
              lanChoice.Update([lanRelay4, lanDirect1], RoutingMode.Automatic, 500) == 0 &&
              lanChoice.Update([lanRelay4, lanDirect1], RoutingMode.Automatic, 3000) == 1,
            "LAN direct 1ms beats 4ms relay in Automatic mode within 2.5s");
        var lanEdge = new PathSelection();
        check(lanEdge.Update([lanRelay1, null], RoutingMode.Automatic, 0) == 0 &&
              lanEdge.Update([lanRelay1, lanDirect12], RoutingMode.Automatic, 500) == 0 &&
              lanEdge.Update([lanRelay1, lanDirect12], RoutingMode.Automatic, 20_000) == 0 &&
              lanEdge.Update([lanRelay1, lanDirect10], RoutingMode.Automatic, 20_500) == 0 &&
              lanEdge.Update([lanRelay1, lanDirect10], RoutingMode.Automatic, 23_000) == 1,
            "LAN unclamped bias keeps exact minGain=5 boundary below 15ms");

        // 1e. Multi-challenger tie-breaking convergence without livelock, while keeping 1-challenger oscillation at 0 switches.
        var fastA = new PathQuality(35, 1, 0, 10);
        var fastB = new PathQuality(36, 1, 0, 10);
        var multi = new PathSelection();
        check(multi.Update([relaySlow, null, null, null], RoutingMode.Automatic, 0) == 0,
            "multi-challenger test starts on slow 150ms incumbent");
        // Incumbent already held >= 10s; two nearly-tied fast relays alternate winning every 500ms.
        for (int step = 0; step < 12; step++)
        {
            long t = 10_000 + step * 500L;
            var q1 = step % 2 == 0 ? fastA : fastB;
            var q2 = step % 2 == 0 ? fastB : fastA;
            int chosen = multi.Update([relaySlow, q1, q2, null], RoutingMode.Automatic, t);
            if (chosen != 0) throw new InvalidOperationException($"Switched prematurely at t={t} to {chosen}");
        }
        int converged = multi.Update([relaySlow, fastA, fastB, null], RoutingMode.Automatic, 16_000);
        check(converged == 1, "two alternating fast challengers converge off 150ms incumbent after 6s lead");

        // Negative: if prior challenger degrades when a new challenger takes over, challengerAt resets.
        var resetSel = new PathSelection();
        resetSel.Update([relaySlow, null, null, null], RoutingMode.Automatic, 0);
        resetSel.Update([relaySlow, fastA, null, null], RoutingMode.Automatic, 10_000);
        resetSel.Update([relaySlow, fastA, null, null], RoutingMode.Automatic, 15_500);
        check(resetSel.Update([relaySlow, degradedLowRtt, fastB, null], RoutingMode.Automatic, 16_000) == 0 &&
              resetSel.Update([relaySlow, degradedLowRtt, fastB, null], RoutingMode.Automatic, 21_500) == 0 &&
              resetSel.Update([relaySlow, degradedLowRtt, fastB, null], RoutingMode.Automatic, 22_000) == 2,
            "challengerAt resets when prior challenger degrades before handover");

        // Negative: brand-new direct arriving after a relay led for 3s still waits its own 2.5s DirectUpgradeLeadMs.
        var directWait = new PathSelection();
        directWait.Update([relaySlow, null, null], RoutingMode.Automatic, 0);
        directWait.Update([relaySlow, fastA, null], RoutingMode.Automatic, 500);
        directWait.Update([relaySlow, fastA, null], RoutingMode.Automatic, 3000);
        check(directWait.Update([relaySlow, fastA, new PathQuality(20, 1, 0, 10)], RoutingMode.Automatic, 3500) == 0 &&
              directWait.Update([relaySlow, fastA, new PathQuality(20, 1, 0, 10)], RoutingMode.Automatic, 5999) == 0 &&
              directWait.Update([relaySlow, fastA, new PathQuality(20, 1, 0, 10)], RoutingMode.Automatic, 6000) == 2,
            "new direct path waits full 2.5s DirectUpgradeLeadMs even after a relay led earlier");

        // Single-challenger oscillation stays at 0 switches.
        var singleOsc = new PathSelection();
        singleOsc.Update([fastA, relaySlow, null], RoutingMode.Automatic, 0);
        for (int i = 1; i <= 1200; i++)
            singleOsc.Update(i % 2 == 0 ? [fastA, relaySlow, null] : [relaySlow, fastA, null], RoutingMode.Automatic, i * 500L);
        check(singleOsc.History.Read(600_000).Switches == 0,
            "single-challenger oscillation preserves 0 switches invariant");

        // 1f. PreferDirect 4s cooldown enforced unconditionally (even for RTT/Jitter degradation with Loss==0 and Samples>=6).
        var highRttDirect = new PathQuality(700, 5, 0, 10);
        var highJitterDirect = new PathQuality(40, 260, 0, 10);
        var cleanDirect = new PathQuality(40, 2, 0, 10);
        foreach (var (label, degradedDirect) in new[] { ("RTT", highRttDirect), ("Jitter", highJitterDirect) })
        {
            var cd = new PathSelection();
            check(cd.Update([relayMid, cleanDirect], RoutingMode.PreferDirect, 0) == 1 &&
                  cd.Update([relayMid, degradedDirect], RoutingMode.PreferDirect, 500) == 0 &&
                  cd.Update([relayMid, cleanDirect], RoutingMode.PreferDirect, 1000) == 0 &&
                  cd.Update([relayMid, cleanDirect], RoutingMode.PreferDirect, 3500) == 0 &&
                  cd.Update([relayMid, cleanDirect], RoutingMode.PreferDirect, 4499) == 0 &&
                  cd.Update([relayMid, cleanDirect with { Samples = 2 }], RoutingMode.PreferDirect, 4500) == 0 &&
                  cd.Update([relayMid, cleanDirect], RoutingMode.PreferDirect, 4500) == 0 &&
                  cd.Update([relayMid, cleanDirect], RoutingMode.PreferDirect, 6999) == 0 &&
                  cd.Update([relayMid, cleanDirect], RoutingMode.PreferDirect, 7000) == 1,
                $"PreferDirect {label} degradation enforces full 4s avoidDirectUntil + 2.5s lead without early bypass");
        }

        var fallback = new PathSelection();
        check(fallback.Update([relayMid, null, cleanDirect], RoutingMode.PreferDirect, 0) == 2 &&
              fallback.Update([relayMid, null, highRttDirect], RoutingMode.PreferDirect, 500) == 0 &&
              fallback.Update([null, relayMid, cleanDirect with { Samples = 1 }], RoutingMode.PreferDirect, 1000) == 1 &&
              fallback.Update([null, null, cleanDirect], RoutingMode.PreferDirect, 1500) == 2,
              "cooling direct yields to a healthy spare but remains usable as the last path");

        // 1g. Lossy P2P (20% loss, !Degraded) does NOT fast-track in 2.5s via directUpgrade.
        var verySlowRelay = new PathQuality(500, 0, 0, 10);
        var lossyDirect = new PathQuality(20, 0, 0.20, 10);
        var lossySel = new PathSelection();
        check(lossySel.Update([verySlowRelay, null], RoutingMode.Automatic, 0) == 0 &&
              lossySel.Update([verySlowRelay, lossyDirect], RoutingMode.Automatic, 500) == 0 &&
              lossySel.Update([verySlowRelay, lossyDirect], RoutingMode.Automatic, 3000) == 0 &&
              lossySel.Update([verySlowRelay, lossyDirect], RoutingMode.Automatic, 9500) == 0 &&
              lossySel.Update([verySlowRelay, lossyDirect], RoutingMode.Automatic, 10_000) == 1,
            "lossy P2P (20% loss) does not fast-track in 2.5s and waits full HealthyHoldMs");
    }

    private static void CheckProbeWindow(Action<bool, string> check)
    {
        // Free-slot preference before eviction.
        var freePref = new ProbeWindow<long>(1000, static (a, b) => a == b);
        freePref.Issue(1, 0);
        freePref.Issue(2, 1);
        check(freePref.Consume(1, 10, out _), "setup consumed slot 0");
        for (int i = 3; i <= 65; i++)
            freePref.Issue(i, 10 + i);
        // Slots 0..63 now hold ids 2..65 (64 total), none evicted!
        check(freePref.Consume(2, 100, out _) && freePref.Consume(65, 101, out _) &&
              freePref.Quality(101).Loss == 0,
            "ProbeWindow.Issue prefers freed !Pending slots before evicting any pending slot");

        // countTimeout:false NEVER evicts countTimeout:true (all 64 counted).
        var protectAll = new ProbeWindow<long>(2000, static (a, b) => a == b);
        for (int i = 1; i <= 64; i++)
            protectAll.Issue(i, i, countTimeout: true);
        for (int i = 1000; i < 1200; i++)
            protectAll.Issue(i, 100 + (i - 1000), countTimeout: false);
        bool allCountedIntact = true;
        for (int i = 1; i <= 64; i++)
            allCountedIntact &= protectAll.Consume(i, 500, out _);
        check(allCountedIntact && protectAll.Quality(500).Loss == 0,
            "countTimeout:false flood never evicts countTimeout:true probes");

        // Mixed 32 counted + 32 uncounted: uncounted flood only recycles uncounted slots.
        var protectMixed = new ProbeWindow<long>(2000, static (a, b) => a == b);
        for (int i = 1; i <= 32; i++) protectMixed.Issue(i, i, countTimeout: true);
        for (int i = 101; i <= 132; i++) protectMixed.Issue(i, 50 + i, countTimeout: false);
        for (int i = 200; i < 320; i++) protectMixed.Issue(i, 200 + (i - 200), countTimeout: false);
        bool mixedCountedIntact = true;
        for (int i = 1; i <= 32; i++)
            mixedCountedIntact &= protectMixed.Consume(i, 500, out _);
        check(mixedCountedIntact && protectMixed.Quality(500).Loss == 0,
            "mixed ProbeWindow keeps all 32 countTimeout:true slots intact under uncounted flood");

        // countTimeout:true prefers evicting oldest uncounted slot without adding timeout loss.
        var preferUncountedEvict = new ProbeWindow<long>(2000, static (a, b) => a == b);
        for (int i = 1; i <= 64; i++)
            preferUncountedEvict.Issue(i, i, countTimeout: false);
        preferUncountedEvict.Issue(999, 100, countTimeout: true);
        check(!preferUncountedEvict.Consume(1, 150, out _) &&
              preferUncountedEvict.Consume(999, 150, out _) &&
              preferUncountedEvict.Quality(150).Loss == 0,
            "countTimeout:true evicts oldest uncounted slot without recording false timeout");

        // When all 64 slots are countTimeout:true, evicting oldest records Outcome(true) in Loss.
        var countedEvict = new ProbeWindow<long>(2000, static (a, b) => a == b);
        for (int i = 1; i <= 64; i++)
            countedEvict.Issue(i, i, countTimeout: true);
        countedEvict.Issue(65, 100, countTimeout: true);
        check(!countedEvict.Consume(1, 120, out _) &&
              countedEvict.Consume(65, 120, out _) &&
              Math.Abs(countedEvict.Quality(120).Loss - 0.5) < 1e-9,
            "evicting a pending countTimeout:true slot records Outcome(true)");
    }

    private static async Task CheckDirectLaneAsync(Action<bool, string> check)
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] salt = RandomNumberGenerator.GetBytes(32);
        var hostEp = new IPEndPoint(IPAddress.Parse("1.1.1.1"), 40001);
        var guestEpV4 = new IPEndPoint(IPAddress.Parse("8.8.8.8"), 40002);
        var guestEpV6 = new IPEndPoint(IPAddress.Parse("2001:4860:4860::8888"), 40003);

        // 2b. High-rate reverse-probe flood under 100ms simulated RTT completes handshake without overflowing ProbeWindow/AcceptCounter.
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var localUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            var lane = new ManagedDirectLane([guestEpV4], key, salt, host: true,
                (_, _) => Task.FromResult(true), cts.Token, localUdp, initialDelayMs: 250);
            try
            {
                var flags = BindingFlags.Instance | BindingFlags.NonPublic;
                var hostProof = (ManagedDirectPath)typeof(ManagedDirectLane).GetField("_proof", flags)!.GetValue(lane)!;
                using var guestProof = new ManagedDirectPath([hostEp], key, salt, host: false);

                // Simulate symmetric 50ms one-way latency (100ms RTT) with 64 distinct probes every 60ms arriving at host.
                // Without reverse-probe rate limiting, wave 2 (arriving at t=110) would overwrite all 64 host ProbeWindow
                // slots before wave 1's reverse-probe echo returns at t=150, livelocking the handshake.
                var toHost = new List<(long DeliverAt, byte[] Packet, IPEndPoint From)>();
                var toGuest = new List<(long DeliverAt, byte[] Packet, IPEndPoint PeerEp)>();
                int reverseIssued = 0;
                int floodProbes = 0;
                long hostReadyAt = -1;

                for (long t = 0; t <= 300 && hostReadyAt < 0; t += 10)
                {
                    if (t % 60 == 0)
                    {
                        for (int s = 0; s < 64; s++)
                        {
                            floodProbes++;
                            var peerEp = new IPEndPoint(IPAddress.Parse("8.8.8.8"), 50000 + s);
                            var peerProbe = guestProof.ProbeImmediate(t)!;
                            toHost.Add((t + 50, peerProbe, peerEp));
                        }
                    }

                    // Deliver packets arriving at guest at time t.
                    for (int idx = toGuest.Count - 1; idx >= 0; idx--)
                    {
                        if (toGuest[idx].DeliverAt > t) continue;
                        var item = toGuest[idx];
                        toGuest.RemoveAt(idx);
                        var (guestEcho, _) = guestProof.Receive(item.Packet, hostEp, t);
                        if (guestEcho is not null)
                            toHost.Add((t + 50, guestEcho, item.PeerEp));
                    }

                    // Deliver packets arriving at host at time t.
                    for (int idx = toHost.Count - 1; idx >= 0; idx--)
                    {
                        if (toHost[idx].DeliverAt > t) continue;
                        var item = toHost[idx];
                        toHost.RemoveAt(idx);
                        lane.ProcessDatagram(localUdp, item.Packet, item.From, t,
                            out var reply, out _, out bool shouldReverse, out _);
                        if (hostReadyAt < 0 && hostProof.Ready(t)) hostReadyAt = t;
                        if (reply is not null)
                        {
                            toGuest.Add((t + 50, reply, item.From));
                            if (shouldReverse && lane.TryAcquireReverseProbe(item.From, t))
                            {
                                reverseIssued++;
                                var rev = hostProof.ProbeImmediate(t)!;
                                toGuest.Add((t + 50, rev, item.From));
                            }
                        }
                    }
                }
                check(hostReadyAt == 150 && reverseIssued == 4 && floodProbes >= 128 && hostProof.Ready(150),
                    $"reverse-probe rate limit survives {floodProbes}-probe birthday flood at 100ms RTT (issued={reverseIssued}, hostReadyAt={hostReadyAt}ms)");

                // Verify per-endpoint cooldown specifically (same endpoint blocked <250ms, allowed >=250ms).
                var testEp = new IPEndPoint(IPAddress.Parse("9.9.9.9"), 45000);
                check(lane.TryAcquireReverseProbe(testEp, 1000) &&
                      !lane.TryAcquireReverseProbe(testEp, 1100) &&
                      !lane.TryAcquireReverseProbe(testEp, 1249) &&
                      lane.TryAcquireReverseProbe(testEp, 1250),
                    "reverse-probe enforces 250ms per-endpoint cooldown");
            }
            finally
            {
                await lane.DisposeAsync();
            }
        }

        // 2c. Multi-socket winner/primary split-brain & IPv4-aux / IPv6-selected prevention + concurrent winner race.
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var primaryUdp = ManagedStun.Bind();
            using var auxUdp = new UdpClient(AddressFamily.InterNetwork);
            var lane = new ManagedDirectLane([guestEpV4, guestEpV6], key, salt, host: true,
                (_, _) => Task.FromResult(true), cts.Token, primaryUdp, initialDelayMs: 250);
            try
            {
                var flags = BindingFlags.Instance | BindingFlags.NonPublic;
                var hostProof = (ManagedDirectPath)typeof(ManagedDirectLane).GetField("_proof", flags)!.GetValue(lane)!;
                using var guestProof = new ManagedDirectPath([hostEp], key, salt, host: false);

                long now = Environment.TickCount64;
                var probeForAux = hostProof.ProbeImmediate(now)!;
                var probeForPrimaryV6 = hostProof.ProbeImmediate(now)!;
                var (echoV4, _) = guestProof.Receive(probeForAux, hostEp, now + 5);
                var (echoV6, _) = guestProof.Receive(probeForPrimaryV6, hostEp, now + 6);

                // Aux IPv4 socket wins first.
                bool auxAccepted = lane.ProcessDatagram(auxUdp, echoV4!, guestEpV4, now + 10,
                    out _, out _, out _, out bool auxClaimed);
                var snap1 = lane.SnapshotTarget(now + 10);
                check(auxAccepted && auxClaimed && ReferenceEquals(snap1.Socket, auxUdp) &&
                      guestEpV4.Equals(snap1.Selected) && !lane.UsesIPv6,
                    "winning aux IPv4 socket atomically binds socket and selected IPv4 endpoint");

                // Late IPv6 Echo arrives on primary DualMode socket -> must be rejected without touching selected!
                bool primaryAccepted = lane.ProcessDatagram(primaryUdp, echoV6!, guestEpV6, now + 15,
                    out _, out _, out _, out bool primaryClaimed);
                var snap2 = lane.SnapshotTarget(now + 15);
                check(!primaryAccepted && !primaryClaimed && ReferenceEquals(snap2.Socket, auxUdp) &&
                      guestEpV4.Equals(snap2.Selected) && !lane.UsesIPv6,
                    "non-winning primary socket late IPv6 Echo cannot overwrite aux IPv4 winner");
            }
            finally
            {
                await lane.DisposeAsync();
            }

            // Concurrent 8-socket winner race -> exactly 1 winner, zero split-brain between _wonSocket and selected.
            using var racePrimary = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            var raceLane = new ManagedDirectLane([guestEpV4], key, salt, host: true,
                (_, _) => Task.FromResult(true), cts.Token, racePrimary, initialDelayMs: 250);
            var raceSockets = Enumerable.Range(0, 8).Select(_ => new UdpClient(AddressFamily.InterNetwork)).ToArray();
            try
            {
                var flags = BindingFlags.Instance | BindingFlags.NonPublic;
                var hostProof = (ManagedDirectPath)typeof(ManagedDirectLane).GetField("_proof", flags)!.GetValue(raceLane)!;
                using var guestProof = new ManagedDirectPath([hostEp], key, salt, host: false);
                long now = Environment.TickCount64;
                var entries = new (UdpClient Socket, byte[] Echo, IPEndPoint Ep)[raceSockets.Length];
                for (int i = 0; i < raceSockets.Length; i++)
                {
                    var ep = new IPEndPoint(IPAddress.Parse("8.8.8.8"), 41000 + i);
                    var p = hostProof.ProbeImmediate(now)!;
                    var (echo, _) = guestProof.Receive(p, hostEp, now + 2);
                    entries[i] = (raceSockets[i], echo!, ep);
                }
                int winnerClaims = 0;
                int winnerIndex = -1;
                using var startGate = new ManualResetEventSlim(false);
                var racers = Enumerable.Range(0, entries.Length).Select(idx => Task.Run(() =>
                {
                    startGate.Wait();
                    raceLane.ProcessDatagram(entries[idx].Socket, entries[idx].Echo, entries[idx].Ep, now + 10,
                        out _, out _, out _, out bool claimed);
                    if (claimed)
                    {
                        Interlocked.Increment(ref winnerClaims);
                        Volatile.Write(ref winnerIndex, idx);
                    }
                })).ToArray();
                startGate.Set();
                await Task.WhenAll(racers);
                var snap = raceLane.SnapshotTarget(now + 10);
                check(winnerClaims == 1 && winnerIndex >= 0 &&
                      ReferenceEquals(snap.Socket, entries[winnerIndex].Socket) &&
                      entries[winnerIndex].Ep.Equals(snap.Selected),
                    "concurrent 8-socket Echo race claims exactly 1 winner with matching socket and selected endpoint");
            }
            finally
            {
                await raceLane.DisposeAsync();
                foreach (var s in raceSockets) s.Dispose();
            }
        }

        // 2d. Live multi-socket aux win + primary stays parked + winning aux failure fails fast (<2s instead of 25s).
        if (ManagedUpnp.FindLocalLanV4() is { } lanIp)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            using var responderUdp = new UdpClient(new IPEndPoint(lanIp, 0));
            var responderEp = (IPEndPoint)responderUdp.Client.LocalEndPoint!;
            var primaryUdp = new UdpClient(new IPEndPoint(lanIp, 0));
            var primaryEp = (IPEndPoint)primaryUdp.Client.LocalEndPoint!;
            using var responderProof = new ManagedDirectPath([primaryEp], key, salt, host: false, allowPrivateV4: true);

            // Responder echoes aux sockets (forcing an aux win) and also sends probes to primaryEp so primary
            // actively exercises reverse-probe TryProbe concurrently with _punchLife cancellation.
            int auxEchoesSent = 0;
            var responderTask = Task.Run(async () =>
            {
                try
                {
                    while (!cts.Token.IsCancellationRequested)
                    {
                        var pkt = await responderUdp.ReceiveAsync(cts.Token);
                        var remote = ManagedStun.Normalize(pkt.RemoteEndPoint);
                        if (remote.Port == primaryEp.Port)
                        {
                            if (responderProof.ProbeImmediate(Environment.TickCount64) is { } toPrimary)
                                await responderUdp.SendAsync(toPrimary, primaryEp, cts.Token);
                            continue;
                        }
                        var (reply, _) = responderProof.Receive(pkt.Buffer, remote, Environment.TickCount64);
                        if (reply is not null)
                        {
                            Interlocked.Increment(ref auxEchoesSent);
                            await responderUdp.SendAsync(reply, pkt.RemoteEndPoint, cts.Token);
                        }
                    }
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
            });

            var liveLane = new ManagedDirectLane([responderEp], key, salt, host: true,
                (_, _) => Task.FromResult(true), cts.Token, primaryUdp,
                initialDelayMs: 0, allowPrivateV4: true, auxSocketOverride: 2);
            try
            {
                var sw = Stopwatch.StartNew();
                while (!liveLane.Ready && sw.ElapsedMilliseconds < 3000)
                    await Task.Delay(20, cts.Token);
                await Task.Delay(80, cts.Token);
                var (wonSocket, selectedEp) = liveLane.SnapshotTarget(Environment.TickCount64);
                check(liveLane.Ready && !liveLane.Finished && auxEchoesSent > 0 &&
                      !ReferenceEquals(wonSocket, primaryUdp) && responderEp.Equals(selectedEp),
                    "live aux socket wins handshake while non-winning primary socket parks cleanly");

                // Simulate abnormal fatal failure on the winning aux socket -> must cancel _life and finish fast.
                var failSw = Stopwatch.StartNew();
                wonSocket.Dispose();
                while (!liveLane.Finished && failSw.ElapsedMilliseconds < 2000)
                    await Task.Delay(20, cts.Token);
                check(liveLane.Finished && failSw.ElapsedMilliseconds < 2000,
                    $"winning aux socket failure fails fast in {failSw.ElapsedMilliseconds} ms instead of 25s blackhole");
            }
            finally
            {
                await cts.CancelAsync();
                await liveLane.DisposeAsync();
                await responderTask;
            }
        }

        // 2e. Post-dispose ProbeImmediate returns null (0 ObjectDisposedException) & concurrent cancel/dispose stress.
        {
            var disposedPath = new ManagedDirectPath([guestEpV4], key, salt, host: true);
            disposedPath.Dispose();
            disposedPath.Dispose();
            check(disposedPath.ProbeImmediate(100) is null &&
                  disposedPath.Probe(200) is null &&
                  disposedPath.Game([1, 2, 3], 300) is null,
                "ManagedDirectPath ProbeImmediate/Probe/Game return null after Dispose without ObjectDisposedException");

            int odeCount = 0;
            int otherErrors = 0;
            for (int round = 0; round < 30; round++)
            {
                using var parentCts = new CancellationTokenSource();
                var sock = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
                var lane = new ManagedDirectLane([guestEpV4], key, salt, host: round % 2 == 0,
                    (_, _) => Task.FromResult(true), parentCts.Token, sock,
                    localNat: NatMappingKind.SymmetricRandom, peerNat: NatMappingKind.Cone, auxSocketOverride: 6);
                await Task.Delay(round % 5 == 0 ? 0 : 10);

                var tasks = new List<Task>
                {
                    Task.Run(() =>
                    {
                        try { parentCts.Cancel(); }
                        catch (ObjectDisposedException) { Interlocked.Increment(ref odeCount); }
                    }),
                    Task.Run(async () =>
                    {
                        try { await lane.DisposeAsync(); }
                        catch (ObjectDisposedException) { Interlocked.Increment(ref odeCount); }
                        catch { Interlocked.Increment(ref otherErrors); }
                    }),
                    Task.Run(async () =>
                    {
                        try { await lane.DisposeAsync(); }
                        catch (ObjectDisposedException) { Interlocked.Increment(ref odeCount); }
                        catch { Interlocked.Increment(ref otherErrors); }
                    }),
                    Task.Run(() =>
                    {
                        try
                        {
                            for (int k = 0; k < 20; k++)
                            {
                                _ = lane.Ready;
                                _ = lane.Suspect;
                                _ = lane.Quality(Environment.TickCount64);
                                _ = lane.TrySend([1, 2, 3]);
                            }
                        }
                        catch (ObjectDisposedException) { Interlocked.Increment(ref odeCount); }
                        catch { Interlocked.Increment(ref otherErrors); }
                    }),
                };
                await Task.WhenAll(tasks);
                await lane.DisposeAsync();
                if (!lane.Finished) Interlocked.Increment(ref otherErrors);
            }

            // Concurrent ManagedDirectPath Dispose + Probe/ProbeImmediate/Game/Receive stress.
            for (int round = 0; round < 30; round++)
            {
                var path = new ManagedDirectPath([guestEpV4], key, salt, host: true);
                var sample = path.Probe(0)!;
                using var gate = new ManualResetEventSlim(false);
                var workers = new[]
                {
                    Task.Run(() =>
                    {
                        gate.Wait();
                        try { path.Dispose(); }
                        catch (ObjectDisposedException) { Interlocked.Increment(ref odeCount); }
                    }),
                    Task.Run(() =>
                    {
                        gate.Wait();
                        try { path.Dispose(); }
                        catch (ObjectDisposedException) { Interlocked.Increment(ref odeCount); }
                    }),
                    Task.Run(() =>
                    {
                        gate.Wait();
                        try
                        {
                            for (int k = 0; k < 50; k++)
                            {
                                _ = path.Probe(k * 100);
                                _ = path.ProbeImmediate(k * 100);
                                _ = path.Game([1, 2, 3], k * 100);
                                _ = path.Receive(sample, guestEpV4, k * 100);
                            }
                        }
                        catch (ObjectDisposedException) { Interlocked.Increment(ref odeCount); }
                        catch { Interlocked.Increment(ref otherErrors); }
                    }),
                };
                gate.Set();
                await Task.WhenAll(workers);
            }
            check(odeCount == 0 && otherErrors == 0,
                $"concurrent cancel/dispose stress completed with 0 ObjectDisposedException (ode={odeCount}, other={otherErrors})");
        }
    }

    private static async Task CheckBondTransportAsync(Action<bool, string> check)
    {
        // 5a. Host initial unconfirmed probe timeout does not pollute loss, and g.Probes[i] is safely published.
        {
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var ep = new RelayDiscovery.Endpoint(new Uri("tcp://127.0.0.1:11010"), false);
            var bond = new BondTransport(
                host: true,
                port: 33771,
                name: "sts2-host-probe-test",
                secret: "secret",
                token: "token",
                endpoints: [(0, "0000000000000001", ep)],
                allowed: () => 0,
                report: _ => { },
                mode: RoutingMode.Automatic);

            var identity = new Peer.PeerIdentity(LoopbackTransport.HostIp);
            using var peer = new Peer("sts2-host-probe-b1", "secret", identity, "token", null);
            uint guestIp = 0x0a000040;
            uint guestOwner = 12345;
            // Register an active route for guestIp on peer so host Receive accepts the guest probe.
            var routesField = typeof(Peer).GetField("routes", flags)!;
            var routesDict = (ConcurrentDictionary<uint, (uint Id, long Last)>)routesField.GetValue(peer)!;
            routesDict[guestIp] = (guestOwner, Environment.TickCount64);

            var pathType = typeof(BondTransport).GetNestedType("Path", BindingFlags.NonPublic)!;
            var pathObj = Activator.CreateInstance(pathType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null,
                [0, 0, ep, peer], null)!;
            var pathArray = Array.CreateInstance(pathType, 1);
            pathArray.SetValue(pathObj, 0);
            typeof(BondTransport).GetField("paths", flags)!.SetValue(bond, pathArray);

            var receiveMethod = typeof(BondTransport).GetMethod("Receive", flags)!;
            using var cts = new CancellationTokenSource();
            byte[] guestProbe = new byte[17];
            guestProbe[0] = (byte)PacketPolicy.Smart;
            BinaryPrimitives.WriteInt64LittleEndian(guestProbe.AsSpan(1), 42L);
            BinaryPrimitives.WriteInt64LittleEndian(guestProbe.AsSpan(9), 0L);

            await (Task)receiveMethod.Invoke(bond, [pathObj, guestIp, (ushort)44001, (ushort)33772, guestProbe, null, cts.Token])!;

            // Read the created Guest and its published ProbeWindow.
            var guestsField = typeof(BondTransport).GetField("guests", flags)!;
            var guestsDict = guestsField.GetValue(bond)!;
            var guestObj = guestsDict.GetType().GetProperty("Item")!.GetValue(guestsDict, [guestIp])!;
            var guestProbes = (ProbeWindow<Peer.RelayProbe>?[])guestObj.GetType().GetField("Probes", flags)!.GetValue(guestObj)!;
            var guestConfirm = (long[])guestObj.GetType().GetField("Confirm", flags)!.GetValue(guestObj)!;
            var win = Volatile.Read(ref guestProbes[0]);
            check(win is not null && Interlocked.Read(ref guestConfirm[0]) < 0,
                "host Receive safely publishes guest ProbeWindow before first confirmation");

            // Expire the initial unconfirmed probe (>1800ms), then confirm a fresh probe -> Loss must stay 0!
            long later = Environment.TickCount64 + 2500;
            win!.Issue(new(777L, peer.Activity), later, countTimeout: true);
            win.Consume(new(777L, peer.Activity), later + 30, out _);
            var qAfterInitialTimeout = win.Quality(later + 30);
            check(qAfterInitialTimeout.Samples == 1 && qAfterInitialTimeout.Loss == 0,
                "host initial unconfirmed probe timeout does not pollute relay loss");

            // Now confirm the guest (Confirm[0] >= 0) and send another guest probe -> its timeout MUST count as loss.
            long confirmedNow = Environment.TickCount64;
            Interlocked.Exchange(ref guestConfirm[0], confirmedNow);
            await (Task)receiveMethod.Invoke(bond, [pathObj, guestIp, (ushort)44001, (ushort)33772, guestProbe, null, cts.Token])!;
            long afterSecondExpire = confirmedNow + 3000;
            win.Issue(new(888L, peer.Activity), afterSecondExpire, countTimeout: true);
            win.Consume(new(888L, peer.Activity), afterSecondExpire + 30, out _);
            var qAfterConfirmedTimeout = win.Quality(afterSecondExpire + 30);
            check(qAfterConfirmedTimeout.Loss > 0,
                "host confirmed probe timeout is counted as loss once relay was previously confirmed");

            await cts.CancelAsync();
            typeof(BondTransport).GetMethod("Retire", flags)!.Invoke(bond, [guestIp]);
        }

        // 5b. 1 Hz reserve relay single-drop survival while preserving 1 Hz cadence on healthy links.
        {
            var schedule = new ProbeSchedule();
            schedule.Due(0, 0, 2, true, true, false, true, false);
            bool ReserveDue(int tick, bool fresh) =>
                schedule.Due(5000 + tick * 500, tick, 2, fresh, true, false, true, false);
            const int FreshMs = 1800;
            // Healthy reserve (relay 2 out of 5, primary=0, backup=1, reserve=2): confirms 50ms after every 1000ms probe.
            long healthyLastConfirm = 50;
            int healthyProbes = 0;
            for (int tick = 1; tick <= 10; tick++)
            {
                long now = tick * 500L;
                bool valid = now - healthyLastConfirm <= FreshMs;
                bool fresh = BondTransport.ProbeFreshForCadence(valid, now, healthyLastConfirm);
                if (ReserveDue(tick, fresh))
                {
                    healthyProbes++;
                    healthyLastConfirm = now + 50;
                }
            }
            check(healthyProbes == 5,
                $"healthy 1 Hz reserve keeps exact 1 Hz cadence (5 probes in 10 ticks, got {healthyProbes})");

            // Single drop at tick=2 (t=1000ms): at tick=3 (t=1500ms), relay is still Valid (1450<=1800) but age>1100 -> recovery probe fires!
            long dropLastConfirm = 50; // confirmed from tick=0 probe
            bool tick1 = ReserveDue(1,
                BondTransport.ProbeFreshForCadence(500 - dropLastConfirm <= FreshMs, 500, dropLastConfirm));
            bool tick2 = ReserveDue(2,
                BondTransport.ProbeFreshForCadence(1000 - dropLastConfirm <= FreshMs, 1000, dropLastConfirm));
            // Suppose tick2 probe is dropped, so dropLastConfirm stays 50.
            bool stillValidAt1500 = 1500 - dropLastConfirm <= FreshMs;
            bool tick3 = ReserveDue(3,
                BondTransport.ProbeFreshForCadence(stillValidAt1500, 1500, dropLastConfirm));
            check(!tick1 && tick2 && stillValidAt1500 && tick3,
                "1 Hz reserve relay fires recovery probe at t=1500ms after single drop before FreshMs=1800ms expiry");
        }

        // 5c. Silent primary eviction falls back from dead/stale backup to fresh reserve or fresh direct.
        {
            var healthy = new PathQuality(40, 2, 0, 5);
            var degraded = new PathQuality(40, 2, 0.30, 5);
            var fewSamples = new PathQuality(40, 2, 0, 2);

            // Primary 0 silent (1500ms), backup 1 also silent (1500ms), reserve 2 fresh (200ms) -> EVICT!
            check(BondTransport.ShouldEvictSilentPrimary(0, 1, 3, [healthy, healthy, healthy, null], [1500L, 1500L, 200L]),
                "silent primary + silent backup evicts to fresh healthy reserve relay");

            // Primary 0 silent, backup 1 dead (null), direct (index 3 == relayCount) ready & healthy -> EVICT!
            check(BondTransport.ShouldEvictSilentPrimary(0, 1, 3, [healthy, null, null, healthy], [1500L, 2500L, 2500L]),
                "silent primary + dead backup evicts to verified healthy direct lane");

            // Primary 0 silent, backup 1 stale, reserve 2 degraded or <3 samples -> DO NOT evict!
            check(!BondTransport.ShouldEvictSilentPrimary(0, 1, 3, [healthy, healthy, degraded, null], [1500L, 1500L, 100L]) &&
                  !BondTransport.ShouldEvictSilentPrimary(0, 1, 3, [healthy, healthy, fewSamples, null], [1500L, 1500L, 100L]) &&
                  !BondTransport.ShouldEvictSilentPrimary(0, 1, 3, [healthy, healthy, healthy, null], [1500L, 1500L, 900L]),
                "silent primary is not evicted when no other candidate is fresh, healthy, and has >=3 samples");

            // Primary 0 still fresh (<=1200ms) -> DO NOT evict!
            check(!BondTransport.ShouldEvictSilentPrimary(0, 1, 3, [healthy, healthy, healthy, null], [1200L, 100L, 100L]),
                "fresh primary (age <= 1200ms) is never early-evicted");
        }

        // 6. Loopback Forward catches TransientUdpError subset and rejects non-transient errors.
        {
            SocketError[] transient =
            [
                SocketError.ConnectionReset, SocketError.ConnectionRefused, SocketError.MessageSize,
                SocketError.WouldBlock, SocketError.TryAgain, SocketError.Interrupted,
                SocketError.NoBufferSpaceAvailable, SocketError.HostUnreachable, SocketError.NetworkUnreachable,
            ];
            check(transient.All(BondTransport.TransientUdpError) &&
                  !BondTransport.TransientUdpError(SocketError.AccessDenied) &&
                  !BondTransport.TransientUdpError(SocketError.AddressAlreadyInUse) &&
                  !BondTransport.TransientUdpError(SocketError.NotSocket),
                "BondTransport.TransientUdpError classifies transient vs fatal UDP socket errors accurately");
        }

        // 7b. Non-Single FEC cache expiry guard covers Economy120, Dual120, Stable150..300, DualPath, Stable, Smart, Extreme.
        {
            var fecPolicies = new[]
            {
                PacketPolicy.Economy120, PacketPolicy.Dual120, PacketPolicy.DualPath, PacketPolicy.Stable,
                PacketPolicy.Smart, PacketPolicy.Extreme, PacketPolicy.Stable150, PacketPolicy.Stable175,
                PacketPolicy.Stable200, PacketPolicy.Stable225, PacketPolicy.Stable250, PacketPolicy.Stable275,
                PacketPolicy.Stable300,
            };
            check(!BondTransport.UsesFec(PacketPolicy.Single) && fecPolicies.All(BondTransport.UsesFec),
                "BondTransport.UsesFec enables FEC and Watch cache expiry for all non-Single policies");

            // Verify BlockEncoder and Receiver Expire actually clear stale state after TTL.
            var enc = new PacketRepair.BlockEncoder();
            var f1 = BondTransport.Frame([1, 2, 3], 1);
            var f2 = BondTransport.Frame([4, 5, 6], 2);
            enc.Record(f1, 100);
            enc.Expire(400); // > 250ms WindowMs
            enc.Record(f2, 410);
            check(enc.TryMakeParity(2, 410) is null,
                "BlockEncoder.Expire clears expired burst window so stale frames do not form parity");

            var rx = new PacketRepair.Receiver();
            var freshEnc = new PacketRepair.BlockEncoder();
            freshEnc.Record(f1, 100);
            freshEnc.Record(f2, 110);
            var p0 = freshEnc.TryMakeParity(2, 110)!;
            var outList = new List<byte[]>();
            rx.AdmitAll(f1, fec: true, 120, outList, out _);
            rx.Expire(1400); // > 1200ms TtlMs
            outList.Clear();
            rx.AdmitAll(p0, fec: true, 1410, outList, out int rec);
            check(rec == 0 && outList.Count == 0,
                "Receiver.Expire clears expired SBT5 data/parity state");
        }
    }

    private static void CheckPacketRepairCascading(Action<bool, string> check)
    {
        var payloads = new[]
        {
            new byte[] { 0x11, 0x22, 0x33 },
            Enumerable.Range(0, 29).Select(i => (byte)(i * 7 + 1)).ToArray(),
            Enumerable.Range(0, 113).Select(i => (byte)(i * 19 ^ 0x5A)).ToArray(),
            Enumerable.Range(0, 417).Select(i => (byte)(i * 37 + 9)).ToArray(),
        };
        var frames = payloads.Select((p, idx) => BondTransport.Frame(p, (ulong)(idx + 1))).ToArray();

        // Build overlapping K=2, K=3, K=4 parities sharing baseSeq=1 (just as BlockEncoder produces across a burst).
        var enc = new PacketRepair.BlockEncoder();
        enc.Record(frames[0], 100);
        enc.Record(frames[1], 110);
        byte[] p0K2 = enc.TryMakeParity(2, 110)!;
        enc.Record(frames[2], 120);
        byte[] p0K3 = enc.TryMakeParity(3, 120)!;
        byte[] p1K3 = enc.TryMakeParity(3, 120)!;
        enc.Record(frames[3], 130);
        byte[] p0K4 = enc.TryMakeParity(4, 130)!;

        // 7a-1. PushParity cascade: seq 1 present, seq 2,3,4 lost; K=4 and K=3 arrive before K=2.
        {
            var rx = new PacketRepair.Receiver();
            var out1 = new List<byte[]>();
            rx.AdmitAll(frames[0], fec: true, 200, out1, out int r0);
            var out4 = new List<byte[]>();
            rx.AdmitAll(p0K4, fec: true, 201, out4, out int r4);
            var out3 = new List<byte[]>();
            rx.AdmitAll(p0K3, fec: true, 202, out3, out int r3);
            var out2 = new List<byte[]>();
            rx.AdmitAll(p0K2, fec: true, 203, out2, out int r2);
            check(r0 == 0 && r4 == 0 && r3 == 0 && r2 == 3 &&
                  out2.Count == 3 &&
                  out2[0].SequenceEqual(frames[1]) &&
                  out2[1].SequenceEqual(frames[2]) &&
                  out2[2].SequenceEqual(frames[3]),
                "SBT5 PushParity cascades across overlapping K=2,3,4 groups to recover 3 chained losses");
        }

        // 7a-2. OnDataAdded cascade: K=4, K=3, K=2 parities buffered first, then seq 1 arrives -> recovers 2,3,4 in order.
        {
            var rx = new PacketRepair.Receiver();
            var tmp = new List<byte[]>();
            rx.AdmitAll(p0K4, fec: true, 200, tmp, out _);
            rx.AdmitAll(p0K3, fec: true, 201, tmp, out _);
            rx.AdmitAll(p0K2, fec: true, 202, tmp, out _);
            var outData = new List<byte[]>();
            rx.AdmitAll(frames[0], fec: true, 203, outData, out int rec);
            check(rec == 3 && outData.Count == 4 &&
                  outData[0].SequenceEqual(frames[0]) &&
                  outData[1].SequenceEqual(frames[1]) &&
                  outData[2].SequenceEqual(frames[2]) &&
                  outData[3].SequenceEqual(frames[3]),
                "SBT5 OnDataAdded cascades across reverse-ordered K=4,3,2 groups when base frame arrives");
        }

        // 7a-3. Legacy SBT4 parity recovery cascades into waiting SBT5 K=3 group.
        {
            var legacyEnc = new PacketRepair.Encoder();
            legacyEnc.Push(frames[0], 100);
            byte[] legacyP = legacyEnc.Push(frames[1], 110)!;

            var rx = new PacketRepair.Receiver();
            var outList = new List<byte[]>();
            rx.AdmitAll(frames[0], fec: true, 200, outList, out _);
            outList.Clear();
            rx.AdmitAll(p0K3, fec: true, 201, outList, out int recBefore);
            outList.Clear();
            rx.AdmitAll(legacyP, fec: true, 202, outList, out int recCascade);
            check(recBefore == 0 && recCascade == 2 && outList.Count == 2 &&
                  outList[0].SequenceEqual(frames[1]) &&
                  outList[1].SequenceEqual(frames[2]),
                "legacy SBT4 parity recovery cascades into waiting SBT5 BlockDecoder group");
        }

        // 7a-4. TrySolveGroup falls back to P1 when P0 fails SolveOne (corrupt P0 length).
        {
            byte[] corruptP0K3 = (byte[])p0K3.Clone();
            // Flip encoded length high byte so SolveOne(P0) derives an impossible length > MaxGameLength and returns null.
            corruptP0K3[15] ^= 0xFF;

            // Case A: data present, corrupt P0 arrives first, then valid P1 arrives.
            var rxA = new PacketRepair.Receiver();
            var outA = new List<byte[]>();
            rxA.AdmitAll(frames[0], fec: true, 300, outA, out _);
            rxA.AdmitAll(frames[1], fec: true, 301, outA, out _);
            outA.Clear();
            rxA.AdmitAll(corruptP0K3, fec: true, 302, outA, out int recBadP0);
            rxA.AdmitAll(p1K3, fec: true, 303, outA, out int recFallbackP1);
            check(recBadP0 == 0 && recFallbackP1 == 1 && outA.Count == 1 && outA[0].SequenceEqual(frames[2]),
                "TrySolveGroup falls back to P1 when corrupt P0 fails SolveOne (parity arrival)");

            // Case B: corrupt P0 and valid P1 both buffered before triggering data arrives.
            var rxB = new PacketRepair.Receiver();
            var outB = new List<byte[]>();
            rxB.AdmitAll(corruptP0K3, fec: true, 300, outB, out _);
            rxB.AdmitAll(p1K3, fec: true, 301, outB, out _);
            rxB.AdmitAll(frames[0], fec: true, 302, outB, out _);
            outB.Clear();
            rxB.AdmitAll(frames[1], fec: true, 303, outB, out int recDataTrigger);
            check(recDataTrigger == 1 && outB.Count == 2 &&
                  outB[0].SequenceEqual(frames[1]) && outB[1].SequenceEqual(frames[2]),
                "TrySolveGroup falls back to P1 when corrupt P0 is stored alongside valid P1 (data arrival)");
        }
    }

    private static async Task CheckStunAndRelayDiscoveryAsync(Action<bool, string> check)
    {
        var stunV4 = new IPEndPoint(IPAddress.Parse("1.1.1.1"), 3478);
        var stunV6 = new IPEndPoint(IPAddress.Parse("2001:4860:4860::8888"), 3478);
        var mappedV6 = new IPEndPoint(IPAddress.Parse("2400:3200::1234"), 43210);
        var localV6 = new IPEndPoint(IPAddress.Parse("2400:3200::5678"), 43211);

        // 8a. IPv4 STUN sub-budget timeout still gives IPv6 STUN a budget slice to succeed.
        using (var udp = ManagedStun.Bind())
        {
            bool v6Probed = false;
            var sw = Stopwatch.StartNew();
            var res = await ManagedStun.DiscoverCore(
                udp,
                CancellationToken.None,
                tryUpnp: false,
                totalBudgetMs: 700,
                v4BudgetMs: 80,
                resolveV4: _ => Task.FromResult(new[] { stunV4 }),
                resolveV6: _ => Task.FromResult<IPEndPoint?>(stunV6),
                probeServer: async (server, token) =>
                {
                    if (server.AddressFamily == AddressFamily.InterNetwork)
                    {
                        await Task.Delay(Timeout.Infinite, token);
                        return new ManagedStun.Result(null, 0);
                    }
                    v6Probed = true;
                    return new ManagedStun.Result(mappedV6, 0);
                },
                localV6Fallback: () => localV6,
                startUpnp: (_, _) => Task.FromResult<ManagedUpnp.Lease?>(null));
            check(v6Probed && res.Candidate is null && mappedV6.Equals(res.V6) && sw.ElapsedMilliseconds < 650,
                $"IPv4 STUN sub-budget timeout preserves time for IPv6 STUN ({sw.ElapsedMilliseconds} ms)");
        }

        // 8b. Total budget expiry runs LocalGlobalV6Endpoint fallback in finally when !ct.IsCancellationRequested; skipped on ct cancel.
        using (var udp = ManagedStun.Bind())
        {
            var res = await ManagedStun.DiscoverCore(
                udp,
                CancellationToken.None,
                tryUpnp: false,
                totalBudgetMs: 120,
                v4BudgetMs: 60,
                resolveV4: _ => Task.FromResult(new[] { stunV4 }),
                resolveV6: _ => Task.FromResult<IPEndPoint?>(stunV6),
                probeServer: async (_, token) =>
                {
                    await Task.Delay(Timeout.Infinite, token);
                    return new ManagedStun.Result(null, 0);
                },
                localV6Fallback: () => localV6,
                startUpnp: (_, _) => Task.FromResult<ManagedUpnp.Lease?>(null));
            check(localV6.Equals(res.V6),
                "ManagedStun populates LocalGlobalV6Endpoint fallback in finally on STUN budget timeout");

            using var cancelCts = new CancellationTokenSource(40);
            bool fallbackCalledOnCancel = false;
            bool threwCanceled = false;
            try
            {
                await ManagedStun.DiscoverCore(
                    udp,
                    cancelCts.Token,
                    tryUpnp: false,
                    totalBudgetMs: 1000,
                    v4BudgetMs: 500,
                    resolveV4: _ => Task.FromResult(new[] { stunV4 }),
                    resolveV6: _ => Task.FromResult<IPEndPoint?>(stunV6),
                    probeServer: async (_, token) =>
                    {
                        await Task.Delay(Timeout.Infinite, token);
                        return new ManagedStun.Result(null, 0);
                    },
                    localV6Fallback: () => { fallbackCalledOnCancel = true; return localV6; },
                    startUpnp: (_, _) => Task.FromResult<ManagedUpnp.Lease?>(null));
            }
            catch (OperationCanceledException) { threwCanceled = true; }
            check(threwCanceled && !fallbackCalledOnCancel,
                "ManagedStun skips LocalGlobalV6Endpoint fallback when caller CancellationToken is cancelled");
        }

        // 8c. In-flight UPnP task completing after cancel triggers disposal continuation (no leaked router mapping).
        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        using (var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
        {
            listener.Start();
            int ctlPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            var deleteReceived = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var acceptCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var serverTask = Task.Run(async () =>
            {
                try
                {
                    using var client = await listener.AcceptTcpClientAsync(acceptCts.Token);
                    using var stream = client.GetStream();
                    byte[] buf = new byte[4096];
                    int n = await stream.ReadAsync(buf, acceptCts.Token);
                    string req = Encoding.UTF8.GetString(buf, 0, n);
                    deleteReceived.TrySetResult(req);
                    byte[] ok = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(ok, acceptCts.Token);
                }
                catch { }
            });

            var inFlightUpnp = new TaskCompletionSource<ManagedUpnp.Lease?>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var cancelCts = new CancellationTokenSource(40);
            bool canceled = false;
            try
            {
                await ManagedStun.DiscoverCore(
                    udp,
                    cancelCts.Token,
                    tryUpnp: true,
                    totalBudgetMs: 1000,
                    v4BudgetMs: 500,
                    resolveV4: async token => { await Task.Delay(Timeout.Infinite, token); return []; },
                    resolveV6: _ => Task.FromResult<IPEndPoint?>(null),
                    probeServer: (_, _) => Task.FromResult(new ManagedStun.Result(null, 0)),
                    localV6Fallback: () => null,
                    startUpnp: (_, _) => inFlightUpnp.Task);
            }
            catch (OperationCanceledException) { canceled = true; }

            // Complete the in-flight UPnP mapping AFTER DiscoverCore has exited cancelled.
            var lateLease = new ManagedUpnp.Lease(
                new IPEndPoint(IPAddress.Parse("1.2.3.4"), 42424),
                new Uri($"http://127.0.0.1:{ctlPort}/ctl/IPConn"),
                "urn:schemas-upnp-org:service:WANIPConnection:1");
            inFlightUpnp.SetResult(lateLease);

            string soapReq = await deleteReceived.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await serverTask;
            check(canceled && soapReq.Contains("DeletePortMapping", StringComparison.Ordinal),
                "in-flight UPnP lease completing after cancel is disposed via continuation (no lease leak)");
        }

        // 10. RelayDiscovery.ConnectFirstAsync enforces per-IP connect sub-timeout so blackhole A-record doesn't starve next IP.
        using (var tcpListener = new TcpListener(IPAddress.Loopback, 0))
        {
            tcpListener.Start();
            int port = ((IPEndPoint)tcpListener.LocalEndpoint).Port;
            using var acceptCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var acceptTask = Task.Run(async () =>
            {
                using var accepted = await tcpListener.AcceptTcpClientAsync(acceptCts.Token);
            });

            var blackhole = IPAddress.Parse("1.1.1.1");
            int attempts = 0;
            var sw = Stopwatch.StartNew();
            using var sock = await RelayDiscovery.ConnectFirstAsync(
                [blackhole, IPAddress.Loopback],
                port,
                perIpTimeoutMs: 120,
                acceptCts.Token,
                connect: async (s, ip, p, token) =>
                {
                    attempts++;
                    if (ip.Equals(blackhole))
                        await Task.Delay(Timeout.Infinite, token);
                    else
                        await s.ConnectAsync(ip, p, token);
                });
            await acceptTask;
            check(sock.Connected && attempts == 2 && sw.ElapsedMilliseconds < 1500,
                $"RelayDiscovery per-IP connect timeout advances past blackhole IP in {sw.ElapsedMilliseconds} ms");

            // Outer cancellation propagates OperationCanceledException immediately.
            using var outerCts = new CancellationTokenSource(50);
            bool propagatedCancel = false;
            try
            {
                using var _ = await RelayDiscovery.ConnectFirstAsync(
                    [blackhole, IPAddress.Loopback],
                    port,
                    perIpTimeoutMs: 5000,
                    outerCts.Token,
                    connect: async (_, _, _, token) => await Task.Delay(Timeout.Infinite, token));
            }
            catch (OperationCanceledException) { propagatedCancel = true; }
            check(propagatedCancel, "RelayDiscovery.ConnectFirstAsync propagates outer cancellation immediately");
        }
    }
}
