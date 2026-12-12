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
    }
}
