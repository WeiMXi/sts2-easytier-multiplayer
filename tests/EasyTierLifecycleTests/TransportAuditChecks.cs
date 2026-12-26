using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using ManagedProof;
using Sts2LanConnect.Scripts;

internal static class TransportAuditChecks
{
    internal static void Run(Action<bool, string> check)
    {
        CheckEndpointParsing(check);
        CheckUdpRelayFramingAsync(check).GetAwaiter().GetResult();
        CheckPeerHandshakeOverflowAsync(check).GetAwaiter().GetResult();
        CheckPeerProbeRelayRttAsync(check).GetAwaiter().GetResult();
        CheckManagedDirectLaneLoopbackAsync(check).GetAwaiter().GetResult();
        CheckSteamBackupIndependentFromSmart(check);
        CheckBondRetireClearsSteamBackup(check);
        CheckHostRelayRetry(check);
        CheckRelayProofLifetime(check);
        CheckConnectProgressConcurrency(check);
    }

    private static void CheckEndpointParsing(Action<bool, string> check)
    {
        check(!LanConnectNetUtil.TryParseEndpoint("192.168.1.20:0", out _, out _, out _),
            "LAN endpoint rejects port 0");
        check(!LanConnectNetUtil.TryParseEndpoint("localhost:0", out _, out _, out _),
            "LAN endpoint rejects localhost port 0");
        check(LanConnectNetUtil.TryParseEndpoint("localhost", out string ip1, out ushort p1, out _)
            && ip1 == "127.0.0.1" && p1 == LanConnectConstants.DefaultPort,
            "LAN endpoint parses bare localhost with default port");
        check(LanConnectNetUtil.TryParseEndpoint("localhost:33772", out string ip2, out ushort p2, out _)
            && ip2 == "127.0.0.1" && p2 == 33772,
            "LAN endpoint parses localhost with explicit port");
        check(LanConnectNetUtil.TryParseEndpoint("192.168.1.20:33771", out string ip3, out ushort p3, out _)
            && ip3 == "192.168.1.20" && p3 == 33771,
            "LAN endpoint parses IPv4 with explicit port");
        check(!LanConnectNetUtil.TryParseEndpoint("192.168.1.20:70000", out _, out _, out _)
            && !LanConnectNetUtil.TryParseEndpoint("::1", out _, out _, out _),
            "LAN endpoint rejects out-of-range ports and IPv6");
    }

    private static async Task CheckUdpRelayFramingAsync(Action<bool, string> check)
    {
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)server.Client.LocalEndPoint!).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        byte[] expectedPayload = new byte[32];
        RandomNumberGenerator.Fill(expectedPayload);

        var serverTask = Task.Run(async () =>
        {
            var req = await server.ReceiveAsync(cts.Token);
            uint conn = BinaryPrimitives.ReadUInt32LittleEndian(req.Buffer);
            byte[] nonce = req.Buffer[8..16];

            // Stray oversized datagram before valid handshake response must not abort Open().
            await server.SendAsync(new byte[128], req.RemoteEndPoint, cts.Token);

            var reply = new byte[16];
            BinaryPrimitives.WriteUInt32LittleEndian(reply, conn);
            reply[4] = 2;
            BinaryPrimitives.WriteUInt16LittleEndian(reply.AsSpan(6), 8);
            nonce.CopyTo(reply, 8);
            await server.SendAsync(reply, req.RemoteEndPoint, cts.Token);

            // Oversized stray datagram before valid data frame must not kill Read().
            await server.SendAsync(new byte[2100], req.RemoteEndPoint, cts.Token);

            var data = new byte[8 + expectedPayload.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(data, conn);
            data[4] = 3;
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(6), (ushort)expectedPayload.Length);
            expectedPayload.CopyTo(data, 8);
            await server.SendAsync(data, req.RemoteEndPoint, cts.Token);

            var close = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(close, conn);
            close[4] = 4;
            BinaryPrimitives.WriteUInt16LittleEndian(close.AsSpan(6), 0);
            await server.SendAsync(close, req.RemoteEndPoint, cts.Token);
        }, cts.Token);

        using var relay = await UdpRelay.Open(new Uri($"udp://127.0.0.1:{port}"), discovered: false, cts.Token);
        byte[] got = await relay.Read(cts.Token);
        check(got.SequenceEqual(expectedPayload), "UdpRelay ignores oversized datagrams and delivers valid payload");

        bool closedCleanly = false;
        try { await relay.Read(cts.Token); }
        catch (EndOfStreamException) { closedCleanly = true; }
        check(closedCleanly, "UdpRelay translates type-4 close frame to EndOfStreamException");
        await serverTask;
    }

    private static async Task CheckPeerHandshakeOverflowAsync(Action<bool, string> check)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(cts.Token);
            using var stream = client.GetStream();
            var lenBuf = new byte[4];
            await stream.ReadExactlyAsync(lenBuf, cts.Token);
            int len = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
            var req = new byte[len];
            await stream.ReadExactlyAsync(req, cts.Token);

            // Protobuf payload: field 1 = magic, field 2 = (ulong)uint.MaxValue + 7 (overflows uint).
            using var pb = new MemoryStream();
            void WriteVarint(ulong v) { while (v >= 0x80) { pb.WriteByte((byte)((v & 0x7f) | 0x80)); v >>= 7; } pb.WriteByte((byte)v); }
            WriteVarint(1 << 3); WriteVarint(0xd1e1a5e1);
            WriteVarint(2 << 3); WriteVarint((ulong)uint.MaxValue + 7UL);
            WriteVarint(3 << 3); WriteVarint(1);
            byte[] body = pb.ToArray();

            var frame = new byte[16 + body.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(0), 7);
            frame[8] = 2; // handshake
            BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(12), (uint)body.Length);
            body.CopyTo(frame, 16);

            var outLen = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(outLen, frame.Length);
            await stream.WriteAsync(outLen, cts.Token);
            await stream.WriteAsync(frame, cts.Token);
        }, cts.Token);

        try
        {
            var identity = new Peer.PeerIdentity(0);
            using var peer = new Peer("sts2-overflow-test", "secret", identity, "token", null);
            bool invalidData = false;
            try
            {
                await peer.Connect(new Uri($"tcp://127.0.0.1:{port}"), cts.Token);
            }
            catch (InvalidDataException) { invalidData = true; }
            check(invalidData && peer.RelayId == 0,
                "Peer.Connect rejects out-of-range relay ID with InvalidDataException without mutating RelayId");
            await serverTask;
        }
        finally
        {
            listener.Stop();
        }
    }

    private static async Task CheckPeerProbeRelayRttAsync(Action<bool, string> check)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var serverTask = Task.Run(async () =>
        {
            // 1. Valid shared relay handshake with simulated 35 ms application RTT.
            using (var client = await listener.AcceptTcpClientAsync(cts.Token))
            using (var stream = client.GetStream())
            {
                var lenBuf = new byte[4];
                await stream.ReadExactlyAsync(lenBuf, cts.Token);
                int len = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
                var req = new byte[len];
                await stream.ReadExactlyAsync(req, cts.Token);

                await Task.Delay(35, cts.Token);

                using var pb = new MemoryStream();
                void WriteVarint(ulong v) { while (v >= 0x80) { pb.WriteByte((byte)((v & 0x7f) | 0x80)); v >>= 7; } pb.WriteByte((byte)v); }
                void WriteBytes(int field, byte[] data) { WriteVarint(((ulong)field << 3) | 2); WriteVarint((ulong)data.Length); pb.Write(data); }
                WriteVarint(1 << 3); WriteVarint(0xd1e1a5e1);
                WriteVarint(2 << 3); WriteVarint(999);
                WriteVarint(3 << 3); WriteVarint(1);
                WriteBytes(5, System.Text.Encoding.UTF8.GetBytes("shared-relay"));
                WriteBytes(6, new byte[32]); // zero digest for shared relay
                byte[] body = pb.ToArray();

                var frame = new byte[16 + body.Length];
                BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(0), 999);
                frame[8] = 2; // handshake
                BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(12), (uint)body.Length);
                body.CopyTo(frame, 16);

                var outLen = new byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(outLen, frame.Length);
                await stream.WriteAsync(outLen, cts.Token);
                await stream.WriteAsync(frame, cts.Token);
            }

            // 2. Non-EasyTier service speaking garbage over TCP.
            using (var client = await listener.AcceptTcpClientAsync(cts.Token))
            using (var stream = client.GetStream())
            {
                var lenBuf = new byte[4];
                await stream.ReadExactlyAsync(lenBuf, cts.Token);
                int len = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
                var req = new byte[len];
                await stream.ReadExactlyAsync(req, cts.Token);

                byte[] garbage = new byte[24];
                BinaryPrimitives.WriteInt32LittleEndian(garbage.AsSpan(0), 20);
                garbage[12] = 99; // invalid frame type
                await stream.WriteAsync(garbage, cts.Token);
            }
        }, cts.Token);

        try
        {
            var probeLog=new List<string>();
            long rtt = await Peer.ProbePool(new Uri($"tcp://127.0.0.1:{port}"), cts.Token,false,probeLog.Add);
            check(probeLog.Count==2 && probeLog.All(line=>line.StartsWith("relay.connect.") &&
                !line.Contains("127.0.0.1") && !line.Contains("relay=")), "pool probe keeps classified events and drops raw handshake identity");
            check(rtt is >= 25 and < 2000, $"Peer.ProbeRelayRttAsync measures real handshake RTT ({rtt} ms)");

            bool rejectedNonRelay = false;
            try { _ = await Peer.ProbeRelayRttAsync(new Uri($"tcp://127.0.0.1:{port}"), cts.Token); }
            catch (InvalidDataException) { rejectedNonRelay = true; }
            check(rejectedNonRelay, "Peer.ProbeRelayRttAsync rejects non-EasyTier TCP service");
            await serverTask;
        }
        finally
        {
            listener.Stop();
        }
    }

    private static async Task CheckManagedDirectLaneLoopbackAsync(Action<bool, string> check)
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] epoch = RandomNumberGenerator.GetBytes(32);
        var hostEp = new IPEndPoint(IPAddress.Parse("1.1.1.1"), 40001);
        var guestEp = new IPEndPoint(IPAddress.Parse("8.8.8.8"), 40002);

        bool rejectedLoopback = false;
        try { _ = new ManagedDirectPath([new IPEndPoint(IPAddress.Loopback, 40001)], key, epoch, host: true); }
        catch (ArgumentException) { rejectedLoopback = true; }
        check(rejectedLoopback, "ManagedDirectPath rejects loopback endpoint");

        using var hostPath = new ManagedDirectPath([guestEp], key, epoch, host: true);
        using var guestPath = new ManagedDirectPath([hostEp], key, epoch, host: false);
        long now = 10_000;
        var hostProbe = hostPath.Probe(now)!;
        var (guestEcho, _) = guestPath.Receive(hostProbe, hostEp, now + 5);
        var (hostEchoReply, _) = hostPath.Receive(guestEcho!, guestEp, now + 10);
        check(hostEchoReply is null && hostPath.Ready(now + 10), "ManagedDirectPath host becomes ready after echo");

        var guestProbe = guestPath.Probe(now + 10)!;
        var (hostEcho, _) = hostPath.Receive(guestProbe, guestEp, now + 15);
        guestPath.Receive(hostEcho!, hostEp, now + 20);
        check(guestPath.Ready(now + 20), "ManagedDirectPath guest becomes ready after echo");

        byte[] plaintext = [1, 2, 3, 4, 5, 6, 7, 8];
        byte[] wire = guestPath.Game(plaintext, now + 25)!;
        var (_, received) = hostPath.Receive(wire, guestEp, now + 30);
        check(received is not null && received.SequenceEqual(plaintext), "ManagedDirectPath encrypts and decrypts game frames");
        var (_, replayed) = hostPath.Receive(wire, guestEp, now + 31);
        check(replayed is null && hostPath.Rejected == 1, "ManagedDirectPath rejects replayed game frame");

        var sock = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var lane = new ManagedDirectLane([guestEp], key, epoch, host: true,
            (_, _) => Task.FromResult(true), cts.Token, sock);
        await Task.Delay(50, cts.Token);
        await lane.DisposeAsync();
        check(lane.Finished, "ManagedDirectLane DisposeAsync terminates background loops cleanly");

        // Verify birthday paradox multi-socket pool spawns and disposes cleanly without socket/task leaks.
        var sock2 = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var birthdayLane = new ManagedDirectLane([guestEp], key, epoch, host: false,
            (_, _) => Task.FromResult(true), cts.Token, sock2,
            localNat: NatMappingKind.SymmetricRandom, peerNat: NatMappingKind.Cone, auxSocketOverride: 8);
        await Task.Delay(120, cts.Token);
        await birthdayLane.DisposeAsync();
        check(birthdayLane.Finished && birthdayLane.Tx > 0,
            "ManagedDirectLane birthday pool probes across auxiliary sockets and disposes cleanly");
    }

    private static void CheckSteamBackupIndependentFromSmart(Action<bool, string> check)
    {
        var availability = new AdaptiveAvailability();
        long now = Environment.TickCount64;
        availability.Observe(true, now - 5_000);

        using var guestUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var bond = new BondTransport(
            host: false,
            port: 0,
            name: "sts2-steam-smart-test",
            secret: "secret",
            token: "token",
            endpoints: [(0, "0000000000000001", new RelayDiscovery.Endpoint(new Uri("tcp://127.0.0.1:11010"), false))],
            allowed: () => 0,
            report: _ => { },
            mode: RoutingMode.Automatic,
            guestAvailability: availability);

        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        typeof(BondTransport).GetField("localPolicy", flags)!.SetValue(bond, PacketPolicy.Smart);
        typeof(BondTransport).GetField("_directGuestSocket", flags)!.SetValue(bond, guestUdp);

        // Attach a verified, ready SteamBackupPipe for HostIp while zero EasyTier/P2P paths are ready.
        var localId = Guid.NewGuid();
        var remoteId = Guid.NewGuid();
        var guestPipe = new SteamBackupPipe(76561198000000108UL, localId, remoteId);
        var hostPipe = new SteamBackupPipe(76561198000000207UL, remoteId, localId);
        byte[] challenge = guestPipe.Probe(now)!;
        guestPipe.Receive(76561198000000108UL, hostPipe.Receive(76561198000000207UL, challenge, now).Reply!, now);
        check(guestPipe.Ready(now), "SteamBackupPipe is ready independently");

        var binding = bond.AddSteamBackup(LoopbackTransport.HostIp, guestPipe);
        check(binding is not null, "BondTransport attaches permanent Steam backup lane");

        // Trigger RefreshChoice with no EasyTier/P2P paths ready. Smart acceleration must still mark waiting/outage.
        typeof(BondTransport).GetMethod("RefreshChoice", flags)!.Invoke(bond, [LoopbackTransport.HostIp, null]);
        string strategy = bond.PacketStrategy(LoopbackTransport.HostIp);
        check(strategy.Contains("智能加速") && strategy.Contains("等待恢复"),
            "ready Steam backup does not count as a Smart Acceleration route: " + strategy);

        bond.RemoveSteamBackup(binding!);
    }

    private static void CheckBondRetireClearsSteamBackup(Action<bool, string> check)
    {
        using var guestUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var bond = new BondTransport(
            host: false,
            port: 0,
            name: "sts2-retire-steam-test",
            secret: "secret",
            token: "token",
            endpoints: [(0, "0000000000000001", new RelayDiscovery.Endpoint(new Uri("tcp://127.0.0.1:11010"), false))],
            allowed: () => 0,
            report: _ => { },
            mode: RoutingMode.Automatic);

        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        typeof(BondTransport).GetField("_directGuestSocket", flags)!.SetValue(bond, guestUdp);

        var pipe1 = new SteamBackupPipe(76561198000000109UL, Guid.NewGuid(), Guid.NewGuid());
        var first = bond.AddSteamBackup(LoopbackTransport.HostIp, pipe1);
        check(first is not null, "first Steam backup attaches to target IP");

        var retire = typeof(BondTransport).GetMethod("Retire", flags)!;
        retire.Invoke(bond, [LoopbackTransport.HostIp]);

        var pipe2 = new SteamBackupPipe(76561198000000110UL, Guid.NewGuid(), Guid.NewGuid());
        var second = bond.AddSteamBackup(LoopbackTransport.HostIp, pipe2);
        check(second is not null, "Retire clears stale Steam backup so re-leased IP can attach a new pipe");
        bond.RemoveSteamBackup(second!);
    }

    private static void CheckHostRelayRetry(Action<bool, string> check)
    {
        // Seed the same route and round-trip state as the relay readers. No sockets
        // connect to a remote endpoint and no wall-clock retry sleeps are needed.
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        var endpoint = new RelayDiscovery.Endpoint(new Uri("tcp://127.0.0.1:11010"), false);
        var bond = new BondTransport(true, 0, "retry", "secret", "token", [], () => 0, _ => { }, RoutingMode.Automatic);
        var type = typeof(BondTransport);
        var pathType = type.GetNestedType("Path", System.Reflection.BindingFlags.NonPublic)!;
        var guestType = type.GetNestedType("Guest", System.Reflection.BindingFlags.NonPublic)!;
        using var failed = new Peer("retry-a", "secret", LoopbackTransport.HostIp, "token", null);
        using var backup = new Peer("retry-b", "secret", LoopbackTransport.HostIp, "token", null);
        var paths = Array.CreateInstance(pathType, 2);
        paths.SetValue(Activator.CreateInstance(pathType, flags, null, [0, 0, endpoint, failed], null), 0);
        paths.SetValue(Activator.CreateInstance(pathType, flags, null, [1, 1, endpoint, backup], null), 1);
        type.GetField("paths", flags)!.SetValue(bond, paths);
        var method = type.GetMethod("OtherRelayAvailable", flags)!;
        bool CanBackOff() => (bool)method.Invoke(bond, [paths.GetValue(0)])!;
        var ready = typeof(Peer).GetField("linkReady", flags)!;
        ready.SetValue(backup, 1);
        backup.Advertised.TrySetResult();
        check(CanBackOff(), "an empty host may back off with another advertised relay");

        var guests = (System.Collections.IDictionary)type.GetField("guests", flags)!.GetValue(bond)!;
        var routes = (System.Collections.IDictionary)typeof(Peer).GetField("routes", flags)!.GetValue(backup)!;
        long[] Add(UdpClient socket, uint address, uint owner)
        {
            var guest = Activator.CreateInstance(guestType, flags, null, [socket, PacketPolicy.Smart, 2, owner], null)!;
            var confirm = (long[])guestType.GetField("Confirm", flags)!.GetValue(guest)!;
            confirm[0] = Environment.TickCount64 - 8_000; // primary expired before the next dial
            guests.Add(address, guest);
            routes.Add(address, (owner, Environment.TickCount64));
            return confirm;
        }
        using var a = new UdpClient();
        using var b = new UdpClient();
        var first = Add(a, 0x0a000040, 2);
        check(!CanBackOff(), "host advertisement and a route alone cannot back off the only common relay");
        first[1] = Environment.TickCount64;
        check(CanBackOff(), "recent round trip on another route allows normal backoff");
        var second = Add(b, 0x0a000041, 3);
        check(!CanBackOff(), "a different teammate's healthy alternate cannot cover an isolated player");
        second[1] = Environment.TickCount64;
        check(CanBackOff(), "every affected teammate has a verified alternative");
        routes[0x0a000041u] = (4u, Environment.TickCount64);
        check(!CanBackOff(), "a new occupant of a reused address cannot inherit another guest's backup");
        routes[0x0a000041u] = (3u, Environment.TickCount64);
        second[1] -= 2_000;
        check(Peer.RemainingRetry(1_100, 8, CanBackOff(), false) == 0,
            "an expired alternate wakes the host from a long retry delay");
        second[0] = Environment.TickCount64 - 31_000;
        check(!CanBackOff(), "fast retries cover a long outage beyond the original timeout");
        second[0] = Environment.TickCount64 - 96_000;
        check(!CanBackOff(), "an old timestamp alone cannot retire a guest that still holds a lease");
        second[0] = -100000;
        check(!CanBackOff(), "a new guest still needs a working route before the host can back off");
        guests.Remove(0x0a000041u);
        check(CanBackOff(), "a retired guest no longer forces fast retries");
        var enabled = pathType.GetField("Enabled", flags)!;
        enabled.SetValue(paths.GetValue(1), false);
        check(!CanBackOff(), "a verified trial slot cannot delay recovery before it carries game traffic");
        enabled.SetValue(paths.GetValue(1), true);
        ready.SetValue(backup, 0);
        check(!CanBackOff(), "a closed backup does not count despite fresh probes");
    }

    private static void CheckRelayProofLifetime(Action<bool, string> check)
    {
        var route = new Peer.LinkActivity(1_000);
        var other = new Peer.LinkActivity(1_000);
        var challenges = new ProbeWindow<Peer.RelayProbe>(1_800, static (a, b) => a == b);
        challenges.Issue(new(41, route), 6_500);
        check(!route.Confirm(challenges, 42, 6_800) && !other.Confirm(challenges, 41, 6_850) &&
            route.LastConfirmed == 1_000 && other.LastConfirmed == 1_000,
            "unknown echoes and another relay cannot extend the keepalive");
        check(route.Confirm(challenges, 41, 7_000) && route.LastPong == 1_000 &&
            !Peer.KeepaliveExpired(8_000, route.LastConfirmed, 0) &&
            Peer.KeepaliveExpired(8_000, other.LastConfirmed, 0),
            "a valid round trip preserves just the working lane when relay pongs stop");
        check(!route.Confirm(challenges, 41, 7_100) && route.LastConfirmed == 7_000,
            "duplicate echoes never refresh the watchdog");
        challenges.Issue(new(42, route), 7_200);
        var reopened = new Peer.LinkActivity(7_300);
        check(!reopened.Confirm(challenges, 42, 7_400) && reopened.LastConfirmed == 7_300,
            "a reply from before reconnect cannot keep a new relay session alive");
        check(!route.Confirm(challenges, 42, 9_001) && route.LastConfirmed == 7_000,
            "an expired probe cannot revive a stalled route");
        challenges.Issue(new(43, route), 12_000);
        check(Peer.KeepaliveExpired(13_501, route.LastConfirmed, 0),
            "outbound probes alone cannot conceal an outage");
        check(route.Confirm(challenges, 43, 13_502, measure: false) &&
            route.LastConfirmed == 13_502 && challenges.Quality(13_502).Samples == 0,
            "a timely piggybacked reply confirms reachability without inventing RTT");
        reopened.Pong(10_000);
        check(reopened.LastPong == 10_000 && !Peer.KeepaliveExpired(16_000, reopened.LastConfirmed, 0) &&
            Peer.KeepaliveExpired(17_000, reopened.LastConfirmed, 0),
            "idle hosts still use the relay heartbeat and detect genuine silence");
    }

    private static void CheckConnectProgressConcurrency(Action<bool, string> check)
    {
        var first = EasyTierConnectProgress.Begin(host: false, EasyTierConnectProgress.Stage.GuestLocal);
        var second = EasyTierConnectProgress.Begin(host: false, EasyTierConnectProgress.Stage.GuestRelays);
        first.Dispose();
        first.Cancel();
        first.Dispose();
        var currentField = typeof(EasyTierConnectProgress).GetField("_current",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        check(ReferenceEquals(currentField.GetValue(null), second),
            "disposing an earlier progress operation does not clobber a newer active operation");
        second.Cancel();
        check(second.Token.IsCancellationRequested, "active progress operation remains cancellable");
        second.Dispose();
        check(currentField.GetValue(null) is null, "disposing cancelled active operation clears _current");
    }
}
