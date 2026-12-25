using System.Net;
using ManagedProof;

internal static class DiscoveryChecks
{
    internal static void Run(Action<bool,string> check)
    {
        byte[] id = Enumerable.Range(1, 12).Select(x => (byte)x).ToArray();
        byte[] mapped = [0,32,0,8,0,1,0x32,0x9a,0x29,0x1a,0xac,0x4a];
        byte[] legacy = [0,1,0,8,0,1,0x13,0x88,1,1,1,1];
        byte[] Reply(params byte[][] parts) => [1,1,0,(byte)parts.Sum(x=>x.Length),
            0x21,0x12,0xa4,0x42,..id,..parts.SelectMany(x=>x)];
        var expected = new IPEndPoint(IPAddress.Parse("8.8.8.8"),5000);
        check(expected.Equals(ManagedStun.Decode(Reply(legacy,mapped),id)), "legacy metadata before XOR address");
        check(expected.Equals(ManagedStun.Decode(Reply(mapped,legacy),id)), "legacy metadata cannot override XOR address");
        check(ManagedStun.Decode(Reply(legacy),id) is null, "plain address cannot nominate a candidate");
        check(ManagedStun.Decode(Reply(mapped,mapped),id) is null, "duplicate XOR rejected");
        check(ManagedStun.Decode(Reply(mapped,[0,1,0,0]),id) is null, "malformed legacy address rejected");
        check(ManagedStun.Decode(Reply(mapped,[0,0x77,0,0]),id) is null, "unknown required attribute rejected");
        check(ManagedStun.Decode(Reply(mapped),new byte[12]) is null, "wrong STUN transaction rejected");
        check(!RelayDiscovery.IsUsableDns(IPAddress.Parse("fec0:0:0:ffff::3%2")) &&
            RelayDiscovery.IsUsableDns(IPAddress.Parse("fec0:0:0:ffff::4")) &&
            RelayDiscovery.IsUsableDns(IPAddress.IPv6Loopback), "filter only Windows placeholder DNS addresses");
        byte[] txt = [0,1,0x80,0,0,1,0,1,0,0,0,0,1,97,0,0,16,0,1,
            0xc0,12,0,16,0,1,0,0,0,1,0,5,1,0xe4,2,0xb8,0xad];
        check(RelayDiscovery.ReadAnswers(txt,1,"a",16).Single()=="中", "TXT joins split UTF-8 before decoding");
        txt[^1]=0xff;
        try { RelayDiscovery.ReadAnswers(txt,1,"a",16); throw new Exception("accepted invalid UTF-8"); }
        catch (InvalidDataException) { check(true, "malformed TXT rejected"); }

        // Symmetric NAT port step estimation and candidate expansion.
        check(ManagedStun.EstimatePortStep(40000, 40001, 40002) == 1 &&
              ManagedStun.EstimatePortStep(40000, 40002, 40004) == 2 &&
              ManagedStun.EstimatePortStep(40010, 40008, 40006) == -2 &&
              ManagedStun.EstimatePortStep(40000, 40002, 40005) == 3,
            "linear symmetric NAT port steps estimated");
        check(ManagedStun.EstimatePortStep(40000, 40000, 40001) == 0 &&
              ManagedStun.EstimatePortStep(40000, 40002, 40001) == 0 &&
              ManagedStun.EstimatePortStep(40000, 51000, 32000) == 0,
            "random or non-monotonic symmetric NAT returns zero step");
        var expanded = ManagedStun.ExpandPredictedEndpoints(new IPEndPoint(IPAddress.Parse("1.1.1.1"), 40004), 2, 12);
        check(expanded.Length == 12 && expanded[0].Port == 40006 && expanded.Select(e => e.Port).Distinct().Count() == 12 &&
              expanded.All(e => e.Port is >= 1024 and <= 65535 && e.Address.Equals(IPAddress.Parse("1.1.1.1"))),
            "predicted endpoints expand uniquely within valid port range");

        // Private LAN IPv4 candidate gating.
        var lanEp = new IPEndPoint(IPAddress.Parse("192.168.1.20"), 41000);
        var linkLocalEp = new IPEndPoint(IPAddress.Parse("169.254.1.20"), 41000);
        var cgnatEp = new IPEndPoint(IPAddress.Parse("100.64.0.10"), 41000);
        check(!ManagedStun.ValidCandidate(lanEp) && ManagedStun.ValidCandidate(lanEp, allowPrivateV4: true) &&
              !ManagedStun.ValidCandidate(linkLocalEp, allowPrivateV4: true) &&
              !ManagedStun.ValidCandidate(cgnatEp, allowPrivateV4: true),
            "private LAN candidate requires explicit gate and rejects link-local/CGNAT");

        // ManagedDirectPath supports up to 24 candidates and private LAN only when explicitly allowed.
        var many = Enumerable.Range(0, 24).Select(i => new IPEndPoint(IPAddress.Parse("8.8.8.8"), 30000 + i)).ToArray();
        using (var _ = new ManagedDirectPath(many, new byte[32], new byte[32], true))
            check(true, "ManagedDirectPath accepts 24 candidates");
        bool rejected25 = false;
        try { _ = new ManagedDirectPath([.. many, new IPEndPoint(IPAddress.Parse("8.8.8.8"), 30025)], new byte[32], new byte[32], true); }
        catch (ArgumentException) { rejected25 = true; }
        check(rejected25, "ManagedDirectPath rejects more than 24 candidates");

        bool rejectedPrivateByDefault = false;
        try { _ = new ManagedDirectPath([lanEp], new byte[32], new byte[32], true); }
        catch (ArgumentException) { rejectedPrivateByDefault = true; }
        check(rejectedPrivateByDefault, "ManagedDirectPath rejects private LAN endpoint by default");

        var lanHostEp = new IPEndPoint(IPAddress.Parse("192.168.1.10"), 41001);
        using (var lanHost = new ManagedDirectPath([lanEp], new byte[32], new byte[32], true, allowPrivateV4: true))
        using (var lanGuest = new ManagedDirectPath([lanHostEp], new byte[32], new byte[32], false, allowPrivateV4: true))
        {
            var probe = lanHost.Probe(100)!;
            var echo = lanGuest.Receive(probe, lanHostEp, 105).Reply!;
            lanHost.Receive(echo, lanEp, 110);
            check(lanHost.Ready(110), "ManagedDirectPath completes handshake over private LAN when explicitly allowed");
        }

        // UPnP IGD SSDP/XML/SOAP parsing and SSRF safety checks.
        check(ManagedUpnp.ParseLocation("HTTP/1.1 200 OK\r\nLOCATION: http://192.168.1.1:5000/rootDesc.xml\r\n") ==
              new Uri("http://192.168.1.1:5000/rootDesc.xml") &&
              ManagedUpnp.ParseLocation("LOCATION: http://8.8.8.8:5000/rootDesc.xml\r\n") is null &&
              ManagedUpnp.ParseLocation("LOCATION: http://127.0.0.1:5000/rootDesc.xml\r\n") is null &&
              ManagedUpnp.ParseLocation("LOCATION: https://192.168.1.1/rootDesc.xml\r\n") is null,
            "UPnP SSDP location accepts only private LAN HTTP gateways");
        string descXml = """
            <root xmlns="urn:schemas-upnp-org:device-1-0">
              <device>
                <serviceList>
                  <service>
                    <serviceType>urn:schemas-upnp-org:service:WANPPPConnection:1</serviceType>
                    <controlURL>/ctl/PPP</controlURL>
                  </service>
                  <service>
                    <serviceType>urn:schemas-upnp-org:service:WANIPConnection:2</serviceType>
                    <controlURL>/ctl/IPConn2</controlURL>
                  </service>
                </serviceList>
              </device>
            </root>
            """;
        var parsedSvc = ManagedUpnp.ParseServiceControlUrl(descXml, new Uri("http://192.168.1.1:5000/rootDesc.xml"));
        check(parsedSvc is { ServiceType: "urn:schemas-upnp-org:service:WANIPConnection:2" } &&
              parsedSvc.Value.ControlUrl == new Uri("http://192.168.1.1:5000/ctl/IPConn2"),
            "UPnP description prefers WANIPConnection:2 and resolves relative controlURL");
        string crossHostXml = """
            <root><device><serviceList><service>
              <serviceType>urn:schemas-upnp-org:service:WANIPConnection:1</serviceType>
              <controlURL>http://192.168.1.2:5000/ctl</controlURL>
            </service></serviceList></device></root>
            """;
        check(ManagedUpnp.ParseServiceControlUrl(crossHostXml, new Uri("http://192.168.1.1:5000/rootDesc.xml")) is null,
            "UPnP rejects cross-host controlURL");
        check(ManagedUpnp.ParseExternalIp("<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body><u:GetExternalIPAddressResponse xmlns:u=\"urn:schemas-upnp-org:service:WANIPConnection:1\"><NewExternalIPAddress>1.2.3.4</NewExternalIPAddress></u:GetExternalIPAddressResponse></s:Body></s:Envelope>")?.Equals(IPAddress.Parse("1.2.3.4")) == true &&
              ManagedUpnp.ParseExternalIp("<r><NewExternalIPAddress>100.64.1.2</NewExternalIPAddress></r>") is null &&
              ManagedUpnp.ParseExternalIp("<r><NewExternalIPAddress>192.168.1.1</NewExternalIPAddress></r>") is null,
            "UPnP external IP accepts only public IPv4 and rejects CGNAT/private addresses");

        // P0: Authenticated peer endpoint learning + multi-exit CGNAT roaming (NAT1/2/UPnP <-> NAT4).
        {
            byte[] pairKey = Enumerable.Range(10, 32).Select(i => (byte)i).ToArray();
            byte[] pairEpoch = Enumerable.Range(50, 32).Select(i => (byte)i).ToArray();
            var hostEp = new IPEndPoint(IPAddress.Parse("1.1.1.1"), 41000);
            var guestStunEp = new IPEndPoint(IPAddress.Parse("8.8.8.8"), 42000);
            var guestRealCgnatEp = new IPEndPoint(IPAddress.Parse("9.9.9.9"), 51234);
            using var hPath = new ManagedDirectPath([guestStunEp], pairKey, pairEpoch, host: true);
            using var gPath = new ManagedDirectPath([hostEp], pairKey, pairEpoch, host: false);

            // Guest (NAT4 / multi-exit CGNAT) probes Host from a different public IP and port.
            var gProbe = gPath.Probe(1000)!;
            var (hEcho, _) = hPath.Receive(gProbe, guestRealCgnatEp, 1010);
            check(hEcho is not null && hPath.ObservedPeers().Length == 1 && hPath.ObservedPeers()[0].Equals(guestRealCgnatEp),
                "ManagedDirectPath learns authenticated peer endpoint across multi-exit CGNAT IP/port change");

            // Host immediately probes back the observed endpoint, completing bidirectional handshake in 1 RTT.
            var hReverseProbe = hPath.ProbeImmediate(1010)!;
            gPath.Receive(hEcho!, hostEp, 1020);
            var (gEcho, _) = gPath.Receive(hReverseProbe, hostEp, 1020);
            hPath.Receive(gEcho!, guestRealCgnatEp, 1030);
            check(gPath.Ready(1020) && hPath.Ready(1030) &&
                  hPath.Selected(1030)!.Equals(guestRealCgnatEp),
                "NAT1/2/UPnP <-> multi-exit NAT4 completes bidirectional handshake via observed endpoint");

            // Unauthenticated forged packet from arbitrary public IP is still rejected and never learned.
            byte[] forged = new byte[41];
            forged[0] = (byte)ManagedDirectPath.Kind.Probe;
            var (forgedReply, _) = hPath.Receive(forged, new IPEndPoint(IPAddress.Parse("4.2.2.1"), 55555), 1035);
            check(forgedReply is null && hPath.ObservedPeers().Length == 1,
                "unauthenticated packet from unknown IP is rejected and not learned");
        }

        // P1: Comb + Birthday Paradox target generation and NAT-aware punch strategy matrix.
        {
            var bases = new[]
            {
                new IPEndPoint(IPAddress.Parse("1.1.1.1"), 40000),
                new IPEndPoint(IPAddress.Parse("1.1.1.2"), 40000),
            };
            var spray = ManagedStun.BuildSprayTargets(bases, portStep: 2, maxTargets: 160, seed: 12345);
            check(spray.Length == 160 &&
                  spray.Distinct().Count() == 160 &&
                  spray.Any(e => e.Address.Equals(IPAddress.Parse("1.1.1.1"))) &&
                  spray.Any(e => e.Address.Equals(IPAddress.Parse("1.1.1.2"))) &&
                  spray.All(e => e.Port is >= 1024 and <= 65535),
                "BuildSprayTargets generates unique comb+birthday targets across multi-exit IPs");

            var coneCone = ManagedDirectLane.PlanPunch(NatMappingKind.Cone, NatMappingKind.Cone, hasPublicV4: true);
            var symCone = ManagedDirectLane.PlanPunch(NatMappingKind.SymmetricRandom, NatMappingKind.Cone, hasPublicV4: true);
            var coneSym = ManagedDirectLane.PlanPunch(NatMappingKind.Cone, NatMappingKind.SymmetricRandom, hasPublicV4: true);
            var linLin = ManagedDirectLane.PlanPunch(NatMappingKind.SymmetricLinear, NatMappingKind.SymmetricLinear, hasPublicV4: true);
            var symSym = ManagedDirectLane.PlanPunch(NatMappingKind.SymmetricRandom, NatMappingKind.MultiExit, hasPublicV4: true);
            var v6Only = ManagedDirectLane.PlanPunch(NatMappingKind.SymmetricRandom, NatMappingKind.SymmetricRandom, hasPublicV4: false);
            check(coneCone == new ManagedDirectLane.PunchPlan(0, 0) &&
                  symCone == new ManagedDirectLane.PunchPlan(48, 0) &&
                  coneSym == new ManagedDirectLane.PunchPlan(0, 384) &&
                  linLin == new ManagedDirectLane.PunchPlan(24, 160) &&
                  symSym == new ManagedDirectLane.PunchPlan(64, 384) &&
                  v6Only == new ManagedDirectLane.PunchPlan(0, 0),
                "NAT-aware punch planner selects optimal birthday/comb strategy per NAT pair");
        }
    }
}
