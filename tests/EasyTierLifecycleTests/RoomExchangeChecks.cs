using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reflection;

namespace ManagedProof;

// Exercise the actual probe queue, receive dispatcher, owner check, and room aggregation.
// Synthetic routes are scoped to the fixture. No traffic leaves the process.
internal sealed partial class BondTransport
{
    internal static async Task CheckRoomExchange(Action<bool,string> check)
    {
        const uint address=0x0a000040;
        var endpoint=new RelayDiscovery.Endpoint(new Uri("tcp://127.0.0.1:11010"),false);
        using var clientPeer=new Peer("test","secret",address,"test",null);
        using var serverPeer=new Peer("test","secret",HostIp,"test",null);
        var guestBond=Create(false,clientPeer,HostIp,serverPeer.Id);
        var server=Create(true,serverPeer,address,clientPeer.Id);
        using var guest=new Guest(new UdpClient(new IPEndPoint(IPAddress.Loopback,0)),PacketPolicy.Single,1,clientPeer.Id);
        server.guests[address]=guest;
        guest.Confirm[0]=Environment.TickCount64;
        var serverLane=server.paths[0];
        var clientLane=guestBond.paths[0];
        server.RefreshChoice(address,guest);
        check(!serverLane.Queue.Reader.TryRead(out _),"legacy guest receives no unsolicited telemetry");
        guestBond.RefreshChoice(HostIp,null);
        check(clientLane.Queue.Reader.TryRead(out var frame) && frame.Bytes[0]==RoomRouting.Tag &&
            frame.From==GuestPort && frame.To==ProbePort,"new guest enqueues a probe-port report");
        await server.Receive(serverLane,address,frame.From,frame.To,frame.Bytes,null,default);
        check(guest.Routing.Find(7,Environment.TickCount64) is {Ready:true},"host receives guest measurements");
        server.RefreshChoice(address,guest);
        check(serverLane.Queue.Reader.TryRead(out var reply) && reply.Owner==clientPeer.Id &&
            reply.From==ProbePort && reply.To==GuestPort,"host replies on the verified route");
        await guestBond.Receive(clientLane,HostIp,reply.From,reply.To,reply.Bytes,null,default);
        check(guestBond.hostHints.Find(7,Environment.TickCount64) is {Seen:1} &&
              guestBond.RoomHint(7,Environment.TickCount64).Contains("/1"),"room aggregate reaches guest HUD");
        check(!IsGameExtra(frame.From,frame.To,frame.Expiry) && !IsGameExtra(reply.From,reply.To,reply.Expiry)
            && IsGameExtra(Game,GuestPort,123) && IsGameExtra(GuestPort,Game,123)
            && !IsGameExtra(Game,GuestPort,null),"probe deadlines do not inflate game redundancy counters");
        check(server.OtherRelayAvailable(clientLane),"confirmed route to actual seat owner qualifies as backup");
        using (var second=new Guest(new UdpClient(new IPEndPoint(IPAddress.Loopback,0)),PacketPolicy.Single,1,clientPeer.Id+2))
        {
            server.guests[address+1]=second;
            long now=Environment.TickCount64;
            var votes=new RoomRouting().Encode([new(7,true,true,36,1,0,0,0,0)],false);
            check(second.Routing.Receive(votes,false,now) && server.RoomHint(7,now).Contains("1/2")
                && guest.Routing.Find(7,now)?.Preferred==false,"two guest preferences aggregate without changing the other pair");
            check(server.RoomHint(7,now+RoomRouting.FreshMs)=="" && !server.OtherRelayAvailable(clientLane),
                "stale votes expire and a guest without backup prevents long cooldown");
            server.guests.TryRemove(address+1,out _);
        }
        using var other=new Guest(new UdpClient(new IPEndPoint(IPAddress.Loopback,0)),PacketPolicy.Single,1,clientPeer.Id+1);
        server.guests[address]=other;
        other.Confirm[0]=Environment.TickCount64;
        await server.Receive(serverLane,address,frame.From,frame.To,frame.Bytes,null,default);
        check(!server.OtherRelayAvailable(clientLane) && !server.Viable(serverLane,address,other),
            "stale seat route cannot delay recovery of the last usable link");
        check(!other.Routing.Fresh(Environment.TickCount64),"re-leased guest rejects previous owner report");

        BondTransport Create(bool hostSide,Peer peer,uint target,uint owner)
        {
            const BindingFlags f=BindingFlags.NonPublic|BindingFlags.Instance;
            typeof(Peer).GetField("linkReady",f)!.SetValue(peer,1);
            var routes=(ConcurrentDictionary<uint,(uint,long)>)typeof(Peer).GetField("routes",f)!.GetValue(peer)!;
            routes[target]=(owner,Environment.TickCount64);
            var b=new BondTransport(hostSide,0,"test","secret","test",[(7,"fixture",endpoint)],()=>0,_=>{},RoutingMode.Automatic);
            b.paths=[new Path(0,7,endpoint,peer){LastConfirm=Environment.TickCount64}];
            return b;
        }
    }
}
