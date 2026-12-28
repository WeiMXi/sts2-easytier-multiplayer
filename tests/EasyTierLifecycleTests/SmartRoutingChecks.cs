using System.Net;
using System.Net.Sockets;
using System.Text;
using ManagedProof;

internal static class SmartRoutingChecks
{
    internal static async Task Run(Action<bool,string> check)
    {
        var health=new RelayHealth();
        health.Failure(100,403);
        check(health.Delay(true)==900000 && health.Delay(false)==1000,"403 cools down only with a working alternate");
        health.Reset();
        for(int i=0;i<9;i++){health.Connected(i*10000+1);health.Failure(i*10000+7000);}
        check(health.Delay(true)==180000 && health.Penalty(90000)>0,"rapid handshake success cannot reset flapping lane");
        health.Connected(91000);health.Failure(160000);
        check(health.Delay(true)==1000 && health.Penalty(225000)==0,"stable and idle links recover");
        var guest=new RoomRouting();
        var host=new RoomRouting();
        var timing=new RoomRouting();
        check(timing.DetailDue(1000) && !timing.DetailDue(3000) && timing.DetailDue(61000),
            "route change reports do not flood periodic lane details");
        timing.Sent(1000);
        timing.Logged(1000);
        timing.RouteChanged();
        timing.RouteChanged();
        check(timing.NextSend==3000 && timing.NextLog==3000,
            "early route change stays scheduled at the coalescing deadline");
        RoomRouting.Row[] rows=[new(4,true,true,40,2,0,0,0,0), new(1,true,false,290,28,1800,60,0,0)];
        var payload=guest.Encode(rows,false);
        check(payload.Length!=17 && payload[0]!=10 && !Enum.IsDefined((PacketPolicy)payload[0]),
            "new frame cannot be interpreted as a legacy game/probe/strategy frame");
        check(host.Receive(payload,false,1000) && host.Find(4,1000)?.Preferred==true &&
              host.Find(1,1000)?.LossBp==1800 && host.Find(0,1000)==null,"sparse room lane ids match regardless of local order");
        check(!host.Receive(payload,false,2000) && !host.Receive(payload,true,3000) &&
            !host.Receive(payload.AsSpan(0,payload.Length-1),false,4000),"duplicate, wrong direction and truncated reports rejected");
        var duplicate=guest.Encode([rows[0],rows[0]],false);
        check(!host.Receive(duplicate,false,5000),"duplicate lane and preferred flags rejected");
        var unavailable=rows[0] with {Ready=false,Preferred=false};
        check(unavailable.Bias>=rows[1].Bias,"unavailable remote lane cannot outrank a degraded one at equal local cost");
        var maliciousVote=guest.Encode([rows[0]],false);
        maliciousVote[^1]=1;
        check(!host.Receive(maliciousVote,false,6000) && host.Find(1,6000)==rows[1],
            "guest cannot inject a room tally or displace the previous report");
        var reply=host.Encode([rows[0] with {Votes=4,Seen=7}],true);
        check(guest.Receive(reply,true,2000) && guest.Find(4,2001)?.Votes==4,"host aggregates reach guest");
        PathQuality?[] local=[new(60,1,0,10),new(70,1,0,10),null];
        int[] bias=[host.Find(1,2000)!.Value.Bias,host.Find(4,2000)!.Value.Bias,0];
        var choice=new PathSelection();
        check(new PathSelection().Update(local,RoutingMode.Automatic,2000)==0 &&
            choice.Update(local,RoutingMode.Automatic,2000,bias)==1,"asymmetric remote quality changes pair choice; legacy uses local score");
        local[1]=null;
        check(choice.Update(local,RoutingMode.Automatic,2100,bias)==0,"local viability beats stale preference immediately");
        check(host.Find(1,36000)==null && !guest.Fresh(37000),"quality reports expire without a peer");
        using var listener=new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        using var ct=new CancellationTokenSource(5000);
        var messages=new List<string>();
        using var peer=new Peer("fixture","fixture",0,"fixture",messages.Add);
        var endpoint=new Uri($"ws://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
        var work=peer.Connect(endpoint,ct.Token);
        using var server=await listener.AcceptTcpClientAsync(ct.Token);
        var stream=server.GetStream();
        using var reader=new StreamReader(stream);
        while(await reader.ReadLineAsync(ct.Token) is {Length:>0}){}
        await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"),ct.Token);
        try{await work;}catch(System.Net.WebSockets.WebSocketException){}
        check(messages.Any(m=>m.Contains("http=403")) && !messages.Any(m=>m.Contains("127.0.0.1")) &&
            peer.Health.Delay(true)==900000,"real loopback HTTP 403 detected and redacted");
    }
}
